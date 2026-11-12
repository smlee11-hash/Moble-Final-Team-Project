using WpfHmi.Core.Models;

namespace WpfHmi.Core.Mes;

// ⑤ 통계·OEE 조회 (GET /kpi?range=lot|today|all 제안). TODO(R6): 필드·계산 주체(라인 컨트롤러 vs MES) 확정.

public enum KpiRange { Lot, Today, All }

/// <summary>불량 종류 하나 (끊김 5 …).</summary>
public sealed record DefectCount(DieState Kind, int Count);

/// <summary>5분 묶음 하나의 수율. Inspected = 그 5분 동안 판정한 원판 수 (판정 불가 포함).</summary>
public sealed record YieldBucket(DateTime Start, int Inspected, int Ok, double YieldPct);

/// <summary>설비 하나의 최근 시간 나눔 (초). 가동·대기·고장(알람).</summary>
public sealed record EquipTime(string Key, string Name, double RunSec, double IdleSec, double DownSec);

/// <summary>자동 보류(SPC) 한 건. DurationSec = 해제까지 (아직이면 null).</summary>
public sealed record SpcRecord(DateTime At, string Text, double? DurationSec);

public sealed record KpiReport(
    KpiRange Range,
    int Inspected, int Ok, int Ng, int Unknown,
    double OeePct, double AvailPct, double PerfPct, double QualPct,
    IReadOnlyList<DefectCount> Defects,
    IReadOnlyDictionary<string, int> DefectsByDie,
    IReadOnlyList<YieldBucket> Yield5Min,
    IReadOnlyList<EquipTime> EquipTimes, double EquipWindowSec,
    IReadOnlyList<SpcRecord> Spc);
