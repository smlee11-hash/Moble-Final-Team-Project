using System.Globalization;
using System.Text.Json;
using WpfHmi.Core.Models;
using WpfHmi.Core.Store;

namespace WpfHmi.Core.Mes.Http;

/// <summary>
/// R6 MES REST 응답(MesDtos) → 화면 모델. 변환은 여기 한 곳에서만 한다 (W-8 계획 2절).
/// - JSON 이름은 snake_case (MES Json.Opts = SnakeCaseLower)
/// - 시각은 <see cref="Time"/> 한 곳에서 바꾼다
/// </summary>
public static class MesMapper
{
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    private static readonly string[] Formats = ["yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss.fff", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF"];

    /// <summary>
    /// MES 시각 → 이 PC 시각. MES는 오프셋 없이 MES PC 현지 시각을 보낸다(받은 UTC를 현지로 바꿔 저장, MesService.cs).
    /// TODO(R6 확인): MES PC = 한국 시각이라고 보고 그대로 읽는다. 오프셋(+09:00, Z)이 붙어 오면 이 PC 시각으로 바꾼다.
    /// </summary>
    public static DateTime? Time(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        if (s.EndsWith('Z') || s.LastIndexOfAny(['+', '-']) > 10)
            return DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var o) ? o.LocalDateTime : null;
        return DateTime.TryParseExact(s, Formats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var t) ? t : null;
    }

    public static InspectResult? Result(string? s) => s?.ToUpperInvariant() switch
    {
        "OK" => InspectResult.Ok,
        "NG" => InspectResult.Ng,
        "UNKNOWN" => InspectResult.Unknown,
        _ => null,
    };

    /// <summary>MES 불량 종류 (Contracts.cs DefectType: OPEN·BRIDGE·PAD_MISSING·OTHER) → 화면.</summary>
    /// MISSING_PAD(CAM1 이름)도 패드 누락. NG인데 종류가 정상·빈 값이면 기타.
    public static DieState Die(string? status, string? type)
    {
        if (status?.ToUpperInvariant() != "NG") return DieState.Normal;
        var s = DieKinds.Parse(type);
        return s == DieState.Normal ? DieState.Other : s;
    }

    public static AlarmLevel Level(string? s) => string.Equals(s, "ALARM", StringComparison.OrdinalIgnoreCase) ? AlarmLevel.Alarm : AlarmLevel.Warn;

    /// <summary>로트 id → (로트 번호, "레시피 v버전").</summary>
    public static (string LotNo, string Recipe) Lot(MesLot l)
    {
        var recipe = "-";
        if (l.Recipe is { ValueKind: JsonValueKind.Object } r
            && r.TryGetProperty("name", out var n) && r.TryGetProperty("version", out var v))
            recipe = $"{n} v{v}";
        return (l.LotNo, recipe);
    }

    /// <summary>원판 한 번 통과 → 목록 한 줄 (상세면 story·timeline·history까지).</summary>
    public static DiscRecord Disc(MesDisc d, (string LotNo, string Recipe)? lot, MesDiscDetail? detail = null)
    {
        var result = Result(d.Result);
        var inspection = Inspection(d, result);
        var defect = result switch
        {
            InspectResult.Ng when inspection is not null => EventText.DieSummary(inspection),
            InspectResult.Unknown => d.UnknownReason ?? "판정 불가",
            _ => "-",
        };
        var steps = detail?.Timeline?.Select(Step).ToList() ?? [];
        var passes = detail?.History?.Select(h => new DiscPass(Key(h.CycleId, h.RunId, h.Id), h.Pass, Result(h.Result), h.StateLabel ?? h.State ?? "-", Time(h.InspectedAt))).ToList();
        return new DiscRecord(
            No: d.Disc ?? 0,   // TODO(R6): 번호 못 읽은 원판(disc null)을 화면에서 어떻게 부를지 — 지금은 00
            Time: Time(d.InspectedAt), Result: result, DefectText: defect, Location: Location(d),
            OnLine: d.FinishedAt is null, Inspection: inspection, Steps: steps,
            Lot: detail?.Lot ?? lot?.LotNo ?? (d.LotId?.ToString() ?? "-"), Recipe: lot?.Recipe ?? "-",
            Key: Key(d.CycleId, d.RunId, d.Id), Pass: d.Pass, Story: detail?.Story, Passes: passes,
            CycleId: string.IsNullOrWhiteSpace(d.CycleId) ? null : d.CycleId,
            InspectionId: InspectionId(detail?.Timeline));
    }

    /// <summary>
    /// H-023: 처리 건 상세 timeline의 검사 이벤트(INSPECTED·INSPECT_FAIL) payload에서 CAM1 검사 ID.
    /// R1이 R3 검사 이벤트 원문을 그대로 MES에 넘김 → inspectionId (snake_case inspection_id도 읽음). 여러 번이면 마지막 것.
    /// </summary>
    public static string? InspectionId(IEnumerable<MesTimeline>? timeline)
    {
        string? id = null;
        foreach (var t in timeline ?? [])
        {
            if (t.Name is not ("INSPECTED" or "INSPECT_FAIL") || t.Payload is not { ValueKind: JsonValueKind.Object } p) continue;
            foreach (var key in (string[])["inspectionId", "inspection_id"])
                if (p.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()))
                {
                    id = v.GetString()!.Trim();
                    break;
                }
        }
        return id;
    }

    /// <summary>
    /// 처리 건 하나를 가리키는 키: cycle_id (MES v2, 같은 운전에서 같은 번호 재투입도 구분) → 없으면 run_id (예전 기록) → 없으면 "id-{DB id}".
    /// HttpMesClient가 이 키로 상세를 연다 (?cycleId= / ?pass_id=).
    /// </summary>
    public static string Key(string? cycleId, string? runId, long id)
        => !string.IsNullOrWhiteSpace(cycleId) ? cycleId : !string.IsNullOrWhiteSpace(runId) ? runId : $"id-{id}";

    private static string Location(MesDisc d)
    {
        var label = d.StateLabel ?? d.State ?? "-";
        return d.Pallet is { } p && d.Slot is { } s ? $"{label} ({p} {s}번 칸)" : label;
    }

    private static InspectionRecord? Inspection(MesDisc d, InspectResult? result)
    {
        if (result is null) return null;
        var dies = (d.Dies ?? []).Select(x => new DieResult(x.Die, Die(x.Status, x.Type), x.XMm, x.YMm)).ToList();
        // 처리 시간은 MES에 없음 → 0 (화면은 0이면 안 보여 줌)
        return new InspectionRecord(d.Disc ?? 0, Time(d.InspectedAt) ?? DateTime.MinValue, result.Value, dies, d.AngleDeg ?? 0, 0, d.UnknownReason);
    }

    /// <summary>MES timeline 한 줄 → 이력 한 줄. 내용은 payload에서 사람이 읽을 값만 골라 짧게.</summary>
    public static HistoryStep Step(MesTimeline t)
        => new(Time(t.Ts), t.Label ?? t.Name ?? "-", StepText(t.Payload));

    private static readonly (string Key, string Label, string Unit)[] StepKeys =
    [
        ("result", "결과", ""), ("die", "", ""), ("to", "→", ""), ("pallet", "팔레트", ""), ("slot", "칸", ""), ("dock", "도크", ""),
        ("angle_deg", "각도", "°"), ("err_mm", "오차", " mm"), ("detail", "", ""), ("reason", "", ""),
    ];

    private static string StepText(JsonElement? payload)
    {
        if (payload is not { ValueKind: JsonValueKind.Object } p) return "";
        var parts = new List<string>();
        foreach (var (key, label, unit) in StepKeys)
        {
            if (!p.TryGetProperty(key, out var v) || v.ValueKind is JsonValueKind.Null or JsonValueKind.Object or JsonValueKind.Array) continue;
            var text = v.ValueKind == JsonValueKind.Number ? v.GetDouble().ToString("0.##", CultureInfo.InvariantCulture) : v.ToString();
            parts.Add(label.Length == 0 ? text + unit : $"{label} {text}{unit}");
        }
        return string.Join(" · ", parts);
    }

    // ===================== ⑤ 통계 =====================

    /// <summary>/api/lots 한 줄 → ⑤ 로트 고르기. Key = MES 로트 id.</summary>
    public static LotSummary LotSummary(MesLot l)
        => new(l.Id.ToString(), l.LotNo, Lot(l).Recipe, string.Equals(l.Status, "RUN", StringComparison.OrdinalIgnoreCase),
            Time(l.StartedAt), Time(l.EndedAt), l.Inspected, l.Ok);

    /// <summary>설비 키(MES가 받은 line/{설비}/state) → 화면 이름. MES 웹 대시보드와 같은 순서. 모르는 키는 그대로 뒤에.</summary>
    private static readonly (string Key, string Name)[] Equips =
        [("line", "라인"), ("feeder", "공급"), ("inspect", "검사"), ("robot", "로봇"), ("marking", "마킹"), ("agv", "AGV"), ("gate", "게이트")];

    /// <summary>
    /// /api/kpi + /api/holds → ⑤ 한 로트. 계산은 MES가 한 값 그대로 (WPF는 ×100·구간 수율만).
    /// - 설비 시간: E10 PRODUCTIVE = 가동, UNSCHEDULED_DOWN = 고장·알람, 나머지(STANDBY·SCHEDULED_DOWN 정비 등) = 대기
    /// - 구간 수율: series 칸마다 OK ÷ (OK+NG+UNKNOWN), 원판이 없는 칸은 뺌
    /// - SPC: holds 중 이 로트 기간에 걸린 것 (MES holds는 로트 구분이 없음) + 알람 SPC_WARN 수
    /// </summary>
    /// <summary>
    /// ① 운전 화면 로트 누계·KPI. yield·oee.oee는 0~1 → %, uph(장/시간) → 장/분. lot이 없으면 모두 null.
    /// 값이 없으면 0이 아니라 null (화면 "미확인").
    /// </summary>
    public static LiveKpi LiveKpi(MesKpi k)
    {
        if (k.Lot is null) return new LiveKpi(null, null, null, null, null);
        static double? Pct(double? v) => v is double x ? Math.Round(x * 100, 1) : null;
        var counts = k.Counts is { Fed: int fed, Ok: int ok, Ng: int ng, Unknown: int unknown }
            ? new LotKpiCounts(fed, ok, ng, unknown) : null;
        return new LiveKpi(k.Lot.Id.ToString(), k.Lot.LotNo, Pct(k.Yield),
            k.Uph is double uph ? Math.Round(uph / 60, 1) : null, Pct(k.Oee?.Oee), k.Lot.Status, counts);
    }

    public static KpiReport Kpi(MesKpi k, IReadOnlyList<MesHold> holds, LotSummary? lot)
    {
        var c = k.Counts ?? new MesKpiCounts();
        var o = k.Oee ?? new MesOee();
        // W8: MES가 안 준 값은 0 %가 아니라 null (화면 "— 데이터 없음"). 운전 화면(LiveKpi)과 같은 /api/kpi 값·같은 반올림
        static double? P(double? v) => v is double x ? Math.Round(x * 100, 1) : null;

        var defects = (k.Pareto ?? []).Select(p => new DefectCount(Die("NG", p.Type), p.Count)).ToList();
        var byDie = (k.Dies ?? []).OrderBy(kv => kv.Key).ToDictionary(kv => kv.Key, kv => kv.Value.Ng);

        var start = Time(k.Lot?.StartedAt) ?? lot?.StartedAt ?? DateTime.MinValue;
        var s = k.Series;
        var bucketSec = s?.BucketS > 0 ? s.BucketS : 60;
        var buckets = new List<YieldBucket>();
        for (var i = 0; i < (s?.Labels?.Count ?? 0); i++)
        {
            int At(List<int>? xs) => xs is not null && i < xs.Count ? xs[i] : 0;
            int ok = At(s!.Ok), n = ok + At(s.Ng) + At(s.Unknown);
            if (n > 0) buckets.Add(new YieldBucket(start.AddSeconds(i * bucketSec), n, ok, Math.Round(100.0 * ok / n, 1)));
        }

        var e10 = k.E10 ?? [];
        var equips = Equips.Where(e => e10.ContainsKey(e.Key))
            .Concat(e10.Keys.Where(key => Equips.All(e => e.Key != key)).Order().Select(key => (Key: key, Name: key)))
            .Select(e =>
            {
                var st = e10[e.Key];
                double Sec(string name) => st.TryGetValue(name, out var v) ? v : 0;
                var run = Sec("PRODUCTIVE");
                var down = Sec("UNSCHEDULED_DOWN");
                return new EquipTime(e.Key, e.Name, run, Math.Max(0, st.Values.Sum() - run - down), down);
            }).ToList();

        var elapsed = k.Lot?.ElapsedS ?? 0;
        var end = start.AddSeconds(elapsed);
        var spc = holds
            .Select(h => (h, At: Time(h.TriggeredAt)))
            .Where(x => x.At is DateTime t && t >= start && t <= end)
            .OrderByDescending(x => x.At)
            .Select(x => new SpcRecord(x.At!.Value, $"{x.h.Die} {x.h.Detail ?? x.h.Rule}".Trim(),
                Time(x.h.ReleasedAt) is DateTime r ? Math.Max(0, (r - x.At!.Value).TotalSeconds) : null))
            .ToList();

        var a = k.Alarms ?? new MesKpiAlarms();
        var m = k.Marking ?? new MesMarking();
        var extra = new KpiExtra(
            k.Yield, k.Uph, k.TaktS, k.LeadTimeS,
            a.Stops, a.DowntimeS, a.MttrS, a.MtbfS, a.ByCode?.GetValueOrDefault("SPC_WARN") ?? 0,
            m.Verified, m.InsideRate, m.MeanErrMm,
            k.Notch?.MeanAbsDeg, k.Notch?.MaxAbsDeg,
            o.Basis, o.IdealCycleS);

        return new KpiReport(k.Lot is null ? null : lot ?? new LotSummary(k.Lot.Id.ToString(), k.Lot.LotNo, k.Lot.Recipe ?? "-",
                string.Equals(k.Lot.Status, "RUN", StringComparison.OrdinalIgnoreCase), Time(k.Lot.StartedAt), null, c.Inspected, c.Ok ?? 0),
            c.Inspected, c.Ok ?? 0, c.Ng ?? 0, c.Unknown ?? 0,
            P(o.Oee), P(o.Availability), P(o.Performance), P(o.Quality),
            defects, byDie, buckets, bucketSec, equips, elapsed, true, spc, extra);
    }

    public static AlarmHistoryRow Alarm(MesAlarm a)
        => new(a.Id.ToString(), a.Code, Level(a.Level), Time(a.RaisedAt) ?? DateTime.MinValue,
            a.Name ?? AlarmCatalog.Get(a.Code).Title, a.Message ?? "",
            Time(a.AckedAt), Time(a.ClearedAt), a.AckedBy ?? "-", "-");
}
