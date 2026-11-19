using Moble.LineContracts;

namespace LineController;

internal sealed class ActiveWaferTracker(string runId)
{
    private readonly Dictionary<string, SingleWaferCycle> _cycles = new(StringComparer.Ordinal);
    private int _sequence;

    public int Count => _cycles.Count;

    public SingleWaferCycle? TryRegisterFeed(
        RunState state, bool mainPulseOutput, bool feederReady,
        string inspectionSessionId, int lastPassSeq, LoadingSlot targetSlot, WaferLot lot)
    {
        // 투입이 허용된 원판마다 별도 처리 건을 연다. 구간별 투입 허가는 이 클래스의 호출자가 판단한다.
        int nextSequence = _sequence + 1;
        var cycle = new SingleWaferCycle(
            $"{runId}-{nextSequence}", inspectionSessionId, lastPassSeq, targetSlot, lot: lot);
        if (!cycle.TryRequestFeed(state, mainPulseOutput, feederReady))
            return null;

        _cycles.Add(cycle.CycleId, cycle);
        _sequence = nextSequence;
        return cycle;
    }

    public SingleWaferCycle? FindInProgress(string cycleId) =>
        _cycles.TryGetValue(cycleId, out var cycle) && !cycle.Completed ? cycle : null;

    public bool TryCloseCompleted(string cycleId)
    {
        // 적재나 수거가 완료된 원판만 추적에서 닫는다. 이후에 온 응답은 다른 원판에 붙이지 않는다.
        return _cycles.TryGetValue(cycleId, out var cycle) && cycle.Completed && _cycles.Remove(cycleId);
    }
}
