namespace LineController;

internal sealed class SimulatedMainBelt(bool isReady, bool startSucceeds) : IMainBelt
{
    public bool IsReady { get; } = isReady;

    public async Task<bool> StartAsync(CancellationToken cancellationToken)
    {
        // 실제 Arduino 대신 R2의 MAIN_RUN 응답을 흉내 낸다. 대기 시간은 응답 전 재전송을 시험하기 위한 값이다.
        Console.WriteLine("[모의 R2] MAIN_RUN 요청");
        await Task.Delay(500, cancellationToken);
        return startSucceeds;
    }
}
