using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Moble.LineContracts;

namespace LineController;

internal sealed partial class IntegratedLine
{
    private ControlMode _mode = ControlMode.Auto;
    private bool _binEmptyReported;
    private string? _manualFeedCycle;
    private long _alarmRaisedAt;
    private const string ManualBeltSpeedState = "manual-belt-speed";
    private bool _manualBeltSpeedNeedsRestore;

    private void ExecuteOperatorService(LineCommand command, CancellationToken token)
    {
        if (command.Cmd == "MANUAL" && Argument(command, "device") == "cam1" && Argument(command, "action") == "snapTest")
        {
            StartSnapTest(command.CmdId!, token);
            return;
        }
        string? reason = command.Cmd switch
        {
            "ALARM_ACK" => AcknowledgeOperatorAlarm(command, token),
            "MAG_REFILLED" or "BIN_EMPTIED" => ReportOperatorWork(command, token),
            "DISC_REMOVED" => ReportOperatorRemoval(command, token),
            "CONFIRM_AUX_CLAMP_OPEN" => ConfirmAuxClampOpen(command, token),
            "CONFIRM_AUX_DISCHARGE" => ConfirmAuxDischarge(command, token),
            "CONFIRM_RESTART_RECOVERY" => ConfirmRestartRecovery(command, token),
            "SET_MODE" => ChangeControlMode(command, token),
            "MANUAL" => ExecuteManualAction(command, token),
            _ => "지원하지 않는 작업자 명령입니다.",
        };
        if (_pendingPusherRecovery?.Command.CmdId == command.CmdId || _clampMotion?.OperatorCmdId == command.CmdId ||
            _manualDeviceCommand?.OperatorId == command.CmdId || _dockReservation?.ManualOperatorId == command.CmdId)
            return; // 장비의 동작과 확인을 기다리는 동안 원래 WPF 명령은 ACK 상태를 유지한다.
        if (_replies.GetValueOrDefault(command.CmdId!)?.Status == AckStatus.Ack)
            Reply(command.CmdId!, reason is null ? AckStatus.Done : AckStatus.Err, reason);
    }

    private static string? Argument(LineCommand command, string name) => command.Args?.GetValueOrDefault(name);

    private string? AcknowledgeOperatorAlarm(LineCommand command, CancellationToken token)
    {
        if (_activeAlarm is not { } alarm || Argument(command, "alarmId") != alarm.AlarmId)
            return "현재 활성 알람의 번호를 확인하세요.";
        if (!alarm.Acknowledged)
        {
            EmitEvent("OPERATOR", alarm.Disc, "알람 확인", level: alarm.Level, alarmId: alarm.AlarmId,
                user: command.User, cycleId: alarm.CycleId);
            _activeAlarm = alarm with { Acknowledged = true };
            // 자동 해제 대상이면 확인 표시와 갱신된 해제 조건을 같은 메시지로 보낸다.
            if (_state == RunState.Alarm)
                TryClearOperatorAlarm(token);
            else
                Send(LineTopics.Alarms, ActiveAlarms, retain: true);
        }
        // DONE은 확인 기록의 완료다. 원인과 장비 상태는 별도의 조회로 확인한다.
        return null;
    }

    private void TryClearOperatorAlarm(CancellationToken token)
    {
        if (token.IsCancellationRequested || _state != RunState.Alarm || _activeAlarm is not { } alarm)
            return;

        var reasons = ReadAlarmClearBlockReasons(alarm);
        if (reasons.Length != 0)
        {
            if (alarm.ClearBlockReasons?.SequenceEqual(reasons) != true)
            {
                // 같은 알람의 해제 조건이 달라질 때만 유지 발행을 갱신한다.
                _activeAlarm = alarm with { ClearBlockReasons = reasons };
                Send(LineTopics.Alarms, ActiveAlarms, retain: true);
            }
            return;
        }

        _activeAlarm = null;
        _softwareStopFeedRecoveryCycle = null;
        _resumeAfterRecheck = false;
        Send(LineTopics.Alarms, ActiveAlarms, retain: true);
        EmitEvent("ALARM_CLEARED", alarm.Disc, "장비 상태와 미완료 원판을 확인해 알람을 해제했습니다.",
            alarmId: alarm.AlarmId, cycleId: alarm.CycleId);
        SetState(RunState.Idle);
    }

    private string? ReportOperatorWork(LineCommand command, CancellationToken token)
    {
        if (_state == RunState.EStop)
            return "비상정지 상태를 현장에서 확인한 뒤 조치 결과를 입력하세요.";
        if (command.Cmd == "MAG_REFILLED")
        {
            EmitEvent("OPERATOR", detail: "매거진 보충 확인", user: command.User);
            PollR2Equipment(token);
        }
        else
        {
            string eventId = $"BIN_EMPTIED-{command.CmdId}";
            // R1을 다시 켜도 MES 저장을 기다리는 같은 작업자 보고를 새로 만들지 않는다.
            if (pendingMes.Contains(eventId) || _mesWriteRecovery.Any(entry => entry.EventId == eventId))
                return null;

            // WPF가 버튼을 눌렀을 때의 시각을 담아, 지연 뒤에도 R6가 그 뒤에 수거된 원판을 구분할 수 있게 한다.
            StoreMesEvent(eventId, JsonSerializer.SerializeToElement(new
            {
                @event = "BIN_EMPTIED", eventId, ts = command.Ts!.Value.ToUniversalTime(), user = command.User,
            }, LineMessageJson.Options));
            _binEmptyReported = true;
            _binConfirmed = false;
            EmitEvent("OPERATOR", detail: "NG 수거함 비움 확인", user: command.User);
        }
        return null;
    }

    private SingleWaferCycle[] ActiveOperatorWafers() =>
        ActiveWafers.ToArray();

    private static int? ObservedDisc(SingleWaferCycle wafer) => wafer.Arrival?.DiscNo ?? wafer.Inspection?.DiscNo;

    private string? OperatorWaferLocation(SingleWaferCycle? wafer) => wafer switch
    {
        { Reject: not null } => "보조 벨트 경로",
        { Pickup: not null } => "로봇 이송 경로",
        { Arrival: not null } => "픽업 받침",
        { } => "투입·검사 구역 · 실제 위치 확인 필요",
        _ when _manualFeedCycle is not null => "주 벨트 · 시험 원판 위치 확인 필요",
        _ => null,
    };

    private string? ReportOperatorRemoval(LineCommand command, CancellationToken token, bool retractAttempted = false)
    {
        if (_pendingPusherRecovery is not null)
            return "이미 밀대 복귀를 확인하고 있습니다.";
        // R7-25: WPF가 승인한 알람 번호를 보냈으면 지금 알람과 같아야 한다. 바뀌었으면 새 알람에서 다시 승인받는다.
        if (Argument(command, "alarmId") is { } approvedAlarm && approvedAlarm != _activeAlarm?.AlarmId)
            return "알람이 바뀌었습니다. 새 알람에서 원판 위치를 다시 확인하세요.";
        // R1-40: 이미 확정했고 제거 기록 스풀만 기다리는 건은 저장이 회복된 뒤 같은 처리 건으로 마무리한다.
        // 확정 전 건은 보관하지 않는다. 재시도는 아래 처음 제거와 같은 조건을 최신 관측으로 다시 검사한다.
        if (Argument(command, "cycleId") is { } heldCycle && _removalAwaitingStorage.TryGetValue(heldCycle, out var held))
            return FinishConfirmedRemoval(held, command);
        // 버튼 응답에는 이 요청을 막는 첫 조건만 보낸다. 알람 화면은 해제에 남은 조건을 별도로 모두 받는다.
        if (_state is not (RunState.Idle or RunState.Paused or RunState.Alarm))
            return "라인을 정지한 뒤 원판 제거를 확인하세요.";
        if (BeltStopHoldReason(!_mainStopRequired, !_auxStopRequired) is { } beltReason)
            return beltReason;
        if (_dockReservation?.GrantedRequestId is not null)
            return "AGV 도크 작업이 끝났는지 확인하세요.";
        if (!RobotAtStandby && !(_robotRecovery is not null && RecoveryRobotParked))
            return "R4 로봇의 대기 자세를 확인하세요.";
        string? cycleId = Argument(command, "cycleId");
        bool operatorPen = _activeAlarm is { Code: ClampAlarmCode } alarm && _approvedClampAlarmId == alarm.AlarmId &&
            ClampAt(LatestClampState, "OPEN") && HasClampPenApproval(alarm, cycleId, LatestClampState);
        if (!operatorPen && !Ready("r5"))
            return "R5 마킹 장비가 준비됐는지 확인하세요.";
        if (!operatorPen && !_plotterParked)
            return "R5 펜의 대기 위치를 확인하세요.";

        var r2State = ObserveR2(token, TimeSpan.FromMilliseconds(500));
        if (BeltStopHoldReason(r2State.MainPulseOutput == false, r2State.AuxPulseOutput == false) is { } outputReason)
            return outputReason;
        if (r2State.PusherOutput != false || r2State.ActiveCmdId is not null)
            return "R2 밀대 동작이 끝났는지 확인하세요.";

        string? discText = Argument(command, "disc");
        if (discText is not null && !int.TryParse(discText, out _))
            return "원판 번호 형식을 확인하세요.";
        int? disc = int.TryParse(discText, out int number) ? number : null;
        if (cycleId is not null && cycleId == _manualFeedCycle && disc is null)
        {
            RecordOperatorRemoval(cycleId, command, disc: null);
            _manualFeedCycle = null;
            return null;
        }

        var candidates = ActiveOperatorWafers();
        // 이 명령은 현재 실행 중 추적하는 원판만 대상으로 한다. 재시작 전 기록은 별도 복구 확인을 사용한다.
        var matches = candidates.Where(w => cycleId is not null ? w.CycleId == cycleId : disc is int && ObservedDisc(w) == disc).ToArray();
        if (matches.Length != 1 || (disc is int && ObservedDisc(matches[0]) != disc) ||
            (cycleId is null && _unfinishedCycles.Count != candidates.Length))
            return "제거한 원판에 해당하는 현재 처리 건을 한 건으로 확인할 수 없습니다.";

        var wafer = matches[0];
        if (wafer.CycleId == _softwareStopFeedRecoveryCycle && _activeAlarm?.CycleId != wafer.CycleId)
            return "마킹 위치 원판을 먼저 정리한 뒤 공급 중단 원판을 확인하세요.";
        if (wafer.OperatorDischargeRecorded)
            return "해당 원판은 수거함에서 확인한 건입니다. 수거 확인 처리를 마무리하세요.";
        if (_robotRecovery is { } unresolved && unresolved.Wafer != wafer && !RobotAtStandby)
            return "진행 중이던 로봇 이송 건부터 확인하세요.";
        if (CheckRecoveryRemoval(wafer, cycleId == wafer.CycleId, r2State) is { } recoveryReason)
            return recoveryReason;
        if (_localMesWriteError is not null && !(_activeAlarm is { Code: ClampAlarmCode } && wafer.Reject is not null))
            return RemovalStorageReason;
        if (_activeAlarm is { Code: ClampAlarmCode } clampAlarm &&
            wafer.Reject is { MarkArrivalId: not null, RobotHandoffComplete: true })
            return RemoveWaferFromClamp(wafer, clampAlarm, r2State, command);
        bool recheckEntry = wafer == _recheckAtAuxEntry && wafer.Reject is { AtAuxEntry: true, RobotHandoffComplete: true };
        bool auxRemoval = CanCloseAuxRemoval(wafer);
        if (auxRemoval && (cycleId != wafer.CycleId || !RecoveryPenParked))
            return "제거한 원판의 처리 건과 알람 이후 확인한 R5 펜 대기 상태가 필요합니다.";
        if (recheckEntry && _r2Observed?.AuxLoadOccupied != false)
            return "보조 벨트 투입부의 시작 IR에서 원판 제거를 확인하세요.";
        if (!recheckEntry && !auxRemoval && wafer.Arrival is not null && (_stationEmptyAt < Math.Max(_clearanceBoundary, _alarmRaisedAt) ||
            Stopwatch.GetElapsedTime(_stationEmptyAt) >= DeviceReplyLifetime))
            return "CAM3에서 픽업 받침이 비었는지 다시 확인하세요.";
        if (IsInterruptedFeed(wafer) && _activeAlarm is not null)
        {
            if (_pendingFeed is not null)
                return "중단된 공급 결과를 먼저 확인하세요.";
            if (r2State.ReturnState == "UNKNOWN")
            {
                if (retractAttempted)
                    return "밀대 복귀 결과를 확인할 수 없습니다. 현장을 확인한 뒤 다시 조치해 주세요.";
                // R1-17: 후퇴를 수반하는 승인은 지금 알람 번호와 처리 건이 모두 있어야 한다.
                if (cycleId != wafer.CycleId || Argument(command, "allowPusherRetract") != "true" ||
                    Argument(command, "alarmId") is not { } retractAlarm || retractAlarm != _activeAlarm?.AlarmId)
                    return "밀대 복귀가 미확인입니다. 해당 원판과 밀대 주변을 확인한 뒤 후퇴를 승인하세요.";
                if (r2State.ExitBlocked != false)
                    return "R2 출구를 비운 뒤 밀대 복귀를 요청하세요.";
                StartPusherRecovery(command, token);
                return null;
            }
            if (ConfirmFeedFaultCleared(r2State, token) is { } feedRecoveryReason)
                return feedRecoveryReason;
        }

        // R1-40: 여기서는 제거 가능 여부만 확인한다. 상태 변경(Removed)은 두 로컬 저장이 확정된 뒤에 한다.
        Func<bool> confirm;
        if (wafer.Pickup is { } pick)
        {
            if (_robotState?.GripperEmpty != true)
                return "R4 그리퍼가 비었는지 확인하세요.";
            if (!wafer.CanConfirmRemovalAfterPickupFailure(pick.CmdId))
                return wafer.FailedPickupSlotObservation switch
                {
                    null => "R4의 이송 실패가 복구 대상으로 기록됐는지 확인하세요.",
                    SlotObservation.Occupied => $"CAM3에서 목표 칸 {pick.Slot}에 원판을 감지했습니다. 해당 칸을 확인하세요.",
                    _ => $"CAM3에서 목표 칸 {pick.Slot}의 비움을 다시 확인하세요.",
                };
            confirm = () => wafer.TryConfirmRemovalAfterPickupFailure(pick.CmdId, true, true, true);
        }
        else
        {
            bool handoffKnown = _robotRecovery?.Wafer != wafer;
            if (!(recheckEntry ? wafer.CanConfirmRemovalAtAuxEntry :
                auxRemoval ? wafer.CanCloseAuxRecovery(handoffKnown) : wafer.CanConfirmRemovalBeforeTransfer))
                return "현재 원판의 이송 단계에서는 [원판 뺌]으로 처리할 수 없습니다.";
            confirm = recheckEntry ? wafer.TryConfirmRemovalAtAuxEntry :
                auxRemoval ? () => wafer.TryCloseAuxRecovery(handoffKnown) : wafer.TryConfirmRemovalBeforeTransfer;
        }

        return CommitOperatorRemoval(wafer, confirm, command);
    }

    private const string RemovalStorageReason =
        "원판 제거 기록을 R1 로컬 파일에 저장하지 못했습니다. 저장 공간·쓰기 권한을 확인한 뒤 같은 원판으로 다시 확인하세요.";
    private const string RemovalListReason =
        "미완료 원판 목록을 R1 로컬 파일에 저장하지 못했습니다. 저장 공간·쓰기 권한을 확인한 뒤 같은 원판으로 다시 확인하세요.";
    // 확정됐고 DISC_REMOVED 스풀 확정만 기다리는 제거 건.
    private readonly Dictionary<string, SingleWaferCycle> _removalAwaitingStorage = new(StringComparer.Ordinal);

    // R1-43: 장비·센서 검사를 통과한 제거만 미완료 목록 해제와 함께 저장한다.
    // 첫 저장이 실패하면 상태를 유지하고, 스풀 저장이 실패하면 재시작 후에도 원래 본문을 복원한다.
    private string? CommitOperatorRemoval(SingleWaferCycle wafer, Func<bool> confirm, LineCommand command)
    {
        if (_pendingOperatorRemoval is not null)
            return RemovalStorageReason;
        var removal = CreateWaferMesRecord("DISC_REMOVED", wafer, new { user = command.User, alarmId = _activeAlarm?.AlarmId,
            detail = "작업자 원판 제거 확인" });
        bool listed = _unfinishedCycles.TryGetValue(wafer.CycleId, out string? lotNo);
        if (!TrySaveUnfinishedRemoval(wafer.CycleId, removal))
        {
            log.Write("operator-removal-storage-pending", new { wafer.CycleId, command.CmdId, store = "line-clearance" });
            return RemovalListReason;
        }
        if (!confirm())
        {
            // 방금 검사한 조건이라 실패하지 않아야 한다. 실패하면 목록을 되돌려 기록을 잃지 않게 한다.
            if (listed)
                _unfinishedCycles[wafer.CycleId] = lotNo;
            SaveLineClearance(false, pendingRemoval: null);
            return "현재 원판의 이송 단계에서는 [원판 뺌]으로 처리할 수 없습니다.";
        }
        _removalAwaitingStorage[wafer.CycleId] = wafer;
        SaveOperatorRemovalEvent(publishImmediately: true);
        return FinishConfirmedRemoval(wafer, command);
    }

    private string? FinishConfirmedRemoval(SingleWaferCycle wafer, LineCommand command)
    {
        if (_localMesWriteError is not null)
        {
            log.Write("operator-removal-storage-pending", new { wafer.CycleId, command.CmdId, store = "spool" });
            return RemovalStorageReason;
        }
        _removalAwaitingStorage.Remove(wafer.CycleId);
        RecordWaferCompletion(wafer);
        FinishOperatorRemoval(wafer);
        if (_discHold is { Applied: false } hold && hold.CycleId == wafer.CycleId)
            _discHold = null;
        EmitEvent("DISC_REMOVED", ObservedDisc(wafer), "작업자 원판 제거 확인", user: command.User, cycleId: wafer.CycleId);
        return null;
    }

    private bool TrySaveUnfinishedRemoval(string cycleId, JsonElement? removal = null)
    {
        bool removed = _unfinishedCycles.Remove(cycleId, out string? lotNo);
        if (!removed && removal is null)
            return true;
        try
        {
            SaveLineClearance(false, removal ?? _pendingOperatorRemoval);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (removed)
                _unfinishedCycles[cycleId] = lotNo;   // 파일에 남은 목록과 메모리를 맞춘다.
            log.Write("line-clearance-save-failed", new { cycleId, error = error.Message });
            return false;
        }
    }

    private void RecordOperatorRemoval(string cycleId, LineCommand command, int? disc, bool collection = false)
    {
        EmitEvent(collection ? "AUX_DISCHARGE_CONFIRMED" : "DISC_REMOVED", disc,
            collection ? "작업자 NG 수거 확인" : "작업자 원판 제거 확인", user: command.User, cycleId: cycleId);
        if (_unfinishedCycles.Remove(cycleId))
            SaveLineClearance(false);
    }

    private string? StoppedDeviceHoldReason(CancellationToken token, bool refreshR2 = true)
    {
        if (ManualMotionHoldReason() is { } manualReason)
            return manualReason;
        // R1-36: 막는 조건 하나만 장비 이름과 함께 돌려준다.
        if (_mainOn || _mainStopRequired)
            return "주 벨트를 정지하세요.";
        if (_auxOn || _auxStopRequired)
            return "보조 벨트를 정지하세요.";
        if (!Ready("r3"))
            return "CAM1 응답 없음 · 검사 장비의 준비 응답을 확인하세요.";
        if (!Ready("r5"))
            return "R5 응답 없음 · CAM2·플로터의 준비 응답을 확인하세요.";
        if (!_plotterParked)
            return "R5 펜이 대기 위치로 확인되지 않았습니다.";
        if (!CanRequestRobotPickup)
            return RobotNotReadyReason();
        var supply = refreshR2 ? ObserveR2(token) : _r2Observed;
        if (supply is null)
            return "R2 응답 없음 · USB 연결과 전원을 확인하세요.";
        if (!supply.FeederReady)
            return supply.Fault is not null ? "R2 공급기 오류를 해제하세요." : "R2 공급기가 대기 상태가 아닙니다.";
        if (supply.MainPulseOutput != false)
            return "R2 주 벨트의 정지 출력을 확인하지 못했습니다.";
        if (supply.AuxPulseOutput != false)
            return "R2 보조 벨트의 정지 출력을 확인하지 못했습니다.";
        return null;
    }

    private string? ChangeControlMode(LineCommand command, CancellationToken token)
    {
        ControlMode? requested = Argument(command, "mode") switch
        {
            "AUTO" => ControlMode.Auto, "MANUAL" => ControlMode.Manual, _ => null,
        };
        if (requested is null)
            return "모드는 AUTO 또는 MANUAL로 요청하세요.";
        if (requested == _mode)
            return null;
        if (_state is not (RunState.Idle or RunState.Paused) || _pendingSnap is not null ||
            _manualDeviceCommand is not null || _clampMotion is not null || _dockReservation?.ManualOperatorId is not null ||
            _lotStartClearance is not null || _lotStart is not null || _lotRollback is { Failure: null } ||
            ActiveRecipeApplying || _discHold is not null ||
            HasActiveWafer || _unfinishedCycles.Count != 0 || _activeRobotCommand is not null)
            return "진행 중인 작업과 시험 원판을 정리한 뒤 모드를 변경하세요.";
        if (StoppedDeviceHoldReason(token) is { } reason)
            return reason;
        if (requested == ControlMode.Auto && UseAuxClamp && (_clampMustRecover || !ClampAt(LatestClampState, "OPEN")))
            return "보조 벨트 고정부를 연 뒤 자동 모드로 전환하세요.";
        if (requested == ControlMode.Auto && RestoreActiveBeltSpeed(token) is { } restoreReason)
            return restoreReason;

        _mode = requested.Value;
        PublishState();
        EmitEvent("OPERATOR", detail: _mode == ControlMode.Manual ? "수동 모드 전환" : "자동 모드 전환", user: command.User);
        return null;
    }

    private string? ExecuteManualAction(LineCommand command, CancellationToken token)
    {
        if (_mode != ControlMode.Manual || _state is not (RunState.Idle or RunState.Paused))
            return "라인이 정지한 상태에서 수동 모드로 전환하세요.";
        var action = (Argument(command, "device") ?? "", Argument(command, "action") ?? "");
        bool stopBelt = action is ("mainbelt", "stop") or ("auxbelt", "stop");
        if (!stopBelt && (_pendingSnap is not null || _manualDeviceCommand is not null || _clampMotion is not null ||
            _dockReservation?.ManualOperatorId is not null))
            return "진행 중인 수동 점검이 끝난 뒤 장비를 움직이세요.";
        if (!stopBelt && ManualMotionHoldReason() is { } motionReason)
            return motionReason;
        if (action == ("mainbelt", "speed"))
        {
            if (SetManualBeltSpeed(command, token) is { } speedError)
                return speedError;
        }
        else if (action == ("mainbelt", "stop"))
            Belt("MAIN", false, command.CmdId!, token);
        else if (action == ("auxbelt", "stop"))
            Belt("AUX", false, command.CmdId!, token);
        else if (action == ("mainbelt", "run"))
        {
            if (_mainOn)
                return ObserveR2(token).MainPulseOutput == true ? null : "R2의 주 벨트 운전 출력을 확인할 수 없습니다.";
            if (StoppedDeviceHoldReason(token) is { } reason)
                return reason;
            Belt("MAIN", true, command.CmdId!, token);
        }
        else if (action == ("feeder", "feed"))
        {
            ObserveStorageVolume();
            UpdateMesStorageFlags(DateTimeOffset.UtcNow);
            if (StorageFeedHoldReason is { } storageReason)
                return storageReason;
            if (_manualFeedCycle is not null)
                return "먼저 이전 시험 원판을 찾아 제거하고 보고하세요.";
            if (!_mainOn || _auxOn || !RobotAtStandby ||
                ObserveR2(token) is not { MainPulseOutput: true, AuxPulseOutput: false, FeederReady: true })
                return "주 벨트를 켜고 공급기 대기와 보조 벨트 정지를 확인하세요.";
            _manualFeedCycle = NewId();
            BeforeWaferMotion(_manualFeedCycle);
            EmitEvent("OPERATOR", detail: "수동 공급 시험 원판 · 주 벨트 확인 필요", user: command.User, cycleId: _manualFeedCycle);
            var reply = R2Command(command.CmdId!, "FEED", token);
            if (reply is not { ExitPassed: true, PusherOutput: false, ReturnState: "CONFIRMED" or "ESTIMATED" })
                throw new InvalidDataException("시험 원판의 출구 통과와 공급기 복귀를 확인하지 못했습니다.");
        }
        else
            return ExecuteAdditionalManualAction(command, action, token);

        EmitEvent("OPERATOR", detail: $"수동 점검 완료 · {action.Item1}/{action.Item2}", user: command.User, cycleId: _manualFeedCycle);
        return null;
    }

    public void LoadManualBeltSpeedState() =>
        _manualBeltSpeedNeedsRestore = pendingMes.ReadLineState(ManualBeltSpeedState) is not null;

    private string? SetManualBeltSpeed(LineCommand command, CancellationToken token)
    {
        // WPF의 수동 점검 요청은 속도를 문자열로 보낸다. R1도 범위와 정수 입력을 확인한다.
        if (!int.TryParse(Argument(command, "value")?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int speed) ||
            !IsSupportedMainBeltSpeed(speed))
            return MainBeltSpeedInputReason;
        if (_mainOn || _mainStopRequired || ObserveR2(token) is not { MainPulseOutput: false, FeederReady: true })
            return "수동 속도를 변경하려면 주 벨트를 정지하고 공급 동작을 끝내세요.";

        // R2가 속도를 적용한 뒤 응답이 유실되거나 R1이 종료될 수 있어, 전송 전에 복원 필요 상태를 기록한다.
        bool restoreAlreadyPending = _manualBeltSpeedNeedsRestore;
        if (!restoreAlreadyPending)
        {
            pendingMes.SaveLineState(ManualBeltSpeedState, JsonSerializer.SerializeToElement(true));
            _manualBeltSpeedNeedsRestore = true;
        }
        string id = command.CmdId!;
        log.Write("r2-request", new { id, command = "MAIN_SET_SPEED", beltSpeed = speed });
        R2Reply reply;
        try
        {
            reply = r2.SetMainBeltSpeed(id, speed, token);
        }
        catch (R2CommandRejectedException error) when (error.Reason == "UNSUPPORTED_COMMAND")
        {
            // R2가 이 명령을 실행하지 않았다고 답했다. 이전 수동 변경의 복원 기록은 보존한다.
            log.Write("r2-manual-speed-rejected", new { id, error.Reason });
            if (!restoreAlreadyPending)
            {
                pendingMes.ClearLineState(ManualBeltSpeedState);
                _manualBeltSpeedNeedsRestore = false;
            }
            return "현재 R2 펌웨어는 주 벨트 수동 속도 변경을 지원하지 않습니다.";
        }
        log.Write("r2-reply", reply);
        if (reply is not { Status: "DONE", Belt: "MAIN", PulseOutput: false } || reply.BeltSpeedMmPerSecond != speed)
            return "R2의 주 벨트 정지와 요청한 속도 적용값을 확인하지 못했습니다.";
        Reply(id, AckStatus.Done, result: JsonSerializer.SerializeToElement(
            new { belt_speed_mm_s = speed, pulseOutput = false }, LineMessageJson.Options));
        return null;
    }

    private string? RestoreActiveBeltSpeed(CancellationToken token)
    {
        if (!_manualBeltSpeedNeedsRestore || _appliedLot is not { } lot)
            return null;
        if (_lotRecipeUnconfirmed || !_activeRecipeMesObserved || !SameLotRecipe(_latestMesLot, lot) ||
            ReadDeviceRecipe(lot) is not { } recipe)
            return "주 벨트 속도를 복원할 MES 활성 로트의 레시피를 확인하세요.";

        // 자동 운전에 수동 설정을 물려주지 않는다. R2에 레시피를 다시 적용하고 새 상태에서 속도까지 대조한다.
        if (!TryApplyR2Recipe(lot, recipe, token, RecipeRestoreTimeout) ||
            ObserveR2(token) is not { MainPulseOutput: false, AuxPulseOutput: false, FeederReady: true } observed ||
            observed.LotNo != lot.Number || observed.RecipeId != recipe.Id ||
            observed.RecipeVersion != lot.RecipeVersion || observed.BeltSpeedMmPerSecond != recipe.BeltSpeed)
            return "자동 운전용 주 벨트 속도의 복원을 R2에서 확인하지 못했습니다.";

        pendingMes.ClearLineState(ManualBeltSpeedState);
        _manualBeltSpeedNeedsRestore = false;
        log.Write("r2-manual-speed-restored", new { lotNo = lot.Number, beltSpeed = recipe.BeltSpeed });
        return null;
    }
}
