using System.Text.Json;
using Moble.LineContracts;

namespace LineController;

internal sealed partial class IntegratedLine
{
    public const string CountersTopic = "line/counters";
    private const string CounterRunState = "run-counters";
    private CounterCheckpoint? _restoredCounterRun;
    private string? _counterRunId;
    private RunCounters _counters = new(0, 0, 0, 0);
    private RunCounters? _publishedCounters;
    private readonly HashSet<string> _countedInputs = new(StringComparer.Ordinal);
    private readonly HashSet<string> _countedInspections = new(StringComparer.Ordinal);

    internal sealed record RunCounters(int Input, int Ok, int Ng, int Unknown);

    private sealed record CounterCheckpoint(string RunId, string LotNo, int? RecipeId, int RecipeVersion,
        RunCounters Counters, string[] InputCycles, string[] InspectionCycles);

    public RunCounters InitialCountersForPublish() => _publishedCounters = _counters;

    public void RestoreCounterCheckpoint()
    {
        if (pendingMes.ReadLineState(CounterRunState) is not { } saved)
            return;
        if (saved.Deserialize<CounterCheckpoint>(LineMessageJson.Options) is not
                { RunId.Length: > 0, LotNo.Length: > 0, RecipeVersion: > 0,
                    InputCycles: { } inputs, InspectionCycles: { } inspections, Counters: { } counts } checkpoint ||
            counts.Ok < 0 || counts.Ng < 0 || counts.Unknown < 0 || counts.Input != inputs.Length ||
            (long)counts.Ok + counts.Ng + counts.Unknown != inspections.Length ||
            inputs.Any(string.IsNullOrWhiteSpace) || inspections.Any(string.IsNullOrWhiteSpace) ||
            inputs.Distinct(StringComparer.Ordinal).Count() != inputs.Length ||
            inspections.Distinct(StringComparer.Ordinal).Count() != inspections.Length ||
            inspections.Except(inputs, StringComparer.Ordinal).Any())
            throw new InvalidDataException("저장된 운전 회차 수량을 읽을 수 없습니다.");
        _restoredCounterRun = checkpoint;
    }

    private static bool CounterLotMatches(CounterCheckpoint checkpoint, MesLot? lot) =>
        lot is not null && checkpoint.LotNo == lot.Number && checkpoint.RecipeVersion == lot.RecipeVersion &&
        checkpoint.RecipeId == lot.Recipe.Int("id");

    private void ObserveCounterLot()
    {
        if (_restoredCounterRun is not { } checkpoint || !_activeRecipeMesObserved)
            return;
        if (!CounterLotMatches(checkpoint, _latestMesLot))
        {
            CloseCounterRun();
            return;
        }
        if (!CounterLotMatches(checkpoint, _appliedLot) || _counterRunId == checkpoint.RunId)
            return;

        // 활성 로트를 대조한 뒤에만 이전 회차를 표시한다. 장비의 RUN 허가는 기존 복구 조건이 담당한다.
        _counterRunId = checkpoint.RunId;
        _counters = checkpoint.Counters;
        _countedInputs.UnionWith(checkpoint.InputCycles);
        _countedInspections.UnionWith(checkpoint.InspectionCycles);
        log.Write("counter-run-restored", new { checkpoint.RunId, checkpoint.LotNo });
    }

    private void StartCounterRun()
    {
        ObserveCounterLot();
        if (_restoredCounterRun is { } restored && _counterRunId == restored.RunId)
        {
            _runId = restored.RunId;
            _restoredCounterRun = null;
            return;
        }
        // 일시정지·재검 재개는 같은 회차를 계속 쓴다. 비우기 완료 후의 RUN은 새 ID로 집계한다.
        if (_state == RunState.Paused && _runId is not null && _counterRunId == _runId)
            return;

        string runId = NewId();
        var counts = new RunCounters(0, 0, 0, 0);
        if (_appliedLot is { } lot)
            SaveCounterCheckpoint(runId, new WaferLot(lot.Number, lot.RecipeVersion, lot.Recipe.Int("id")), counts, [], []);
        _runId = _counterRunId = runId;
        _countedInputs.Clear();
        _countedInspections.Clear();
        _counters = counts;
    }

    private void CloseCounterRun()
    {
        pendingMes.ClearLineState(CounterRunState);
        _restoredCounterRun = null;
    }

    private void SaveCounterCheckpoint(string runId, WaferLot lot, RunCounters counts,
        IEnumerable<string> inputs, IEnumerable<string> inspections) =>
        pendingMes.SaveLineState(CounterRunState, JsonSerializer.SerializeToElement(new CounterCheckpoint(
            runId, lot.Number, lot.RecipeId, lot.RecipeVersion, counts,
            inputs.ToArray(), inspections.ToArray()), LineMessageJson.Options));

    private void CountInput(SingleWaferCycle wafer)
    {
        // R2의 출구 IR 통과를 한 번 확인한 투입 건만 센다.
        if (_counterRunId is not { } runId || _countedInputs.Contains(wafer.CycleId))
            return;
        var counts = _counters with { Input = _counters.Input + 1 };
        if (wafer.Lot is { } lot)
            SaveCounterCheckpoint(runId, lot, counts, _countedInputs.Append(wafer.CycleId), _countedInspections);
        _countedInputs.Add(wafer.CycleId);
        _counters = counts;
    }

    private void CountInspection(SingleWaferCycle wafer, InspectionVerdict verdict)
    {
        // CAM1에서 받아 해당 투입 건에 연결된 판정만 센다. 검사 전 원판은 판정 불가로 올리지 않는다.
        if (_counterRunId is not { } runId || !_countedInputs.Contains(wafer.CycleId) || _countedInspections.Contains(wafer.CycleId))
            return;

        var counts = verdict switch
        {
            InspectionVerdict.Ok => _counters with { Ok = _counters.Ok + 1 },
            InspectionVerdict.Ng => _counters with { Ng = _counters.Ng + 1 },
            _ => _counters with { Unknown = _counters.Unknown + 1 },
        };
        if (wafer.Lot is { } lot)
            SaveCounterCheckpoint(runId, lot, counts, _countedInputs, _countedInspections.Append(wafer.CycleId));
        _countedInspections.Add(wafer.CycleId);
        _counters = counts;
    }

    private void PublishCounters()
    {
        if (_publishedCounters == _counters)
            return;

        Send(CountersTopic, _counters, retain: true);
        _publishedCounters = _counters;
    }
}
