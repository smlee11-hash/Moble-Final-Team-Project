using WpfHmi.Core.Models;

namespace WpfHmi.Core.Mes;

// ⑤ 통계·OEE. 범위 = 로트 하나 (이번 로트 / 지난 로트, W-8 R7 결정 11-18).
// 진짜: MES GET /api/kpi?lot={id} (계산은 MES, mes/src/WaferMes/Services/KpiCalc.cs). 가짜: FakeMesClient가 계산.

/// <summary>
/// 로트 하나 (⑤ 범위 고르기). Key = 조회 키 (진짜 MES: 로트 id, 가짜: 로트 번호).
/// Running = 진행 중. Inspected·Ok = 그 로트의 검사·OK 수.
/// </summary>
public sealed record LotSummary(
    string Key, string LotNo, string Recipe, bool Running, DateTime? StartedAt, DateTime? EndedAt, int Inspected, int Ok);

/// <summary>불량 종류 하나 (끊김 5 …).</summary>
public sealed record DefectCount(DieState Kind, int Count);

/// <summary>시간 구간 하나의 수율. Inspected = 그 구간에 판정한 원판 수 (판정 불가 포함).</summary>
public sealed record YieldBucket(DateTime Start, int Inspected, int Ok, double YieldPct);

/// <summary>설비 하나의 시간 나눔 (초). 가동·대기(정비·기타 포함)·고장(알람).</summary>
public sealed record EquipTime(string Key, string Name, double RunSec, double IdleSec, double DownSec);

/// <summary>자동 보류(SPC) 한 건. DurationSec = 해제까지 (아직이면 null).</summary>
public sealed record SpcRecord(DateTime At, string Text, double? DurationSec);

/// <summary>
/// MES가 더 주는 지표 (W-8 4절 b·c·d). 가짜 MES는 null. 값이 없으면(원판 0장 등) 각 칸 null.
/// MarkInsideRate·YieldRate는 0~1.
/// </summary>
public sealed record KpiExtra(
    double? YieldRate, double? Uph, double? TaktSec, double? LeadSec,
    int Stops, double? DowntimeSec, double? MttrSec, double? MtbfSec, int SpcWarns,
    int MarkVerified, double? MarkInsideRate, double? MarkMeanErrMm,
    double? NotchMeanDeg, double? NotchMaxDeg,
    string? OeeBasis, double? IdealCycleSec);

/// <summary>
/// ⑤ 한 로트의 통계. Lot이 null이면 로트 없음 (개수는 0).
/// OEE 4개 값이 null이면 MES가 안 줌 = "— 데이터 없음" (0 %와 구분, W8).
/// BucketSec = 수율 구간 길이 (가짜 5분, 진짜 MES는 로트 길이에 따라 60 s 이상).
/// EquipWindowSec = 설비 시간을 본 기간, EquipWholeLot = 그 기간이 로트 전체인지 (가짜는 최근 15분).
/// </summary>
public sealed record KpiReport(
    LotSummary? Lot,
    int Inspected, int Ok, int Ng, int Unknown,
    double? OeePct, double? AvailPct, double? PerfPct, double? QualPct,
    IReadOnlyList<DefectCount> Defects,
    IReadOnlyDictionary<string, int> DefectsByDie,
    IReadOnlyList<YieldBucket> YieldBuckets, double BucketSec,
    IReadOnlyList<EquipTime> EquipTimes, double EquipWindowSec, bool EquipWholeLot,
    IReadOnlyList<SpcRecord> Spc,
    KpiExtra? Extra = null);

/// <summary>① 운전 화면에 표시할 MES 로트 누계 (R7-30).</summary>
public sealed record LotKpiCounts(int Fed, int Ok, int Ng, int Unknown);

/// <summary>
/// ① 운전 화면 로트 누계·KPI. 진짜: GET /api/kpi (lot 생략 = 진행 중 로트) 한 번. 가짜: FakeMesClient가 계산.
/// LotKey가 null이면 진행 중 로트 없음. 각 값이 null이면 MES가 안 줌(원판 0장 등) → 화면 "미확인".
/// LotStatus = MES lot.status (RUN / DONE / PENDING …, 없으면 null).
/// </summary>
public sealed record LiveKpi(string? LotKey, string? LotNo, double? YieldPct, double? ThroughputPerMin, double? OeePct,
    string? LotStatus = null, LotKpiCounts? Counts = null)
{
    /// <summary>
    /// 운전 화면에 보여도 되는지 (#58 점검). MES /api/kpi는 진행 중 로트가 없으면 마지막 종료·대기 로트를 돌려줄 수 있고,
    /// MES 웹이 로트를 먼저 종료하면 R1이 같은 번호로 운전 중이어도 DONE이 온다 (R6-04).
    /// → line/state.lot이 있고 MES 응답 로트와 같고 MES lot.status가 RUN일 때만 Shown.
    /// W9 (12-01 실물): 운전 상태는 보지 않는다. R1은 알람·대기(ALARM·IDLE) 중에도 진행 중 로트를 line/state.lot으로 보내고
    /// MES도 같은 로트를 RUN으로 주는데, 예전엔 RUN 계열만 허용해 그동안 "진행 중 로트 없음"으로 보였음.
    /// 끝난 로트는 MES lot.status(DONE)·로트 번호 대조로 가린다. line/state를 아직 못 받았거나(run null) 켜지는 중(BOOTING)이면 보이지 않음.
    /// </summary>
    public static LiveKpiMatch Match(LiveKpi? k, RunState? run, string? lineLot)
    {
        if (k is null) return LiveKpiMatch.NotReceived;
        var lot = LineStateInfo.LotOrNull(lineLot);
        if (k.LotKey is null || lot is null || run is null or RunState.Booting) return LiveKpiMatch.NoLineLot;
        if (!string.Equals(LineStateInfo.LotOrNull(k.LotNo), lot, StringComparison.Ordinal)) return LiveKpiMatch.OtherLot;
        return k.LotStatus?.Trim().ToUpperInvariant() switch
        {
            "RUN" => LiveKpiMatch.Shown,
            "DONE" => LiveKpiMatch.MesLotDone,
            "PENDING" => LiveKpiMatch.MesLotPending,
            _ => LiveKpiMatch.MesLotUnknown,   // 상태 없음·그 밖의 값도 숫자 안 보임
        };
    }
}

/// <summary>MES KPI 응답과 라인 로트 대조 결과. Shown만 값 표시, 나머지는 "미확인".</summary>
public enum LiveKpiMatch
{
    NotReceived,   // 아직 못 받음·실패·시간 초과
    NoLineLot,     // 라인 로트 없음(line/state.lot 없음·아직 못 받음·켜지는 중) 또는 MES에 진행 중 로트 없음
    OtherLot,      // MES 응답 로트 ≠ 라인 로트 (종료 로트·다음 로트 반영 전)
    MesLotDone,    // 같은 로트지만 MES lot.status = DONE (MES 로트 종료)
    MesLotPending, // 같은 로트지만 MES lot.status = PENDING (MES 로트 대기)
    MesLotUnknown, // 같은 로트지만 MES lot.status 없음·그 밖의 값
    Shown,
}
