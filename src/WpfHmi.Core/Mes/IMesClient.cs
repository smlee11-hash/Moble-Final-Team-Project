using WpfHmi.Core.Models;

namespace WpfHmi.Core.Mes;

// ============================================================================
// MES(R6) 조회 — 지난 기록. 데이터목록 초안 3절의 REST 제안을 기준으로 한 임시 모델.
// TODO(R6): REST 주소·필드 확정 후 MesRestClient(W-8)로 교체. 화면은 이 인터페이스만 본다.
// ============================================================================

/// <summary>원판 이력 한 단계 (투입·검사·로봇·마킹·수거·반출). Ts가 없으면 아직 안 일어난 단계.</summary>
public sealed record HistoryStep(DateTime? Ts, string Stage, string Text);

/// <summary>원판 한 장의 기록 (GET /discs, GET /discs/{no}).</summary>
public sealed record DiscRecord(
    int No, DateTime FedAt, InspectResult? Result, string DefectText, string Location, bool OnLine,
    InspectionRecord? Inspection, IReadOnlyList<HistoryStep> Steps, string Lot, string Recipe);

/// <summary>알람 이력 한 줄 (GET /alarms). 확인·해제가 없으면 null.</summary>
public sealed record AlarmHistoryRow(
    string AlarmId, string Code, AlarmLevel Level, DateTime RaisedAt, string Title, string Detail,
    DateTime? AckAt, DateTime? ClearedAt, string Handler, string Memo);

/// <summary>원판 목록 거르기. No: 번호 하나만, OnlyNg: NG·판정 불가만.</summary>
public sealed record DiscQuery(int? No = null, bool OnlyNg = false);

public interface IMesClient
{
    /// <summary>원판 목록 (최근이 위).</summary>
    Task<IReadOnlyList<DiscRecord>> GetDiscsAsync(DiscQuery query);

    Task<DiscRecord?> GetDiscAsync(int no);

    /// <summary>알람 이력 (최근이 위).</summary>
    Task<IReadOnlyList<AlarmHistoryRow>> GetAlarmsAsync(DateTime from);

    /// <summary>레시피 항목 정의 (화면 칸 구성).</summary>
    Task<IReadOnlyList<RecipeField>> GetRecipeFieldsAsync();

    /// <summary>레시피 모든 버전 (이름 순, 새 버전이 위).</summary>
    Task<IReadOnlyList<RecipeInfo>> GetRecipesAsync();

    /// <summary>새 버전으로 저장 (기존 버전은 고치지 않음). 저장된 레시피를 돌려준다.</summary>
    Task<RecipeInfo> SaveRecipeAsync(string name, IReadOnlyDictionary<string, string> values, string author, string note);

    /// <summary>⑤ 통계·OEE (GET /kpi?range=). 범위: 이번 로트 / 오늘 / 전체.</summary>
    Task<KpiReport> GetKpiAsync(KpiRange range);

    /// <summary>새 기록이 생겼을 때 (가짜는 이벤트마다, 진짜는 주기 조회 — TODO(R6) 방식 확정).</summary>
    event Action? Changed;
}
