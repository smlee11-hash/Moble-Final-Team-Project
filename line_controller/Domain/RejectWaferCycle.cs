namespace LineController;

internal sealed record MarkTarget(string Die, double X, double Y)
{
    public bool IsValid => (Die is "D1" or "D2" or "D3" or "D4") && double.IsFinite(X) && double.IsFinite(Y);
}

internal enum MarkObservation { Ok, Missing, Outside, Unknown }
internal enum MarkOutcome { Pending, Skipped, Ok, Failed }

internal sealed record RejectPickupRequest(string CmdId, string ArrivalId);
internal sealed record MarkRequest(string CmdId, string ArrivalId, int? DiscNo, string MarkFrame, IReadOnlyList<MarkTarget> Targets);

internal sealed class RejectWaferCycle(string cycleId, WaferInspection inspection, WaferArrival pickupArrival)
{
    private enum Phase { Handoff, Transfer, StoppingAtMark, CheckingDisc, ReadyToMark, Marking, ReadyToDischarge, Discharging, StoppingAfterDischarge, Complete }

    private Phase _phase;
    private bool _released;
    private bool _robotClear;
    private bool _beltConfirmed;
    private bool _binConfirmed;
    private bool _beltEmpty;
    private string? _markArrivalId;
    private string? _beltCmdId;
    private string? _stopCheckId;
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
    public bool Completed => _phase == Phase.Complete;
    public bool IsMarking => _phase == Phase.Marking;
    public bool AwaitingMarkArrival =>
        _phase == Phase.Transfer && _beltConfirmed && Outcome == MarkOutcome.Pending && _markArrivalId is null;
    public bool AtAuxEntry => _phase == Phase.Handoff;
    public bool IsDischarging => _phase is Phase.Discharging or Phase.StoppingAfterDischarge or Phase.Complete;
    public bool MarkParked => _phase == Phase.ReadyToDischarge && _penClear;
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

    public string? TryCheckDiscStopped()
    {
        if (_phase != Phase.StoppingAtMark || !_beltConfirmed)
            return null;

        _phase = Phase.CheckingDisc;
        return _stopCheckId = $"{cycleId}-disc-stop";
    }

    public void ReportDiscStopped(string cmdId, string arrivalId, bool stopped)
    {
        // R2 펄스 출력 OFF와 CAM2가 관측한 원판 정지를 모두 확인한 뒤 펜을 내린다.
        if (_phase == Phase.CheckingDisc && _stopCheckId == cmdId && _markArrivalId == arrivalId && stopped)
            _phase = Phase.ReadyToMark;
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
        _phase == Phase.ReadyToDischarge && _penClear ? RequestBelt("discharge", Phase.Discharging) : null;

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
        if (!_markDone || !_penClear || observations is null ||
            _targets.Any(target => !observations.TryGetValue(target.Die, out var result) || result == MarkObservation.Unknown))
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

        Outcome = !outside && missing.Length == 0 ? MarkOutcome.Ok : MarkOutcome.Failed;
        _phase = Phase.ReadyToDischarge;
    }
}
