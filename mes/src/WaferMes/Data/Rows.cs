namespace WaferMes.Data;

// DB 표 한 줄 = 클래스 하나. 열 이름은 snake_case(disc_no) ↔ 속성은 PascalCase(DiscNo) — Dapper가 자동 연결.
// 표 설명: docs/DB_설계.md

public sealed class Recipe
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public int Version { get; set; }
    public double BeltSpeedMmS { get; set; }
    public double IdealCycleS { get; set; }
    public string? Params { get; set; }          // JSON (검사 기준·마킹 방식 등)
    public string? Note { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class Lot
{
    public long Id { get; set; }
    public string LotNo { get; set; } = "";
    public long? RecipeId { get; set; }
    public string? RecipeSnapshot { get; set; }  // JSON: 시작할 때 고정한 레시피 사본
    public int? PlannedQty { get; set; }
    public string Status { get; set; } = "RUN";  // RUN / DONE
    public DateTime StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }
    public int FedCount { get; set; }
    public string? Operator { get; set; }
}

/// <summary>원판 '한 번 통과'. 같은 번호를 다시 넣으면 새 줄(pass_no+1) → 이력이 쌓임.</summary>
public sealed class Disc
{
    public long Id { get; set; }
    public long? LotId { get; set; }
    public int? DiscNo { get; set; }
    public int PassNo { get; set; }
    public string Result { get; set; } = "";     // OK / NG / UNKNOWN
    public string? UnknownReason { get; set; }
    public string State { get; set; } = "";
    public double? AngleDeg { get; set; }
    public double? StationAngleDeg { get; set; }
    public string? PalletCode { get; set; }
    public int? SlotNo { get; set; }
    public double? NotchErrDeg { get; set; }
    public DateTime InspectedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public bool OnHold { get; set; }
    public string? RunId { get; set; }            // R1의 공정 건 ID (한 번 투입 = 하나)
    public bool? SlotAngleOk { get; set; }        // 적재 방향이 허용 범위 안인가 (CAM3 판정)
    public bool BinEstimated { get; set; }        // 수거함 배출을 카메라로 못 보고 추정함
}

public sealed class DieResult
{
    public long Id { get; set; }
    public long DiscId { get; set; }
    public string Die { get; set; } = "";        // D1~D4
    public string Status { get; set; } = "";     // OK / NG
    public string? DefectType { get; set; }      // OPEN / BRIDGE / PAD_MISSING / OTHER
    public double? XMm { get; set; }             // 불량 위치 (스티커 중심 기준)
    public double? YMm { get; set; }
    public double? AreaMm2 { get; set; }
}

public sealed class Mark
{
    public long Id { get; set; }
    public long DiscId { get; set; }
    public string Die { get; set; } = "";
    public double? XMm { get; set; }
    public double? YMm { get; set; }
    public bool? Inside { get; set; }            // 카메라2: 점이 다이 안인가
    public double? ErrMm { get; set; }
    public bool Skipped { get; set; }
    public DateTime MarkedAt { get; set; }
    public DateTime? VerifiedAt { get; set; }
}

public sealed class EventRow
{
    public long Id { get; set; }
    public DateTime Ts { get; set; }
    public string Topic { get; set; } = "";
    public string? Equip { get; set; }
    public string Name { get; set; } = "";
    public int? DiscNo { get; set; }
    public long? DiscId { get; set; }
    public long? LotId { get; set; }
    public string? Payload { get; set; }         // 받은 JSON 원본
    public string MsgKey { get; set; } = "";
}

public sealed class Alarm
{
    public long Id { get; set; }
    public string Code { get; set; } = "";
    public string Level { get; set; } = "";      // ALARM(■ 멈춤) / WARN(▲ 계속)
    public string Source { get; set; } = "LINE"; // LINE / MES / AGV
    public string? Equip { get; set; }
    public int? DiscNo { get; set; }
    public long? LotId { get; set; }
    public string? Message { get; set; }
    public DateTime RaisedAt { get; set; }
    public DateTime? AckedAt { get; set; }
    public string? AckedBy { get; set; }
    public DateTime? ClearedAt { get; set; }
}

public sealed class EquipState
{
    public long Id { get; set; }
    public string Equip { get; set; } = "";
    public string State { get; set; } = "";      // 라인이 보낸 값 (RUN, IDLE …)
    public string E10 { get; set; } = "";        // PRODUCTIVE, STANDBY …
    public DateTime StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }
}

public sealed class Pallet
{
    public long Id { get; set; }
    public string Code { get; set; } = "";
    public string? Dock { get; set; }            // 이동 중이면 NULL
    public string Status { get; set; } = "";     // FILLING / FULL / MOVING / SHIPPED / SPARE / RESERVED
    public int Trips { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public sealed class PalletSlot
{
    public long Id { get; set; }
    public long PalletId { get; set; }
    public int SlotNo { get; set; }
    public long DiscId { get; set; }
    public DateTime PlacedAt { get; set; }
    public DateTime? EmptiedAt { get; set; }     // NULL = 지금 그 칸에 있음
}

public sealed class AgvTask
{
    public long Id { get; set; }
    public string CmdId { get; set; } = "";      // "M7" (MES 명령 번호)
    public string Cmd { get; set; } = "SWAP";
    public string Dock { get; set; } = "";
    public string? FullPallet { get; set; }
    public string? SparePallet { get; set; }
    public string? SpareDock { get; set; }
    public string TriggerSrc { get; set; } = "AUTO";   // AUTO / MANUAL / R1
    public string? ReqId { get; set; }                // R1의 교체 작업 ID (swap-9)
    public DateTime? FullRemovedAt { get; set; }      // 만재 팔레트를 반출 자리에 내려놓은 시각
    public string Status { get; set; } = "QUEUED";
    public string? Step { get; set; }
    public int Retries { get; set; }
    public string? Error { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? SentAt { get; set; }
    public DateTime? AckedAt { get; set; }
    public DateTime? DoneAt { get; set; }
}

public sealed class Hold
{
    public long Id { get; set; }
    public string RuleName { get; set; } = "";
    public string? Die { get; set; }
    public long? LotId { get; set; }
    public string? DiscIds { get; set; }         // JSON 배열
    public string? Detail { get; set; }
    public string? CmdId { get; set; }
    public DateTime TriggeredAt { get; set; }
    public DateTime? ReleasedAt { get; set; }
    public string? ReleasedBy { get; set; }
    public string? ReleaseNote { get; set; }
    public int? DiscNo { get; set; }             // 원판 하나 보류(HOLD_DISC)일 때
    public string? AckResult { get; set; }       // R1 응답: HOLD_APPLIED / IN_MOTION / ALREADY_FINISHED …
}
