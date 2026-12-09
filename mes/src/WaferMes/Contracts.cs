namespace WaferMes;

/// <summary>MQTT 토픽·이름 약속 (시스템구조 제안 v0.2 3-1절 + 신호표 v0.3). 표: docs/통신계약_MES_v0.1.md</summary>
public static class Topics
{
    // 구독 (라인 → MES)
    public const string LineEvent = "line/+/event";   // {"name":"INSPECTED","disc":7,...}
    public const string LineState = "line/+/state";   // {"equip":"robot","state":"RUN"} (유지)
    public const string LineRunState = "line/state"; // R1 운전 상태 {"run":"RUNNING"} (유지)
    public const string LineLink = "line/link";       // R1 연결 상태 배열 [{"owner":"R1","connected":false,...}] (유지 · R1 종료 시 Last Will)
    public const string LineAlarm = "line/alarm";     // R1 활성 알람 배열. 예전 단일 알람 객체도 수신.
    public const string LineCmdAck = "line/cmd/ack";
    public const string AgvEvent = "agv/event";       // {"id":"M5","name":"AT_DOCK"}
    public const string AgvState = "agv/state";
    public const string LineReq = "line/req";         // R1 → MES 요청: {"type":"STATE?","reqId":"req-1"} · {"type":"SWAP_REQUEST","swapId":"swap-9","dock":"A"}
    public const string LineEventAny = "line/event";  // (R1 단일 토픽으로 보낼 때) {"event":"MARK_RESULT","eventId":...}
    // R1↔R6 연동규격 초안 토픽 (2026-11-14)
    public const string LineMesEvent = "line/mes/event";          // R1 → MES 공정 기록 {"event":"MARK_RESULT","eventId":...,"runId":...,"discNo":5}
    public const string LineMesCmd = "line/mes/cmd";              // R1 → MES 요청 {"cmd":"SWAP_REQUEST","jobId":"swap-9","dock":"A"} · {"cmd":"STATE?","cmdId":"c-1"}
    public const string LineMesCmdResult = "line/mes/cmd/result"; // R1 → MES 보류 명령 결과 {"cmdId":"M13","result":"HOLD_APPLIED"}
    // AGV 배차 프로그램(agv/dispatcher, 별도 실행)과 주고받는 토픽 — R1 역할 분담 v2 연동 협의안 3절 (2026-11-18)
    // 토픽 이름은 R6 제안 (미정 / 담당 R6·R7 확인). 바꾸면 여기 한 곳만 고치면 MES·배차 프로그램 둘 다 바뀜
    public const string AgvDispatchCmd = "agv/dispatch/cmd";       // MES 웹·WPF → 배차: {"cmdId":"M12","cmd":"DISPATCH","dock":"A"} · RETURN_PALLET · PAUSE · RESUME
    public const string AgvDispatchReply = "agv/dispatch/reply";   // 배차 → 요청한 쪽: {"cmdId":"M12","ok":true,"msg":"..."}
    public const string AgvDispatchEvent = "agv/dispatch/event";   // 배차 → MES: {"type":"task"|"shipped"|"pallets"|"alarm", ...} (MES가 화면·원판 상태 갱신)
    public const string AgvDispatchState = "agv/dispatch/state";   // 배차 → 모두 (유지): {"online":true,"agv_state":"IDLE","paused":false,...}
    // R1 ↔ 배차 프로그램 (R1 「AGV 배차 도크 허가·교체 완료 연동 협의안」 2026-11-19). QoS 1, 유지 안 함
    public const string LineAgvCmd = "line/agv/cmd";                 // R1 → 배차 (예비. R1은 기존 line/mes/cmd 를 계속 씀): {"cmd":"SWAP_REQUEST","jobId":"swap-009","dock":"A"}
    public const string AgvLineReply = "agv/line/reply";             // 배차 → R1: SWAP_ACK · SWAP_PROGRESS · SWAP_DONE · SWAP_ERR
    public const string AgvLineDockRequest = "agv/line/dock/request"; // 배차 → R1: {"type":"DOCK_ACCESS_REQUEST","requestId":"dock-009-1","jobId":"swap-009","dock":"A"}
    public const string LineAgvDockReply = "line/agv/dock/reply";    // R1 → 배차: {"type":"DOCK_ACCESS_RESULT","requestId":"dock-009-1","jobId":"swap-009","dock":"A","granted":true}
    // R1 → MES 로트 활성화 (R1 「로트 활성화와 AGV 배차 분리 회신안」 2026-11-18). 유지 안 함
    public const string LineMesLotActivate = "line/mes/lot/activate";            // R1 → MES: {"cmdId":"W-LOT-002","cmd":"ACTIVATE_LOT","lotNo":"L-002","recipeId":1,"recipeVersion":3}
    public const string MesLineLotActivateResult = "mes/line/lot/activate/result"; // MES → R1: {"cmdId":"W-LOT-002","status":"DONE"|"ERR",...}

    /// <summary>MES가 구독. AGV 배차는 배차 프로그램이 맡으므로 agv/event는 구독하지 않음 (agv/state는 설비 상태 기록·3D 화면용)</summary>
    public static readonly string[] Subscriptions = [LineEvent, LineEventAny, LineMesEvent, LineState, LineRunState, LineLink, LineAlarm, LineCmdAck, LineMesCmdResult, LineReq, LineMesCmd, LineMesLotActivate, AgvState, AgvDispatchEvent, AgvDispatchState];
    /// <summary>배차 프로그램이 구독 (R1 교체 요청·도크 허가 · AGV 보고 · 배차 요청).
    /// R1 회신(2026-11-19 실물 재검·도크 허가): 교체는 기존 line/mes/cmd(요청) · mes/line/reply(응답)를 계속 씀. line/agv/cmd 도 받음</summary>
    public static readonly string[] DispatcherSubscriptions = [LineRunState, LineAgvCmd, LineAgvDockReply, LineReq, LineMesCmd, AgvEvent, AgvState, AgvDispatchCmd];

    // 발행 (MES → 라인·화면)
    public const string LineCmd = "line/cmd";          // (예전) MES → R1 명령 — Compat.LegacyTopics일 때 같이 보냄          // {"id":"M12","cmd":"HOLD_FEED"} · {"id":"M13","cmd":"HOLD_DISC","discNo":5,"runId":"run-018"}
    public const string MesReply = "mes/reply";        // (예전) MES → R1 응답 전부 — Compat.LegacyTopics일 때 같이 보냄
    public const string MesLineEventResult = "mes/line/event/result";   // MES → R1 저장 응답: EVENT_SAVED / EVENT_FAILED / EVENT_CONFLICT
    public const string MesLineReply = "mes/line/reply";               // MES → R1 응답: STATE · SWAP_ACK/PROGRESS/DONE/ERR · REQ_ERR
    public const string MesLineCmd = "mes/line/cmd";                   // MES → R1 명령: HOLD_DISC · RELEASE_DISC · HOLD_FEED · ALARM_ACK
    public const string AgvCmd = "agv/cmd";            // {"id":"M5","cmd":"SWAP","dock":"A"}
    public static string MesDisc(int? no) => $"mes/disc/{(no?.ToString() ?? "unknown")}";
    public const string MesKpi = "mes/kpi";
    public const string MesLot = "mes/lot";
    public const string MesAlarms = "mes/alarms/active";
    public const string MesPallets = "mes/pallets";
    public const string MesStatus = "mes/status";
}

/// <summary>R1 ↔ R6 요청 이름 중 아직 확정 전인 것 (미정 / 담당 R1 확인) — 바꾸면 여기만 고침</summary>
public static class ReqNames
{
    /// <summary>R1 → MES (line/mes/lot/activate): 장비 적용 확인 뒤 예약 로트 활성화 요청 → 답은 mes/line/lot/activate/result 의 status DONE / ERR</summary>
    public const string ActivateLot = "ACTIVATE_LOT";
    /// <summary>(예전 R6 제안 — R1이 옮길 때까지 같이 받음) line/mes/cmd 의 LOT_ACTIVATE → mes/line/reply 의 LOT_ACTIVATED / LOT_ERR</summary>
    public const string LotActivate = "LOT_ACTIVATE";
    public const string LotActivated = "LOT_ACTIVATED", LotErr = "LOT_ERR";
    /// <summary>배차 ↔ R1 도크 사용 허가</summary>
    public const string DockAccessRequest = "DOCK_ACCESS_REQUEST", DockAccessResult = "DOCK_ACCESS_RESULT";
    public const string DockAccessRelease = "DOCK_ACCESS_RELEASE", DockAccessReleaseResult = "DOCK_ACCESS_RELEASE_RESULT";
    public const string AgvReceiptQuery = "SWAP_RECEIPT_QUERY", AgvReceiptResult = "SWAP_RECEIPT_RESULT";
    /// <summary>R1 → MES (line/mes/event): 실물 재검 분리 결과 이벤트 이름</summary>
    public const string DiscSeparated = "DISC_SEPARATED", SeparateFailed = "SEPARATE_FAILED";
}

/// <summary>원판 한 번 통과(pass)의 상태 (상태기계 v0.1 2절)</summary>
public static class DiscState
{
    public const string Inspected = "INSPECTED", InFlight = "IN_FLIGHT", AtStation = "AT_STATION", Robot = "ROBOT",
        InPallet = "IN_PALLET", Aux = "AUX", Marking = "MARKING", InBin = "IN_BIN", Shipped = "SHIPPED",
        Removed = "REMOVED", Lost = "LOST", Separated = "SEPARATED";

    public static readonly string[] Final = [InPallet, InBin, Shipped, Removed, Lost, Separated];

    public static readonly Dictionary<string, string> Label = new()
    {
        [Inspected] = "검사됨", [InFlight] = "이동 중", [AtStation] = "받침", [Robot] = "로봇 이송",
        [InPallet] = "팔레트 적재", [Aux] = "보조 벨트", [Marking] = "마킹 중", [InBin] = "수거함",
        [Shipped] = "반출됨", [Removed] = "작업자 제거", [Lost] = "유실", [Separated] = "재검 분리",
    };

    public static string LabelOf(string s) => Label.GetValueOrDefault(s, s);

    /// <summary>작업이 끝난 원판 (적재·수거·반출·제거·재검 분리). 늦게 온 제거·유실·적재·수거 보고로 상태·칸·완료 시각을 바꾸지 않음 (H-014-R6-1).
    /// 유실(LOST)은 MES가 추정한 상태라 뒤에 온 작업자 제거로 바로잡을 수 있게 뺌</summary>
    public static bool Settled(string s) => s is InPallet or InBin or Shipped or Removed or Separated;
}

/// <summary>원판 판정 값. NONE = 검사 결과 없이 작업자가 뺀 처리 건 (H-014-R6-1) — OK·NG·UNKNOWN 검사 수량에 넣지 않음</summary>
public static class DiscResult
{
    public const string Ok = "OK", Ng = "NG", Unknown = "UNKNOWN", None = "NONE";
}

public static class Names
{
    /// <summary>이벤트 이름 → (바뀔 원판 상태 또는 null, 설명)</summary>
    public static readonly Dictionary<string, (string? State, string Text)> EventState = new()
    {
        ["GATE_OPENED"] = (DiscState.InFlight, "게이트 통과"),
        ["STATION_ARRIVED"] = (DiscState.AtStation, "받침 도착"),
        ["PICK_OK"] = (DiscState.Robot, "로봇 OK 이송 시작"),
        ["PICK_NG"] = (DiscState.Robot, "로봇 NG 이송 시작"),
        ["GRIPPED"] = (null, "집음"),
        ["LIFTED"] = (null, "들어 올림"),
        ["CLEAR_STATION"] = (null, "받침에서 벗어남"),
        ["RELEASED"] = (null, "놓음"),
        ["CLEAR_AUX"] = (null, "보조 벨트에서 벗어남"),
        ["AUX_AT_MARK"] = (DiscState.Marking, "마킹 구역 도착"),
        ["MARK_MEASURED"] = (DiscState.Marking, "마킹 위치 측정"),
        ["MARK_SKIPPED"] = (null, "마킹 생략"),
    };

    /// <summary>화면·이력에 보이는 이벤트 한글 이름</summary>
    public static readonly Dictionary<string, string> EventKo = new()
    {
        ["INSPECTED"] = "검사", ["INSPECT_FAIL"] = "검사 실패(기준 마크)", ["GATE_OPENED"] = "게이트 통과",
        ["STATION_ARRIVED"] = "받침 도착", ["PICK_OK"] = "로봇 OK 이송", ["PICK_NG"] = "로봇 NG 이송", ["GRIPPED"] = "집음",
        ["LIFTED"] = "들어 올림", ["CLEAR_STATION"] = "받침 벗어남", ["RELEASED"] = "놓음", ["SLOT_VERIFIED"] = "칸 적재 확인",
        ["CLEAR_AUX"] = "보조 벨트 벗어남", ["AUX_AT_MARK"] = "마킹 구역 도착", ["MARK_MEASURED"] = "마킹 위치 측정",
        ["MARK_DOT"] = "점 찍음", ["MARK_VERIFIED"] = "마킹 확인", ["MARK_SKIPPED"] = "마킹 생략", ["AUX_EMPTY"] = "보조 벨트 비움", ["AUX_DISCHARGED"] = "수거함 통과",
        ["DISC_REMOVED"] = "작업자 제거", ["DISC_LOST"] = "유실", ["ID_MISMATCH"] = "번호 불일치", ["EXIT_IR"] = "투입",
        ["PALLET_FULL"] = "팔레트 만재", ["PALLET_PRESENT"] = "팔레트 확인", ["PALLET_RETURNED"] = "빈 팔레트 반납",
        ["DRAIN_DONE"] = "비우기 완료", ["LOT_END"] = "로트 종료",
        ["DISC_SEPARATED"] = "재검 분리 완료", ["SEPARATE_FAILED"] = "재검 분리 불가", ["BIN_EMPTIED"] = "수거함 비움", ["MAG_EMPTY"] = "매거진 비었음",
        ["MAG_REFILLED"] = "매거진 보충", ["MODE"] = "운전 모드",
        ["AGV_ACK"] = "AGV 명령 받음", ["AGV_AT_DOCK"] = "AGV 도크 도착", ["AGV_LIFTED"] = "AGV 들어 올림",
        ["AGV_DROPPED"] = "AGV 내려놓음", ["AGV_AT_OUT"] = "AGV 반출 자리", ["AGV_AT_SPARE"] = "AGV 예비 자리",
        ["AGV_DONE"] = "AGV 교환 완료", ["AGV_ERR"] = "AGV 실패",
        ["ALARM_RAISED"] = "알람 발생", ["ALARM_CLEARED"] = "알람 해제", ["ALARM_ACKED"] = "알람 확인",
    };

    public static readonly Dictionary<string, string> AgvKo = new()
    {
        ["ACK"] = "명령 받음", ["AT_DOCK"] = "도크 도착", ["LIFTED"] = "팔레트 들어 올림", ["DROPPED"] = "팔레트 내려놓음",
        ["AT_OUT"] = "반출 자리 도착", ["AT_SPARE"] = "예비 자리 도착", ["DONE"] = "교환 완료", ["ERR"] = "실패",
        ["DEST_OCCUPIED"] = "반출 자리 참 → 대기", ["NO_SPARE"] = "예비 팔레트 없음",
    };

    /// <summary>알람 코드 설명 (신호표 8절, 상태기계 1절)</summary>
    public static readonly Dictionary<string, string> AlarmText = new()
    {
        ["FEED_JAM"] = "공급 걸림", ["EXIT_STUCK"] = "출구 막힘", ["CAM1_STALE"] = "카메라1 영상 끊김",
        ["CAM3_STALE"] = "카메라3 영상 끊김", ["GATE_PASS"] = "게이트 통과 실패", ["STATION_ARRIVE_FAIL"] = "받침 도착 실패",
        ["PICK_FAIL"] = "집기 실패", ["PICK_FAIL_RETRY"] = "집기 재시도", ["PLOTTER_FAULT"] = "플로터 멈춤",
        ["MARK_CAL"] = "마킹 보정 필요", ["BIN_FULL"] = "수거함 가득", ["COMM_LOST"] = "통신 끊김",
        ["ID_MISMATCH"] = "번호 불일치", ["DISC_LOST"] = "원판 유실", ["SPC_ALARM"] = "SPC 경보(검사)",
        ["SPC_HOLD"] = "SPC 자동 보류(MES)", ["SPC_WARN"] = "SPC 연속 불량 경고(MES)", ["MAG_EMPTY"] = "매거진 비었음", ["NOTCH_ERR"] = "노치 방향 오차",
        ["AGV_COMM_LOST"] = "AGV 응답 없음", ["AGV_FAIL"] = "AGV 교환 실패", ["AGV_NO_SPARE"] = "예비 팔레트 없음",
        ["AGV_DEST_OCCUPIED"] = "반출 자리 참", ["ESTOP"] = "비상정지",
        ["AGV_NEED_CHECK"] = "AGV 작업 확인 필요", ["AGV_DOCK_WAIT"] = "도크 허가 대기",
    };

    public static string AlarmName(string code) => AlarmText.GetValueOrDefault(code, code);

    /// <summary>설비 상태 → SEMI E10 6분류 (OEE·가동률 계산용)</summary>
    public static readonly Dictionary<string, string> E10 = new()
    {
        ["RUN"] = "PRODUCTIVE", ["BUSY"] = "PRODUCTIVE", ["DRAIN"] = "PRODUCTIVE",
        ["RUNNING"] = "PRODUCTIVE", ["DRAINING"] = "PRODUCTIVE", ["PAUSED"] = "STANDBY", ["BOOTING"] = "STANDBY",
        ["IDLE"] = "STANDBY", ["WAIT"] = "STANDBY", ["PAUSE"] = "STANDBY", ["READY"] = "STANDBY",
        ["ALARM"] = "UNSCHEDULED_DOWN", ["DOWN"] = "UNSCHEDULED_DOWN", ["ESTOP"] = "UNSCHEDULED_DOWN",
        ["COMM_LOST"] = "UNSCHEDULED_DOWN", ["PM"] = "SCHEDULED_DOWN", ["MAINT"] = "SCHEDULED_DOWN",
        ["SETUP"] = "ENGINEERING", ["TEST"] = "ENGINEERING", ["OFF"] = "NON_SCHEDULED",
    };

    public static readonly Dictionary<string, string> DefectAlias = new(StringComparer.OrdinalIgnoreCase)
    {
        ["끊김"] = "OPEN", ["OPEN"] = "OPEN", ["브리지"] = "BRIDGE", ["BRIDGE"] = "BRIDGE",
        ["패드누락"] = "PAD_MISSING", ["PAD_MISSING"] = "PAD_MISSING", ["MISSING_PAD"] = "PAD_MISSING", ["기타"] = "OTHER", ["OTHER"] = "OTHER",
    };

    public static readonly Dictionary<string, string> DefectKo = new()
    {
        ["OPEN"] = "끊김", ["BRIDGE"] = "브리지", ["PAD_MISSING"] = "패드 누락", ["OTHER"] = "기타",
    };
}
