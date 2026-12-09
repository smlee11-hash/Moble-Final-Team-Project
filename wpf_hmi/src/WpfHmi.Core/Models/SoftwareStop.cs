namespace WpfHmi.Core.Models;

/// <summary>
/// H-018 버튼 소프트웨어 운전 정지 — R1 #147(2cc299c) line_controller/Application/IntegratedSoftwareStop.cs 코드 그대로.
/// line/state.run:"ESTOP" + line/alarm code:"SOFTWARE_STOP"(alarmId, clearBlockReasons). 해제 승인은 Cmds.ConfirmSoftwareStop.
/// 해제 뒤 현장 조치가 남으면 R1이 SOFTWARE_STOP_RECOVERY(원판·cycleId) 또는 기존 고정부 알람을 띄운다 → 기존 [원판 뺌]·[밀대 후퇴 승인].
/// </summary>
public static class SoftwareStopCodes
{
    public const string Alarm = "SOFTWARE_STOP";
    public const string Recovery = "SOFTWARE_STOP_RECOVERY";
    public const string ButtonPressed = "STOP_BUTTON_PRESSED";
    public const string ButtonUnconfirmed = "STOP_BUTTON_UNCONFIRMED";
    public const string R2Unconfirmed = "R2_STOP_UNCONFIRMED";
    public const string R4Unconfirmed = "R4_STOP_UNCONFIRMED";
    public const string R5Unconfirmed = "R5_STOP_UNCONFIRMED";
    public const string RecordUnconfirmed = "STOP_RECORD_UNCONFIRMED";
    public const string ResetPending = "STOP_RESET_PENDING";
}

public static class SoftwareStop
{
    /// <summary>화면 상단 한 줄 (H-018-R7-1). AGV는 직접 정지 대상에서 제외 (R1 회신 R6 절).</summary>
    public const string Header = "소프트웨어 운전 정지 · 하드웨어 비상정지 아님 · AGV는 정지 대상 아님 (진행 중 AGV 작업은 기존 허가로 관리)";

    public const string ConfirmTitle = "소프트웨어 운전 정지 해제";

    public const string ConfirmMessage =
        "정지 잠금 해제를 R1에 요청합니다. 아래를 모두 확인했습니까?\n\n" +
        "□ 현장 정지 버튼을 돌려 버튼 해제했다\n□ 라인 위 원판 위치를 확인했다\n□ 손이 벨트·밀대·로봇·플로터 구역 밖에 있다\n\n" +
        "해제가 끝나도 라인은 움직이지 않습니다. 운전은 [운전]을 따로 누르세요.";

    public const string RunLockText = "[운전] 잠금 · " + DisplayText.SoftwareStopText + " — [복구 확인]으로 정지 잠금을 해제한 뒤 [운전]";

    public const string ManualLockText = "수동 구동 잠금 · " + DisplayText.SoftwareStopText + " 중 — 운전 화면 [복구 확인]으로 해제한 뒤 사용";

    public static ActiveAlarm? Find(IEnumerable<ActiveAlarm> alarms) => alarms.FirstOrDefault(a => a.Code == SoftwareStopCodes.Alarm);

    public static bool Has(ActiveAlarm a, string code) => a.ClearBlockReasons?.Any(r => r.Code == code) == true;

    /// <summary>
    /// ① 버튼 눌림 ② 정지 잠금 ③ 장치별 정지 미확인 (H-018-R7-1). 해제 확인 중(STOP_RESET_PENDING)은 따로.
    /// 장치 이름은 R1 clearBlockReasons 코드 기준(R2·R4·R5). 기록 미확인(STOP_RECORD_UNCONFIRMED)은 뒤에 붙임.
    /// </summary>
    public static string Stage(ActiveAlarm a)
    {
        var record = Has(a, SoftwareStopCodes.RecordUnconfirmed) ? " · R1 정지 잠금 기록 미확인" : "";
        if (Has(a, SoftwareStopCodes.ResetPending))
            return "해제 확인 중 — R1이 장치 잠금 해제와 정지 상태를 확인하고 있습니다" + record;
        if (Has(a, SoftwareStopCodes.ButtonPressed))
            return "① 버튼 눌림 — 현장 정지 버튼을 돌려 해제하세요" + record;
        if (Has(a, SoftwareStopCodes.ButtonUnconfirmed))
            return "① 버튼 상태 미확인 — R2가 최신 정지 버튼 상태를 보내지 않았습니다" + record;
        var devices = new List<string>();
        if (Has(a, SoftwareStopCodes.R2Unconfirmed)) devices.Add("R2 벨트·밀대·고정부");
        if (Has(a, SoftwareStopCodes.R4Unconfirmed)) devices.Add("R4 로봇");
        if (Has(a, SoftwareStopCodes.R5Unconfirmed)) devices.Add("R5 플로터");
        if (devices.Count > 0)
            return $"③ 장치별 정지 미확인 · {string.Join(" · ", devices)} — 현장에서 멈췄는지 확인" + record;
        return "② 정지 잠금 — 버튼 해제됨 · 현장 확인 뒤 [복구 확인]" + record;
    }
}
