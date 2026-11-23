namespace LineController;

internal sealed partial class IntegratedLine
{
    public const string CountersTopic = "line/counters";
    private string? _counterRunId;
    private RunCounters _counters = new(0, 0, 0, 0);
    private RunCounters? _publishedCounters;
    private readonly HashSet<string> _countedInputs = new(StringComparer.Ordinal);
    private readonly HashSet<string> _countedInspections = new(StringComparer.Ordinal);

    internal sealed record RunCounters(int Input, int Ok, int Ng, int Unknown);

    public RunCounters InitialCountersForPublish() => _publishedCounters = _counters;

    private void StartCounterRun(string runId)
    {
        // 일시정지·재검에서 재개할 때는 기존 runId를 유지하므로 수량도 이어진다.
        if (_counterRunId == runId)
            return;

        _counterRunId = runId;
        _countedInputs.Clear();
        _countedInspections.Clear();
        _counters = new(0, 0, 0, 0);
    }

    private void CountInput(SingleWaferCycle wafer)
    {
        // R2의 출구 IR 통과를 한 번 확인한 투입 건만 센다.
        if (_counterRunId is not null && _countedInputs.Add(wafer.CycleId))
            _counters = _counters with { Input = _counters.Input + 1 };
    }

    private void CountInspection(SingleWaferCycle wafer, InspectionVerdict verdict)
    {
        // CAM1에서 받아 해당 투입 건에 연결된 판정만 센다. 검사 전 원판은 판정 불가로 올리지 않는다.
        if (!_countedInputs.Contains(wafer.CycleId) || !_countedInspections.Add(wafer.CycleId))
            return;

        _counters = verdict switch
        {
            InspectionVerdict.Ok => _counters with { Ok = _counters.Ok + 1 },
            InspectionVerdict.Ng => _counters with { Ng = _counters.Ng + 1 },
            _ => _counters with { Unknown = _counters.Unknown + 1 },
        };
    }

    private void PublishCounters()
    {
        if (_publishedCounters == _counters)
            return;

        Send(CountersTopic, _counters, retain: true);
        _publishedCounters = _counters;
    }
}
