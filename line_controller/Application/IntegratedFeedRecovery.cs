using System.Diagnostics;
using Moble.LineContracts;

namespace LineController;

internal sealed partial class IntegratedLine
{
    private PendingPusherRecovery? _pendingPusherRecovery;
    private const string FeedFaultAlarm = "R2_FEED_FAULT";
    private (string CycleId, bool AfterSoftwareStop)? _interruptedFeedRecovery;
    private (string CycleId, string Reason)? _lastFeedFailure;

    private sealed record PendingPusherRecovery(LineCommand Command, Task<R2Reply> Result);

    private bool IsInterruptedFeed(SingleWaferCycle? wafer) =>
        ReferenceEquals(wafer, Wafer) && wafer is { Completed: false, FeedCompleted: false, Pickup: null, Reject: null };

    private void AlarmOnFeedFailure(string reason, CancellationToken token)
    {
        var wafer = Wafer;
        // 먼저 나타난 장비 알람이 있어도 뒤 공급의 결과는 같은 처리 건에 보관한다.
        if (wafer is not null)
            _lastFeedFailure = (wafer.CycleId, reason);
        Alarm(reason, token, FeedFaultAlarm, affectedWafer: wafer);
    }

    private void QueueInterruptedFeedRecovery(string firstCycleId, bool afterSoftwareStop)
    {
        if (Wafer is { } supply && supply.CycleId != firstCycleId && IsInterruptedFeed(supply))
            _interruptedFeedRecovery = (supply.CycleId, afterSoftwareStop);
    }

    private bool CanOperateOnInterruptedFeed(ActiveAlarm? alarm, string cycleId) =>
        _interruptedFeedRecovery is not { } recovery || recovery.CycleId != cycleId ||
        alarm is { CycleId: { } target } && target == cycleId &&
        (recovery.AfterSoftwareStop || alarm.Code != ClampAlarmCode);

    private void AdvanceInterruptedFeedRecovery()
    {
        if (_state != RunState.Alarm || _interruptedFeedRecovery is not { } recovery ||
            _activeAlarm is not { CycleId: { } previousCycle } alarm)
            return;
        if (Wafer is not { } supply || supply.CycleId != recovery.CycleId || !IsInterruptedFeed(supply))
        {
            _interruptedFeedRecovery = null;
            return; // 늦게 확인된 정상 FEED에는 공급 고장 조치를 만들지 않는다.
        }

        bool clampAlarm = alarm.Code == ClampAlarmCode;
        bool recoveringClampAgain = !recovery.AfterSoftwareStop && clampAlarm && previousCycle == recovery.CycleId;
        if (previousCycle == recovery.CycleId && !recoveringClampAgain)
            return;
        if (_localMesWriteError is not null || _removalAwaitingStorage.ContainsKey(previousCycle) ||
            !recoveringClampAgain && ActiveWafers.Any(wafer => wafer.CycleId == previousCycle))
            return;
        if (!recovery.AfterSoftwareStop && (_pendingFeed is not null ||
                clampAlarm && ReadClampRecoveryBlock(alarm, LatestClampState) is not null))
            return;

        string alarmId = NewId();
        if (clampAlarm && _approvedClampAlarmId == alarm.AlarmId)
            _approvedClampAlarmId = alarmId; // 재부팅 뒤 R2 레시피 확인에 기존 열기 승인 근거를 유지한다.
        string detail = "마킹 위치 원판을 정리했습니다. 공급 중단 원판과 밀대 상태를 확인하세요.";
        string code = clampAlarm ? ClampAlarmCode : SoftwareStopRecoveryAlarm;
        if (!recovery.AfterSoftwareStop)
        {
            code = FeedFaultAlarm; // WPF의 기존 [현장 조치 완료] 카드에 다음 처리 건을 넘긴다.
            string? result = _lastFeedFailure is { } failure && failure.CycleId == supply.CycleId
                ? failure.Reason : _r2ClearanceSample >= _alarmRaisedAt ? _r2Observed?.Fault : null;
            detail = $"중단된 공급 건의 출구와 밀대 상태를 확인하세요. {result ?? "R2 공급 완료를 확인하지 못했습니다."}";
        }
        _activeAlarm = new(alarmId, code, AlarmLevel.Alarm,
            DateTimeOffset.UtcNow, "공급 중단 원판 확인 필요", detail, Disc: ObservedDisc(supply),
            CycleId: supply.CycleId, Location: OperatorWaferLocation(supply));
        _alarmRaisedAt = Stopwatch.GetTimestamp();
        _nextPoll = DateTimeOffset.MinValue;
        Send(LineTopics.Alarms, ActiveAlarms, retain: true);
        EmitEvent("ALARM", ObservedDisc(supply), detail, level: AlarmLevel.Alarm, alarmId: alarmId, cycleId: supply.CycleId);
    }

    private void StartPusherRecovery(LineCommand command, CancellationToken token)
    {
        // 작업자의 원판 제거·후퇴 승인과 해당 공급 건의 정지를 확인한 뒤에만 R2에 한 번 요청한다.
        // 결과 대기 중에도 R4 등 다른 장비의 상태 조회와 WPF 알람 갱신은 계속한다.
        string id = NewId();
        log.Write("r2-request", new { id, command = "RECOVER_PUSHER", operatorCmdId = command.CmdId });
        _pendingPusherRecovery = new(command, r2.ExecuteAsync(id, "RECOVER_PUSHER", token));
    }

    private void CompletePusherRecovery(CancellationToken token)
    {
        var recovery = _pendingPusherRecovery!;
        _pendingPusherRecovery = null;
        string? reason;
        try
        {
            try
            {
                log.Write("r2-reply", recovery.Result.GetAwaiter().GetResult());
            }
            catch (Exception error) when (error is TimeoutException ||
                error is OperationCanceledException && !token.IsCancellationRequested)
            {
                // 후퇴가 실행됐을 수 있다. 같은 작업에서 다시 움직이지 않고 새 STATE?로 결과를 대조한다.
                log.Write("r2-pusher-recovery-unconfirmed", error.Message);
            }
            // R1-17: 재시작 복구에서 승인한 후퇴는 원래 재시작 복구를 이어서 처리한다.
            reason = recovery.Command.Cmd == "CONFIRM_RESTART_RECOVERY"
                ? ConfirmRestartRecovery(recovery.Command, token, retractAttempted: true)
                : ReportOperatorRemoval(recovery.Command, token, retractAttempted: true);
        }
        catch (Exception error) when (error is IOException or TimeoutException or InvalidDataException or InvalidOperationException
            or UnauthorizedAccessException)
        {
            reason = $"밀대 복귀 또는 공급 고장 해제를 확인하지 못했습니다. {error.Message}";
        }
        Reply(recovery.Command.CmdId!, reason is null ? AckStatus.Done : AckStatus.Err, reason);
    }

    private string? ConfirmFeedFaultCleared(R2Reply before, CancellationToken token)
    {
        if (before.ExitBlocked != false || before.ReturnState is not ("CONFIRMED" or "ESTIMATED"))
            return "R2 출구 비움과 밀대 복귀 상태를 확인하세요.";
        if (before.FeederReady)
            return null;

        // WPF의 [현장 조치 완료]로 해당 원판과 정지를 확인한 뒤에만 UNO 잠금 해제를 요청한다.
        // 이 명령으로 밀대나 벨트를 움직이지 않는다. 새 STATE?가 확인되기 전에는 원판을 완료 처리하지 않는다.
        using var resetDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        resetDeadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            R2Command(NewId(), "CLEAR_FEED_FAULT", resetDeadline.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && resetDeadline.IsCancellationRequested)
        {
            // 응답만 유실됐을 수 있으므로 같은 작업에서 해제 명령을 다시 보내지 않고 실제 상태를 확인한다.
            log.Write("r2-feed-fault-clear-unconfirmed", "R2 공급 고장 해제 응답을 받지 못했습니다.");
        }
        catch (TimeoutException error)
        {
            log.Write("r2-feed-fault-clear-unconfirmed", error.Message);
        }
        catch (InvalidOperationException error)
        {
            return $"R2 공급 고장 해제 실패 · {error.Message}";
        }

        return ObserveR2(token, TimeSpan.FromMilliseconds(500)) is
            { FeederReady: true, MainPulseOutput: false, AuxPulseOutput: false }
            ? null
            : "R2 공급 고장 해제와 벨트 정지를 확인하지 못했습니다. 현장 조치 후 다시 확인하세요.";
    }
}
