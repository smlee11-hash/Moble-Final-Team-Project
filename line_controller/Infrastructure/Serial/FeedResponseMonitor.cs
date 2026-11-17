namespace LineController;

internal enum FeedTimeoutAction { Wait, ResendSameId, QueryStatus }

internal sealed class FeedResponseMonitor(
    SingleWaferCycle cycle, TimeSpan sentAt, TimeSpan ackTimeout, TimeSpan doneTimeout, bool deviceDeduplicates)
{
    private TimeSpan _deadline = sentAt + ackTimeout;
    private bool _acknowledged;
    private bool _retried;
    private bool _statusRequested;
    private bool _connectionLost;

    public void ReportAck(string cmdId, TimeSpan receivedAt)
    {
        if (cmdId != cycle.FeedCmdId || _acknowledged || cycle.FeedCompleted)
            return;

        _acknowledged = true;
        _deadline = receivedAt + doneTimeout;
    }

    public FeedTimeoutAction CheckTimeout(TimeSpan now, bool connected)
    {
        if (!connected)
        {
            _connectionLost = true;
            _statusRequested = false;
            return FeedTimeoutAction.Wait;
        }

        if (cycle.FeedCompleted || _statusRequested || (!_connectionLost && now < _deadline))
            return FeedTimeoutAction.Wait;

        // R2가 같은 ID의 재실행을 막을 수 있을 때만 수신 확인이 없는 FEED를 한 번 재전송한다.
        if (!_connectionLost && !_acknowledged && !_retried && deviceDeduplicates)
        {
            _retried = true;
            _deadline = now + ackTimeout;
            return FeedTimeoutAction.ResendSameId;
        }

        // 완료 응답 유실은 기존 요청의 결과 조회로 확인한다. 공급기를 다시 밀지 않는다.
        _statusRequested = true;
        return FeedTimeoutAction.QueryStatus;
    }
}
