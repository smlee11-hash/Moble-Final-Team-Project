namespace LineController;

internal readonly record struct FeedInputs(
    bool AutomaticRunning,
    bool PickupStationEmpty,
    bool RobotClear,
    bool WaferInTransit);

internal enum FeedDecision
{
    SendFeed,
    AutomaticStopped,
    PickupStationUnavailable,
    RobotInPickupArea,
    FeedAlreadyReserved,
}

internal sealed class FeedController
{
    private bool _feedReserved;

    public FeedDecision Evaluate(FeedInputs inputs)
    {
        if (!inputs.AutomaticRunning)
            return FeedDecision.AutomaticStopped;

        if (_feedReserved || inputs.WaferInTransit)
            return FeedDecision.FeedAlreadyReserved;

        if (!inputs.PickupStationEmpty)
            return FeedDecision.PickupStationUnavailable;

        if (!inputs.RobotClear)
            return FeedDecision.RobotInPickupArea;

        // 투입을 허용한 직후에는 원판이 아직 받침에 닿지 않아 비어 있다고 보일 수 있다.
        // 이때 다음 원판을 또 요청하지 않도록 R1이 투입 자리를 먼저 예약한다.
        _feedReserved = true;
        return FeedDecision.SendFeed;
    }
}
