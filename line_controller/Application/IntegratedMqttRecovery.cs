using System.Diagnostics;
using Moble.LineContracts;

namespace LineController;

internal sealed partial class IntegratedLine
{
    private string? _r1ConnectionId;
    private string? _interruptedRecheckId;

    public bool HasMqttConnection => _r1ConnectionId is not null;

    public void OpenMqttConnection(string connectionId)
    {
        _r1ConnectionId = connectionId;
        _nextPoll = DateTimeOffset.MinValue;
    }

    public void HandleMqttDisconnect()
    {
        _r1ConnectionId = null;
        InterruptManualDeviceCommand("MQTT 연결이 끊겼습니다. 진행하던 수동 점검의 실제 상태를 확인하세요.");
        OnSoftwareStopMqttDisconnect();
        InvalidateClampPenApproval();
        if (_discHold is { Applied: false } pendingHold)
            _interruptedRecheckId = pendingHold.CmdId;
        if (CurrentSoftwareStop is not null)
            ApplySoftwareStop();
        else if (_activeAlarm is not null || _state == RunState.EStop)
            StopOutputs();
        else
        {
            var discharge = ActiveWafers.FirstOrDefault(wafer => wafer.Reject?.IsDischarging == true);
            Alarm("MQTT 연결이 끊겼습니다. 정지와 진행 중이던 작업을 확인하세요.", CancellationToken.None,
                discharge is null ? "COMM_LOST" : AuxDischargeUnconfirmed,
                auxiliaryFirst: discharge is not null, affectedWafer: discharge);
        }
        _alarmRaisedAt = Stopwatch.GetTimestamp();

        // 브로커 단절 전 조회나 수신 대기 명령으로 새 동작을 시작하지 않는다. 처리 건과 예약은 유지한다.
        _polls.Clear();
        _readyUntil.Clear();
        _operationalUntil.Clear();
        _linkObservations.Clear();
        _camSlots.Clear();
        _publishedEquipment.Clear();
        _robotState = null;
        _nextSlotDuringTransfer = null;
        if (_pickupClearance is { } pickup)
        {
            pickup.Empty = null;
            pickup.Busy = null;
        }
        _stationEmptyAt = _auxEmptyAt = _cam1ClearancePoll = _r5ClearancePoll = 0;
        _r2Observed = null;
        _r5ReportedNoActiveMark = _r5RecoveryParked = _plotterParked = _penClear = false;
        _agvIdle = _mesWritable = false;
        _mesAvailableSpare = null;
        _drainCompleted = false;
        InvalidateFirstLotClearance();
        InterruptNgExitWatch();

        while (_operatorRequests.TryDequeue(out var command))
            Reply(command.CmdId!, AckStatus.Err, "MQTT 연결이 끊겨 요청을 실행하지 않았습니다. 현재 상태를 확인하세요.");
        if (_lotStartClearance is { } clearance)
        {
            _lotStartClearance = null;
            Reply(clearance.CommandId, AckStatus.Err, "MQTT 연결이 끊겨 착수 전 비움 확인을 중단했습니다.");
        }
        if (_lotStart is not null)
            FailLotStart("MQTT 연결이 끊겨 착수 결과가 미확인입니다. 로트와 레시피를 다시 확인합니다.");
        _heldSwapOffered = false;
        if (_dockReservation is { HeldBeforeDispatch: false })
        {
            _dockPaused = true;
            _dockReconnectAt = _alarmRaisedAt;
            _dockPauseConfirmedAfterReconnect = false;
            _restoredSwapQuery = new(0, 0);
        }
        FailPendingDiscRecheck("MQTT 연결 단절로 재검 정지를 확인하지 못했습니다.");
        if (_robotRecovery is { } previous)
            _robotRecovery = new(previous.Wafer, previous.TargetId);
        else
            BeginRobotRecovery();
        log.Write("mqtt-recovery-start", new { cycles = ActiveWafers.Select(wafer => wafer.CycleId).ToArray() });
    }

    private void RecoverInterruptedFeed(PendingFeed feed, CancellationToken token)
    {
        try
        {
            if (r2.QueryPrevious(feed.Wafer.FeedCmdId, token) is { TargetStatus: "DONE" } state &&
                state.TargetCmdId == feed.Wafer.FeedCmdId && state.FeederReady)
            {
                ApplyFeedResult(feed, state, token);
                return;
            }
        }
        catch (Exception error) when (error is IOException or TimeoutException or InvalidDataException or InvalidOperationException
            or UnauthorizedAccessException)
        {
            log.Write("r2-feed-recovery-state-unconfirmed", error.Message);
        }
        PublishEarlyInspection(feed);
    }
}
