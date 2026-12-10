namespace WpfHmi.Core.Models;

// ============================================================================
// 임시 모델 — R1 Contracts가 오기 전까지 사용. 필드는 docs/WPF_데이터목록_v0.2.md 기준.
// TODO(R1): Contracts로 교체 (매핑 층 한 곳에서).
// ============================================================================

/// <summary>검사 결과 (신호표 4-3: OK / NG / UNKNOWN=판정 불가).</summary>
public enum InspectResult { Ok, Ng, Unknown }

/// <summary>다이 상태 (프로젝트_배경 1절의 불량 종류).</summary>
public enum DieState { Normal, Open, Bridge, MissingPad, Other }

/// <summary>불량 종류 이름 → 다이 상태 (MQTT·MES 공통 한 곳).
/// 약속 이름은 PAD_MISSING, CAM1(R3)은 MISSING_PAD로 보냄(11-30 실물) → 둘 다 패드 누락. 모르는 이름은 기타.</summary>
public static class DieKinds
{
    public static DieState Parse(string? name) => name?.Trim().ToUpperInvariant() switch
    {
        "OK" or "NORMAL" => DieState.Normal,
        "OPEN" => DieState.Open,
        "BRIDGE" => DieState.Bridge,
        "PAD_MISSING" or "MISSING_PAD" => DieState.MissingPad,
        _ => DieState.Other,
    };
}

/// <summary>원판이 지금 있는 곳 (데이터목록 line/discs.location).</summary>
public enum DiscLocation { MainBelt, Gate, InFlight, Station, Robot, AuxBelt }

/// <summary>설비 상태. 화면 색: Down=알람 빨강, Warn=경고 노랑, 나머지 회색.</summary>
public enum EquipState { Idle, Run, Warn, Down }

public enum AckStatus { Ack, Done, Err }

public enum ConnectionState { Disconnected, Connecting, Connected }

/// <summary>
/// line/state (유지 메시지). Lot = 현재(활성) 로트, NextLot = 대기 로트 (11-19 R1·R7, contracts "로트 표시와 착수").
/// 둘 다 null이면 없음 — R1의 빈 문자열·미포함도 매퍼(<c>LineMapper.ToState</c>)가 null로 바꾼다.
/// Recipe·RecipeVersion은 현재 로트의 레시피.
/// </summary>
public sealed record LineStateInfo(
    RunState Run, ControlMode Mode, string Recipe, int RecipeVersion, string? Lot, double UptimeSec, string? NextLot = null)
{
    /// <summary>null·빈 문자열·공백 → null (로트 없음).</summary>
    public static string? LotOrNull(string? lot) => string.IsNullOrWhiteSpace(lot) ? null : lot.Trim();
}

/// <summary>line/equip/{설비}. Sub는 화면에 그대로 쓰는 한 줄 상태(데이터목록 초안: R1이 한국어로 보냄).</summary>
public sealed record EquipStatus(string Key, EquipState State, string Sub);

public sealed record DieResult(string Name, DieState State, double? XMm = null, double? YMm = null);

/// <summary>검사 한 건 (INSPECTED / INSPECT_FAIL).</summary>
public sealed record InspectionRecord(
    int Disc, DateTime Ts, InspectResult Result, IReadOnlyList<DieResult> Dies,
    double AngleDeg, int ProcMs, string? FailReason = null);

/// <summary>line/discs의 원판 하나. Pos는 그 구간 안 진행률 0~1 (벨트·이동 중일 때).</summary>
public sealed record DiscPosition(int Disc, DiscLocation Location, double Pos, InspectResult? Result);

/// <summary>line/event. Type은 신호표 이름(DISC_FED, INSPECTED, PLACED …). Text 조립은 EventText가 함.</summary>
public sealed record LineEvent(
    long Id, DateTime Ts, string Type, int? Disc = null,
    InspectionRecord? Inspection = null, string? To = null, string? Detail = null,
    AlarmLevel? Level = null, string? AlarmId = null, string? User = null);

/// <summary>
/// 활성 알람·경고 한 건 (line/alarm 목록의 원소).
/// Acknowledged = 작업자가 확인함 (R1-04: ALARM_ACK DONE 뒤 원인이 남아 있는 동안 line/alarm에 acknowledged:true).
/// 공통 타입에 아직 없어 매퍼가 원본 JSON에서 읽는다.
/// </summary>
public sealed record ActiveAlarm(
    string AlarmId, string Code, AlarmLevel Level, DateTime Ts, string Title, string Detail, int? Disc, string Fix,
    bool Acknowledged = false, string? CycleId = null, IReadOnlyList<ClearBlockReason>? ClearBlockReasons = null);

/// <summary>알람 해제에 남은 조건 하나 (R1 line/alarm.clearBlockReasons, contracts README "알람 해제 대기"). Reason은 한국어 그대로 표시.</summary>
public sealed record ClearBlockReason(string Code, string Reason);

/// <summary>
/// line/counters. R1은 input·ok·ng·unknown 네 값만 보낸다 (R1-09) — 본문에 없는 값은 null(미확인), 0으로 보이지 않게.
/// 수율·처리량·OEE는 MES HTTP 값이 기준이며 가짜 라인만 함께 보낸다.
/// </summary>
public sealed record LineCounters(
    int? Input, int? Ok, int? Ng, int? Unknown, double? YieldPct = null, double? ThroughputPerMin = null,
    double? OeePct = null, double? AvailPct = null, double? PerfPct = null, double? QualPct = null);

/// <summary>팔레트 하나. Slots의 null = R1이 확인한 적재 번호 없음. State = LOADING / FULL / SWAPPING.</summary>
/// <summary>
/// line/pallets 도크 하나. SlotStates = H-020-R7-1 CAM3 칸 점유(선택, slots와 같은 순서·길이). null이면 기존 slots 번호 기준.
/// 길이가 다르거나 모르는 값이 오면 그 도크 전체를 Unknown으로 표시하고 SlotStatesValid로 구분한다.
/// </summary>
public sealed record PalletInfo(string Dock, IReadOnlyList<int?> Slots, string State, IReadOnlyList<SlotState>? SlotStates = null,
    bool SlotStatesValid = true);

/// <summary>H-020-R7-1 칸 점유 (R1 slotStates: EMPTY·OCCUPIED·UNKNOWN).</summary>
public enum SlotState { Empty, Occupied, Unknown }

/// <summary>
/// line/pallets. Spare = 교체용 빈 팔레트 수 (R6 계산, R1 전달) — 생략(null)이면 미확인, 0은 0개.
/// Bin·BinMax 생략도 미확인 (수거함 확인 상태는 line/equip/bin).
/// </summary>
public sealed record PalletsInfo(IReadOnlyList<PalletInfo> Pallets, int? Spare, int? Bin, int? BinMax);

// ---------- R1 신규 line/state 필드 (A단계: 읽기 전용, Line:R1StateV2) ----------
// 공통 타입(contracts LineStateInfo)에 아직 없음 → LineMapper.ToExtras가 line/state 원본 JSON에서 직접 읽는다.
// PR #43이 병합되면 매퍼 한 곳만 contracts 타입으로 바꾼다. 필드가 없으면 null = 미확인 (0/false와 구분).
// 근거: 기획/받은자료/2026-11-21_R1_R7_통합점검_확인요청.md (R1-02·03·06·07)

/// <summary>재시작 복구 대기 (R1-02). 있으면 이전 실행의 미완료 기록이 남음.</summary>
public sealed record R1RestartRecovery(string? Id, int? UnfinishedCount);

/// <summary>MES 저장 상태 (R1-06). 각 값이 없으면 null.</summary>
public sealed record R1MesStorage(
    int? PendingCount, int? ConflictCount, bool? Delayed, bool? CapacityWarning, bool? FeedHold, string? FeedHoldReason);

/// <summary>
/// line/state의 R1 신규 필드. 객체가 통째로 없으면 MesStorage·RestartRecovery = null.
/// StartLotAllowed·StartLotBlockReason = R1이 판단한 [착수] 가능 여부와 사유 (R1-03, PR #54 contracts). 없으면 null(미확인).
/// </summary>
public sealed record R1StateExtras(
    bool? RunHold, string? RunHoldReason, R1RestartRecovery? RestartRecovery, R1MesStorage? MesStorage, bool? DrainCompleted,
    bool? StartLotAllowed = null, string? StartLotBlockReason = null)
{
    public static R1StateExtras Empty { get; } = new(null, null, null, null, null);
}

/// <summary>
/// line/link 한 줄 — 장치·프로그램 연결 상태 (R1 공통 타입 <c>LineLinkStatus</c>에서 변환). 주소는 실물이 정해지면 R1이 보냄.
/// Connected가 null이면 "알 수 없음": 이전 목록엔 있었는데 새 목록에서 빠진 장비 (예: R1 LWT로 R1 줄만 옴). LineStore가 정함.
/// </summary>
public sealed record LinkStatus(string Device, string Owner, string Address, bool? Connected, int? LatencyMs, DateTime? LastSeen);

/// <summary>line/cmd (보낼 것).</summary>
public sealed record LineCommand(string CmdId, DateTimeOffset Ts, string User, string Cmd, IReadOnlyDictionary<string, string>? Args = null);

/// <summary>line/cmd/ack.</summary>
/// <param name="Result">DONE.result (R1 #147 수동 점검: clampState·clampBasis·pointVerified 등). 맨 위 값만 문자열로 (null 값은 null).</param>
public sealed record CommandAck(string CmdId, AckStatus Status, string? Reason = null, IReadOnlyDictionary<string, string?>? Result = null);

/// <summary>line/cmd/result — 놓친 결과 조회의 답 (7-5). Found=false면 R1에 그 번호 기록이 없음 (전달 안 됐거나 R1 재시작).</summary>
public sealed record CommandResult(string CmdId, bool Found, AckStatus? Status = null, string? Reason = null,
    IReadOnlyDictionary<string, string?>? Result = null);

// ---------- 받은 메시지 한 덩어리 (토픽 하나 = 종류 하나) ----------
public abstract record LineMessage;
/// <summary>line/state. Extras = R1 신규 필드 (없으면 null — 가짜 라인 기본·예전 R1).</summary>
public sealed record StateMessage(LineStateInfo State, R1StateExtras? Extras = null) : LineMessage;
public sealed record EquipMessage(EquipStatus Equip) : LineMessage;
public sealed record DiscsMessage(IReadOnlyList<DiscPosition> Discs) : LineMessage;
public sealed record EventMessage(LineEvent Event) : LineMessage;
public sealed record AlarmsMessage(IReadOnlyList<ActiveAlarm> Alarms) : LineMessage;
public sealed record CountersMessage(LineCounters Counters) : LineMessage;
public sealed record PalletsMessage(PalletsInfo Pallets) : LineMessage;
public sealed record AckMessage(CommandAck Ack) : LineMessage;
public sealed record ResultMessage(CommandResult Result) : LineMessage;
public sealed record LinksMessage(IReadOnlyList<LinkStatus> Links) : LineMessage;

/// <summary>명령 이름 (데이터목록 2절). TODO(R1): Contracts 이름 확정.</summary>
public static class Cmds
{
    public const string Run = "RUN";
    public const string Pause = "PAUSE";
    public const string Drain = "DRAIN";
    public const string AlarmAck = "ALARM_ACK";
    public const string DiscRemoved = "DISC_REMOVED";
    public const string MagRefilled = "MAG_REFILLED";
    public const string BinEmptied = "BIN_EMPTIED";
    public const string PalletReturned = "PALLET_RETURNED";
    public const string SetMode = "SET_MODE";
    public const string Manual = "MANUAL";
    // RECIPE_SELECT는 없앰 (11-18 결정: 로트·레시피는 MES, WPF는 표시만)

    /// <summary>대기 로트 착수 (11-19 R1·R7). args.lotNo = line/state.nextLot. 운전 시작은 따로 RUN.</summary>
    public const string StartLot = "START_LOT";

    /// <summary>재시작 복구 확인 (contracts/messages/README.md). args.recoveryId = line/state.restartRecovery.id. 운전 시작은 따로 RUN.</summary>
    public const string ConfirmRestartRecovery = "CONFIRM_RESTART_RECOVERY";

    /// <summary>
    /// 고정부 열기 승인 (H-016-R7-1, R1 #114). args.alarmId = line/alarm의 AUX_CLAMP_UNCONFIRMED 알람 ID(문자열).
    /// R1이 R2에 열기를 한 번 요청하고 DONE = 열기 완료 + 최신 OPEN 확인. 운전 시작은 따로 RUN. 자동 재전송 없음.
    /// </summary>
    public const string ConfirmAuxClampOpen = "CONFIRM_AUX_CLAMP_OPEN";

    /// <summary>
    /// H-018 소프트웨어 운전 정지 해제 승인 (R1 #147 회신 H-018-R1-1 · R7 회신 H-018-R7-1). args.alarmId = line/alarm SOFTWARE_STOP 알람 ID.
    /// 한 번만 보내고 자동 재시도 없음. DONE 뒤 운전은 따로 [운전].
    /// </summary>
    public const string ConfirmSoftwareStop = "CONFIRM_SOFTWARE_STOP";
}

/// <summary>NG 고정부 알람·남은 조건 코드 (R1 #114 line_controller/Application/IntegratedAuxClamp.cs).</summary>
public static class AuxClampCodes
{
    /// <summary>line/alarm code — 고정부 위치 확인 필요.</summary>
    public const string Unconfirmed = "AUX_CLAMP_UNCONFIRMED";
    /// <summary>clearBlockReasons code — 열기 조건이 맞음, 작업자 승인 대기 → [복구 확인] 켬.</summary>
    public const string OpenRequired = "AUX_CLAMP_OPEN_REQUIRED";
    /// <summary>clearBlockReasons code — R1이 열기 결과 확인 중 → 승인 잠금.</summary>
    public const string RecoveryPending = "AUX_CLAMP_RECOVERY_PENDING";
    /// <summary>
    /// clearBlockReasons code — R1-35: 자동 펜 확인 불가(R5 미준비 등) → 작업자 펜 확인 뒤 열기 승인.
    /// [복구 확인] 켬, CONFIRM_AUX_CLAMP_OPEN에 penParkConfirmed:"true" 필수. 열기 승인 전·진행 중 [원판 뺌] 잠금.
    /// </summary>
    public const string PenConfirmRequired = "AUX_CLAMP_PEN_CONFIRM_REQUIRED";
    /// <summary>clearBlockReasons code — R1-35: 작업자 펜 확인으로 열림 확인 → 원판을 꺼낸 뒤 [원판 뺌]. [복구 확인] 끔.</summary>
    public const string RemovalRequired = "AUX_CLAMP_REMOVAL_REQUIRED";
}
