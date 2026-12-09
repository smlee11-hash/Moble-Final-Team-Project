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
    public string Status { get; set; } = "RUN";  // PENDING(적용 대기) / RUN / DONE / CANCELED
    public DateTime StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }
    public int FedCount { get; set; }
    public string? Operator { get; set; }
    public DateTime? ReservedAt { get; set; }     // 다음 로트로 예약한 시각 (활성화되면 started_at = 활성화 시각)
    public string? ReqId { get; set; }            // 예약 요청 ID (같은 ID로 다시 요청하면 같은 예약을 돌려줌)
    public string? ActivateCmdId { get; set; }    // R1의 활성화 요청 ID (LOT_ACTIVATE cmdId)
}

/// <summary>원판 '한 번 통과'. 같은 번호를 다시 넣으면 새 줄(pass_no+1) → 이력이 쌓임.</summary>
public sealed class Disc
{
    public long Id { get; set; }
    public long? LotId { get; set; }
    public int? DiscNo { get; set; }
    public int PassNo { get; set; }
    public string Result { get; set; } = "";     // OK / NG / UNKNOWN · NONE = 검사 기록 없이 작업자 제거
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
    public string? RunId { get; set; }            // R1이 보낸 runId 그대로 (v2부터 '운전 회차', 예전 형식은 '한 번 투입')
    public string? CycleId { get; set; }          // 원판 한 장의 처리 건 ID (v2 cycleId, 예전 형식은 runId)
    public int? RecipeVersion { get; set; }       // 투입 당시 레시피 버전 (R1 recipeVersion)
    public string? LotCheck { get; set; }         // NULL = 로트 확인됨 · UNKNOWN_LOT · LOT_MISMATCH · NO_LOT(로트 번호 없음·원래 로트 못 찾음) (귀속 확인 필요)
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
    public bool? Inside { get; set; }            // 카메라2: 점이 다이 안인가 (UNKNOWN이면 null)
    public string? Result { get; set; }          // R1 MARK_RESULT: OK · MISSING(점 누락) · OUTSIDE(다이 밖) · UNKNOWN(확인 불가)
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
    public string? Note { get; set; }            // RECEIVED_ONLY = 이미 끝난 원판에 늦게 온 보고 (상태 변경 없이 수신만 기록)
}

public sealed class Alarm
{
    public long Id { get; set; }
    public string Code { get; set; } = "";
    public string Level { get; set; } = "";      // ALARM(■ 멈춤) / WARN(▲ 계속)
    public string Source { get; set; } = "LINE"; // LINE / MES / AGV
    public string? LineAlarmId { get; set; }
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
    public string CmdId { get; set; } = "";      // "A7" (배차 프로그램 명령 번호, 예전 기록은 "M7")
    public string Cmd { get; set; } = "SWAP";
    public string Dock { get; set; } = "";
    public string? FullPallet { get; set; }
    public string? SparePallet { get; set; }
    public string? SpareDock { get; set; }
    public string TriggerSrc { get; set; } = "AUTO";   // AUTO / MANUAL / R1
    public string? ReqId { get; set; }                // R1의 교체 작업 ID (swap-9)
    public DateTime? FullRemovedAt { get; set; }      // 만재 팔레트를 반출 자리에 내려놓은 시각
    public DateTime? EmptyPlacedAt { get; set; }      // 빈 팔레트를 라인 도크에 내려놓은 시각 (이 뒤 이탈선 도착 = DONE)
    public bool ExitLate { get; set; }                // 빈 팔레트 배치 뒤 ExitTimeoutS 안에 DONE 없음 → DELAYED(AGV_EXIT_TIMEOUT) 보냄
    public string? Permit { get; set; }               // R1 도크 허가: null(아직) / REQUESTED / GRANTED / DENIED
    public string? PermitReq { get; set; }            // 마지막 허가 요청 ID (dock-swap-009-1)
    public DateTime? PermitAt { get; set; }           // 마지막 허가 요청·응답 시각
    public bool? DispatchPending { get; set; }        // true면 첫 차량 발행 호출 전. 예전 SENT 기록은 null(미확인)
    public string? LineHold { get; set; }              // H-018 정지 후 R1 재요청, 수동 종료 또는 차량 상태 확인
    public string? ReleaseReq { get; set; }            // 해제 중인 이전 도크 허가 요청 ID
    public DateTime? ReleaseAt { get; set; }
    public string? ReceiptEpoch { get; set; }           // 차량이 발행 시점에 광고한 영속 수신 장부 ID
    public string? RecoveryReq { get; set; }            // 작업자가 확인한 같은 교체의 차량 확인 번호
    public string? RecoveryPos { get; set; }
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
    public string? AckReason { get; set; }
    public string? ReleaseCmdId { get; set; }    // 해제 명령 ID (RELEASE_DISC · RELEASE_FEED)
    public string? ReleaseAck { get; set; }      // 해제 명령에 대한 R1 응답 (DONE …)
    public string? ReleaseReason { get; set; }
    public DateTime? ReleaseRequestedAt { get; set; }
    public string? Separation { get; set; }      // 실물 재검: RESERVED(분리 예약) / SEPARATED / FAILED / RECOVER(회수 대상) / RECOVERED
    public string? Location { get; set; }        // 분리된 자리 또는 회수할 위치 (예: "재검 자리", "P1-3", "수거함")
    public DateTime? RecoveredAt { get; set; }
    public string? RecoveredBy { get; set; }
}
