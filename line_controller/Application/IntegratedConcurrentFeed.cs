using System.Diagnostics;
using Moble.LineContracts;

namespace LineController;

internal sealed partial class IntegratedLine
{
    private SingleWaferCycle? _auxEntryWafer;
    private DateTimeOffset _auxEntryProgress;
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
        WaferForRobotCommand(id) is { } transfer && (transfer == _palletWafer || transfer == _auxiliaryWafer || transfer == _auxEntryWafer) &&
        _dockReservation?.GrantedRequestId is null && !_dockPaused && HasFreshPickupClearance;

    private void TransferClearPickupForOverlap()
    {
        if (!allowConcurrentFeed || _state != RunState.Running ||
            Wafer is not { Completed: false } wafer)
            return;

        // R4가 이번 이송을 수행한다고 답한 뒤의 새 CAM3 비움만 다음 장의 근거로 사용한다.
        bool pickupCleared = RobotCommandFor(wafer) is { } id && id == _activeRobotCommand && HasFreshPickupClearance;
        bool legacyMarking = CanRequestRobotPickup && wafer.Reject?.IsMarking == true;
        bool rear = wafer.Reject is not null && _auxiliaryWafer is not null;
        if (wafer.Pickup is not null ? _palletWafer is not null : rear && _auxEntryWafer is not null)
            return;
        bool placed = rear && wafer.Reject is { RobotHandoffComplete: true } && RobotAtStandby &&
            !_stationOccupied && _stationEmptyAt > _robotCommandChangedAt &&
            Stopwatch.GetElapsedTime(_stationEmptyAt) < DeviceReplyLifetime;
        if ((!pickupCleared && !legacyMarking && !placed) || _sequence?.DetachForOverlap(pickupCleared || placed) != wafer)
            return;

        if (wafer.Pickup is not null)
        {
            _palletWafer = wafer;
            _palletProgress = _cycleProgress;
        }
        else if (rear)
        {
            _auxEntryWafer = wafer;
            _auxEntryProgress = _cycleProgress;
        }
        else
        {
            _auxiliaryWafer = wafer;
            _auxiliaryProgress = _cycleProgress;
        }
        log.Write(pickupCleared ? "overlap-pickup-clear" : "overlap-marking", new { wafer.CycleId });
    }

    // 앞 NG는 마킹과 펜 복귀, 고정부 열림을 마친 뒤에만 입구에 다음 NG를 받는다.
    private bool RearNgWaitingAtPickup(SingleWaferCycle? wafer) =>
        allowConcurrentFeed && _ngExitReported && _auxEntryWafer is null && _palletWafer is null &&
        _auxiliaryWafer?.Reject?.MarkParked == true &&
        wafer is { Completed: false, FeedCompleted: true, IdentityAmbiguous: false, Reject: null,
            Arrival.DiscNo: int arrived, Inspection: { DiscNo: int inspected, Verdict: InspectionVerdict.Ng,
                MarkFrame: "sticker-v0.2", MarkTargets: { Count: > 0 } targets } } &&
        arrived == inspected && targets.All(target => target.IsValid) && HasFreshAuxClearance &&
        _r2Observed is { NgExitCount: >= 0, NgExitBlocked: false };

    private bool CanLoadRearNg(SingleWaferCycle wafer) =>
        RearNgWaitingAtPickup(wafer) && CanRequestRobotPickup && Ready("r5") && _plotterParked;

    private SingleWaferCycle? RearNg => _auxEntryWafer ??
        (_auxiliaryWafer is not null && Wafer?.Reject is { } ? Wafer : null);

    private bool HasAuxiliaryPredecessor(SingleWaferCycle wafer) =>
        wafer != _auxiliaryWafer && wafer == RearNg;

    private bool TryAdvanceSharedDischarge(SingleWaferCycle wafer, RejectWaferCycle reject, bool isRear, CancellationToken token)
    {
        if (!reject.MarkParked)
            return true;

        string? rearTransfer = null;
        var rear = wafer == _auxiliaryWafer ? RearNg : null;
        if (wafer == _auxiliaryWafer && rear is null && RearNgWaitingAtPickup(Wafer))
            return true;
        if (rear?.Reject is { AtAuxEntry: true } entry)
        {
            // R4 이탈과 새 R2 시작 IR 점유를 보고 나서 두 원판을 같은 AUX_RUN으로 움직인다.
            if (!entry.RobotHandoffComplete || !RobotAtStandby ||
                _r2Observed is not { AuxLoadOccupied: true, AuxPulseOutput: false, Fault: null } ||
                _r2ClearanceSample <= _robotCommandChangedAt ||
                Stopwatch.GetElapsedTime(_r2ClearanceSample) >= DeviceReplyLifetime)
                return true;
            rearTransfer = entry.TryStartTransfer(_penClear);
            if (rearTransfer is null)
                return true;
        }
        if (!isRear && !WatchNgExit(wafer, token))
            return false;
        if (reject.TryStartDischarge() is { } discharge)
            StepAux(wafer, reject, discharge, true, token);
        if (rearTransfer is not null && rear?.Reject is { } following)
            ConfirmAuxOutput(rear, following, rearTransfer, run: true);
        return true;
    }

    private void ReleaseAuxiliaryHead(SingleWaferCycle wafer)
    {
        if (wafer != _auxiliaryWafer)
            return;
        _auxiliaryWafer = _auxEntryWafer;
        _auxiliaryProgress = _auxEntryProgress;
        _auxEntryWafer = null;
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
