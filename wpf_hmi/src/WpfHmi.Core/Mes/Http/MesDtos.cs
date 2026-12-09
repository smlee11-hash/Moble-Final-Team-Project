using System.Text.Json;

namespace WpfHmi.Core.Mes.Http;

// ============================================================================
// R6 MES REST 응답 모양 그대로 (snake_case JSON ↔ 이 이름, MesMapper.Json).
// 근거: mes/src/WaferMes/Services/Dto.cs · Api.cs (11-18 main). 시각은 문자열 그대로 받아 MesMapper가 바꾼다.
// MES DTO가 공용 contracts로 옮겨지면 이 사본은 지운다 (결정사항 미정: MES Contracts.cs 통합 여부, R1·R6).
// ============================================================================

/// <summary>GET /api/discs 한 줄 · /api/discs/{no}의 disc (MES DiscDto).</summary>
public sealed record MesDisc(
    long Id, int? Disc, int Pass, long? LotId, string? Result, string? UnknownReason, string? State, string? StateLabel,
    double? AngleDeg, string? Pallet, int? Slot, double? NotchErrDeg, bool OnHold, string? InspectedAt, string? FinishedAt,
    List<MesDie>? Dies, List<MesMark>? Marks, string? RunId = null, bool? SlotAngleOk = null, bool BinEstimated = false,
    string? CycleId = null);

public sealed record MesDie(string Die, string? Status, string? Type, double? XMm, double? YMm, double? AreaMm2);

public sealed record MesMark(string Die, double? XMm, double? YMm, bool? Inside, double? ErrMm, bool Skipped);

/// <summary>GET /api/discs/{no} — "7번 원판 어떻게 됐어?".</summary>
public sealed record MesDiscDetail(
    bool Ok, string? Story, MesDisc? Disc, string? Lot, List<MesTimeline>? Timeline, List<MesPass>? History, string? Msg = null);

public sealed record MesTimeline(string? Ts, string? Name, string? Label, string? Equip, JsonElement? Payload);

/// <summary>
/// 같은 번호의 처리 건 하나 (상세 history). cycle_id = 처리 건 하나 (MES v2) — 한 운전(runId)에서 같은 번호를 두 번 넣어도 다름.
/// </summary>
public sealed record MesPass(long Id, string? RunId, int Pass, string? Result, string? State, string? StateLabel, string? InspectedAt,
    string? CycleId = null);

/// <summary>GET /api/alarms 한 줄 (MES AlarmDto).</summary>
public sealed record MesAlarm(
    long Id, string Code, string? Name, string? Level, string? Source, string? Equip, int? Disc, string? Message,
    string? RaisedAt, string? AckedAt, string? AckedBy, string? ClearedAt, double? DurationS);

/// <summary>GET /api/lots 한 줄 (최근이 위). recipe = 로트 시작 때 고정한 레시피 사본. status RUN = 진행 중.</summary>
public sealed record MesLot(long Id, string LotNo, string? Status, JsonElement? Recipe, string? StartedAt, string? EndedAt,
    int Inspected = 0, int Ok = 0);

/// <summary>
/// GET /api/kpi?lot={id} (MES KpiCalc.Compute + MesService.Kpi). lot 생략 = 진행 중 로트, 없으면 가장 최근 로트.
/// 로트가 하나도 없으면 lot null, counts·oee는 빈 객체 → 모든 칸을 null 허용으로 받는다.
/// </summary>
public sealed class MesKpi
{
    public MesKpiLot? Lot { get; set; }
    public MesKpiCounts? Counts { get; set; }
    public double? Yield { get; set; }
    public double? Uph { get; set; }
    public double? LeadTimeS { get; set; }
    public double? TaktS { get; set; }
    public List<MesPareto>? Pareto { get; set; }
    public Dictionary<string, MesDieStat>? Dies { get; set; }
    public MesSeries? Series { get; set; }
    public MesKpiAlarms? Alarms { get; set; }
    public MesOee? Oee { get; set; }
    /// <summary>설비 → SEMI E10 상태 → 초 (로트 전체). 설비 키는 MES가 받은 line/{설비}/state.</summary>
    public Dictionary<string, Dictionary<string, double>>? E10 { get; set; }
    public MesMarking? Marking { get; set; }
    public MesNotch? Notch { get; set; }
}

public sealed record MesKpiLot(long Id, string LotNo, string? Status, int? PlannedQty, string? Recipe, string? StartedAt, double ElapsedS);

public sealed class MesKpiCounts
{
    public int Fed { get; set; }
    public int Inspected { get; set; }
    public int Ok { get; set; }
    public int Ng { get; set; }
    public int Unknown { get; set; }
}

public sealed record MesPareto(string Type, int Count);

public sealed record MesDieStat(int Ng, int Total, double Rate);

/// <summary>처리 추이. JSON 키는 OK·NG·UNKNOWN (대소문자 무시로 받음).</summary>
public sealed class MesSeries
{
    public List<string>? Labels { get; set; }
    public List<int>? Ok { get; set; }
    public List<int>? Ng { get; set; }
    public List<int>? Unknown { get; set; }
    public double BucketS { get; set; }
}

public sealed class MesKpiAlarms
{
    public int Count { get; set; }
    public int Stops { get; set; }
    public Dictionary<string, int>? ByCode { get; set; }
    public double? DowntimeS { get; set; }
    public double? MttrS { get; set; }
    public double? MtbfS { get; set; }
}

/// <summary>OEE 3요소 (0~1). basis = 가용률을 어떻게 셌는지 (MES 문구).</summary>
public sealed class MesOee
{
    public double? Oee { get; set; }
    public double? Availability { get; set; }
    public double? Performance { get; set; }
    public double? Quality { get; set; }
    public double? IdealCycleS { get; set; }
    public string? Basis { get; set; }
}

public sealed class MesMarking
{
    public int Marks { get; set; }
    public int Verified { get; set; }
    public double? InsideRate { get; set; }
    public double? MeanErrMm { get; set; }
}

public sealed class MesNotch
{
    public double? MeanAbsDeg { get; set; }
    public double? MaxAbsDeg { get; set; }
}

/// <summary>GET /api/holds 한 줄 (최근 50건, 로트 구분 없음).</summary>
public sealed record MesHold(long Id, string? Rule, string? Die, string? Detail, string? TriggeredAt, string? ReleasedAt, int? DiscNo);

/// <summary>GET /api/health. received = MES가 받은 메시지 수 (늘면 새 기록).</summary>
public sealed record MesHealth(bool Mqtt, bool Db, long Received, string? Time);

/// <summary>GET /api/recipes 한 줄 (이름 순, 새 버전이 위). params = JSON 객체 (inspect·marking·spc_n 등, 모르는 키도 있음).</summary>
public sealed record MesRecipe(long Id, string Name, int Version, double BeltSpeedMmS, double IdealCycleS, JsonElement? Params,
    string? Note, string? CreatedAt);

/// <summary>POST /api/recipes 응답: 성공 {ok, id, version} / 거부 400 {ok:false, msg}.</summary>
public sealed record MesSaveResult(bool Ok, long? Id = null, int? Version = null, string? Msg = null);
