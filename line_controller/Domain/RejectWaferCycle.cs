namespace LineController;

internal sealed record MarkTarget(string Die, double X, double Y)
{
    public bool IsValid => (Die is "D1" or "D2" or "D3" or "D4") && double.IsFinite(X) && double.IsFinite(Y);
}

internal enum MarkObservation { Ok, Missing, Outside, Unknown }
internal enum MarkOutcome { Pending, Skipped, Ok, Failed, Unverified }

internal sealed record RejectPickupRequest(string CmdId, string ArrivalId);
internal sealed record MarkRequest(string CmdId, string ArrivalId, int? DiscNo, string MarkFrame, IReadOnlyList<MarkTarget> Targets);

internal sealed class RejectWaferCycle(string cycleId, WaferInspection inspection, WaferArrival pickupArrival)
{
    private enum Phase
    {
        Handoff, Transfer, StoppingAtMark, CheckingDisc, DiscStopped, ClosingClamp, ClampClosed, CheckingClampedDisc,
        ReadyToMark, Marking, ReadyToDischarge, OpeningClamp, Discharging, StoppingAfterDischarge, Complete,
    }

    private Phase _phase;
    private bool _released;
    private bool _robotClear;
    private bool _beltConfirmed;
    private bool _binConfirmed;
    private bool _beltEmpty;
    private string? _markArrivalId;
    private string? _beltCmdId;
    private string? _stopCheckId;
    private bool _useClamp;
    private bool _clampReopened;
    private MarkRequest? _markRequest;
    private IReadOnlyList<MarkTarget> _targets = inspection.MarkTargets?.DistinctBy(target => target.Die).ToArray() ?? [];
    private IReadOnlyDictionary<string, MarkObservation>? _observations;
    private bool _markDone;
    private bool _penClear;
    private int _markAttempts;
    private readonly Dictionary<string, (MarkObservation Result, string CmdId)> _verifiedDies = new();

    public RejectPickupRequest Pickup { get; } = new($"{cycleId}-reject-pick", pickupArrival.Id);
    public MarkOutcome Outcome { get; private set; } =
        inspection.Verdict == InspectionVerdict.Ng ? MarkOutcome.Pending : MarkOutcome.Skipped;
    public string OutcomeDetail => Outcome switch
    {
        MarkOutcome.Ok => "마킹 성공",
        MarkOutcome.Failed => "마킹 실패",
        MarkOutcome.Unverified => "마킹 확인 불가",
        _ => "마킹 생략",
    };
    public bool Completed => _phase == Phase.Complete;
    public bool IsMarking => _phase == Phase.Marking;
    public bool MarkResultRecorded { get; set; }

    public void CompleteSharedDischarge()
    {
        // 앞 원판만 수거되고 뒤 원판이 벨트에 남아 있다. 전체 비움과 벨트 정지는 뒤 원판이 처리한다.
        if (_phase == Phase.Discharging && _binConfirmed)
            _phase = Phase.Complete;
    }
    public bool AwaitingMarkArrival =>
        _phase == Phase.Transfer && _beltConfirmed && Outcome == MarkOutcome.Pending && _markArrivalId is null;
    public bool AtAuxEntry => _phase == Phase.Handoff;
    public bool IsDischarging => _phase is Phase.Discharging or Phase.StoppingAfterDischarge or Phase.Complete;
    public bool MarkParked => _phase == Phase.ReadyToDischarge && _penClear && (!_useClamp || _clampReopened);
    public bool RequiresClosedClampForMark => _useClamp && _phase == Phase.ReadyToMark;
    public bool RobotHandoffComplete => _released && _robotClear;
    public bool EntryWasClear { get; set; }
    public string? MarkArrivalId => _markArrivalId;
    public string? ActiveMarkId => _markRequest?.CmdId;
    public IReadOnlyDictionary<string, (MarkObservation Result, string CmdId)> VerifiedDies => _verifiedDies;

    public void ReportRobotHandoff(string cmdId, bool released = false, bool clearAux = false)
    {
        if (_phase != Phase.Handoff || Pickup.CmdId != cmdId)
            return;

        _released |= released;
        _robotClear |= clearAux;
    }

    public string? TryStartTransfer(bool penClear)
    {
        // R4는 놓기 절차 완료와 로봇 이탈을 각각 보고한다. 원판 도착은 CAM2가 확인한다.
        if (_phase != Phase.Handoff || !RobotHandoffComplete || !penClear)
            return null;

        return RequestBelt("transfer", Phase.Transfer);
    }

    public void ReportAtMark(string arrivalId, int? discNo)
    {
        if (_phase != Phase.Transfer || _markArrivalId is not null || string.IsNullOrWhiteSpace(arrivalId) ||
            (discNo is int observed && (inspection.DiscNo ?? pickupArrival.DiscNo) is int expected && observed != expected))
            return;

        _markArrivalId = arrivalId;
        if (Outcome == MarkOutcome.Skipped)
            _phase = Phase.Discharging;
    }

    public string? TryStopAtMark() =>
        _phase == Phase.Transfer && _beltConfirmed && _markArrivalId is not null
            ? RequestBelt("mark-stop", Phase.StoppingAtMark)
            : null;

    public void ReportBeltOutput(string cmdId, bool pulseOutput)
    {
        if (_beltCmdId != cmdId)
            return;

        if (_phase is Phase.Transfer or Phase.Discharging)
            _beltConfirmed = pulseOutput;
        else if (_phase == Phase.StoppingAtMark && !pulseOutput)
            _beltConfirmed = true;
        else if (_phase == Phase.StoppingAfterDischarge && !pulseOutput)
            _phase = Phase.Complete;
    }

    public string? TryCheckDiscStopped(bool useClamp = false)
    {
        if (_phase == Phase.StoppingAtMark && _beltConfirmed)
        {
            _useClamp = useClamp;
            _phase = Phase.CheckingDisc;
            return _stopCheckId = $"{cycleId}-disc-stop";
        }
        if (_phase == Phase.ClampClosed)
        {
            _phase = Phase.CheckingClampedDisc;
            return _stopCheckId = $"{cycleId}-disc-stop-clamped";
        }
        return null;
    }

    public bool IsCurrentStopCheck(string cmdId, string arrivalId) =>
        (_phase is Phase.CheckingDisc or Phase.CheckingClampedDisc) && _stopCheckId == cmdId && _markArrivalId == arrivalId;

    public void ReportDiscStopped(string cmdId, string arrivalId, bool stopped)
    {
        // 고정부 사용 시 닫기 전후를 서로 다른 CAM2 확인 명령으로 판단한다.
        if (stopped && IsCurrentStopCheck(cmdId, arrivalId))
            _phase = _useClamp && _phase == Phase.CheckingDisc ? Phase.DiscStopped : Phase.ReadyToMark;
    }

    public bool TryBeginClampClose()
    {
        if (_phase != Phase.DiscStopped)
            return false;
        _phase = Phase.ClosingClamp;
        return true;
    }

    public bool TryBeginClampOpen()
    {
        if (!_useClamp || _clampReopened || !_penClear || _phase != Phase.ReadyToDischarge)
            return false;
        _phase = Phase.OpeningClamp;
        return true;
    }

    public void ConfirmClampPosition(bool open)
    {
        if (!open && _phase == Phase.ClosingClamp)
            _phase = Phase.ClampClosed;
        else if (open && _phase == Phase.OpeningClamp)
        {
            _clampReopened = true;
            _phase = Phase.ReadyToDischarge;
        }
    }

    public MarkRequest? TryRequestMark()
    {
        if (_phase != Phase.ReadyToMark)
            return null;

        _phase = Phase.Marking;
        _markDone = false;
        _penClear = false;
        _observations = null;
        _markAttempts++;
        return _markRequest = new($"{cycleId}-mark-{_markAttempts}",
            _markArrivalId!, inspection.DiscNo, inspection.MarkFrame!, _targets);
    }

    public void ReportMarkProgress(string cmdId, bool done = false, bool penClear = false)
    {
        if (_phase != Phase.Marking || _markRequest?.CmdId != cmdId)
            return;

        _markDone |= done;
        _penClear |= penClear;
        FinishMarkAttempt();
    }

    public void ReportMarkVerification(string cmdId, IReadOnlyDictionary<string, MarkObservation> observations)
    {
        if (_phase != Phase.Marking || _markRequest?.CmdId != cmdId)
            return;

        _observations = new Dictionary<string, MarkObservation>(observations);
        FinishMarkAttempt();
    }

    public string? TryStartDischarge() =>
        _phase == Phase.ReadyToDischarge && _penClear && (!_useClamp || _clampReopened)
            ? RequestBelt("discharge", Phase.Discharging) : null;

    public bool ReportDischarge(string arrivalId, bool binConfirmed = false, bool beltEmpty = false)
    {
        // 마킹 구역 이탈만으로는 수거 처리하지 않는다. 이 시험은 수거 위치 통과와 벨트 비움을 기다린다.
        if (_phase != Phase.Discharging || _markArrivalId != arrivalId)
            return false;

        bool newDischarge = binConfirmed && !_binConfirmed;
        _binConfirmed |= binConfirmed;
        _beltEmpty |= beltEmpty;
        return newDischarge;
    }

    public string? TryStopAfterDischarge() =>
        _phase == Phase.Discharging && _beltConfirmed && _binConfirmed && _beltEmpty
            ? RequestBelt("discharge-stop", Phase.StoppingAfterDischarge)
            : null;

    private string RequestBelt(string operation, Phase next)
    {
        _phase = next;
        _beltConfirmed = false;
        return _beltCmdId = $"{cycleId}-aux-{operation}";
    }

    private void FinishMarkAttempt()
    {
        var observations = _observations;
        // R5의 UNKNOWN은 다이의 점을 판독하지 못했다는 결과다. 결과가 빠진 다이는 계속 기다린다.
        if (!_markDone || !_penClear || observations is null ||
            _targets.Any(target => !observations.ContainsKey(target.Die)))
            return;

        foreach (MarkTarget target in _targets)
            _verifiedDies[target.Die] = (observations[target.Die], _markRequest!.CmdId);

        var missing = _targets.Where(target => observations[target.Die] == MarkObservation.Missing).ToArray();
        bool outside = _targets.Any(target => observations[target.Die] == MarkObservation.Outside);
        if (!outside && missing.Length > 0 && _markAttempts == 1)
        {
            // 첫 마킹에서 실제로 빠졌다고 확인한 다이만 한 번 더 요청한다.
            _targets = missing;
            _phase = Phase.ReadyToMark;
            return;
        }

        Outcome = outside || missing.Length > 0 ? MarkOutcome.Failed
            : _verifiedDies.Values.Any(observation => observation.Result == MarkObservation.Unknown)
                ? MarkOutcome.Unverified : MarkOutcome.Ok;
        _phase = Phase.ReadyToDischarge;
    }
}
