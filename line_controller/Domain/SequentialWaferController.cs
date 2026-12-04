using Moble.LineContracts;

namespace LineController;

internal enum DrainStopResult { Ignored, Drained, RestartRequired }

internal sealed class SequentialWaferController(string runId)
{
    private readonly HashSet<string> _completedArrivalIds = new(StringComparer.Ordinal);
    private SingleWaferCycle? _activeCycle;
    private WaferInspection? _lastDetachedInspection;
    private int _sequence;
    private bool _cam1Ready = true;
    private int _drainSequence;
    private string? _drainStopId;
    private bool _resumeRequested;
    private bool _restartPending;

    public RunState State { get; private set; } = RunState.Running;
    public SingleWaferCycle? ActiveCycle => _activeCycle;

    public SingleWaferCycle? TryRequestNextFeed(
        bool mainPulseOutput, bool feederReady,
        string inspectionSessionId, int lastPassSeq, LoadingSlot targetSlot, WaferLot? lot = null)
    {
        // 주 벨트와 받침에는 한 장만 둔다. 동시 운전에서는 받침을 비운 원판을 별도 구간으로 넘긴다.
        if (!_cam1Ready || _restartPending || _activeCycle is { Completed: false } ||
            targetSlot.State != LoadingSlotState.Empty ||
            string.IsNullOrWhiteSpace(inspectionSessionId) || lastPassSeq < 0)
            return null;

        if ((_activeCycle?.Inspection ?? _lastDetachedInspection) is { } previous && previous.SessionId == inspectionSessionId)
            lastPassSeq = Math.Max(lastPassSeq, previous.PassSeq);

        int nextSequence = _sequence + 1;
        var candidate = new SingleWaferCycle(
            $"{runId}-{nextSequence}", inspectionSessionId, lastPassSeq, targetSlot, _completedArrivalIds, lot);
        if (!candidate.TryRequestFeed(State, mainPulseOutput, feederReady))
            return null;

        // 이전에 완료한 CAM3 도착 이벤트가 재전송돼도 새 원판에 연결하지 않는다.
        if (_activeCycle?.Arrival is { } previousArrival)
            _completedArrivalIds.Add(previousArrival.Id);

        _activeCycle = candidate;
        _sequence = nextSequence;
        return candidate;
    }

    public SingleWaferCycle? DetachForOverlap(bool pickupCleared)
    {
        if (State != RunState.Running || _activeCycle is not { Completed: false } cycle ||
            (!pickupCleared && cycle.Reject?.IsMarking != true))
            return null;

        // 로봇이나 보조 벨트로 넘긴 원판의 늦은 CAM1·CAM3 보고를 뒤 원판에 연결하지 않는다.
        if (cycle.Arrival is { } arrival)
            _completedArrivalIds.Add(arrival.Id);
        _lastDetachedInspection = cycle.Inspection;
        _activeCycle = null;
        return cycle;
    }

    public void ReportCam1Ready(bool ready)
    {
        _cam1Ready = ready;
        if (!ready)
            _activeCycle?.HoldTransferAfterCam1Loss();
    }

    public bool TryReconcileInspection(WaferArrival observedArrival) =>
        _cam1Ready && _activeCycle?.TryReconcileInspection(observedArrival) == true;

    public bool TryBeginDrain()
    {
        if (State != RunState.Running)
            return false;

        State = RunState.Draining;
        return true;
    }

    public string? TryRequestDrainStop(bool auxStopped)
    {
        // 기존 원판의 적재·수거 및 보조 벨트 정지 확인 뒤 R2에 메인 정지를 한 번 요청한다.
        if (State != RunState.Draining || _activeCycle is { Completed: false } || !auxStopped || _drainStopId is not null)
            return null;

        _drainStopId = $"{runId}-drain-{++_drainSequence}-main-stop";
        return _drainStopId;
    }

    public bool TryCancelDrain(bool canResume)
    {
        if (State != RunState.Draining || !canResume || !_cam1Ready || _resumeRequested)
            return false;

        if (_drainStopId is not null)
            _resumeRequested = true;
        else
            State = RunState.Running;

        return true;
    }

    public DrainStopResult ReportDrainStop(string cmdId, bool mainPulseOutput)
    {
        if (_drainStopId != cmdId || mainPulseOutput)
            return DrainStopResult.Ignored;

        _drainStopId = null;
        State = RunState.Idle;
        _restartPending = _resumeRequested;
        _resumeRequested = false;
        return _restartPending ? DrainStopResult.RestartRequired : DrainStopResult.Drained;
    }

    public bool ConfirmMainRestart(bool mainPulseOutput)
    {
        if (!_restartPending || !_cam1Ready || !mainPulseOutput)
            return false;

        _restartPending = false;
        State = RunState.Running;
        return true;
    }
}
