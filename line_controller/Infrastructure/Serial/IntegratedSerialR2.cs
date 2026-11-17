namespace LineController;

internal sealed class IntegratedSerialR2(R2SerialSession session) : IIntegratedR2
{
    public R2Reply State(CancellationToken token, TimeSpan? responseTimeout = null) =>
        session.Query(null, token, responseTimeout);

    public R2Reply Execute(string id, string command, CancellationToken token)
    {
        try
        {
            return session.Execute(id, command, token);
        }
        catch (TimeoutException) when (command == "FEED")
        {
            var state = session.Query(id, token);
            if (state.TargetStatus != "DONE" || !state.FeederReady)
                throw new InvalidOperationException($"공급 결과 미확인 · {id} · {state.TargetStatus}");
            return state;
        }
    }
}
