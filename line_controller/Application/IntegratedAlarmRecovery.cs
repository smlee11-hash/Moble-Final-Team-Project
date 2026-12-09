using System.Diagnostics;
using Moble.LineContracts;

namespace LineController;

internal sealed partial class IntegratedLine
{
    private static bool SupportsAutomaticAlarmClear(string code) =>
        code is "COMM_LOST" or "CAM1_STALE" or "R4_UNHEALTHY" or "R4_PICK_FAILED" or "R2_FEED_FAULT" or
            "LOCAL_MES_WRITE_FAILED" or "ACTIVE_RECIPE_UNCONFIRMED" or "R2_USB_UNAVAILABLE" or
            "R4_RESULT_TIMEOUT" or "R4_COMMAND_MISMATCH" or "RECHECK_STOP_UNCONFIRMED" or
            StationArrivalUnconfirmed or Cam1ResultUnconfirmed or WaferIdentityMismatch or AuxRecoveryRequired or AuxDischargeUnconfirmed or
            R5UnhealthyAlarm or AuxMarkArrivalTimeoutAlarm or ClampAlarmCode or SoftwareStopRecoveryAlarm;

    private AlarmClearBlockReason[] ReadAlarmClearBlockReasons(ActiveAlarm alarm)
    {
        var reasons = new List<AlarmClearBlockReason>();
        if (!alarm.Acknowledged && alarm.Code != ClampAlarmCode)
            reasons.Add(new("ALARM_ACK_REQUIRED", "알람을 확인하세요."));
        if (alarm.Code == "LOCAL_MES_WRITE_FAILED" && StorageFeedHoldReason is not null)
            reasons.Add(new("MES_STORAGE_BLOCKED", "R1의 MES 공정 기록 저장 상태를 확인하세요."));
        if (_pendingFeed is not null)
            reasons.Add(new("FEED_RESULT_PENDING", "R2의 원판 공급 결과를 기다리고 있습니다."));
        if (_unfinishedCycles.Count != 0 || HasActiveWafer)
            reasons.Add(new("UNFINISHED_WAFER", "미완료 원판의 위치와 제거 여부를 확인하세요."));
        // 3차 [1]: 제거를 확정했지만 DISC_REMOVED가 로컬에 아직 저장되지 않았으면 알람을 풀지 않는다.
        if (_removalAwaitingStorage.Count != 0)
            reasons.Add(new("REMOVAL_RECORD_PENDING", "원판 제거 기록의 로컬 저장을 확인한 뒤 같은 원판으로 다시 확인하세요."));
        if (_discHold is { Applied: true })
            reasons.Add(new("RECHECK_RELEASE_REQUIRED", "MES에서 해당 원판의 재검 보류를 해제하세요."));
        if (alarm.Code is StationArrivalUnconfirmed or Cam1ResultUnconfirmed or WaferIdentityMismatch && !RecoveryStationEmpty)
            reasons.Add(new("STATION_NOT_CLEAR", "CAM3의 최신 픽업 받침 비움 응답을 기다리고 있습니다."));

        // 알람 이후에 R2가 보고한 상태만 해제 판단에 사용한다.
        var supply = _r2ClearanceSample >= _alarmRaisedAt &&
            Stopwatch.GetElapsedTime(_r2ClearanceSample) < DeviceReplyLifetime ? _r2Observed : null;
        if (alarm.Code == ClampAlarmCode && ReadClampRecoveryBlock(alarm, supply) is { } clampBlock)
            reasons.Add(clampBlock);
        if (verifyActiveRecipes && _appliedLot is { } lot && ClampRecipeRecoveryRequired(alarm, lot))
            reasons.Add(new("ACTIVE_RECIPE_UNCONFIRMED", "R2에 현재 로트의 레시피와 벨트 속도가 적용됐는지 확인하세요."));
        if (_r2UsbUnavailable)
            reasons.Add(new("R2_USB_UNAVAILABLE", "R2 USB 연결이 끊겼습니다. 벨트와 밀대의 정지 상태를 확인할 수 없습니다."));
        else if (supply is null)
            reasons.Add(new("R2_STATE_UNCONFIRMED", "R2의 최신 공급기 상태를 기다리고 있습니다."));
        else
        {
            if (supply.Fault is not null)
                reasons.Add(new("R2_FEED_FAULT", "R2 공급 고장 해제 대기"));
            else if (!supply.FeederReady)
                reasons.Add(new("R2_FEEDER_NOT_READY", "R2 공급기의 출구와 밀대 대기 상태를 확인하세요."));
            // 두 장이 정지했으면 공급 건의 알람에만 후퇴 승인 버튼을 표시한다.
            if (IsInterruptedFeed(Wafer) && (_softwareStopFeedRecoveryCycle is null || alarm.CycleId == _softwareStopFeedRecoveryCycle) &&
                supply.ReturnState == "UNKNOWN" && _pendingPusherRecovery is null &&
                _pendingFeed is null && supply.ActiveCmdId is null && supply.PusherOutput == false)
                reasons.Add(new("R2_PUSHER_RETRACT_REQUIRED", "밀대 주변을 확인하세요. 현장 조치에서 승인하면 밀대가 후퇴합니다."));
        }
        if (_pendingPusherRecovery is not null)
            reasons.Add(new("R2_PUSHER_RECOVERY_PENDING", "밀대 후퇴와 복귀 상태를 확인하고 있습니다."));

        if (_mainOn || _auxOn || _mainStopRequired || _auxStopRequired ||
            supply is not null && (supply.MainPulseOutput != false || supply.AuxPulseOutput != false))
            reasons.Add(new("BELTS_STOP_UNCONFIRMED", "주·보조 벨트의 정지 상태를 확인하세요."));
        if (!Ready("r3") || _cam1ClearancePoll < _alarmRaisedAt)
            reasons.Add(new("CAM1_NOT_READY", "CAM1 검사 장비가 준비됐는지 확인하세요."));
        if (!Ready("r5") || _r5ClearancePoll < _alarmRaisedAt)
            reasons.Add(new("CAM2_NOT_READY", "CAM2 마킹 장비가 준비됐는지 확인하세요."));
        if (_dockReservation?.GrantedRequestId is not null || _dockPaused)
            reasons.Add(new("DOCK_ACCESS_ACTIVE", "AGV 도크 작업 상태를 확인하세요."));
        if (!RobotAtStandby || _robotState!.RequestedAt < _alarmRaisedAt)
            reasons.Add(new("ROBOT_NOT_AT_STANDBY", "로봇이 대기 자세인지 확인하세요."));
        if (!_plotterParked)
            reasons.Add(new("PEN_NOT_PARKED", "플로터 펜이 대기 위치인지 확인하세요."));
        if (!SupportsAutomaticAlarmClear(alarm.Code))
            reasons.Add(new("FAULT_DIAGNOSIS_REQUIRED", "알람 상세 원인과 장비 동작을 확인하세요."));

        return reasons.DistinctBy(reason => reason.Code).ToArray();
    }
}
