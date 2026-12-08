using System.Text.Json;
using System.Text.Json.Serialization;

namespace Moble.LineContracts;

public static class LineTopics
{
    public const string Command = "line/cmd";
    public const string CommandAck = "line/cmd/ack";
    public const string CommandResultRequest = "line/cmd/result/get";
    public const string CommandResult = "line/cmd/result";
    public const string State = "line/state";
    public const string Discs = "line/discs";
    public const string Pallets = "line/pallets";
    public const string Event = "line/event";
    public const string Alarms = "line/alarm";
    public const string Links = "line/link";
    public const string EquipmentPrefix = "line/equip/";
}

// WPF 또는 시험 클라이언트가 보내는 명령이다. R1은 수신한 필수 필드를 확인하고 같은 CmdId로 답한다.
public sealed record LineCommand(
    string? CmdId, DateTimeOffset? Ts, string? User, string? Cmd,
    IReadOnlyDictionary<string, string>? Args = null);

// ACK는 접수, DONE은 명령의 완료 조건 충족, ERR는 실패 또는 실행 불가를 뜻한다.
public sealed record CommandAck(string CmdId, AckStatus Status, string? Reason = null, JsonElement? Result = null);

// WPF가 놓친 응답을 조회한다. Found가 false면 R1 실행 세션에 해당 명령 기록이 없다.
public sealed record CommandResultRequest(string? CmdId);
public sealed record CommandResult(string CmdId, bool Found, AckStatus? Status = null, string? Reason = null,
    JsonElement? Result = null);

// WPF는 마지막 명령 응답과 별개로 이 메시지를 받아 운전 상태와 버튼을 갱신한다.
public sealed record LineStateInfo(
    RunState Run, ControlMode Mode, string Recipe, int RecipeVersion, string? Lot, double UptimeSec,
    // 예약을 취소하면 WPF가 이전 표시를 지울 수 있도록 nextLot을 null로도 보낸다.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? NextLot = null,
    // 필드가 없는 이전 R1 메시지는 null로 읽는다. R1의 새 메시지는 보류 여부를 항상 보낸다.
    bool? RunHold = null, string? RunHoldReason = null, MesStorageStatus? MesStorage = null,
    // R1이 비우기 뒤 정지를 확인한 상태다. 필드가 없는 이전 메시지는 false로 읽는다.
    bool DrainCompleted = false, RestartRecoveryStatus? RestartRecovery = null,
    bool? StartLotAllowed = null, string? StartLotBlockReason = null);

// 재시작 전에 완료를 확인하지 못한 작업에만 표시한다. Id는 현재 R1이 표시한 복구 요청에만 쓴다.
public sealed record RestartRecoveryStatus(string Id, int UnfinishedCount);

// R1이 로컬에 보관한 MES 기록과 신규 투입 보류를 화면에 표시한다.
public sealed record MesStorageStatus(int PendingCount, int ConflictCount, bool Delayed,
    bool CapacityWarning, bool FeedHold, string? FeedHoldReason = null);

// WPF 상태도의 원판 한 장이다. Pos는 구간 내 화면 표시 비율이고 Result는 검사·대조 전에는 생략된다.
public sealed record DiscPosition(int Disc, DiscLocation Location, double Pos, DiscResult? Result = null);
public enum DiscLocation { MainBelt, Gate, InFlight, Station, Robot, AuxBelt }
public enum DiscResult { Ok, Ng, Unknown }

// R1의 A/B 팔레트 칸과 MES가 확인한 교체용 빈 팔레트 수다. 재고 미확인 시 Spare는 생략한다.
public sealed record LinePallets(IReadOnlyList<LineDockPallet> Pallets, int? Spare = null);
public sealed record LineDockPallet(string Dock, IReadOnlyList<int?> Slots, LineDockPalletState State,
    IReadOnlyList<LinePalletSlotState>? SlotStates = null);
public enum LineDockPalletState { Loading, Full, Swapping }
public enum LinePalletSlotState { Empty, Occupied, Unknown }

// 설비 키는 MQTT 토픽의 마지막 부분에서 읽고, 본문은 화면 상태와 짧은 설명을 담는다.
public sealed record EquipmentStatus(EquipmentState State, string Sub);

// connected는 통신 연결 여부이며, 장비의 동작 준비 상태는 line/equip에서 읽는다.
public sealed record LineLinkStatus(
    string Device, string Owner, string Address, bool Connected,
    int? LatencyMs = null, DateTimeOffset? LastSeen = null, string? R1ConnectionId = null);

public sealed record LineEvent(
    long Id, DateTimeOffset Ts, string Type, int? Disc = null, string? To = null,
    string? Detail = null, AlarmLevel? Level = null, string? AlarmId = null, string? User = null, string? CycleId = null);

// line/alarm의 본문은 활성 항목 목록이다. 명령의 alarmId와 동일한 문자열을 사용한다.
public sealed record ActiveAlarm(
    string AlarmId, string Code, AlarmLevel Level, DateTimeOffset Ts, string Title,
    string Detail, int? Disc = null, string? Fix = null, bool Acknowledged = false,
    string? CycleId = null, string? Location = null, AlarmClearBlockReason[]? ClearBlockReasons = null);

public sealed record AlarmClearBlockReason(string Code, string Reason);

public enum AckStatus { Ack, Done, Err }
public enum RunState { Booting, Running, Paused, Draining, Idle, Alarm, EStop }
public enum ControlMode { Auto, Manual }
public enum EquipmentState { Run, Idle, Warn, Down }
public enum AlarmLevel { Alarm, Warn }
