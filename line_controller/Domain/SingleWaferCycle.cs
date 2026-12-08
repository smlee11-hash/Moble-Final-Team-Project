using Moble.LineContracts;

namespace LineController;

internal enum InspectionVerdict { Ok, Ng, Unknown }
internal enum PusherReturn { Unknown, Estimated, Confirmed }
internal enum PickupDecision { WaitingForInput, LineStopped, IdentityUnconfirmed, InspectionNotOk, SlotUnavailable, AlreadyRequested, Requested }

internal sealed record WaferInspection(
    string Id, string SessionId, int PassSeq, int? DiscNo, InspectionVerdict Verdict,
    string? MarkFrame = null, IReadOnlyList<MarkTarget>? MarkTargets = null);
internal sealed record WaferArrival(string Id, int? DiscNo);
internal sealed record PickupRequest(string CmdId, string ArrivalId, string Slot, double TargetAngleDeg);
internal sealed record WaferLot(string Number, int RecipeVersion, int? RecipeId = null);

internal sealed class SingleWaferCycle(
    string cycleId, string inspectionSessionId, int lastPassSeq, LoadingSlot slot,
    IReadOnlySet<string>? completedArrivalIds = null, WaferLot? lot = null)
{
    public string FeedCmdId { get; } = $"{cycleId}-feed";
    public string CycleId { get; } = cycleId;
    public WaferLot? Lot { get; } = lot;
    public bool ExitPassed { get; private set; }
    public bool FeedCompleted { get; private set; }
    public PusherReturn ReturnState { get; private set; }
    public WaferInspection? Inspection { get; private set; }
    public long ExitConfirmedAt { get; private set; }
    public long InspectionReceivedAt { get; private set; }
    public WaferArrival? Arrival { get; private set; }
    public PickupRequest? Pickup { get; private set; }
    public bool RobotTransferObserved { get; private set; }
    public bool IdentityAmbiguous => _ambiguousIdentity;
    public bool HasConflictingDiscNumbers =>
        Inspection?.DiscNo is int inspected && Arrival?.DiscNo is int arrived && inspected != arrived;
    public bool LoadingCompleted { get; private set; }
    public RejectWaferCycle? Reject { get; private set; }
    public bool OperatorDischargeRecorded { get; set; }
    public bool ClampRemovalRecorded { get; set; }
    public bool Removed { get; private set; }
    public bool Completed => LoadingCompleted || Removed || Reject?.Completed == true;

    private bool _feedRequested;
    private bool _ambiguousIdentity;
    private bool _slotAvailable;
    private bool _inspectionRecoveryPending;

    public bool TryRequestFeed(RunState runState, bool mainPulseOutput, bool feederReady)
    {
        if (_feedRequested || runState != RunState.Running || !mainPulseOutput || !feederReady)
            return false;

        // 원판 번호는 아직 모른다. R1은 FEED의 명령 ID로 한 장의 작업을 먼저 열어 둔다.
        _feedRequested = true;
        return true;
    }

    public void ReportFeedExit(string cmdId, long confirmedAt = 0)
    {
        if (_feedRequested && cmdId == FeedCmdId)
        {
            ExitPassed = true;
            if (ExitConfirmedAt == 0)
                ExitConfirmedAt = confirmedAt;
        }
    }

    public void ReportFeedDone(string cmdId, bool exitPassed, bool pusherOutput, PusherReturn returnState)
    {
        if (!_feedRequested || cmdId != FeedCmdId || FeedCompleted)
            return;

        // R2의 DONE에도 출구 IR 통과 결과가 들어온다. 시간으로 계산한 복귀는 추정값으로 기록한다.
        ExitPassed |= exitPassed;
        ReturnState = returnState;
        FeedCompleted = IsFeedComplete(ExitPassed, pusherOutput, returnState);
    }

    public static bool IsFeedComplete(bool exitPassed, bool pusherOutput, PusherReturn returnState) =>
        exitPassed && !pusherOutput && returnState != PusherReturn.Unknown;

    public void ReportInspection(WaferInspection inspection, long receivedAt = 0)
    {
        // CAM1은 투입 직전 조회한 세션과 통과 순번 이후의 검사 결과만 현재 작업에 연결한다.
        if (!_feedRequested || Completed || _inspectionRecoveryPending || Pickup is not null || Reject is not null ||
            inspection.SessionId != inspectionSessionId || inspection.PassSeq <= lastPassSeq)
            return;

        if (Inspection is { } previous)
        {
            _ambiguousIdentity |= previous.Id != inspection.Id || previous.PassSeq != inspection.PassSeq ||
                previous.DiscNo != inspection.DiscNo || previous.Verdict != inspection.Verdict ||
                previous.MarkFrame != inspection.MarkFrame ||
                !(previous.MarkTargets ?? []).SequenceEqual(inspection.MarkTargets ?? []);
            return;
        }

        Inspection = inspection;
        InspectionReceivedAt = receivedAt;
    }

    public void ReportArrival(WaferArrival arrival)
    {
        if (!_feedRequested || Completed || Pickup is not null || Reject is not null || completedArrivalIds?.Contains(arrival.Id) == true)
            return;

        if (Arrival is { } previous)
        {
            _ambiguousIdentity |= previous != arrival;
            return;
        }

        Arrival = arrival;
    }

    public void ReportSlotState(string slotId, SlotObservation observation, bool? palletPresent)
    {
        if (!_inspectionRecoveryPending && slotId == slot.SlotId)
            _slotAvailable = palletPresent == true && observation == SlotObservation.Empty;
    }

    public PickupDecision TryRequestPickup(RunState runState, double targetAngleDeg)
    {
        if (Pickup is not null || Reject is not null)
            return PickupDecision.AlreadyRequested;
        if (runState is not (RunState.Running or RunState.Draining))
            return PickupDecision.LineStopped;
        if (Completed || _inspectionRecoveryPending || !FeedCompleted ||
            Inspection is not { } inspection || Arrival is not { } arrival)
            return PickupDecision.WaitingForInput;
        if (_ambiguousIdentity || inspection.DiscNo is null || inspection.DiscNo != arrival.DiscNo)
            return PickupDecision.IdentityUnconfirmed;
        if (inspection.Verdict != InspectionVerdict.Ok)
            return PickupDecision.InspectionNotOk;

        // R4가 적재함과 빈 칸을 확인한 뒤에만 R1이 그 칸을 예약하고 PICK_OK를 보낸다.
        string cmdId = $"{CycleId}-pick";
        if (!_slotAvailable || !slot.TryReserve(cmdId, inspection.DiscNo))
            return PickupDecision.SlotUnavailable;

        Pickup = new PickupRequest(cmdId, arrival.Id, slot.SlotId, targetAngleDeg);
        return PickupDecision.Requested;
    }

    public RejectWaferCycle? TryRequestRejectPickup(RunState runState, bool beltStopped, bool loadPositionClear, bool penClear)
    {
        if (Completed || Pickup is not null || Reject is not null || runState is not (RunState.Running or RunState.Draining) ||
            _inspectionRecoveryPending || !FeedCompleted || _ambiguousIdentity || !beltStopped || !loadPositionClear || !penClear ||
            Inspection is not { } inspection || Arrival is not { } arrival || inspection.Verdict == InspectionVerdict.Ok)
            return null;

        // 한 장씩 추적하는 시험에서 UNKNOWN의 미판독 번호는 허용한다. 서로 다른 번호는 이송을 보류한다.
        if (inspection.DiscNo is int inspected && arrival.DiscNo is int arrived && inspected != arrived)
            return null;

        if (inspection.Verdict == InspectionVerdict.Ng &&
            (inspection.DiscNo is null || inspection.DiscNo != arrival.DiscNo ||
             inspection.MarkFrame != "sticker-v0.2" || inspection.MarkTargets is not { Count: > 0 } targets ||
             targets.Any(target => !target.IsValid)))
            return null;

        Reject = new RejectWaferCycle(CycleId, inspection, arrival);
        return Reject;
    }

    public void ReportRobotTransfer(string cmdId)
    {
        // R4가 같은 이송 명령을 수행 중이라고 보고하면 화면에서 이송 구간을 표시한다.
        if (!Completed && (Pickup?.CmdId == cmdId || Reject?.Pickup.CmdId == cmdId))
            RobotTransferObserved = true;
    }

    public void ReportRobotReturned(string cmdId)
    {
        if (Pickup?.CmdId != cmdId || LoadingCompleted)
            return;

        slot.ReportRobotReturned(cmdId);
        LoadingCompleted = slot.State == LoadingSlotState.Occupied;
    }

    public void ReportLoadingVerification(string cmdId, string slotId, SlotObservation observation, SlotAngle angle)
    {
        if (Pickup?.CmdId != cmdId || LoadingCompleted)
            return;

        slot.ReportCameraObservation(cmdId, slotId, observation, angle);
        LoadingCompleted = slot.State == LoadingSlotState.Occupied;
    }

    public void HoldTransferAfterCam1Loss()
    {
        // 이미 R4로 보낸 이송은 추적을 유지한다. 이송 전이면 원판을 다시 대조할 때까지 보류한다.
        if (!Completed && Pickup is null && Reject is null)
        {
            _inspectionRecoveryPending = true;
            _slotAvailable = false;
        }
    }

    public bool TryReconcileInspection(WaferArrival observedArrival)
    {
        // 재접속 후 CAM3가 같은 도착 건의 원판을 다시 확인해야 보관 중인 CAM1 결과를 쓸 수 있다.
        if (!_inspectionRecoveryPending || !FeedCompleted || _ambiguousIdentity ||
            Inspection?.DiscNo is not int discNo || Arrival != observedArrival || observedArrival.DiscNo != discNo)
            return false;

        _inspectionRecoveryPending = false;
        return true;
    }

    public bool TryConfirmRemovalAfterCam1Loss()
    {
        // 호출 전에 작업자가 해당 원판을 찾아 라인에서 제거했는지 확인한다.
        if (!_inspectionRecoveryPending || !FeedCompleted)
            return false;

        Removed = true;
        _inspectionRecoveryPending = false;
        return true;
    }

    public void ReportPickupFailed(string cmdId)
    {
        if (Pickup?.CmdId == cmdId && !Completed)
            slot.ReportPickupFailed(cmdId);
    }

    public void ReportPlacementVerificationInterrupted()
    {
        if (Pickup is { } pick && !Completed)
            slot.ReportPlacementVerificationInterrupted(pick.CmdId);
    }

    public SlotObservation? FailedPickupSlotObservation =>
        Pickup is { } pick ? slot.FailedPickupObservation(pick.CmdId) : null;

    // R1-40: 저장을 확정하기 전에 상태를 바꾸지 않고 제거 가능 여부만 본다.
    public bool CanConfirmRemovalAfterPickupFailure(string cmdId) =>
        Pickup?.CmdId == cmdId && !Completed && FailedPickupSlotObservation == SlotObservation.Empty;

    public bool CanConfirmRemovalBeforeTransfer => _feedRequested && !Completed && Pickup is null && Reject is null;

    public bool CanConfirmRemovalAtAuxEntry => !Completed && Reject is { AtAuxEntry: true, RobotHandoffComplete: true };

    public bool CanCloseAuxRecovery(bool handoffKnown) =>
        !Completed && Reject is not null && !(handoffKnown && !Reject.RobotHandoffComplete);

    public bool TryConfirmRemovalAfterPickupFailure(string cmdId, bool robotClear, bool gripperEmpty, bool waferRemoved)
    {
        // R4의 로봇 복귀와 별개로 복구 시점의 안전 위치, 빈 그리퍼, 원판 제거를 확인한다.
        if (Pickup?.CmdId != cmdId || Completed || !robotClear || !gripperEmpty || !waferRemoved ||
            !slot.TryReleaseFailedPickup(cmdId))
            return false;

        Removed = true;
        return true;
    }

    public bool TryConfirmRemovalBeforeTransfer()
    {
        // R1이 정지 및 현장 제거를 확인한 뒤, 다른 장비가 이송을 시작하기 전의 건만 닫는다.
        if (!_feedRequested || Completed || Pickup is not null || Reject is not null)
            return false;
        Removed = true;
        return true;
    }

    public bool TryConfirmRemovalAtAuxEntry()
    {
        if (Completed || Reject is not { AtAuxEntry: true, RobotHandoffComplete: true })
            return false;

        Removed = true;
        return true;
    }

    public bool TryCloseAuxRecovery(bool handoffKnown)
    {
        // 확인된 현장 조치로 원판 추적을 닫는다. IR 수거 성공이나 보조 벨트 전체 비움을 대신 보고하지 않는다.
        if (Completed || Reject is null || (handoffKnown && !Reject.RobotHandoffComplete))
            return false;
        Removed = true;
        return true;
    }
}
