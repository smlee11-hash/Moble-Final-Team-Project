using WpfHmi.Core.Models;

namespace WpfHmi.Core.Store;

/// <summary>
/// W2 (11-30 화면 점검 1-2·1-4): ① 운전 조작 맨 위 "지금 할 일" 한 줄. 상태 문구 3줄이 작고 섞여 무엇을 해야 할지 모름.
/// 위에서부터 먼저 맞는 것 하나만 (연결 → 비상정지 → 복구 확인 → 알람 → 수동 → 운전 상태 → 로트).
/// 판단만 하고 명령은 보내지 않음. 버튼 허가는 그대로 각 버튼 조건이 정함.
/// </summary>
public static class NextAction
{
    /// <param name="online">WPF MQTT 연결됨.</param>
    /// <param name="r1Online">라인 컨트롤러 ●(true)/○(false)/?(null).</param>
    /// <param name="state">line/state (못 받았으면 null).</param>
    /// <param name="alarms">지금 걸린 알람·경고 (R1 line/alarm).</param>
    /// <param name="alarmsKnown">알람 목록을 끊긴 뒤 다시 받음.</param>
    /// <param name="recovery">재시작 복구 확인 대기 (line/state restartRecovery).</param>
    /// <param name="canStartLot">[착수]를 누를 수 있음.</param>
    /// <param name="startLotGate">착수를 막은 이유 한 줄 (없으면 "").</param>
    /// <param name="canRun">[운전]을 누를 수 있음.</param>
    /// <param name="runHold">R1 line/state runHold (받았을 때만 true/false, 모르면 null).</param>
    /// <param name="runHoldReason">R1 runHoldReason.</param>
    public static (string Text, Tone Tone) Of(bool online, bool? r1Online, LineStateInfo? state,
        IEnumerable<ActiveAlarm> alarms, bool alarmsKnown, bool recovery, bool canStartLot, string startLotGate, bool canRun,
        bool? runHold = null, string? runHoldReason = null)
    {
        if (!online) return ("MQTT 연결 확인 · 다시 붙으면 자동으로 이어짐", Tone.Warn);
        if (r1Online != true) return ("라인 컨트롤러(R1) 연결 확인 · R1 프로그램이 켜져 있는지", Tone.Warn);
        if (state is null) return ("라인 상태 받는 중", Tone.Neutral);
        if (state.Run == RunState.EStop) return ($"{DisplayText.SoftwareStopText} · 정지 버튼 해제·현장 확인 뒤 [복구 확인]", Tone.Alarm);
        if (recovery) return ("[복구 확인] · 재시작 전 미완료 원판을 현장에서 확인하고 치운 뒤", Tone.Warn);
        // #87 점검: R1이 운전을 보류 중이면(레시피 확인 중·장비 불일치·CAM3 비움 신호 등) "운전 가능"보다 먼저 사유
        if (runHold == true) return (DisplayText.RunHoldText(runHoldReason), Tone.Warn);

        if (alarmsKnown)
        {
            var hard = alarms.Where(a => a.Level == AlarmLevel.Alarm).ToList();
            if (hard.Any(a => !a.Acknowledged)) return ("알람 처리 · 알람 화면에서 원인 확인 후 [확인]", Tone.Alarm);
            if (hard.Count > 0) return ("알람 원인 처리 · 확인됨, 남은 조건이 풀리면 R1이 자동 해제", Tone.Warn);
        }

        if (state.Mode == ControlMode.Manual) return ("수동 모드 · 자동 운전은 ④ 수동 점검에서 자동으로 전환", Tone.Neutral);

        var lot = LineStateInfo.LotOrNull(state.Lot);
        var next = LineStateInfo.LotOrNull(state.NextLot);
        switch (state.Run)
        {
            case RunState.Running: return (lot is null ? "운전 중" : $"운전 중 · 로트 {lot}", Tone.Ok);
            case RunState.Draining: return ("비우는 중 · 라인의 원판이 끝날 때까지 대기", Tone.Neutral);
            case RunState.Paused: return (canRun ? "일시정지 중 · [운전]으로 다시 시작" : "일시정지 중", Tone.Neutral);
            case RunState.Booting: return ("라인 준비 중", Tone.Neutral);
            case RunState.Alarm: return ("라인 알람 · 알람 화면 확인", Tone.Alarm);
        }

        // 정지(IDLE)
        if (next is not null && canStartLot) return ($"[착수]로 MES 예약 로트 {next} 적용", Tone.Neutral);
        if (next is not null) return (startLotGate.Length > 0 ? startLotGate : $"착수 대기 · 예약 로트 {next}", Tone.Warn);
        if (lot is not null && canRun) return ($"운전 가능 · [운전] (로트 {lot})", Tone.Ok);
        if (lot is not null) return ($"로트 {lot} · 운전 조건 확인 (아래 R1 상태·최근 명령)", Tone.Neutral);
        return ("MES 웹에서 다음 로트 예약", Tone.Neutral);
    }
}
