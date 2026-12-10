using WpfHmi.Core.Models;

namespace WpfHmi.Core.Mes;

/// <summary>가짜 MES — ⑤ 통계·OEE 계산. 진짜는 MES(R6)가 계산 (TODO(R6)).</summary>
public sealed partial class FakeMesClient
{
    /// <summary>설비 상태 시간을 보는 기간 (화면설계 "15분").</summary>
    public const double EquipWindowSec = 15 * 60;

    /// <summary>설비 상태 시간 카드에 넣는 설비 (화면설계: 공급·로봇·플로터·AGV).</summary>
    private static readonly (string Key, string Name)[] EquipShown = [("feeder", "공급"), ("robot", "로봇"), ("marking", "플로터"), ("agv", "AGV")];

    private LineCounters? _lastCounters;
    private readonly Dictionary<string, List<(DateTime From, EquipState State)>> _equipLog = [];
    private readonly Dictionary<string, SpcOpen> _spc = [];

    private sealed record SpcOpen(DateTime At, string Text) { public DateTime? ClearedAt { get; set; } }

    private void TrackEquip(EquipStatus e)
    {
        if (!_equipLog.TryGetValue(e.Key, out var log)) _equipLog[e.Key] = log = [];
        if (log.Count > 0 && log[^1].State == e.State) return;
        log.Add((_clock(), e.State));
        // 오래된 기록은 버림 (기간 앞 1개는 남겨 시작 상태로 씀)
        var cut = _clock().AddSeconds(-EquipWindowSec);
        while (log.Count > 1 && log[1].From < cut) log.RemoveAt(0);
    }

    private void TrackSpc(IReadOnlyList<ActiveAlarm> active)
    {
        var now = _clock();
        foreach (var a in active.Where(a => a.Code == "SPC_ALARM" && !_spc.ContainsKey(a.AlarmId)))
            _spc[a.AlarmId] = new SpcOpen(a.Ts, a.Detail);
        foreach (var (id, open) in _spc)
            if (open.ClearedAt is null && active.All(a => a.AlarmId != id)) open.ClearedAt = now;
    }

    /// <summary>가짜 로트 목록 = 이번 실행 동안 원판이 들어온 로트 (+ 원판이 아직 없는 지금 로트). Key = 로트 번호.</summary>
    public Task<IReadOnlyList<LotSummary>> GetLotsAsync()
    {
        lock (_gate)
        {
            var lots = _discs.Values.GroupBy(d => d.Lot)
                .Select(g => Summary(g.Key, g))
                .ToList();
            if (_lot != "-" && lots.All(l => l.Key != _lot)) lots.Add(Summary(_lot, []));
            return Task.FromResult<IReadOnlyList<LotSummary>>(
                lots.OrderByDescending(l => l.Running).ThenByDescending(l => l.StartedAt).ToList());
        }
    }

    private LotSummary Summary(string lot, IEnumerable<Disc> discs)
    {
        var list = discs.ToList();
        var judged = list.Where(d => d.Result is not null && d.Inspection is not null).ToList();
        return new LotSummary(lot, lot, list.FirstOrDefault()?.Recipe ?? _recipe, lot == _lot,
            list.Count > 0 ? list.Min(d => d.FedAt) : null, null,
            judged.Count, judged.Count(d => d.Result == InspectResult.Ok));
    }

    public Task<KpiReport> GetKpiAsync(string? lotKey = null)
    {
        lock (_gate)
        {
            var lotNo = lotKey ?? _lot;
            var discs = _discs.Values.Where(d => d.Lot == lotNo).ToList();
            LotSummary? lot = lotNo == "-" && discs.Count == 0 ? null : Summary(lotNo, discs);
            var judged = discs.Where(d => d.Result is not null && d.Inspection is not null).ToList();
            var ok = judged.Count(d => d.Result == InspectResult.Ok);
            var ng = judged.Count(d => d.Result == InspectResult.Ng);
            var unknown = judged.Count(d => d.Result == InspectResult.Unknown);

            // 불량 다이 (NG 원판의 불량 다이 모두)
            var badDies = judged.Where(d => d.Result == InspectResult.Ng)
                .SelectMany(d => d.Inspection!.Dies.Where(x => x.State != DieState.Normal)).ToList();
            var defects = badDies.GroupBy(x => x.State).Select(g => new DefectCount(g.Key, g.Count()))
                .OrderByDescending(x => x.Count).ThenBy(x => x.Kind).ToList();
            var byDie = new[] { "D1", "D2", "D3", "D4" }.ToDictionary(n => n, n => badDies.Count(x => x.Name == n));

            // 5분 묶음 수율 (판정 시각 기준)
            var buckets = judged
                .GroupBy(d => Floor5(d.Inspection!.Ts))
                .OrderBy(g => g.Key)
                .Select(g =>
                {
                    var okN = g.Count(d => d.Result == InspectResult.Ok);
                    return new YieldBucket(g.Key, g.Count(), okN, Math.Round(100.0 * okN / g.Count(), 1));
                }).ToList();

            // OEE: 가짜는 라인의 최근 지표를 그대로 씀 (진짜는 범위별로 MES가 계산 — TODO(R1·R6))
            var c = _lastCounters;
            var report = new KpiReport(lot, judged.Count, ok, ng, unknown,
                c?.OeePct, c?.AvailPct, c?.PerfPct, c?.QualPct,   // W8: 가짜 라인 지표가 아직 없으면 null (0 % 아님) — 운전 화면과 같은 출처
                defects, byDie, buckets, 300, EquipTimes(), EquipWindowSec, false,
                _spc.Values.OrderByDescending(s => s.At)
                    .Select(s => new SpcRecord(s.At, s.Text, s.ClearedAt is { } t ? Math.Max(0, (t - s.At).TotalSeconds) : null)).ToList());
            return Task.FromResult(report);
        }
    }

    /// <summary>
    /// ① 운전 화면 로트 누계·KPI. 수량은 이번 로트의 원판 기록, 처리량·OEE는 가짜 라인의 최근 지표.
    /// 로트가 없거나 판정 0장이면 수율 null.
    /// </summary>
    public Task<LiveKpi> GetLiveKpiAsync()
    {
        lock (_gate)
        {
            if (LineStateInfo.LotOrNull(_lot) is null || _lot == "-") return Task.FromResult(new LiveKpi(null, null, null, null, null));
            var discs = _discs.Values.Where(d => d.Lot == _lot).ToList();
            var judged = discs.Where(d => d.Result is not null && d.Inspection is not null).ToList();
            var ok = judged.Count(d => d.Result == InspectResult.Ok);
            var counts = new LotKpiCounts(discs.Count, ok, judged.Count(d => d.Result == InspectResult.Ng),
                judged.Count(d => d.Result == InspectResult.Unknown));
            double? yield = judged.Count == 0 ? null : Math.Round(100.0 * ok / judged.Count, 1);
            var c = _lastCounters;
            return Task.FromResult(new LiveKpi(_lot, _lot, yield, c?.ThroughputPerMin, c?.OeePct, "RUN", counts));
        }
    }

    private static DateTime Floor5(DateTime t) => new(t.Year, t.Month, t.Day, t.Hour, t.Minute / 5 * 5, 0, t.Kind);

    /// <summary>최근 15분을 가동(Run)·대기(Idle·Warn)·고장(Down)으로 나눈 초.</summary>
    private IReadOnlyList<EquipTime> EquipTimes()
    {
        var now = _clock();
        var start = now.AddSeconds(-EquipWindowSec);
        var result = new List<EquipTime>();
        foreach (var (key, name) in EquipShown)
        {
            double run = 0, idle = 0, down = 0;
            if (_equipLog.TryGetValue(key, out var log))
                for (var i = 0; i < log.Count; i++)
                {
                    var from = log[i].From < start ? start : log[i].From;
                    var to = i + 1 < log.Count ? log[i + 1].From : now;
                    var sec = Math.Max(0, (to - from).TotalSeconds);
                    switch (log[i].State)
                    {
                        case EquipState.Run: run += sec; break;
                        case EquipState.Down: down += sec; break;
                        default: idle += sec; break;
                    }
                }
            result.Add(new EquipTime(key, name, run, idle, down));
        }
        return result;
    }
}
