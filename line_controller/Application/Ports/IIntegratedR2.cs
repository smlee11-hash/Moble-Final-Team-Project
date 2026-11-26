namespace LineController;

internal interface IIntegratedR2
{
    R2Reply State(CancellationToken token, TimeSpan? responseTimeout = null);
    R2Reply Execute(string id, string command, CancellationToken token);
    R2Reply SetMainBeltSpeed(string id, int speedMmPerSecond, CancellationToken token);
    bool TryApplyRecipe(string lotNo, int recipeId, int recipeVersion, double beltSpeedMmPerSecond,
        CancellationToken token, TimeSpan? responseTimeout = null);
}
