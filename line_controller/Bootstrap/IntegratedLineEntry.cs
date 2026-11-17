namespace LineController;

internal static class IntegratedLineEntry
{
    public static async Task<int> RunAsync(string? port)
    {
        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };
        Console.CancelKeyPress += cancel;
        try
        {
            RunSettings settings = RunSettings.Load();
            string directory = Environment.GetEnvironmentVariable("R1_LOG_DIR") ?? Path.Combine(AppContext.BaseDirectory, "logs");
            using var link = port is null ? null : new R2SerialLink(port, RunSettings.ReadPositiveSetting("R1_R2_BAUD", 115200));
            var timeout = TimeSpan.FromMilliseconds(RunSettings.ReadPositiveSetting("R1_R2_TIMEOUT_MS", 15000));
            if (link is not null)
                await Task.Delay(TimeSpan.FromSeconds(2), stop.Token);
            IIntegratedR2 r2 = link is null
                ? new IntegratedMockR2(settings.R2Ready, settings.R2StartSucceeds)
                : new IntegratedSerialR2(new R2SerialSession(link, timeout));
            var line = new IntegratedLine(r2, new LineJournal(directory));
            try
            {
                Console.WriteLine($"R1 통합 초안 · R2 {(port ?? "모의")} · 로그 {directory}");
                await new MqttRunSession(settings, new RunController(new SimulatedMainBelt(settings.R2Ready, settings.R2StartSucceeds)), line)
                    .RunAsync(stop.Token);
            }
            finally
            {
                line.StopOutputs();
            }
            return 0;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"R1 통합 실행 종료 · {error.Message}");
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
        }
    }
}
