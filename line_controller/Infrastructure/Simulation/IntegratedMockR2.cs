namespace LineController;

internal sealed class IntegratedMockR2(bool ready, bool startSucceeds) : IIntegratedR2
{
    private bool _main;
    private bool _aux;

    public R2Reply State(CancellationToken token, TimeSpan? responseTimeout = null) =>
        new(null, "STATE", null, null, null, null, null, false, false,
            ready ? "ESTIMATED" : "UNKNOWN", _main, _aux, null, null, null, null);

    public R2Reply Execute(string id, string command, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Console.WriteLine($"[모의 R2] {command} · {id}");
        var state = State(token) with { CmdId = id, Type = null, Status = "DONE" };
        switch (command)
        {
            case "MAIN_RUN":
            case "MAIN_STOP":
                _main = command == "MAIN_RUN" && startSucceeds;
                return state with { Belt = "MAIN", PulseOutput = _main };
            case "AUX_RUN":
            case "AUX_STOP":
                _aux = command == "AUX_RUN";
                return state with { Belt = "AUX", PulseOutput = _aux };
            case "FEED" when ready && _main:
                return state with { ExitPassed = true };
            default:
                throw new InvalidOperationException($"모의 R2에서 {command}을 실행할 수 없습니다.");
        }
    }
}
