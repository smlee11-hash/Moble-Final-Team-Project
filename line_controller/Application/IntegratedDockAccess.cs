using System.Diagnostics;
using System.Text.Json;
using Moble.LineContracts;

namespace LineController;

internal sealed partial class IntegratedLine
{
    private const string DockAccessRequestTopic = "agv/line/dock/request";
    internal const string DockAccessReplyTopic = "line/agv/dock/reply";
    private const string LoadingDockState = "loading-dock";
    private static readonly string[] LoadingDocks = ["A", "B"];
    private const int RestoredSwapQueryLimit = 3;
    private static readonly TimeSpan RestoredSwapQueryInterval = TimeSpan.FromSeconds(5);
    private DockReservation? _dockReservation;
    private bool _dockPaused;
    private long _dockReconnectAt;
    private bool _dockPauseConfirmedAfterReconnect;
    private RestoredSwapQuery? _restoredSwapQuery;
    private bool _restoredSwapTimedOut;
    private string? _swapDelayDetail;
    private string? _loadingDock;
    private bool _loadingDockRestored;

    // 정상 자동 교체의 예약·지연은 해당 도크에만 적용한다. 수동 교환과 위치 미확인 복구는 별도다.
    private bool DockRecoveryBlocksAutomaticMotion =>
        _dockReservation?.ManualOperatorId is not null ||
        _dockReconnectAt != 0 || _restoredSwapQuery is not null || _restoredSwapTimedOut;

    private DockReservation? _releasedManualDock;
    private bool _heldSwapOffered;
    private sealed record DockReservation(string JobId, string Dock, string? GrantedRequestId, string? ManualOperatorId = null,
        bool WaitForRun = false, string[]? ReleasedRequestIds = null, string[]? SupersededRequestIds = null,
        DateTimeOffset? GrantedRequestedAt = null)
    {
        public bool HeldBeforeDispatch => WaitForRun && GrantedRequestId is null;

        public bool WasReleased(string requestId) => ReleasedRequestIds?.Contains(requestId, StringComparer.Ordinal) == true;
    }
    private sealed record RestoredSwapQuery(int Sent, long LastSentAt);

    public void RestoreDockReservation()
    {
        if (pendingMes.ReadLineState(LoadingDockState) is { } loading)
        {
            if (loading.ValueKind != JsonValueKind.String || loading.GetString() is not ("A" or "B"))
                throw new InvalidDataException("저장된 적재 도크를 확인할 수 없습니다.");
            _loadingDock = loading.GetString();
            _loadingDockRestored = true;
        }

        if (pendingMes.ReadLineState("dock-reservation") is not { } saved)
            return;
        if (saved.Deserialize<DockReservation>(LineMessageJson.Options) is not
            { JobId.Length: > 0, Dock: "A" or "B" } reservation)
            throw new InvalidDataException("저장된 AGV 도크 예약을 확인할 수 없습니다.");

        _dockReservation = reservation;
        _blockedDocks.Add(reservation.Dock);
        _swapJobs[reservation.Dock] = reservation.JobId;
        if (!reservation.HeldBeforeDispatch)
        {
            _dockPaused = true;
            _restoredSwapQuery = new(0, 0);
        }
        if (reservation.ManualOperatorId is { } operatorId)
            _replies[operatorId] = new(operatorId, AckStatus.Ack);
    }

    private void PollRestoredSwap()
    {
        if (_restoredSwapQuery is not { } query || _dockReservation is not { } reservation ||
            (query.Sent > 0 && Stopwatch.GetElapsedTime(query.LastSentAt) < RestoredSwapQueryInterval))
            return;

        if (query.Sent == RestoredSwapQueryLimit)
        {
            // 응답을 잃었다고 해서 빈 팔레트가 준비됐다고 판단할 수 없다. 기존 도크 예약은 유지한다.
            _restoredSwapQuery = null;
            _restoredSwapTimedOut = true;
            log.Write("swap-recovery-timeout", new { reservation.JobId, reservation.Dock, attempts = query.Sent });
            return;
        }

        // R6 배차에 저장된 교체 상태만 다시 묻는다. 새 작업을 만들거나 차량을 움직이는 명령은 보내지 않는다.
        _restoredSwapQuery = new(query.Sent + 1, Stopwatch.GetTimestamp());
        Send("line/mes/cmd", new { cmd = "SWAP_STATUS?", jobId = reservation.JobId, dock = reservation.Dock },
            whileSoftwareStopped: true);
    }

    private void StopRestoredSwapQueries()
    {
        _restoredSwapQuery = null;
        _restoredSwapTimedOut = false;
    }

    private void SaveDockReservation(DockReservation reservation)
    {
        pendingMes.SaveLineState("dock-reservation", JsonSerializer.SerializeToElement(reservation, LineMessageJson.Options));
        _dockReservation = reservation;
    }

    private void ReportDockAccess(JsonElement body)
    {
        string? type = body.Str("type");
        if (type is not ("DOCK_ACCESS_REQUEST" or "DOCK_ACCESS_RELEASE") || body.Str("jobId") is not { Length: > 0 } jobId ||
            body.Str("requestId") is not { Length: > 0 } requestId || body.Str("dock") is not { } dock ||
            dock is not ("A" or "B"))
            return;

        if (type == "DOCK_ACCESS_RELEASE")
        {
            ReleaseUnusedDockGrant(jobId, dock, requestId, body.Str("reason"));
            return;
        }

        bool resume = body.IsTrue("resume");
        DateTimeOffset? requestedAt = body.TryGetProperty("ts", out var timestamp) && timestamp.ValueKind == JsonValueKind.String &&
            timestamp.TryGetDateTimeOffset(out var sourceTime) ? sourceTime : null;
        string? reason = null;
        if (_dockReservation is not { } current || current.JobId != jobId || current.Dock != dock ||
            !_blockedDocks.Contains(dock) || _state == RunState.EStop || CurrentSoftwareStop is not null ||
            (_state == RunState.Alarm && !CanResumeDockAfterReconnect(resume)) || _discHold is not null || _resumeAfterRecheck ||
            (_dockPaused && (!resume || current.GrantedRequestId == requestId)) ||
            (resume && body.Str("dockPosition") is not ("OUTSIDE" or "INSIDE")) ||
            (body.Str("dockPosition") == "INSIDE" && current.GrantedRequestId is null))
            reason = "DOCK_STATE_UNCONFIRMED";
        else if (current.WasReleased(requestId) || current.SupersededRequestIds?.Contains(requestId, StringComparer.Ordinal) == true ||
            current.GrantedRequestId != requestId && requestedAt < current.GrantedRequestedAt)
            reason = "PERMIT_MISMATCH";
        // 버튼 복구로 라인 잠금만 풀렸다. 이전 허가는 미발행 해제·최종 이탈 또는 기존 AGV 재개 절차까지 보존한다.
        else if (current.WaitForRun && current.GrantedRequestId is not null && (!resume || !_dockPaused))
            reason = "DOCK_STATE_UNCONFIRMED";
        else if (current.HeldBeforeDispatch && (resume || !CanReofferHeldSwap(dock)))
            reason = "DOCK_STATE_UNCONFIRMED";
        else if (current.ManualOperatorId is null && !resume && _state is RunState.Running or RunState.Draining
            ? !CanGrantAutomaticDock(dock) : !RobotAtStandby)
            reason = "ROBOT_IN_DOCK_ZONE";
        else if (current.GrantedRequestId != requestId)
        {
            // R6가 이 허가를 받아 움직일 수 있으므로, 응답을 발행하기 전에 예약과 허가를 디스크에 남긴다.
            // R6는 응답을 놓치면 같은 작업으로 새 요청 번호를 쓴다. 이미 교체된 요청 번호는 다시 활성화하지 않는다.
            SaveDockReservation(current with
            {
                GrantedRequestId = requestId,
                GrantedRequestedAt = requestedAt ?? current.GrantedRequestedAt,
                SupersededRequestIds = current.GrantedRequestId is { } previous
                    ? [.. (current.SupersededRequestIds ?? []), previous] : current.SupersededRequestIds,
                WaitForRun = false,
            });
            _swapStarted[dock] = DateTimeOffset.UtcNow;
            _dockPaused = false;
            _dockReconnectAt = 0;
            log.Write("dock-access-granted", new { jobId, dock, requestId });
        }

        Send(DockAccessReplyTopic, new { type = "DOCK_ACCESS_RESULT", requestId, jobId, dock,
            granted = reason is null, reason }, whileSoftwareStopped: reason is not null);
    }

    private void ReleaseUnusedDockGrant(string jobId, string dock, string requestId, string? dispatchProof)
    {
        string? reason = null;
        var current = _dockReservation;
        if (dispatchProof != "NOT_DISPATCHED")
            reason = "PERMIT_MISMATCH";
        else if ((current is not null && current.JobId == jobId && current.Dock == dock &&
            current.WasReleased(requestId)) ||
            (_releasedManualDock is { } manual && manual.JobId == jobId && manual.Dock == dock &&
                manual.WasReleased(requestId)))
        {
            // 같은 해제 응답을 다시 보낸다. 이후 발급한 다른 허가에는 영향을 주지 않는다.
        }
        else if (current is null || current.JobId != jobId || current.Dock != dock || current.GrantedRequestId != requestId)
            reason = "PERMIT_MISMATCH";
        else
        {
            try
            {
                // R6가 차량 명령 미발행을 확인한 경우에만 사용 허가를 해제한다.
                if (current.ManualOperatorId is { } operatorId)
                {
                    ReleaseDockSwap(dock);
                    _releasedManualDock = current with { ReleasedRequestIds = [requestId] };
                    CompleteManualSwap(operatorId, "라인 정지로 차량 출발 전 교환을 종료했습니다. 다시 요청하세요.");
                }
                else
                {
                    SaveDockReservation(current with
                    {
                        GrantedRequestId = null,
                        WaitForRun = true,
                        ReleasedRequestIds = [.. (current.ReleasedRequestIds ?? []), requestId],
                    });
                    ParkUndispatchedSwap(dock);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                reason = "RELEASE_NOT_SAVED";
                log.Write("dock-permit-release-not-saved", new { jobId, dock, requestId, error = error.Message });
            }
        }

        Send(DockAccessReplyTopic, new { type = "DOCK_ACCESS_RELEASE_RESULT", jobId, dock, requestId,
            status = reason is null ? "DONE" : "ERR", reason }, whileSoftwareStopped: true);
    }

    private void HoldDockSwapBeforeStopReset()
    {
        if (_dockReservation is not { } current)
            return;
        if (current.GrantedRequestId is not null)
        {
            if (!current.WaitForRun)
                SaveDockReservation(current with { WaitForRun = true });
            return;
        }
        if (current.ManualOperatorId is { } operatorId)
        {
            ReleaseDockSwap(current.Dock);
            CompleteManualSwap(operatorId, "라인 정지로 차량 출발 전 교환을 종료했습니다. 다시 요청하세요.");
            return;
        }
        if (!current.WaitForRun)
            SaveDockReservation(current with { WaitForRun = true });
        ParkUndispatchedSwap(current.Dock);
    }

    private bool CanReofferHeldSwap(string dock) =>
        _state == RunState.Running && CurrentSoftwareStop is null &&
        _slots.Keys.Where(slot => slot.StartsWith(dock, StringComparison.Ordinal))
            .All(slot => CamSlotState(slot) == SlotObservation.Occupied);

    private bool HasPendingDockPlacement(string dock) =>
        _slots.Values.Any(slot => slot.SlotId.StartsWith(dock, StringComparison.Ordinal) &&
            slot.State == LoadingSlotState.Reserved) ||
        ActiveWafers.Any(wafer => wafer.Pickup?.Slot.StartsWith(dock, StringComparison.Ordinal) == true);

    private bool CanGrantAutomaticDock(string dock) =>
        !HasPendingDockPlacement(dock) &&
        (RobotAtStandby || _activeRobotCommand is { } id && WaferForRobotCommand(id) is not null && RobotFault() is null);

    private bool DockIsFull(string dock) =>
        !HasPendingDockPlacement(dock) &&
        (_dockReservation is { Dock: var exchanging, ManualOperatorId: null } && exchanging == dock ||
            _slots.Values.Where(slot => slot.SlotId.StartsWith(dock, StringComparison.Ordinal))
                .All(slot => slot.State == LoadingSlotState.Occupied ||
                    _loadingDockRestored && CamSlotState(slot.SlotId) == SlotObservation.Occupied));

    private void SelectLoadingDock(LoadingSlot slot)
    {
        string dock = slot.SlotId[..1];
        if (_loadingDock == dock)
            return;

        pendingMes.SaveLineState(LoadingDockState, JsonSerializer.SerializeToElement(dock));
        log.Write("loading-dock-changed", new { from = _loadingDock, to = dock, slot = slot.SlotId,
            reason = _loadingDock is null ? "FIRST_AVAILABLE" : "PREVIOUS_DOCK_FULL" });
        _loadingDock = dock;
    }

    private void ParkUndispatchedSwap(string dock)
    {
        _heldSwapOffered = false;
        _dockPaused = false;
        _dockReconnectAt = 0;
        _dockPauseConfirmedAfterReconnect = false;
        _swapStarted.Remove(dock);
        _swapDelayDetail = null;
        StopRestoredSwapQueries();
    }

    private bool CanResumeDockAfterReconnect(bool resume) =>
        // 차량이 도크 안에 남아 있으면 전체 알람 해제 전에 해당 교체만 마쳐야 한다.
        // R6가 현장 확인 후 같은 작업으로 재개를 요청하고, 현재 R2 출력·로봇 대기를 확인한 경우만 허용한다.
        resume && _dockPaused && _dockReconnectAt != 0 && _dockPauseConfirmedAfterReconnect &&
        _activeAlarm is { } alarm && SupportsAutomaticAlarmClear(alarm.Code) &&
        !_mainStopRequired && !_auxStopRequired && !_mainOn && !_auxOn &&
        _r2ClearanceSample >= _dockReconnectAt && Stopwatch.GetElapsedTime(_r2ClearanceSample) < DeviceReplyLifetime &&
        _r2Observed is { MainPulseOutput: false, AuxPulseOutput: false, PusherOutput: false, ActiveCmdId: null } &&
        RecoveryRobotParked;

    private bool HasDockGrant(string jobId, string dock) =>
        _dockReservation is { GrantedRequestId: not null } reservation &&
        reservation.JobId == jobId && reservation.Dock == dock;

    private string? BeginManualSwap(string operatorId, string dock, CancellationToken token)
    {
        if (_swapJobs.Count != 0 || !Ready("mes") || !_agvIdle || _unfinishedCycles.Count != 0)
            return "AGV 대기, 교환 중인 도크와 시험 원판 정리를 먼저 확인하세요.";
        if (StoppedDeviceHoldReason(token) is { } reason)
            return reason;
        if (_dockReservation is not null || _dockPaused || CurrentSoftwareStop is not null)
            return "도크 예약과 라인 정지 상태를 확인하세요.";
        // WPF 요청 번호를 그대로 교환 작업 ID에 사용한다. R1 재시작 뒤에도 같은 번호로 결과만 조회한다.
        BeginDockSwap(new(operatorId, dock, null, operatorId), "SWAP_TEST");
        return null;
    }

    private void BeginDockSwap(DockReservation reservation, string command)
    {
        SaveDockReservation(reservation);
        _blockedDocks.Add(reservation.Dock);
        _swapJobs[reservation.Dock] = reservation.JobId;
        _swapStarted[reservation.Dock] = DateTimeOffset.UtcNow;
        foreach (string slot in _slots.Keys.Where(name => name.StartsWith(reservation.Dock, StringComparison.Ordinal)))
            _camSlots.Remove(slot);
        log.Write("dock-swap-requested", new { reservation.JobId, reservation.Dock });
        Send("line/mes/cmd", new { cmd = command, jobId = reservation.JobId, dock = reservation.Dock });
    }

    private void CompleteManualSwap(string operatorId, string? reason, JsonElement? result = null)
    {
        if (_replies.GetValueOrDefault(operatorId)?.Status == AckStatus.Ack)
            Reply(operatorId, reason is null ? AckStatus.Done : AckStatus.Err, reason, result);
    }

    private void ConfirmSwap(string dock, string jobId)
    {
        ReleaseDockSwap(dock);
        foreach (string slot in _slots.Keys.Where(name => name.StartsWith(dock, StringComparison.Ordinal)).ToArray())
        {
            _slots[slot] = new LoadingSlot(slot);
            _camSlots.Remove(slot);
        }
        log.Write("dock-swap-completed", new { jobId, dock, loadingDock = _loadingDock });
        EmitEvent("AGV_SWAP", detail: "빈 팔레트 배치·차량 이탈 완료", to: dock);
    }

    private void ReleaseDockSwap(string dock)
    {
        pendingMes.ClearLineState("dock-reservation");
        _dockReservation = null;
        _dockPaused = false;
        _dockReconnectAt = 0;
        StopRestoredSwapQueries();
        _swapDelayDetail = null;
        _swapJobs.Remove(dock);
        _swapStarted.Remove(dock);
        _blockedDocks.Remove(dock);
    }
}
