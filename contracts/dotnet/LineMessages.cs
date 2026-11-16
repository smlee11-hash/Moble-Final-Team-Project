namespace Moble.LineContracts;

public static class LineTopics
{
    public const string Command = "line/cmd";
    public const string CommandAck = "line/cmd/ack";
    public const string CommandResultRequest = "line/cmd/result/get";
    public const string CommandResult = "line/cmd/result";
    public const string State = "line/state";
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
    RunState Run, ControlMode Mode, string Recipe, int RecipeVersion, string Lot, double UptimeSec);

public enum AckStatus { Ack, Done, Err }
public enum RunState { Booting, Running, Paused, Draining, Idle, Alarm, EStop }
public enum ControlMode { Auto, Manual }
