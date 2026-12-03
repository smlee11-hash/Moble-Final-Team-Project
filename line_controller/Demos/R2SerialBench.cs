namespace LineController;

internal static class R2SerialBench
{
    internal enum Mode { Status, MainBelt, Feed }

    public static async Task<int> RunAsync(Mode mode, string portName, string? previousId = null)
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
            int baudRate = RunSettings.ReadPositiveSetting("R1_R2_BAUD", 115200);
            var timeout = TimeSpan.FromMilliseconds(RunSettings.ReadPositiveSetting("R1_R2_TIMEOUT_MS", 15000));
            using var link = new R2SerialLink(portName, baudRate);
            Console.WriteLine($"[R2 USB] {portName} · {baudRate} 8N1 · 응답 제한 {timeout.TotalMilliseconds}ms");
            // 포트를 연 직후 재부팅하는 보드가 첫 요청을 놓치지 않도록 부팅 시간을 둔다.
            await Task.Delay(TimeSpan.FromSeconds(2), stop.Token);
            var session = new R2SerialSession(link, timeout);
            R2Reply initial = session.Query(null, stop.Token);
            switch (mode)
            {
                case Mode.Status:
                    PrintState(previousId is null ? initial : session.Query(previousId, stop.Token));
                    break;
                case Mode.MainBelt:
                    await TestMainBeltAsync(session, initial, TimeSpan.FromSeconds(1), stop.Token);
                    break;
                case Mode.Feed:
                    FeedOnce(session, initial, stop.Token);
                    break;
            }
            return 0;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            Console.Error.WriteLine("R2 시험 중단 · 장비 상태를 다시 확인하세요.");
            return 1;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"R2 시험 실패 · {error.Message}");
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
        }
    }

    internal static async Task TestMainBeltAsync(
        R2SerialSession session, R2Reply initial, TimeSpan runTime, CancellationToken token)
    {
        PrintState(initial);
        if (initial.MainPulseOutput != false || initial.AuxPulseOutput != false ||
            initial.PusherOutput != false || initial.ExitBlocked != false ||
            initial.ActiveCmdId is not null || initial.Fault is not null)
            throw new InvalidOperationException("빈 벨트 시험은 벨트·밀대 출력이 꺼지고 출구가 비어 있으며 진행 작업과 오류가 없어야 합니다.");

        token.ThrowIfCancellationRequested();
        try
        {
            // 벨트 단독 시험은 공급 명령 없이 R2의 메인 벨트 펄스 출력만 확인한다.
            session.Execute(R2SerialSession.NewCommandId(), "MAIN_RUN", token).RequireBelt("MAIN", true);
            Console.WriteLine("[R1] 메인 벨트 펄스 출력 켜짐 확인");
            await Task.Delay(runTime, token);
        }
        finally
        {
            // 시작 응답이 유실되거나 Ctrl+C를 눌러도 실제 출력이 켜졌을 수 있어 정지를 요청한다.
            try
            {
                session.Execute(R2SerialSession.NewCommandId(), "MAIN_STOP", CancellationToken.None).RequireBelt("MAIN", false);
                Console.WriteLine("[R1] 메인 벨트 펄스 출력 꺼짐 확인");
            }
            catch (Exception error)
            {
                throw new InvalidOperationException("메인 벨트 정지 미확인 · 장비에서 직접 정지 상태를 확인하세요.", error);
            }
        }
    }

    internal static void FeedOnce(R2SerialSession session, R2Reply initial, CancellationToken token)
    {
        PrintState(initial);
        if (!initial.FeederReady || initial.MainPulseOutput != false || initial.AuxPulseOutput != false)
            throw new InvalidOperationException("한 장 시험은 공급기 준비와 두 벨트 정지를 먼저 확인해야 합니다.");

        string startId = R2SerialSession.NewCommandId();
        string feedId = R2SerialSession.NewCommandId();
        Exception? stopFailure = null;
        token.ThrowIfCancellationRequested();
        try
        {
            session.Execute(startId, "MAIN_RUN", token).RequireBelt("MAIN", true);
            R2Reply feed = WaitForFeed(session, feedId, token);

            // R2가 보고한 출구 IR 통과와 밀대 구동 종료·복귀를 별도로 남긴다.
            bool exitPassed = feed.ExitPassed == true;
            if (exitPassed)
                Console.WriteLine($"[R2 → R1] 출구 IR 통과 확인 · {feedId}");

            var returnState = feed.ReturnState switch
            {
                "CONFIRMED" => PusherReturn.Confirmed,
                "ESTIMATED" => PusherReturn.Estimated,
                _ => PusherReturn.Unknown,
            };
            // 미보고 출력값은 꺼짐으로 해석할 수 없으므로 공급 완료 요건을 충족하지 못한다.
            if (!SingleWaferCycle.IsFeedComplete(exitPassed, feed.PusherOutput != false, returnState))
                throw new InvalidDataException($"출구 IR 통과·밀대 출력 꺼짐·복귀를 모두 확인하지 못했습니다 · {feedId}");

            string returnText = returnState == PusherReturn.Confirmed ? "복귀 센서 확인" : "구동 시간으로 복귀 추정";
            Console.WriteLine($"[R1] FEED 완료 · 밀대 출력 꺼짐 · {returnText} · {feedId}");
        }
        finally
        {
            try
            {
                session.Execute(R2SerialSession.NewCommandId(), "MAIN_STOP", CancellationToken.None).RequireBelt("MAIN", false);
                Console.WriteLine("[R1] 메인 벨트 펄스 출력 꺼짐 확인");
            }
            catch (Exception error)
            {
                stopFailure = error;
                Console.Error.WriteLine($"[R1] 메인 벨트 정지 미확인 · 장비에서 직접 정지 상태를 확인하세요 · {error.Message}");
            }
        }

        if (stopFailure is not null)
            throw new InvalidOperationException("메인 벨트 정지를 확인하지 못해 한 장 시험을 완료하지 못했습니다.", stopFailure);
    }

    private static R2Reply WaitForFeed(R2SerialSession session, string feedId, CancellationToken token)
    {
        try
        {
            return session.Execute(feedId, "FEED", token);
        }
        catch (TimeoutException)
        {
            // 펌웨어의 중복 차단을 실물에서 검증하기 전에는 기존 FEED를 결과 조회로 복구한다.
            Console.WriteLine($"[R1] FEED 응답 미확인 · 기존 결과 조회 · {feedId}");
            R2Reply state = session.Query(feedId, token);
            if (state.TargetStatus != "DONE" || !state.FeederReady)
                throw new InvalidOperationException($"기존 공급 완료를 확인하지 못했습니다 · {state.TargetStatus} · {feedId}");
            return state;
        }
    }

    private static void PrintState(R2Reply state)
    {
        Console.WriteLine($"[R2 → R1] STATE · 출구 IR 감지={state.ExitBlocked} · 밀대 출력={state.PusherOutput} · 복귀={state.ReturnState}");
        Console.WriteLine($"[R2 → R1] MAIN={state.MainPulseOutput} · AUX={state.AuxPulseOutput} · 작업={state.ActiveCmdId ?? "없음"} · 오류={state.Fault ?? "없음"}");
        if (state.ClampState is not null)
            Console.WriteLine($"[R2 → R1] 고정부={state.ClampState} · 근거={state.ClampBasis ?? "미보고"} · 진행={state.ClampActiveCmdId ?? "없음"}");
        if (state.TargetCmdId is not null)
            Console.WriteLine($"[R2 → R1] 이전 요청 {state.TargetCmdId} · 결과={state.TargetStatus} · IR 통과={state.ExitPassed?.ToString() ?? "미보고"}");
    }

}
