using System.Text.Json.Nodes;
using WaferMes.Data;

namespace WaferMes.Services;

/// <summary>
/// KPI: 수율, UPH, 불량 파레토, 다이 위치별 불량률, 알람 MTTR·MTBF, OEE.
///   OEE = 가용률 × 성능 × 품질
///   가용률 = 가동 시간 / 계획 시간 (라인 상태가 오면 E10 PRODUCTIVE − ■알람, 없으면 '경과 − ■알람')
///   성능   = 이상 사이클 × 검사 수 / 가동 시간 (이상 사이클 = 로트에 고정된 레시피 값)
///   품질   = OK / 검사 수
/// </summary>
public static class KpiCalc
{
    private static double Overlap(DateTime a0, DateTime a1, DateTime b0, DateTime b1)
    {
        var lo = a0 > b0 ? a0 : b0;
        var hi = a1 < b1 ? a1 : b1;
        return Math.Max(0, (hi - lo).TotalSeconds);
    }

    private static double? R(double? v, int d) => v.HasValue ? Math.Round(v.Value, d) : null;

    public static Dictionary<string, object?> Compute(Tx t, MesOptions o, long? lotId, DateTime now)
    {
        var lot = lotId.HasValue ? t.One<Lot>("SELECT * FROM lots WHERE id=@lotId", new { lotId })
            : t.One<Lot>("SELECT * FROM lots WHERE status='RUN' ORDER BY id DESC LIMIT 1")
              ?? t.One<Lot>("SELECT * FROM lots ORDER BY id DESC LIMIT 1");
        if (lot == null)
            return new() { ["lot"] = null, ["counts"] = new Dictionary<string, int>(), ["oee"] = new Dictionary<string, object>(), ["generated_at"] = Fmt.Iso(now) };

        DateTime t0 = lot.StartedAt, t1 = lot.EndedAt ?? now;
        var elapsed = Math.Max(1.0, (t1 - t0).TotalSeconds);
        var all = t.Q<Disc>("SELECT * FROM discs WHERE lot_id=@Id ORDER BY inspected_at, id", lot);
        // 검사 기록 없이 작업자가 뺀 처리 건(NONE)은 검사 수량·추이·리드타임에서 빼고, 제거 수에만 셈 (H-014-R6-1)
        var discs = all.Where(d => d.Result != DiscResult.None).ToList();
        int inspected = discs.Count, ok = discs.Count(d => d.Result == "OK"), ng = discs.Count(d => d.Result == "NG"),
            unk = discs.Count(d => d.Result == "UNKNOWN");
        int St(string s) => all.Count(d => d.State == s);

        // 불량 파레토 · 다이 위치별
        var dieRows = t.Q<DieResult>("SELECT r.* FROM die_results r JOIN discs d ON d.id = r.disc_id WHERE d.lot_id=@Id", lot);
        var pareto = dieRows.Where(r => r.Status == "NG").GroupBy(r => r.DefectType ?? "OTHER")
            .Select(g => new { type = g.Key, count = g.Count() }).OrderByDescending(x => x.count).ToList();
        var dies = o.Line.Dies.ToDictionary(d => d, d =>
        {
            var rows = dieRows.Where(r => r.Die == d).ToList();
            var bad = rows.Where(r => r.Status == "NG").ToList();
            return (object)new
            {
                ng = bad.Count, total = rows.Count, rate = rows.Count > 0 ? Math.Round((double)bad.Count / rows.Count, 3) : 0,
                types = bad.GroupBy(r => r.DefectType ?? "OTHER").ToDictionary(g => g.Key, g => g.Count()),
            };
        });

        // 처리 추이 (최대 30칸)
        var bucket = Math.Max(60.0, elapsed / 30);
        var nb = (int)(elapsed / bucket) + 1;
        var series = new Dictionary<string, object>
        {
            ["labels"] = Enumerable.Range(0, nb).Select(i => t0.AddSeconds(i * bucket).ToString("HH:mm")).ToList(),
        };
        foreach (var res in new[] { "OK", "NG", "UNKNOWN" })
        {
            var arr = new int[nb];
            foreach (var d in discs.Where(d => d.Result == res))
                arr[Math.Clamp((int)((d.InspectedAt - t0).TotalSeconds / bucket), 0, nb - 1)]++;
            series[res] = arr;
        }
        series["bucket_s"] = Math.Round(bucket);

        // 리드타임(검사 → 최종 위치), 택트(검사 간격)
        var leads = discs.Where(d => d.FinishedAt.HasValue).Select(d => (d.FinishedAt!.Value - d.InspectedAt).TotalSeconds).ToList();
        var gaps = discs.Zip(discs.Skip(1), (a, b) => (b.InspectedAt - a.InspectedAt).TotalSeconds).ToList();

        // 알람 (로트 시간대에 걸친 것), 겹치는 ■알람 구간은 합쳐서 계산
        var alarms = t.Q<Alarm>("SELECT * FROM alarms WHERE raised_at <= @t1 AND (cleared_at IS NULL OR cleared_at >= @t0)", new { t0, t1 });
        var stops = alarms.Where(a => a.Level == "ALARM").ToList();
        var merged = new List<(DateTime A, DateTime B)>();
        foreach (var (a0, a1) in stops.Select(a => (A: a.RaisedAt > t0 ? a.RaisedAt : t0, B: (a.ClearedAt ?? now) < t1 ? a.ClearedAt ?? now : t1))
                     .OrderBy(x => x.A))
        {
            if (merged.Count > 0 && a0 <= merged[^1].B) merged[^1] = (merged[^1].A, a1 > merged[^1].B ? a1 : merged[^1].B);
            else merged.Add((a0, a1));
        }
        var downtime = merged.Sum(m => Math.Max(0, (m.B - m.A).TotalSeconds));
        var repaired = stops.Where(a => a.ClearedAt.HasValue).Select(a => (a.ClearedAt!.Value - a.RaisedAt).TotalSeconds).ToList();
        double? mttr = repaired.Count > 0 ? repaired.Average() : null;
        double? mtbf = stops.Count > 0 ? (elapsed - downtime) / stops.Count : null;

        // 설비 상태 (E10)
        var segs = t.Q<EquipState>("SELECT * FROM equipment_states WHERE started_at <= @t1 AND (ended_at IS NULL OR ended_at >= @t0) ORDER BY started_at, id",
            new { t0, t1 });
        var e10 = new Dictionary<string, Dictionary<string, double>>();
        var timeline = new Dictionary<string, List<object>>();
        foreach (var s in segs)
        {
            DateTime a0 = s.StartedAt > t0 ? s.StartedAt : t0, a1 = (s.EndedAt ?? now) < t1 ? s.EndedAt ?? now : t1;
            var sec = Overlap(a0, a1, t0, t1);
            if (!e10.TryGetValue(s.Equip, out var m)) e10[s.Equip] = m = [];
            m[s.E10] = m.GetValueOrDefault(s.E10) + sec;
            if (!timeline.TryGetValue(s.Equip, out var l)) timeline[s.Equip] = l = [];
            l.Add(new { from = Math.Round((a0 - t0).TotalSeconds, 1), to = Math.Round((a1 - t0).TotalSeconds, 1), state = s.State, e10 = s.E10 });
        }

        double ideal = o.Rules.IdealCycleS;
        string recipeName = "-";
        if (Json.Node(lot.RecipeSnapshot) is JsonObject snap)
        {
            ideal = snap.Dbl("ideal_cycle_s") ?? ideal;
            recipeName = $"{snap.Str("name")} v{snap.Str("version")}";
        }
        double planned, runTime;
        string basis;
        if (e10.TryGetValue("line", out var lineE10))
        {
            planned = elapsed - lineE10.GetValueOrDefault("NON_SCHEDULED");
            // 라인이 RUN이라고 보고해도 ■알람(SPC 보류 등)이 떠 있던 시간은 가동에서 뺀다 (겹치는 부분만)
            runTime = segs.Where(s => s.Equip == "line" && s.E10 == "PRODUCTIVE")
                .Select(s => (A: s.StartedAt > t0 ? s.StartedAt : t0, B: (s.EndedAt ?? now) < t1 ? s.EndedAt ?? now : t1))
                .Sum(p => Math.Max(0, (p.B - p.A).TotalSeconds) - merged.Sum(m => Overlap(p.A, p.B, m.A, m.B)));
            basis = "라인 상태(E10) − ■알람";
        }
        else
        {
            planned = elapsed;
            runTime = Math.Max(0, elapsed - downtime);
            basis = "경과 − ■알람 시간";
        }
        double availability = planned > 0 ? runTime / planned : 0;
        double performance = runTime > 0 ? Math.Min(1.0, ideal * inspected / runTime) : 0;
        double quality = inspected > 0 ? (double)ok / inspected : 0;

        var marks = t.Q<Mark>("SELECT m.* FROM marks m JOIN discs d ON d.id = m.disc_id WHERE d.lot_id=@Id", lot);
        var verified = marks.Where(m => m.Inside.HasValue).ToList();
        var errs = verified.Where(m => m.ErrMm.HasValue).Select(m => m.ErrMm!.Value).ToList();
        var notch = discs.Where(d => d.NotchErrDeg.HasValue).Select(d => Math.Abs(d.NotchErrDeg!.Value)).ToList();

        return new()
        {
            ["lot"] = new { id = lot.Id, lot_no = lot.LotNo, status = lot.Status, planned_qty = lot.PlannedQty, recipe = recipeName,
                started_at = Fmt.Iso(t0), elapsed_s = Math.Round(elapsed) },
            ["counts"] = new
            {
                fed = lot.FedCount, inspected, ok, ng, unknown = unk,
                placed = St(DiscState.InPallet) + St(DiscState.Shipped), in_bin = St(DiscState.InBin), shipped = St(DiscState.Shipped),
                removed = St(DiscState.Removed), lost = St(DiscState.Lost), in_line = discs.Count(d => d.FinishedAt == null),
                on_hold = discs.Count(d => d.OnHold),
            },
            ["yield"] = inspected > 0 ? Math.Round((double)ok / inspected, 4) : null,
            ["uph"] = elapsed >= 60 ? Math.Round(inspected / (elapsed / 3600), 1) : null,
            ["lead_time_s"] = leads.Count > 0 ? Math.Round(leads.Average(), 1) : null,
            ["takt_s"] = gaps.Count > 0 ? Math.Round(gaps.Average(), 1) : null,
            ["pareto"] = pareto,
            ["dies"] = dies,
            ["series"] = series,
            ["alarms"] = new
            {
                count = alarms.Count, stops = stops.Count,
                by_code = alarms.GroupBy(a => a.Code).OrderByDescending(g => g.Count()).ToDictionary(g => g.Key, g => g.Count()),
                downtime_s = Math.Round(downtime), mttr_s = R(mttr, 1), mtbf_s = R(mtbf, 0),
            },
            ["oee"] = new
            {
                oee = Math.Round(availability * performance * quality, 4), availability = Math.Round(availability, 4),
                performance = Math.Round(performance, 4), quality = Math.Round(quality, 4), ideal_cycle_s = ideal,
                run_time_s = Math.Round(runTime), planned_s = Math.Round(planned), basis,
            },
            ["e10"] = e10.ToDictionary(kv => kv.Key, kv => kv.Value.ToDictionary(x => x.Key, x => Math.Round(x.Value))),
            ["timeline"] = timeline,
            ["marking"] = new
            {
                marks = marks.Count, verified = verified.Count,
                inside_rate = verified.Count > 0 ? Math.Round((double)verified.Count(m => m.Inside == true) / verified.Count, 3) : (double?)null,
                mean_err_mm = errs.Count > 0 ? Math.Round(errs.Average(), 2) : (double?)null,
                skipped = marks.Count(m => m.Skipped),
            },
            ["notch"] = new
            {
                mean_abs_deg = notch.Count > 0 ? Math.Round(notch.Average(), 2) : (double?)null,
                max_abs_deg = notch.Count > 0 ? Math.Round(notch.Max(), 2) : (double?)null,
            },
            ["generated_at"] = Fmt.Iso(now),
        };
    }
}
