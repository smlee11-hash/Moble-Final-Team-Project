namespace LineController;

internal interface IIntegratedR2
{
    R2Reply State(CancellationToken token, TimeSpan? responseTimeout = null);
    R2Reply Execute(string id, string command, CancellationToken token);
}
