namespace LineController;

internal sealed class R2DisconnectedException(string message) : IOException(message);

internal sealed class R2CommandRejectedException(string command, string id, string? reason)
    : InvalidOperationException($"R2 {command} 실패 · {reason ?? "사유 미보고"} · {id}")
{
    public string? Reason { get; } = reason;
}

internal interface IIntegratedR2
{
    bool? TransportConnected => null;
    event Action<R2Reply>? StopButtonChanged { add { } remove { } }
    R2Reply State(CancellationToken token, TimeSpan? responseTimeout = null);
    R2Reply SoftwareStopState(CancellationToken token) => throw new InvalidOperationException("R2 정지 상태 조회를 지원하지 않습니다.");
    R2Reply? QueryPrevious(string targetCmdId, CancellationToken token) => null;
    R2Reply Execute(string id, string command, CancellationToken token);
    Task<R2Reply> ExecuteAsync(string id, string command, CancellationToken token) =>
        Task.FromResult(Execute(id, command, token));
    Task<R2Reply> ExecuteClampAsync(string id, string command, CancellationToken token) =>
        ExecuteAsync(id, command, token);
    Task<R2Reply> ResetSoftwareStopAsync(string id, string stopToken, long? usbSession, CancellationToken token) =>
        Task.FromException<R2Reply>(new InvalidOperationException("R2 소프트웨어 정지 해제를 지원하지 않습니다."));
    Task<R2Reply> QueryInspectionDisplaySessionAsync(long? usbSession, CancellationToken token);
    Task<R2Reply> SetInspectionDisplayAsync(string id, string lcdSessionId, int displaySeq, string state, long? usbSession,
        CancellationToken token);
    R2Reply SetMainBeltSpeed(string id, int speedMmPerSecond, CancellationToken token);
    bool TryApplyRecipe(string lotNo, int recipeId, int recipeVersion, double beltSpeedMmPerSecond,
        CancellationToken token, TimeSpan? responseTimeout = null);
}
