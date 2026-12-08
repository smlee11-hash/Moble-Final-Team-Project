namespace LineController;

internal sealed class IntegratedSerialR2(R2SerialSession session) : IIntegratedR2
{
    public bool? TransportConnected => session.TransportConnected;
    public event Action<R2Reply>? StopButtonChanged
    {
        add => session.AddStopButtonHandler(value);
        remove => session.RemoveStopButtonHandler(value);
    }

    public R2Reply State(CancellationToken token, TimeSpan? responseTimeout = null) =>
        session.Query(null, token, responseTimeout);

    public R2Reply SoftwareStopState(CancellationToken token) => session.SoftwareStopState(token);

    public R2Reply QueryPrevious(string targetCmdId, CancellationToken token) =>
        session.Query(targetCmdId, token, TimeSpan.FromMilliseconds(500));

    public R2Reply SetMainBeltSpeed(string id, int speedMmPerSecond, CancellationToken token) =>
        session.SetMainBeltSpeed(id, speedMmPerSecond, token);

    public bool TryApplyRecipe(string lotNo, int recipeId, int recipeVersion, double beltSpeedMmPerSecond,
        CancellationToken token, TimeSpan? responseTimeout = null)
    {
        // USB에서 R2의 DONE만 적용 완료로 해석한다. 단위 변환과 실제 속도 제한은 펌웨어가 맡는다.
        var reply = session.ApplyRecipe(lotNo, recipeId, recipeVersion, beltSpeedMmPerSecond, token, responseTimeout);
        return reply.LotNo == lotNo && reply.RecipeId == recipeId && reply.RecipeVersion == recipeVersion &&
            reply.MainPulseOutput != true && reply.AuxPulseOutput != true;
    }

    public R2Reply Execute(string id, string command, CancellationToken token) =>
        ExecuteAsync(id, command, token).GetAwaiter().GetResult();

    public Task<R2Reply> ExecuteClampAsync(string id, string command, CancellationToken token) =>
        session.ExecuteAsync(id, command, token, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(1500));

    public Task<R2Reply> ResetSoftwareStopAsync(string id, string stopToken, long? usbSession, CancellationToken token) =>
        session.ResetSoftwareStopAsync(id, stopToken, usbSession, token);

    public Task<R2Reply> QueryInspectionDisplaySessionAsync(long? usbSession, CancellationToken token) =>
        session.QueryInspectionDisplaySessionAsync(usbSession, token);

    public Task<R2Reply> SetInspectionDisplayAsync(string id, string lcdSessionId, int displaySeq, string state,
        long? usbSession, CancellationToken token) =>
        session.SetInspectionDisplayAsync(id, lcdSessionId, displaySeq, state, usbSession, token);

    public async Task<R2Reply> ExecuteAsync(string id, string command, CancellationToken token)
    {
        try
        {
            return await session.ExecuteAsync(id, command, token).ConfigureAwait(false);
        }
        catch (TimeoutException) when (command == "FEED")
        {
            // FEED가 이미 실행됐을 수 있어 같은 명령을 재발행하지 않고 해당 번호의 결과만 확인한다.
            var state = await session.QueryAsync(id, token).ConfigureAwait(false);
            if (state.TargetStatus != "DONE" || !state.FeederReady)
                throw new InvalidOperationException($"공급 결과 미확인 · {id} · {state.TargetStatus}");
            return state;
        }
    }
}
