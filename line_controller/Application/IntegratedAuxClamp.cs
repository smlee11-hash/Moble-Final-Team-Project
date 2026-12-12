using System.Diagnostics;
using Moble.LineContracts;

namespace LineController;

internal sealed partial class IntegratedLine
{
    private const string ClampAlarmCode = "AUX_CLAMP_UNCONFIRMED";
    private const string ClampOpenRequired = "AUX_CLAMP_OPEN_REQUIRED";
    private const string ClampPenConfirmRequired = "AUX_CLAMP_PEN_CONFIRM_REQUIRED";
    private const string ClampRemovalRequired = "AUX_CLAMP_REMOVAL_REQUIRED";
    private const string ClampRecoveryPending = "AUX_CLAMP_RECOVERY_PENDING";
    private const string ClampNotOpenReason = "R2의 최신 고정부 열림 상태를 확인하세요.";
    private static readonly TimeSpan ClampStatusTimeout = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ClampDoneTimeout = TimeSpan.FromSeconds(5);
    private bool _clampReported;
    private bool _clampHoldingWafer;
    private bool _clampMustRecover;
    private string? _approvedClampAlarmId;
    private bool _r5ReportedNoActiveMark;
    private ClampPenApproval? _clampPenApproval;
    private ClampMotion? _clampMotion;

    private sealed class ClampPositionException(string message) : InvalidOperationException(message);
    private sealed record ClampPenApproval(string AlarmId, string CycleId, long? UsbSession);
    private sealed record ClampMotion(string Id, bool Open, long? UsbSession, SingleWaferCycle? Wafer,
        string? OperatorCmdId, long StartedAt, Task<R2Reply> Result, long? QueriedAt = null)
    {
        public bool CanReadResult => Result.IsCompleted &&
            (QueriedAt is not { } at || Stopwatch.GetElapsedTime(at) >= ClampStatusTimeout);
    }

    private bool CircleMarking => _appliedLot is { } lot && ReadDeviceRecipe(lot) is { Marking: "CIRCLE" };
    private bool UseAuxClamp => CircleMarking || _clampReported;

    private static bool ClampAt(R2Reply? state, string position) =>
        state is { ClampBasis: "ESTIMATED", ClampActiveCmdId: null } && state.ClampState == position;

    private R2Reply? LatestClampState => !_r2UsbUnavailable && r2.TransportConnected is not false &&
        _r2ClearanceSample != 0 && Stopwatch.GetElapsedTime(_r2ClearanceSample) < DeviceReplyLifetime
        ? _r2Observed : null;

    private SingleWaferCycle? ClampRecoveryWafer(ActiveAlarm alarm) =>
        MarkingWafer is { Completed: false, Reject: { MarkArrivalId: not null, RobotHandoffComplete: true, IsDischarging: false } } wafer &&
        wafer.CycleId == alarm.CycleId ? wafer : null;

    // R5의 명시적인 null은 진행 중인 마킹이 없다는 뜻이다. 실제 펜 위치는 작업자가 현장에서 확인한다.
    private bool CanUseClampPenConfirmation(ActiveAlarm alarm, R2Reply? supply) =>
        ClampRecoveryWafer(alarm) is not null &&
        _r5ReportedNoActiveMark && _r5ClearancePoll >= _alarmRaisedAt && _r5ClearancePoll != 0 &&
        Stopwatch.GetElapsedTime(_r5ClearancePoll) < DeviceReplyLifetime &&
        _r2ClearanceSample >= _alarmRaisedAt && !_r2UsbUnavailable && r2.TransportConnected is not false &&
        supply is { MainPulseOutput: false, AuxPulseOutput: false, PusherOutput: false, ActiveCmdId: null } &&
        _pendingFeed is null && _pendingPusherRecovery is null &&
        !_mainOn && !_auxOn && !_mainStopRequired && !_auxStopRequired &&
        CanRequestRobotPickup && _robotState!.RequestedAt >= _alarmRaisedAt;

    private bool HasClampPenApproval(ActiveAlarm alarm, string? cycleId, R2Reply? supply) =>
        _clampPenApproval is { } approval && approval.AlarmId == alarm.AlarmId &&
        approval.CycleId == cycleId && supply?.UsbSession == approval.UsbSession &&
        CanUseClampPenConfirmation(alarm, supply);

    private void InvalidateClampPenApproval()
    {
        if (_clampPenApproval is not { } approval)
            return;
        _clampPenApproval = null;
        if (_activeAlarm is not { Code: ClampAlarmCode } alarm || alarm.AlarmId != approval.AlarmId ||
            ClampRecoveryWafer(alarm) is null)
            return;
        if (_clampMotion is { OperatorCmdId: not null })
            StopOutputs(auxiliaryFirst: true);
        if (_approvedClampAlarmId == alarm.AlarmId)
            RenewClampApprovalAlarm(alarm, "이전 작업자 확인이 만료됐습니다. 현장에서 펜과 막대를 다시 확인하세요.");
    }

    private void CheckClampPenApproval()
    {
        if (_clampPenApproval is { } approval &&
            (_activeAlarm is not { Code: ClampAlarmCode } alarm ||
                !HasClampPenApproval(alarm, approval.CycleId, LatestClampState) ||
                _clampMotion is null && !ClampAt(LatestClampState, "OPEN")))
            InvalidateClampPenApproval();
    }

    private void CheckIdleClamp(CancellationToken token)
    {
        // 착수는 정지 상태에서 레시피를 적용한다. 적용이 끝난 원형 마킹 로트가 운전을 시작하기 전에 열림을 확인한다.
        if (!CircleMarking || _mode != ControlMode.Auto || _state is not (RunState.Idle or RunState.Paused) ||
            _activeAlarm is not null || _restartRecovery is not null || _lotRecipeUnconfirmed ||
            _lotStartClearance is not null || _lotStart is not null || _lotRecovery is not null ||
            LatestClampState is not { } state || !_clampMustRecover && ClampAt(state, "OPEN"))
            return;
        Alarm(ClampNotOpenReason, token, ClampAlarmCode);
    }

    private void RequireOpenClamp(R2Reply? state)
    {
        if (UseAuxClamp && (_clampMustRecover || !ClampAt(state, "OPEN")))
            throw new ClampPositionException(ClampNotOpenReason);
    }

    private void RenewClampAlarmAfterLoss()
    {
        if (_activeAlarm is not { } alarm || alarm.Code is not (ClampAlarmCode or FeedFaultAlarm) ||
            _approvedClampAlarmId != alarm.AlarmId ||
            LatestClampState is not { ClampState: "UNKNOWN" })
            return;

        RenewClampApprovalAlarm(alarm with { Code = ClampAlarmCode, Title = "NG 고정부 위치 확인 필요" },
            "열기 승인 뒤 R2가 고정부 위치 미확인을 보고했습니다.");
    }

    // WPF는 열기 DONE을 받은 알람 번호를 잠근다. 새 현장 확인이 필요하면 새 알람 번호를 발행한다.
    private void RenewClampApprovalAlarm(ActiveAlarm alarm, string detail)
    {
        _clampPenApproval = null;
        _approvedClampAlarmId = null;
        _clampMustRecover = true;
        if (_activeRecipeRepair is { Requests.Count: 1 } repair && repair.Requests.ContainsKey("r2"))
            _activeRecipeRepair = null;
        _alarmRaisedAt = Stopwatch.GetTimestamp();
        _nextPoll = DateTimeOffset.MinValue;
        string id = NewId();
        _activeAlarm = alarm with
        {
            AlarmId = id, Ts = DateTimeOffset.UtcNow, Detail = detail, Acknowledged = false, ClearBlockReasons = null,
        };
        Send(LineTopics.Alarms, ActiveAlarms, retain: true);
        EmitEvent("ALARM", alarm.Disc, detail, level: alarm.Level, alarmId: id, cycleId: alarm.CycleId);
    }

    private bool ClampRecipeRecoveryRequired(ActiveAlarm alarm, MesLot lot) =>
        alarm.Code is (ClampAlarmCode or FeedFaultAlarm) && _approvedClampAlarmId == alarm.AlarmId &&
        ActiveRecipeState("r2", lot) != AppliedRecipeState.Matched;

    private bool CanRepairClampRecipe(ActiveAlarm alarm, MesLot lot) =>
        _state == RunState.Alarm && ClampRecipeRecoveryRequired(alarm, lot) && !_clampMustRecover && _clampMotion is null &&
        !HasActiveWafer && _unfinishedCycles.Count == 0 &&
        !_mainOn && !_auxOn && !_mainStopRequired && !_auxStopRequired &&
        _dockReservation?.GrantedRequestId is null && !_dockPaused &&
        LatestClampState is { MainPulseOutput: false, AuxPulseOutput: false, FeederReady: true } supply &&
        ClampAt(supply, "OPEN") && RecoveryPenParked &&
        RobotAtStandby && _robotState!.RequestedAt >= _alarmRaisedAt;

    private string? RemoveWaferFromClamp(SingleWaferCycle wafer, ActiveAlarm alarm, R2Reply supply, LineCommand command)
    {
        if (Argument(command, "cycleId") != wafer.CycleId || alarm.CycleId != wafer.CycleId)
            return "마킹 위치에서 제거한 원판의 처리 건을 고정부 알람과 대조하세요.";
        if (_approvedClampAlarmId != alarm.AlarmId || _clampMustRecover || _clampMotion is not null || !ClampAt(supply, "OPEN"))
            return "[복구 확인]에서 고정부 열기를 승인하고 최신 열림을 확인하세요.";
        if ((!RecoveryPenParked && !HasClampPenApproval(alarm, wafer.CycleId, supply)) ||
            !RobotAtStandby || _robotState!.RequestedAt < _alarmRaisedAt)
            return "알람 이후 R4 로봇 대기와 R5 펜 복귀를 다시 확인하세요.";
        // R1-41: 기록 전에 CAM2 최신 점유를 본다. 같은 도착 ID(또는 ID 모름)로 아직 보이면 거부한다.
        if (_cam2OccupancyUnknown)
            return Cam2UnknownReason;
        // 1장 운전에서는 도착 ID가 바뀌어도(R5 재시작 등) CAM2가 원판을 보면 거부한다.
        if (_auxMarkOccupied && (!allowConcurrentFeed || _latestAuxArrivalId is null ||
            _latestAuxArrivalId == wafer.Reject?.MarkArrivalId))
            return "CAM2 마킹 구역에 원판 있음 · 원판을 제거한 뒤 다시 확인하세요.";
        if (_localMesWriteError is not null)
            return _localMesWriteError;

        // 실제 원판 제거는 R6가 이미 처리하는 DISC_REMOVED로 기록한다. IR 수거 완료 처리는 만들지 않는다.
        // R1-40: 같은 처리 건의 재시도는 기록을 다시 만들지 않는다. 로컬 확정 전에는 목록·DONE을 바꾸지 않는다.
        if (!wafer.ClampRemovalRecorded)
        {
            RecordMes("DISC_REMOVED", wafer, new { user = command.User, alarmId = alarm.AlarmId,
                detail = "고정부 복구 중 작업자 원판 제거 확인" });
            wafer.ClampRemovalRecorded = true;
        }
        if (_localMesWriteError is not null)
            return _localMesWriteError;
        if (!wafer.CanCloseAuxRecovery(handoffKnown: true))
            return "마킹 위치의 원판 인계 결과를 확인하세요.";
        // R1-40: 미완료 목록까지 저장한 뒤에 추적을 닫는다. 실패하면 같은 처리 건 재시도로 이어간다.
        if (!TrySaveUnfinishedRemoval(wafer.CycleId))
            return RemovalListReason;
        wafer.TryCloseAuxRecovery(handoffKnown: true);
        if (!HasOtherAuxiliaryWafer(wafer))
            _auxMarkOccupied = false;
        FinishOperatorRemoval(wafer);
        _clampPenApproval = null;
        EmitEvent("DISC_REMOVED", ObservedDisc(wafer), "작업자 원판 제거 확인", user: command.User, cycleId: wafer.CycleId);
        CompleteMesDiscCommands(wafer);
        _nextPoll = DateTimeOffset.MinValue;
        return null;
    }

    private R2Reply ObserveClampState(CancellationToken token)
    {
        try
        {
            return ObserveR2(token, ClampStatusTimeout);
        }
        catch (Exception error) when (IsClampTransportError(error))
        {
            throw new ClampPositionException($"R2의 최신 고정부 상태를 확인하지 못했습니다. {error.Message}");
        }
    }

    private AlarmClearBlockReason? ReadClampRecoveryBlock(ActiveAlarm? alarm, R2Reply? supply)
    {
        if (_clampMotion is not null)
            return new(ClampRecoveryPending, "고정부 열기 결과를 확인하고 있습니다.");
        if (!_clampMustRecover && ClampAt(supply, "OPEN"))
            return alarm is not null && _approvedClampAlarmId == alarm.AlarmId && _localMesWriteError is null &&
                HasClampPenApproval(alarm, alarm.CycleId, supply)
                ? new(ClampRemovalRequired, "고정부 열림을 확인했습니다. 해당 원판을 꺼낸 뒤 [원판 뺌]을 누르세요.")
                : null;
        if (supply is null || supply.ClampState is null)
            return new("AUX_CLAMP_STATE_UNCONFIRMED", "R2의 최신 고정부 상태 응답을 확인하세요.");
        if (_mainOn || _auxOn || _mainStopRequired || _auxStopRequired ||
            supply.MainPulseOutput != false || supply.AuxPulseOutput != false)
            return new("BELTS_STOP_UNCONFIRMED", "주·보조 벨트의 정지 출력을 확인하세요.");
        bool automaticPenPark = _plotterParked && Ready("r5") && _r5ClearancePoll >= _alarmRaisedAt;
        if (!automaticPenPark && (alarm is null || !CanUseClampPenConfirmation(alarm, supply)))
            return new("PEN_NOT_PARKED", "플로터 펜이 대기 위치인지 확인하세요.");
        if (!CanRequestRobotPickup || _robotState!.RequestedAt < _alarmRaisedAt)
            return new("ROBOT_NOT_AT_STANDBY", "로봇이 고정부 작업 구역을 벗어나 대기 중인지 확인하세요.");
        if (supply.ClampActiveCmdId is not null || supply.ClampState is not ("UNKNOWN" or "CLOSED" or "OPEN"))
            return new("AUX_CLAMP_MOTION_UNCONFIRMED", "이전 고정부 동작의 정지 상태를 확인하세요.");
        return automaticPenPark
            ? new(ClampOpenRequired, "막대 주변을 확인한 뒤 [복구 확인]에서 열기를 승인하세요.")
            : new(ClampPenConfirmRequired, "펜이 올라가 대기 중이고 막대 주변이 비었는지 현장에서 확인하세요.");
    }

    private string? ConfirmAuxClampOpen(LineCommand command, CancellationToken token)
    {
        if (_state != RunState.Alarm || _activeAlarm is not { Code: ClampAlarmCode } alarm ||
            Argument(command, "alarmId") != alarm.AlarmId)
            return "현재 고정부 알람의 번호를 확인하세요.";
        if (_clampMotion is not null)
            return "이미 고정부 열기 결과를 확인하고 있습니다.";

        try
        {
            var state = ObserveR2(token, ClampStatusTimeout);
            RenewClampAlarmAfterLoss();
            CheckClampPenApproval();
            if (_activeAlarm?.AlarmId != alarm.AlarmId)
                return "고정부 위치 상태가 바뀌었습니다. 새 알람에서 열기를 승인하세요.";
            var block = ReadClampRecoveryBlock(alarm, state);
            bool operatorPenRequired = block?.Code == ClampPenConfirmRequired;
            bool operatorPen = Argument(command, "penParkConfirmed") == "true" &&
                CanUseClampPenConfirmation(alarm, state);
            if (operatorPenRequired && !operatorPen)
                return block!.Reason;
            if (!operatorPenRequired && block?.Code != ClampOpenRequired)
                return block?.Reason ?? "이미 고정부의 열림을 확인했습니다.";
            if (operatorPen)
                _clampPenApproval = new(alarm.AlarmId, alarm.CycleId!, state.UsbSession);
            if (operatorPen && ClampAt(state, "OPEN"))
            {
                // 확인 갱신 때 이미 열려 있으면 구동하지 않고 최신 OPEN을 사용한다.
                _clampHoldingWafer = _clampMustRecover = false;
                _approvedClampAlarmId = alarm.AlarmId;
            }
            else
                BeginClampMotion(open: true, state, wafer: null, command.CmdId, token);
            EmitEvent("OPERATOR", alarm.Disc, operatorPen ? "작업자 펜 대기 확인 및 고정부 열기 승인" : "고정부 열기 승인",
                alarmId: alarm.AlarmId,
                user: command.User, cycleId: alarm.CycleId);
            return null;
        }
        catch (Exception error) when (IsClampTransportError(error))
        {
            log.Write("aux-clamp-approval-unconfirmed", error.Message);
            return "R2의 고정부 상태를 확인하지 못했습니다. USB 연결과 정지 상태를 확인하세요.";
        }
    }

    private void MoveClampForWafer(SingleWaferCycle wafer, bool open, CancellationToken token)
    {
        var state = ObserveClampState(token);
        if (_clampMotion is not null || _auxOn || _auxStopRequired || state.AuxPulseOutput != false ||
            !ClampAt(state, open ? "CLOSED" : "OPEN"))
            throw new ClampPositionException("보조 벨트 정지와 동작 전 고정부 위치를 확인하지 못했습니다.");
        BeginClampMotion(open, state, wafer, operatorCmdId: null, token);
    }

    private void BeginClampMotion(bool open, R2Reply state, SingleWaferCycle? wafer, string? operatorCmdId,
        CancellationToken token)
    {
        string id = NewId();
        string command = open ? "AUX_CLAMP_OPEN" : "AUX_CLAMP_CLOSE";
        if (!open)
            _clampHoldingWafer = true;
        log.Write("r2-request", new { id, command });
        // USB 응답을 기다리는 동안에도 MQTT 상태·알람·장비 조회는 계속 처리한다.
        _clampMotion = new(id, open, state.UsbSession, wafer, operatorCmdId, Stopwatch.GetTimestamp(),
            SendClampMotionAsync(id, command, token));
        if (wafer is not null)
            RecordWaferProgress(wafer);
    }

    private async Task<R2Reply> SendClampMotionAsync(string id, string command, CancellationToken token) =>
        await r2.ExecuteClampAsync(id, command, token).ConfigureAwait(false);

    private void CompleteClampMotion(CancellationToken token)
    {
        var motion = _clampMotion!;
        string expected = motion.Open ? "OPEN" : "CLOSED";
        try
        {
            R2Reply response;
            try
            {
                response = motion.Result.GetAwaiter().GetResult();
                if (response.CmdId != motion.Id || response.Status != "DONE" ||
                    response.UsbSession != motion.UsbSession || !ClampAt(response, expected))
                    throw new ClampPositionException("R2 고정부 완료 응답의 명령 번호나 위치가 맞지 않습니다.");
            }
            catch (TimeoutException)
            {
                // ACK/DONE 유실이면 원래 ID만 조회한다. R2가 결과를 잊었다면 구동을 재전송하지 않는다.
                response = r2.QueryPrevious(motion.Id, token) ??
                    throw new ClampPositionException("R2에 고정부 명령의 완료 기록이 없습니다.");
                if (response.UsbSession == motion.UsbSession && response.TargetCmdId == motion.Id &&
                    response.TargetStatus == "RUNNING" && Stopwatch.GetElapsedTime(motion.StartedAt) < ClampDoneTimeout)
                {
                    // ACK만 유실된 정상 3초 동작은 완료 제한 안에서 같은 ID의 결과를 다시 조회한다.
                    _clampMotion = motion with { QueriedAt = Stopwatch.GetTimestamp() };
                    return;
                }
                if (response.TargetCmdId != motion.Id || response.TargetStatus != "DONE" ||
                    response.UsbSession != motion.UsbSession || !ClampAt(response, expected))
                    throw new ClampPositionException("R2에서 이전 고정부 명령의 완료와 위치를 확인하지 못했습니다.");
            }
            log.Write("r2-reply", response);
            var latest = ObserveR2(token, ClampStatusTimeout);
            if (latest.UsbSession != motion.UsbSession || latest.AuxPulseOutput != false ||
                motion.OperatorCmdId is not null && latest.MainPulseOutput != false || !ClampAt(latest, expected))
                throw new ClampPositionException("같은 R2 연결에서 고정부의 최신 위치와 벨트 정지를 확인하지 못했습니다.");
            if (_clampPenApproval is { } operatorPen &&
                (_activeAlarm is not { Code: ClampAlarmCode } alarm || !HasClampPenApproval(alarm, operatorPen.CycleId, latest)))
                throw new ClampPositionException("고정부 열기 중 작업자 확인의 적용 조건이 바뀌었습니다.");

            _clampMotion = null;
            if (motion.Open)
                _clampHoldingWafer = _clampMustRecover = false;
            if (motion.Wafer is { Reject: { } reject } wafer)
            {
                reject.ConfirmClampPosition(motion.Open);
                RecordWaferProgress(wafer);
            }
            if (motion.OperatorCmdId is { } approval)
            {
                _approvedClampAlarmId = _activeAlarm?.AlarmId;
                if (_mode == ControlMode.Manual && _state is RunState.Idle or RunState.Paused)
                    ReplyManualClamp(approval, expected);
                else
                    Reply(approval, AckStatus.Done);
            }
        }
        catch (Exception error) when (IsClampTransportError(error))
        {
            const string reason = "고정부 동작 결과가 미확인입니다. 벨트 정지와 고정부 위치를 확인하세요.";
            log.Write("aux-clamp-unconfirmed", new { motion.Id, error = error.Message });
            if (_state == RunState.Alarm)
                StopOutputs(auxiliaryFirst: true);
            else
                Alarm(reason, token, ClampAlarmCode, auxiliaryFirst: true, affectedWafer: motion.Wafer);
        }
    }

    private (string Id, Task<R2Reply> Result, string? OperatorCmdId)? StopPendingClamp()
    {
        if (_clampMotion is not { } motion)
            return null;
        _clampMotion = null;
        _clampPenApproval = null;
        _clampMustRecover = true;
        string id = NewId();
        const string command = "AUX_CLAMP_STOP";
        // 중단 직전의 완료는 이송을 재개하는 근거가 될 수 없다. USB 결과는 오류만 회수한다.
        _ = motion.Result.ContinueWith(task => { _ = task.Exception; }, TaskScheduler.Default);
        var result = SendClampMotionAsync(id, command, CancellationToken.None);
        _r2Observed = null;
        return (id, result, motion.OperatorCmdId);
    }

    private static bool IsClampTransportError(Exception error) =>
        error is IOException or TimeoutException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException;
}
