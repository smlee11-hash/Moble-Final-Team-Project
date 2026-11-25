namespace LineController;

internal sealed class IntegratedSerialR2(R2SerialSession session) : IIntegratedR2
{
    public R2Reply State(CancellationToken token, TimeSpan? responseTimeout = null) =>
        session.Query(null, token, responseTimeout);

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
