namespace LineController;

internal interface IMainBelt
{
    bool IsReady { get; }
    Task<bool> StartAsync(CancellationToken cancellationToken);
}
