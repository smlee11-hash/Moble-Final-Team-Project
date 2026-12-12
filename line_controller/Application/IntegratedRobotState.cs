using System.Diagnostics;
using System.Text.Json;

namespace LineController;

internal sealed partial class IntegratedLine
{
    private sealed record RobotState(long RequestedAt, DateTimeOffset ValidUntil, bool Healthy, bool Ready, bool? Busy,
        bool AtStandby, string? ActiveCmdId, bool GripperEmpty);

    private RobotState? _robotState;
    private string? _activeRobotCommand;
    private long _robotCommandChangedAt;

    // 현장 복구와 정지 상태에서의 점검에는 기존 도크 안전 확인을 적용한다.
    private bool CanRequestRobotPickup => _dockReservation?.GrantedRequestId is null && !_dockPaused && RobotAtStandby;
    private bool CanRequestAutomaticPickup => !DockRecoveryBlocksAutomaticMotion && RobotAtStandby;

    private bool RobotAtStandby =>
        _activeRobotCommand is null &&
        _robotState is { Healthy: true, Ready: true, Busy: false, AtStandby: true, ActiveCmdId: null } state &&
        state.RequestedAt >= _robotCommandChangedAt && state.ValidUntil > DateTimeOffset.UtcNow;

    private void ReportRobotState(JsonElement body, long requestedAt, DateTimeOffset receivedAt, long receivedTimestamp)
    {
        // 픽업 송신이나 DONE 전에 보낸 조회는 그 뒤의 작업 상태를 확인하는 근거로 쓰지 않는다.
        if (requestedAt < _robotCommandChangedAt)
            return;

        if (body.Str("status") == "ERR" || !body.TryGetProperty("activeCmdId", out var activeId) ||
            activeId.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
        {
            _robotState = null;
            return;
        }

        bool? busy = body.TryGetProperty("busy", out var value) ? value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        } : null;
        _robotState = new(requestedAt, receivedAt + DeviceReplyLifetime, body.IsTrue("healthy"), body.IsTrue("ready"),
            busy, body.IsTrue("atStandby"), activeId.GetString(), body.IsTrue("gripperEmpty"));
        if (_robotState is { Healthy: true, Busy: true, ActiveCmdId: { } runningCommand } &&
            runningCommand == _activeRobotCommand)
        {
            if (_pickupClearance is { Busy: null } pickup && pickup.CommandId == runningCommand)
                pickup.Busy = ReadRobotObservation(body, receivedTimestamp);
            WaferForRobotCommand(runningCommand)?.ReportRobotTransfer(runningCommand);
        }
    }

    private void InvalidateRobotSlots()
    {
        // 신규 이송 준비 여부와 CAM3 관측의 유효성은 별개다.
        // 작업 ID 불일치는 이송을 보류하는 근거이며 빈칸 관측을 삭제하는 근거로 사용하지 않는다.
        bool unhealthy = _robotState is { Healthy: false };
        bool expired = _linkObservations.TryGetValue("r4", out var observation) &&
            DateTimeOffset.UtcNow - observation.SeenAt >= DeviceReplyLifetime;
        if (_camSlots.Count == 0 || (!unhealthy && !expired))
            return;

        log.Write("r4-slots-invalidated", new
        {
            reason = unhealthy ? "UNHEALTHY" : "REPLY_EXPIRED", count = _camSlots.Count,
        });
        _camSlots.Clear();
    }

    private void SetRobotCommand(string? id)
    {
        _activeRobotCommand = id;
        _robotCommandChangedAt = Stopwatch.GetTimestamp();
        if (id is not null)
        {
            _pickupClearance = allowConcurrentFeed && WaferForRobotCommand(id) is { } wafer
                ? new(wafer.CycleId, id, _robotCommandChangedAt, _stationArrivalSourceAt) : null;
            _pickupFeedWait = null;
        }
        else if (_pickupClearance is { Done: null })
            _pickupClearance = null;
        // 이송 중 CAM3가 가려져도 다음 공급용 빈칸 후보는 픽업 요청부터 20초간 기억한다.
        // 실제 적재에는 여전히 CAM3의 최신 빈칸 보고를 사용한다.
        if (id is not null)
        {
            _nextSlotDuringTransfer = allowConcurrentFeed ? FindFeedSlot() : null;
            _nextSlotObservationExpires = _nextSlotDuringTransfer is not null
                ? DateTimeOffset.UtcNow.AddSeconds(20) : default;
        }
        else if (_pickupClearance is null)
            _nextSlotDuringTransfer = null;
    }

    private (string Code, string Reason)? RobotFault()
    {
        if (_robotState is not { } state || state.ValidUntil <= DateTimeOffset.UtcNow)
            return ("COMM_LOST", "R4 로봇·CAM3의 최신 상태 응답을 받지 못했습니다.");
        if (!state.Healthy)
            return ("R4_UNHEALTHY", "R4 로봇 또는 CAM3 상태가 정상으로 확인되지 않았습니다.");

        // R4가 실제 수행 중이라고 답한 작업만 대조한다. 복귀 상태가 DONE보다 먼저 오면 DONE을 기다린다.
        string? activeRobotId = _manualDeviceCommand is { Device: "r4" } manual ? manual.Id : _activeRobotCommand;
        if (state.RequestedAt >= _robotCommandChangedAt &&
            ((state.Busy == true || state.ActiveCmdId is not null) &&
             (activeRobotId is null || state.ActiveCmdId != activeRobotId || state.Busy != true)))
            return ("R4_COMMAND_MISMATCH", "R4가 보고한 이송 명령 ID가 R1 기록과 일치하지 않습니다.");

        if (_activeRobotCommand is not null && Stopwatch.GetElapsedTime(_robotCommandChangedAt) > WaferProgressTimeout)
            return ("R4_RESULT_TIMEOUT", "R4 이송의 DONE을 제한 시간 안에 받지 못했습니다.");

        return null;
    }
}
