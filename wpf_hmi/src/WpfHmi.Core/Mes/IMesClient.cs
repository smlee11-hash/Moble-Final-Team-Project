using WpfHmi.Core.Models;

namespace WpfHmi.Core.Mes;

// ============================================================================
// MES(R6) 조회 — 지난 기록. 화면은 이 인터페이스만 본다.
// 가짜: FakeMesClient (이번 실행 동안 받은 라인 메시지) / 진짜: Http.HttpMesClient (R6 MES REST, W-8).
// MES 응답 ↔ 이 모델 변환은 Http/MesMapper 한 곳.
// ============================================================================

/// <summary>원판 이력 한 단계. Ts가 없으면 아직 안 일어난 단계 (가짜 MES만 — 진짜 MES는 일어난 것만 보냄).</summary>
public sealed record HistoryStep(DateTime? Ts, string Stage, string Text);

/// <summary>같은 번호 원판의 통과 하나 (재투입 이력). Key로 그 통과의 상세를 다시 조회.</summary>
public sealed record DiscPass(string Key, int Pass, InspectResult? Result, string Location, DateTime? At);

/// <summary>
/// 원판 한 번 통과의 기록 (목록 한 줄 / 상세).
/// Time = 목록 시각 (가짜 MES: 투입 시각, 진짜 MES: 검사 시각 — <see cref="IMesClient.DiscTimeLabel"/>).
/// Key = 처리 건 하나를 가리키는 값 (진짜 MES: cycle_id → 없으면 run_id → "id-{n}", 가짜: 번호).
/// 같은 번호를 다시 넣으면 Key가 다름 — 한 운전(runId) 안에서 두 번 넣어도 cycle_id로 구분.
/// Story·Passes는 상세 조회에서만 (진짜 MES). CycleId = R1 처리 번호 (진짜 MES cycle_id, 없으면 null — 원판 뺌 신호에 씀).
/// </summary>
public sealed record DiscRecord(
    int No, DateTime? Time, InspectResult? Result, string DefectText, string Location, bool OnLine,
    InspectionRecord? Inspection, IReadOnlyList<HistoryStep> Steps, string Lot, string Recipe,
    string? Key = null, int Pass = 1, string? Story = null, IReadOnlyList<DiscPass>? Passes = null, string? CycleId = null)
{
    public string Id => Key ?? No.ToString();
}

/// <summary>알람 이력 한 줄 (GET /alarms). 확인·해제가 없으면 null.</summary>
public sealed record AlarmHistoryRow(
    string AlarmId, string Code, AlarmLevel Level, DateTime RaisedAt, string Title, string Detail,
    DateTime? AckAt, DateTime? ClearedAt, string Handler, string Memo);

/// <summary>원판 목록 거르기. No: 번호 하나만, OnlyNg: NG·판정 불가만, Lot: 로트 하나만 (<see cref="LotSummary.Key"/>, null = 전체).</summary>
public sealed record DiscQuery(int? No = null, bool OnlyNg = false, string? Lot = null);

/// <summary>
/// MES 조회 실패 (꺼짐·시간 초과·오류 응답·깨진 JSON). 화면은 마지막 값을 그대로 두고 "MES 연결 안 됨 · 오래됨"을 보여 준다.
/// NotYet이면 MES 연결 상태와 상관없는 안내 (아직 연결하지 않은 기능, 저장 전 값 거부·MES의 저장 거부) — 오래됨 표시를 붙이지 않음.
/// </summary>
public sealed class MesUnavailableException(string message, Exception? inner = null, bool notYet = false)
    : Exception(message, inner)
{
    public bool NotYet { get; } = notYet;
}

public interface IMesClient
{
    /// <summary>원판 목록 (최근이 위).</summary>
    Task<IReadOnlyList<DiscRecord>> GetDiscsAsync(DiscQuery query);

    /// <summary>
    /// 원판 하나의 상세. key = 처리 건 하나 (진짜 MES: cycle_id, 예전 기록은 run_id·"id-{n}". 없으면 가장 최근 처리 건).
    /// 기록이 없거나 그 처리 건을 못 찾으면 null.
    /// </summary>
    Task<DiscRecord?> GetDiscAsync(int no, string? key = null);

    /// <summary>알람 이력 (최근이 위).</summary>
    Task<IReadOnlyList<AlarmHistoryRow>> GetAlarmsAsync(DateTime from);

    /// <summary>레시피 항목 정의 (화면 칸 구성).</summary>
    Task<IReadOnlyList<RecipeField>> GetRecipeFieldsAsync();

    /// <summary>레시피 모든 버전 (이름 순, 새 버전이 위).</summary>
    Task<IReadOnlyList<RecipeInfo>> GetRecipesAsync();

    /// <summary>
    /// 새 버전으로 저장 (기존 버전은 고치지 않음). 저장된 레시피를 돌려준다. baseVersion = 고친 버전 (진짜 MES: 그 버전의 params에서 시작).
    /// 실패(범위 밖 값·MES 거부·응답 없음)는 <see cref="MesUnavailableException"/> — 메시지에 사유.
    /// </summary>
    Task<RecipeInfo> SaveRecipeAsync(string name, IReadOnlyDictionary<string, string> values, string author, string note, int? baseVersion = null);

    /// <summary>⑤ 로트 목록 (최근이 위).</summary>
    Task<IReadOnlyList<LotSummary>> GetLotsAsync();

    /// <summary>⑤ 통계·OEE. lotKey = <see cref="LotSummary.Key"/>, null이면 이번 로트 (진행 중, 없으면 가장 최근).</summary>
    Task<KpiReport> GetKpiAsync(string? lotKey = null);

    /// <summary>① 운전 화면 KPI (이번 로트의 수율·처리량·OEE). 진짜 MES는 /api/kpi 한 번만 조회. 주기 조회는 <see cref="LiveKpiService"/>.</summary>
    Task<LiveKpi> GetLiveKpiAsync();

    /// <summary>② 목록의 시각 열 이름 (가짜: 투입 시각, 진짜 MES: 검사 시각).</summary>
    string DiscTimeLabel => "투입 시각";

    /// <summary>새 기록이 생겼을 때 (가짜는 이벤트마다, 진짜는 /api/health의 받은 메시지 수가 늘 때).</summary>
    event Action? Changed;
}
