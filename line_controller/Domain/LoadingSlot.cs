namespace LineController;

internal enum LoadingSlotState { Empty, Reserved, Occupied }
internal enum SlotObservation { Unknown, Empty, Occupied }
internal enum SlotAngle { Unknown, Ok, Ng }

internal sealed class LoadingSlot(string slotId)
{
    private string? _activeCommand;
    private bool _robotReturned;
    private bool _pickupFailed;
    private int? _reservedDiscNo;
    private SlotObservation _observation;
    private SlotAngle _observedAngle;

    public string SlotId { get; } = slotId;
    public LoadingSlotState State { get; private set; }
    public SlotAngle Angle { get; private set; }
    public int? DiscNo { get; private set; }

    public bool TryReserve(string cmdId, int? discNo = null)
    {
        if (State != LoadingSlotState.Empty || string.IsNullOrWhiteSpace(cmdId))
            return false;

        _activeCommand = cmdId;
        _reservedDiscNo = discNo;
        _robotReturned = false;
        _pickupFailed = false;
        _observation = SlotObservation.Unknown;
        _observedAngle = SlotAngle.Unknown;
        State = LoadingSlotState.Reserved;
        return true;
    }

    public void ReportRobotReturned(string cmdId)
    {
        if (!MatchesReservation(cmdId))
            return;

        _robotReturned = true;
        TryComplete();
    }

    public void ReportCameraObservation(string cmdId, string slotId, SlotObservation observation, SlotAngle angle)
    {
        // R4의 CAM3 결과는 이 칸을 예약한 작업과 대조한다. 가림이나 빈 칸 보고만으로 예약을 해제하지 않는다.
        if (SlotId != slotId || !MatchesReservation(cmdId))
            return;

        _observation = observation;
        _observedAngle = angle;
        TryComplete();
    }

    public void ReportPickupFailed(string cmdId)
    {
        if (!MatchesReservation(cmdId) || _pickupFailed)
            return;

        _pickupFailed = true;
        _observation = SlotObservation.Unknown;
    }

    public void ReportPlacementVerificationInterrupted(string cmdId)
    {
        // R4 복귀를 받은 미완료 이송만 제거 복구 대상으로 전환한다. 이후 같은 ID의 새 CAM3 비움이 필요하다.
        if (_robotReturned)
            ReportPickupFailed(cmdId);
    }

    public SlotObservation? FailedPickupObservation(string cmdId) =>
        MatchesReservation(cmdId) && _pickupFailed ? _observation : null;

    public bool TryReleaseFailedPickup(string cmdId)
    {
        // 픽업 실패 이후 CAM3가 목표 칸을 새로 보고해야 슬롯을 재사용할 수 있다.
        if (FailedPickupObservation(cmdId) != SlotObservation.Empty)
            return false;

        State = LoadingSlotState.Empty;
        _activeCommand = null;
        _reservedDiscNo = null;
        return true;
    }

    private bool MatchesReservation(string cmdId) =>
        State == LoadingSlotState.Reserved && _activeCommand == cmdId;

    private void TryComplete()
    {
        if (_pickupFailed || !_robotReturned || _observation != SlotObservation.Occupied)
            return;

        // 지정 칸의 점유가 확인되면 각도 판정을 별도 결과로 남기고 적재를 완료한다.
        State = LoadingSlotState.Occupied;
        DiscNo = _reservedDiscNo;
        Angle = _observedAngle;
        _activeCommand = null;
        _reservedDiscNo = null;
    }
}
