using System.Diagnostics;
using System.Text.Json;
using Moble.LineContracts;

namespace LineController;

internal sealed partial class IntegratedLine
{
    private SingleWaferCycle? _palletWafer;
    private DateTimeOffset _palletProgress;
    private LoadingSlot? _nextSlotDuringTransfer;
    private DateTimeOffset _nextSlotObservationExpires;
    private PickupClearance? _pickupClearance;
    private DateTimeOffset? _stationArrivalSourceAt;
    private string? _pickupFeedWait;

    private sealed record RobotObservation(long ReceivedAt, DateTimeOffset? SourceAt);

    private sealed class PickupClearance(string cycleId, string commandId, long sentAt, DateTimeOffset? arrivalSourceAt)
    {
        public string CycleId { get; } = cycleId;
        public string CommandId { get; } = commandId;
        public long SentAt { get; } = sentAt;
        public DateTimeOffset? ArrivalSourceAt { get; } = arrivalSourceAt;
        public RobotObservation? Above { get; set; }
        public bool AboveInvalidated { get; set; }
        public RobotObservation? Empty { get; set; }
        public RobotObservation? Busy { get; set; }
        public RobotObservation? Done { get; set; }
    }

    private static string? RobotCommandFor(SingleWaferCycle? wafer) =>
        wafer?.Pickup?.CmdId ?? wafer?.Reject?.Pickup.CmdId;

    private SingleWaferCycle? WaferForRobotCommand(string? cmdId) => cmdId is null
        ? null : ActiveWafers.FirstOrDefault(wafer => RobotCommandFor(wafer) == cmdId);

    private bool AvailableFeedSlot(LoadingSlot slot) =>
        slot.State == LoadingSlotState.Empty && !_blockedDocks.Contains(slot.SlotId[..1]);

    private static RobotObservation ReadRobotObservation(JsonElement body, long receivedAt) =>
        new(receivedAt, body.TryGetProperty("ts", out var value) && value.ValueKind == JsonValueKind.String &&
            value.TryGetDateTimeOffset(out var sourceAt) ? sourceAt : null);

    private void ObservePickupClearance(string? type, JsonElement body, long receivedAt)
    {
        if (!allowConcurrentFeed)
            return;
        var observation = ReadRobotObservation(body, receivedAt);
        if (type == "STATION_ARRIVED")
        {
            _stationArrivalSourceAt = observation.SourceAt;
            InvalidatePickupVisionAndAbove();
        }
        else if (type == "AT_PICK_ABOVE")
        {
            // 로봇이 실제 파지·들어 올림을 끝냈다는 R4 신호다. CAM3 영상 관측값은 바꾸지 않는다.
            if (_state != RunState.Running || _pickupClearance is not { Above: null, AboveInvalidated: false, Done: null } current ||
                _activeRobotCommand != current.CommandId || body.Str("cmdId") != current.CommandId || receivedAt <= current.SentAt ||
                !IsFreshPickupObservation(observation) || observation.SourceAt is not { Offset: var offset } source ||
                offset != TimeSpan.Zero || body.Str("ts") is not { } timestamp ||
                !(timestamp.EndsWith("Z", StringComparison.Ordinal) || timestamp.EndsWith("+00:00", StringComparison.Ordinal)) ||
                (current.ArrivalSourceAt is { } arrival && source <= arrival))
                return;
            current.Above = observation;
            log.Write("pickup-above-observed", new { current.CycleId, cmdId = current.CommandId, sourceAt = source, receivedAt });
        }
        else if (type == "STATION_EMPTY" && _state == RunState.Running &&
            _pickupClearance is { } pickup && receivedAt > pickup.SentAt)
        {
            if (observation.SourceAt is { } source &&
                ((pickup.ArrivalSourceAt is { } arrival && source <= arrival) ||
                 (_stationArrivalSourceAt is { } latestArrival && source <= latestArrival) ||
                 (pickup.Empty?.SourceAt is { } prior && source <= prior)))
                return;

            pickup.Empty = observation;
            log.Write("pickup-clearance-observed", new { pickup.CycleId, cmdId = pickup.CommandId,
                receivedAt, basis = PickupSupplyEvidence()?.Basis ?? "PENDING" });
        }
    }

    private void InvalidatePickupVisionAndAbove()
    {
        if (_pickupClearance is not { } pickup)
            return;
        // 새 받침 도착이나 연결 단절 뒤에 이전 픽업의 ABOVE가 다시 도착해도 공급을 열지 않는다.
        pickup.AboveInvalidated = true;
        pickup.Above = pickup.Empty = null;
    }

    private static bool IsFreshPickupObservation(RobotObservation observation) =>
        Stopwatch.GetElapsedTime(observation.ReceivedAt) < DeviceReplyLifetime;

    private (string Basis, RobotObservation Observation)? PickupSupplyEvidence()
    {
        if (_pickupClearance is not { } pickup)
            return null;

        // ABOVE는 현재 픽업 ID로 직접 확인한다. ABOVE가 없는 경로는 기존 CAM3 비움 대조를 사용한다.
        if (pickup.Above is { } above && IsFreshPickupObservation(above))
            return ("ABOVE", above);

        if (pickup.Empty is not { } empty || _stationOccupied || !IsFreshPickupObservation(empty))
            return null;
        if (pickup.Done is { } done && EmptyFollows(empty, done))
            return ("DONE", empty);
        if (pickup.Busy is { } busy && EmptyFollows(empty, busy) &&
            (pickup.Done is not null || _activeRobotCommand == pickup.CommandId &&
                _robotState is { Healthy: true, Busy: true } robot && robot.ActiveCmdId == pickup.CommandId))
            return ("BUSY", empty);
        return null;
    }

    // 도착 순서가 뒤집히면 같은 R4 PC가 발행한 시각끼리 비교한다. 시각이 없으면 다음 비움 보고를 기다린다.
    private static bool EmptyFollows(RobotObservation empty, RobotObservation anchor) =>
        empty.SourceAt is { } observed && anchor.SourceAt is { } baseline
            ? observed > baseline
            : empty.ReceivedAt > anchor.ReceivedAt;

    private bool CanUsePickupSlotCandidate() =>
        PickupSupplyEvidence() is not null && _pickupClearance is { } pickup &&
        (pickup.Done is { } done ? Stopwatch.GetElapsedTime(done.ReceivedAt) < DeviceReplyLifetime
            : _activeRobotCommand == pickup.CommandId);

    private bool CanSupplyAfterPickup() =>
        !DockRecoveryBlocksAutomaticMotion &&
        (_pickupClearance is not null ? PickupSupplyEvidence() is not null : RobotAtStandby);

    private string? PickupSupplyWaitReason()
    {
        if (DockRecoveryBlocksAutomaticMotion)
            return "도크 교체 복구 확인 대기";
        if (_appliedLot is null || LotChangePending)
            return "활성 로트 확인 또는 로트 전환 대기";
        if (PickupSupplyEvidence() is null)
            return "현재 픽업의 ABOVE 또는 CAM3 받침 비움 확인 대기";
        if (Wafer is { Completed: false })
            return "이송 중 원판을 별도로 추적할 구간 대기";
        if (_pendingFeed is not null)
            return "공급 응답 대기";
        return !Ready("r3") || !_cam1ZoneEmpty || _cam1Session is null || _lastPassSeq < 0
            ? "CAM1 준비·검사 구역 비움 확인 대기" : null;
    }

    private void LogPickupFeedWait(string? reason)
    {
        if (reason == _pickupFeedWait)
            return;
        _pickupFeedWait = reason;
        if (reason is not null && _pickupClearance is { } pickup)
            log.Write("pickup-supply-hold", new { pickup.CycleId, cmdId = pickup.CommandId, reason });
    }

    private void TransferClearPickupForOverlap()
    {
        if (!allowConcurrentFeed || _state != RunState.Running ||
            Wafer is not { Completed: false } wafer)
            return;

        // 받침에서 분리한 원판은 계속 같은 명령 ID로 추적한다. 마킹 진입은 분리 근거로 사용하지 않는다.
        if (_pickupClearance?.CycleId != wafer.CycleId || PickupSupplyEvidence() is not { } evidence)
            return;
        if (wafer.Pickup is not null ? _palletWafer is not null : _auxiliaryWafer is not null)
            return;
        if (_sequence?.DetachForOverlap() != wafer)
            return;

        if (wafer.Pickup is not null)
        {
            _palletWafer = wafer;
            _palletProgress = _cycleProgress;
        }
        else
        {
            _auxiliaryWafer = wafer;
            _auxiliaryProgress = _cycleProgress;
        }
        log.Write("overlap-pickup-clear", new { wafer.CycleId, cmdId = RobotCommandFor(wafer), basis = evidence.Basis });
    }

    private bool WaitingForEarlierWafer(SingleWaferCycle wafer) =>
        wafer is { Completed: false, FeedCompleted: true, Pickup: null, Reject: null, IdentityAmbiguous: false,
            Arrival.DiscNo: int arrived, Inspection.DiscNo: int inspected } && arrived == inspected &&
        (_activeRobotCommand is not null || _palletWafer is not null ||
            (_auxiliaryWafer is not null && wafer.Inspection.Verdict != InspectionVerdict.Ok));

    private bool AdvancePalletTransfer(CancellationToken token)
    {
        RecordFinishedPallet();
        if (_palletWafer is null || DateTimeOffset.UtcNow - _palletProgress <= WaferProgressTimeout)
            return true;
        _palletWafer.ReportPlacementVerificationInterrupted();
        Alarm("로봇 복귀 또는 CAM3 적재 확인을 제한 시간 안에 받지 못했습니다.", token,
            "R4_PICK_FAILED", affectedWafer: _palletWafer);
        return false;
    }

    private void RecordFinishedPallet()
    {
        if (_palletWafer is not { Completed: true } wafer)
            return;
        RecordWaferCompletion(wafer);
        _palletWafer = null;
    }
}
