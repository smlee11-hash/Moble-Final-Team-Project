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

    public Task<KpiReport> GetKpiAsync(KpiRange range)
    {
        lock (_gate)
        {
            IEnumerable<Disc> discs = _discs.Values;
            discs = range switch
            {
                KpiRange.Lot => discs.Where(d => d.Lot == _lot),
                KpiRange.Today => discs.Where(d => d.FedAt.Date == DateTime.Today),
                _ => discs,
            };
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
            var report = new KpiReport(range, judged.Count, ok, ng, unknown,
                c?.OeePct ?? 0, c?.AvailPct ?? 0, c?.PerfPct ?? 0, c?.QualPct ?? 0,
                defects, byDie, buckets, EquipTimes(), EquipWindowSec,
                _spc.Values.OrderByDescending(s => s.At)
                    .Select(s => new SpcRecord(s.At, s.Text, s.ClearedAt is { } t ? Math.Max(0, (t - s.At).TotalSeconds) : null)).ToList());
            return Task.FromResult(report);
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
