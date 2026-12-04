using System.Diagnostics;
using Moble.LineContracts;

namespace LineController;

internal sealed partial class IntegratedLine
{
    private SingleWaferCycle? _palletWafer;
    private DateTimeOffset _palletProgress;
    private LoadingSlot? _nextSlotDuringTransfer;

    private static string? RobotCommandFor(SingleWaferCycle? wafer) =>
        wafer?.Pickup?.CmdId ?? wafer?.Reject?.Pickup.CmdId;

    private SingleWaferCycle? WaferForRobotCommand(string? cmdId) => cmdId is null
        ? null : ActiveWafers.FirstOrDefault(wafer => RobotCommandFor(wafer) == cmdId);

    private bool AvailableFeedSlot(LoadingSlot slot) =>
        slot.State == LoadingSlotState.Empty && !_blockedDocks.Contains(slot.SlotId[..1]);

    private bool HasFreshPickupClearance =>
        !_stationOccupied && _stationEmptyAt > _robotCommandChangedAt &&
        _activeRobotBusyAt != 0 && _stationEmptyAt > _activeRobotBusyAt &&
        Stopwatch.GetElapsedTime(_stationEmptyAt) < DeviceReplyLifetime;

    private bool CanFeedWhileRobotTransfers() =>
        allowConcurrentFeed && _activeRobotCommand is { } id &&
        WaferForRobotCommand(id) is { } transfer && (transfer == _palletWafer || transfer == _auxiliaryWafer) &&
        _dockReservation?.GrantedRequestId is null && !_dockPaused && HasFreshPickupClearance;

    private void TransferClearPickupForOverlap()
    {
        if (!allowConcurrentFeed || _state != RunState.Running ||
            Wafer is not { Completed: false } wafer)
            return;

        // R4가 이번 이송을 수행한다고 답한 뒤의 새 CAM3 비움만 다음 장의 근거로 사용한다.
        bool pickupCleared = RobotCommandFor(wafer) is { } id && id == _activeRobotCommand && HasFreshPickupClearance;
        bool legacyMarking = CanRequestRobotPickup && wafer.Reject?.IsMarking == true;
        if (wafer.Pickup is not null ? _palletWafer is not null : _auxiliaryWafer is not null)
            return;
        if ((!pickupCleared && !legacyMarking) || _sequence?.DetachForOverlap(pickupCleared) != wafer)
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
        log.Write(pickupCleared ? "overlap-pickup-clear" : "overlap-marking", new { wafer.CycleId });
    }

    private bool WaitingForEarlierWafer(SingleWaferCycle wafer) =>
        wafer is { Completed: false, FeedCompleted: true, Pickup: null, Reject: null, IdentityAmbiguous: false,
            Arrival.DiscNo: int arrived, Inspection.DiscNo: int inspected } && arrived == inspected &&
        (_activeRobotCommand is not null || _palletWafer is not null ||
            (_auxiliaryWafer is not null && wafer.Inspection.Verdict != InspectionVerdict.Ok));

    private TimeSpan ProgressTimeout(SingleWaferCycle wafer)
    {
        // 실측 기준 25 mm/s보다 느린 레시피는 받침 도착 감시만 늘린다. 실제 투입 허가는 센서와 장비 신호로 판단한다.
        const int referenceSpeed = 25;
        if (!allowConcurrentFeed || wafer != Wafer || wafer.Arrival is not null ||
            _appliedLot is not { } lot || ReadDeviceRecipe(lot) is not { BeltSpeed: > 0 and < referenceSpeed } recipe)
            return WaferProgressTimeout;
        return TimeSpan.FromSeconds(Math.Ceiling(WaferProgressTimeout.TotalSeconds * referenceSpeed / recipe.BeltSpeed));
    }

    private bool AdvancePalletTransfer(CancellationToken token)
    {
        RecordFinishedPallet();
        if (_palletWafer is null || DateTimeOffset.UtcNow - _palletProgress <= WaferProgressTimeout)
            return true;
        Alarm("로봇 복귀 또는 CAM3 적재 확인을 제한 시간 안에 받지 못했습니다.", token);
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
