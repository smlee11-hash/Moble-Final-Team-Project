using System.Text.Json.Serialization;

namespace Moble.LineContracts;

public static class LineTopics
{
    public const string Command = "line/cmd";
    public const string CommandAck = "line/cmd/ack";
    public const string CommandResultRequest = "line/cmd/result/get";
    public const string CommandResult = "line/cmd/result";
    public const string State = "line/state";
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
public sealed record CommandAck(string CmdId, AckStatus Status, string? Reason = null);

// WPF가 놓친 응답을 조회한다. Found가 false면 R1 실행 세션에 해당 명령 기록이 없다.
public sealed record CommandResultRequest(string? CmdId);
public sealed record CommandResult(string CmdId, bool Found, AckStatus? Status = null, string? Reason = null);

// WPF는 마지막 명령 응답과 별개로 이 메시지를 받아 운전 상태와 버튼을 갱신한다.
public sealed record LineStateInfo(
    RunState Run, ControlMode Mode, string Recipe, int RecipeVersion, string? Lot, double UptimeSec,
    // 예약을 취소하면 WPF가 이전 표시를 지울 수 있도록 nextLot을 null로도 보낸다.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? NextLot = null);

// 설비 키는 MQTT 토픽의 마지막 부분에서 읽고, 본문은 화면 상태와 짧은 설명을 담는다.
public sealed record EquipmentStatus(EquipmentState State, string Sub);

// connected는 통신 연결 여부이며, 장비의 동작 준비 상태는 line/equip에서 읽는다.
public sealed record LineLinkStatus(
    string Device, string Owner, string Address, bool Connected,
    int? LatencyMs = null, DateTimeOffset? LastSeen = null);

public sealed record LineEvent(
    long Id, DateTimeOffset Ts, string Type, int? Disc = null, string? To = null,
    string? Detail = null, AlarmLevel? Level = null, string? AlarmId = null, string? User = null);

// line/alarm의 본문은 활성 항목 목록이다. 명령의 alarmId와 동일한 문자열을 사용한다.
public sealed record ActiveAlarm(
    string AlarmId, string Code, AlarmLevel Level, DateTimeOffset Ts, string Title,
    string Detail, int? Disc = null, string? Fix = null);

public enum AckStatus { Ack, Done, Err }
public enum RunState { Booting, Running, Paused, Draining, Idle, Alarm, EStop }
public enum ControlMode { Auto, Manual }
public enum EquipmentState { Run, Idle, Warn, Down }
public enum AlarmLevel { Alarm, Warn }
