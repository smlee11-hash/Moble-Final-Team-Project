namespace LineController;

internal sealed class R2DisconnectedException(string message) : IOException(message);

internal interface IIntegratedR2
{
    bool? TransportConnected => null;
    R2Reply State(CancellationToken token, TimeSpan? responseTimeout = null);
    R2Reply? QueryPrevious(string targetCmdId, CancellationToken token) => null;
    R2Reply Execute(string id, string command, CancellationToken token);
    Task<R2Reply> ExecuteAsync(string id, string command, CancellationToken token) =>
        Task.FromResult(Execute(id, command, token));
    Task<R2Reply> ExecuteClampAsync(string id, string command, CancellationToken token) =>
        ExecuteAsync(id, command, token);
    Task<R2Reply> SetInspectionDisplayAsync(string id, int displaySeq, string state, long? usbSession,
        CancellationToken token);
    R2Reply SetMainBeltSpeed(string id, int speedMmPerSecond, CancellationToken token);
    bool TryApplyRecipe(string lotNo, int recipeId, int recipeVersion, double beltSpeedMmPerSecond,
        CancellationToken token, TimeSpan? responseTimeout = null);
}
