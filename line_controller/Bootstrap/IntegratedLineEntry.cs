using System.Diagnostics;

namespace LineController;

internal static class IntegratedLineEntry
{
    public static async Task<int> RunAsync(string? port, Stopwatch processUptime, bool allowConcurrentMarking = false)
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
            if (allowConcurrentMarking && settings.Host is not ("127.0.0.1" or "localhost" or "::1"))
            {
                Console.Error.WriteLine("여러 장 모의 운전은 이 PC의 시험 브로커에서 실행하세요.");
                return 1;
            }
            string directory = Environment.GetEnvironmentVariable("R1_LOG_DIR") ?? Path.Combine(AppContext.BaseDirectory, "logs");
            string pendingDirectory = Environment.GetEnvironmentVariable("R1_MES_PENDING_DIR") ??
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Moble", "LineController", "mes-pending");
            using var pendingMes = new MesPendingStore(pendingDirectory, settings);
            using var link = port is null ? null : new R2SerialLink(port, RunSettings.ReadPositiveSetting("R1_R2_BAUD", 115200));
            var timeout = TimeSpan.FromMilliseconds(RunSettings.ReadPositiveSetting("R1_R2_TIMEOUT_MS", 15000));
            // 모의 R2의 시작 IR은 기본 비움이다. 실물 USB에서는 STATE?의 감지값을 그대로 사용한다.
            string? simAuxLoad = Environment.GetEnvironmentVariable("R1_SIM_AUX_LOAD_OCCUPIED");
            string? ngExitFixture = settings.Host is ("localhost" or "127.0.0.1" or "::1")
                ? Environment.GetEnvironmentVariable("R1_TEST_NG_EXIT_IR") : null;
            if (link is not null)
                await Task.Delay(TimeSpan.FromSeconds(2), stop.Token);
            IIntegratedR2 r2 = link is null
                ? new IntegratedMockR2(settings.R2Ready, settings.R2StartSucceeds, simAuxLoad, ngExitFixture)
                : new IntegratedSerialR2(new R2SerialSession(link, timeout));
            // 기존 모의 시험 자료는 레시피 필드가 생기기 전 형식이다. 루프백에서 그 시험을 돌릴 때만 예외를 둔다.
            bool legacyFixture = link is null && settings.Host is ("localhost" or "127.0.0.1" or "::1") &&
                Environment.GetEnvironmentVariable("R1_TEST_LEGACY_RECIPE_FIXTURE") == "1";
            var line = new IntegratedLine(r2, new LineJournal(directory), port is null ? "모의 R2" : $"USB {port}", pendingMes,
                processUptime, allowConcurrentMarking, verifyActiveRecipes: !legacyFixture);
            line.RestoreDockReservation();
            line.RestoreLotRecipeHold();
            line.RestoreLineClearance();
            line.LoadManualBeltSpeedState();
            line.InitializeMesStorage();
            try
            {
                string mode = allowConcurrentMarking ? "여러 장 모의 운전" : "한 장 순차 운전";
                Console.WriteLine($"R1 {mode} · R2 {(port ?? "모의")} · 로그 {directory} · MES 미확인 {pendingMes.Count}건 · 충돌 보류 {pendingMes.ConflictCount}건");
                await new MqttRunSession(settings, new RunController(new SimulatedMainBelt(settings.R2Ready, settings.R2StartSucceeds)),
                    processUptime, line)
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
