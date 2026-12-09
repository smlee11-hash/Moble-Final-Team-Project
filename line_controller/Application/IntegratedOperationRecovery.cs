using System.Diagnostics;
using Moble.LineContracts;

namespace LineController;

internal sealed partial class IntegratedLine
{
    private const string StationArrivalUnconfirmed = "STATION_ARRIVE_FAIL";
    private const string Cam1ResultUnconfirmed = "CAM1_RESULT_TIMEOUT";
    private const string WaferIdentityMismatch = "WAFER_IDENTITY_MISMATCH";
    private const string AuxRecoveryRequired = "AUX_RECOVERY_REQUIRED";
    private const string AuxDischargeUnconfirmed = "AUX_DISCHARGE_UNCONFIRMED";
    private bool _r5RecoveryParked;

    private bool RecoveryPenParked =>
        _r5RecoveryParked && Ready("r5") && _r5ClearancePoll >= _alarmRaisedAt;
    private bool RecoveryStationEmpty => !_stationOccupied && _stationEmptyAt >= _alarmRaisedAt &&
        _stationEmptyAt != 0 && Stopwatch.GetElapsedTime(_stationEmptyAt) < DeviceReplyLifetime;

    private bool CheckCameraProgress(SingleWaferCycle wafer, long receivedAt, CancellationToken token)
    {
        if (wafer.Completed || _state is not (RunState.Running or RunState.Draining))
            return false;
        // CAM1의 검사 원판과 CAM3의 실제 픽업 원판이 다르면 어느 쪽 검사 결과로도 이송하지 않는다.
        if (wafer.HasConflictingDiscNumbers)
        {
            Alarm($"원판 번호가 일치하지 않습니다. CAM1 검사 {wafer.Inspection?.DiscNo:00}번, CAM3 픽업 받침 {wafer.Arrival?.DiscNo:00}번을 보고했습니다. 받침의 원판을 확인하세요.",
                token, WaferIdentityMismatch, affectedWafer: wafer);
            return true;
        }
        if (wafer.Inspection is null && wafer.ExitConfirmedAt != 0 &&
            Stopwatch.GetElapsedTime(wafer.ExitConfirmedAt, receivedAt) >= WaferProgressTimeout)
        {
            Alarm("공급 출구 IR 통과를 확인한 뒤 45초 안에 CAM1 검사 결과가 오지 않았습니다.", token,
                Cam1ResultUnconfirmed, affectedWafer: wafer);
            return true;
        }
        if (wafer.Arrival is null && wafer.InspectionReceivedAt != 0 &&
            Stopwatch.GetElapsedTime(wafer.InspectionReceivedAt, receivedAt) >= WaferProgressTimeout)
        {
            Alarm("CAM1 검사 결과를 받은 뒤 45초 안에 CAM3의 받침 도착을 확인하지 못했습니다.", token,
                StationArrivalUnconfirmed, affectedWafer: wafer);
            return true;
        }
        return false;
    }

    private string? CheckRecoveryRemoval(SingleWaferCycle wafer, bool hasCycleId, R2Reply supply)
    {
        if (_activeAlarm?.Code is StationArrivalUnconfirmed or Cam1ResultUnconfirmed or WaferIdentityMismatch &&
            (!hasCycleId || !RecoveryStationEmpty))
            return "제거한 처리 건 번호와 알람 이후 CAM3에서 확인한 받침 비움이 필요합니다.";

        // R1-42: NG 원판은 로봇 복구 여부와 상관없이 보조 벨트 시작 IR이 원판을 보면 제거로 처리하지 않는다.
        if (wafer.Pickup is null && wafer.Reject is { MarkArrivalId: null } && supply.AuxLoadOccupied == true)
            return "보조 벨트 투입부의 시작 IR에서 원판이 감지됩니다. 제거한 뒤 다시 확인하세요.";
        if (_robotRecovery is not { } recovery || recovery.Wafer != wafer)
            return null;
        if (!hasCycleId || !RecoveryRobotParked || !RecoveryStationEmpty || recovery.Status == "RUNNING")
            return "원판 처리 건, 로봇 대기 및 빈 그리퍼와 CAM3 받침 비움을 확인하세요.";
        if (wafer.Pickup is { } pick)
        {
            if (!FreshRecoverySlot(recovery, SlotObservation.Empty))
                return $"CAM3에서 목표 칸 {pick.Slot}의 비움을 확인하세요.";
            wafer.ReportPickupFailed(pick.CmdId);
            wafer.ReportLoadingVerification(pick.CmdId, pick.Slot, SlotObservation.Empty, SlotAngle.Unknown);
        }
        else if (supply.AuxLoadOccupied != false)
            return "R2 시작 IR에서 보조 벨트 투입부를 비운 상태인지 확인하세요.";
        return null;
    }

    private bool CanCloseAuxRemoval(SingleWaferCycle wafer) =>
        wafer.Reject is not null && _activeAlarm is not null &&
        (_robotRecovery?.Wafer == wafer || wafer.Reject.RobotHandoffComplete &&
            SupportsAutomaticAlarmClear(_activeAlarm.Code));

    private void FinishOperatorRemoval(SingleWaferCycle wafer)
    {
        if (_pickupClearance?.CycleId == wafer.CycleId)
            _pickupClearance = null;
        if (_robotRecovery?.Wafer == wafer)
        {
            SetRobotCommand(null);
            _robotRecovery = null;
        }
        if (_ngExitWatch?.Wafer == wafer)
            _ngExitWatch = null;
        if (_auxMarkArrivalWait?.CycleId == wafer.CycleId)
            _auxMarkArrivalWait = null;
        if (wafer == _auxiliaryWafer)
            _auxiliaryWafer = null;
        if (wafer == _palletWafer)
            _palletWafer = null;
        if (wafer == Wafer)
            _activeRecorded = wafer.CycleId;
        if (_recheckAtAuxEntry == wafer)
            _recheckAtAuxEntry = null;
    }

    private string? ConfirmAuxDischarge(LineCommand command, CancellationToken token)
    {
        if (_state != RunState.Alarm || _activeAlarm is not { Code: AuxDischargeUnconfirmed } alarm ||
            Argument(command, "alarmId") != alarm.AlarmId || Argument(command, "cycleId") is not { } id ||
            id != alarm.CycleId || ActiveWafers.SingleOrDefault(wafer => wafer.CycleId == id) is not { } candidate ||
            candidate.Reject is not { IsDischarging: true } || HasOtherAuxiliaryWafer(candidate))
            return "수거함에서 확인한 원판과 수거 미확인 알람의 처리 건을 대조하세요.";
        if (BeltStopHoldReason(!_mainStopRequired, !_auxStopRequired) is { } reason)
            return reason;
        if (!RobotAtStandby || !RecoveryPenParked)
            return "R4 대기 자세와 R5 펜의 대기 위치를 다시 확인하세요.";
        if (ObserveR2(token, TimeSpan.FromMilliseconds(500)) is not
            { MainPulseOutput: false, AuxPulseOutput: false, PusherOutput: false, ActiveCmdId: null,
                AuxLoadOccupied: false, NgExitBlocked: not true })
            return "R2의 주·보조 벨트와 밀대 정지, 보조 벨트 입구와 수거 IR 비움을 확인하세요.";

        // 쓰기 장애로 보관 중인 최초 확인도 동일한 본문으로 저장한다. 다시 누를 때 확인 이력을 새로 만들지 않는다.
        if (_localMesWriteError is null && !candidate.OperatorDischargeRecorded)
        {
            RecordMes("AUX_DISCHARGE_CONFIRMED", candidate, new { basis = "OPERATOR", user = command.User, alarmId = alarm.AlarmId });
            candidate.OperatorDischargeRecorded = true;
        }
        if (_localMesWriteError is not null)
            return "R1에 작업자 수거 확인을 저장하지 못했습니다. 저장 상태를 확인하세요.";
        candidate.TryCloseAuxRecovery(handoffKnown: true);
        FinishOperatorRemoval(candidate);
        RecordOperatorRemoval(candidate.CycleId, command, ObservedDisc(candidate), collection: true);
        CompleteMesDiscCommands(candidate);
        return null;
    }
}
