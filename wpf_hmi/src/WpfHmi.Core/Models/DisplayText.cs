namespace WpfHmi.Core.Models;

/// <summary>열거형 → 화면 한국어 문구·색 구분. 문구는 한 곳에서만 정한다.</summary>
public static class DisplayText
{
    public static string Of(RunState s) => s switch
    {
        RunState.Booting => "시작 준비",
        RunState.Running => "운전 중",
        RunState.Paused => "일시정지",
        RunState.Draining => "비우기 중",
        RunState.Idle => "정지 가능",
        RunState.Alarm => "■ 알람",
        RunState.EStop => "■ 비상정지",
        _ => s.ToString(),
    };

    /// <summary>위쪽 띠 운전 상태. 내가 보낸 일시정지가 진행 중인 DRAINING은 일시정지로 (R1 11-17 ②).</summary>
    public const string PausingText = "일시정지 중 · 현재 원판 처리 후 정지";

    public static string RunText(RunState s, bool pauseInProgress) =>
        s == RunState.Draining && pauseInProgress ? PausingText : Of(s);

    public static Tone ToneOf(RunState s) => s switch
    {
        RunState.Running => Tone.Ok,
        RunState.Alarm or RunState.EStop => Tone.Alarm,
        _ => Tone.Neutral,
    };

    public static string Of(ControlMode m) => m switch
    {
        ControlMode.Auto => "자동",
        ControlMode.Manual => "수동",
        _ => m.ToString(),
    };

    public static string CommandLabel(string cmd) => cmd switch
    {
        Cmds.Run => "운전",
        Cmds.Pause => "일시정지",
        Cmds.Drain => "비우기",
        Cmds.AlarmAck => "알람 확인",
        Cmds.DiscRemoved => "원판 뺌",
        Cmds.MagRefilled => "매거진 보충",
        Cmds.BinEmptied => "수거함 비움",
        Cmds.PalletReturned => "빈 팔레트 반납",
        Cmds.SetMode => "모드 변경",
        Cmds.Manual => "수동 조작",
        Cmds.RecipeSelect => "레시피 선택",
        _ => cmd,
    };

    public static string Of(AlarmLevel l) => l switch
    {
        AlarmLevel.Alarm => "■ 알람",
        AlarmLevel.Warn => "▲ 경고",
        _ => l.ToString(),
    };
}
