using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Moble.LineContracts;

namespace LineController;

internal static class R2SerialDemo
{
    public static int Run()
    {
        try
        {
            Verify("정상 공급", FeedScenario.Normal);
            Verify("FEED 완료 유실 · 같은 ID 조회", FeedScenario.LostDone);
            Verify("FEED 완료 유실 · 통과 증거 미보고", FeedScenario.NoExitEvidence);
            Verify("R2 공급 걸림 · EXIT_STUCK", FeedScenario.FeedError);
            Verify("재연결 · 이전 공급 결과만 조회", FeedScenario.Reconnect);
            VerifyMainBelt(FeedScenario.Normal, null);
            VerifyMainBelt(FeedScenario.BeltStartReplyLost, "MAIN_RUN 최종 응답 미확인");
            VerifyMainBelt(FeedScenario.BeltStopUnconfirmed, "메인 벨트 정지 미확인");
            VerifyRecipe(FeedScenario.Normal, expected: true);
            VerifyRecipe(FeedScenario.RecipeMismatch, expected: false);
            VerifyRecipe(FeedScenario.RecipeAckOnly, expected: false);
            VerifyManualSpeed(FeedScenario.Normal);
            VerifyManualSpeed(FeedScenario.ManualSpeedError);
            VerifyNgExitStatus();
            VerifyInterleavedFeedStateAndStopAsync().GetAwaiter().GetResult();
            VerifyDispatcherReconnectAsync().GetAwaiter().GetResult();
            VerifyClampSerialAsync().GetAwaiter().GetResult();
            VerifyLcdSerialAsync().GetAwaiter().GetResult();
            VerifySoftwareStopAsync().GetAwaiter().GetResult();
            VerifySoftwareStopAsync(trackSupply: true).GetAwaiter().GetResult();
            VerifySoftwareStopAsync(trackSupply: true, twoWafers: true).GetAwaiter().GetResult();
            VerifySoftwareStopAsync(trackSupply: true, twoWafers: true, mqttLossBeforeButton: true).GetAwaiter().GetResult();
            VerifySoftwareStopAsync(trackSupply: true, twoWafers: true, mqttLossBeforeButton: true, withClamp: true).GetAwaiter().GetResult();
            VerifySoftwareStopAsync(resetInterruption: "button").GetAwaiter().GetResult();
            VerifySoftwareStopAsync(resetInterruption: "device-state").GetAwaiter().GetResult();
            VerifyRestoredSoftwareStopAsync(unoAlreadyUnlocked: false).GetAwaiter().GetResult();
            VerifyRestoredSoftwareStopAsync(unoAlreadyUnlocked: true).GetAwaiter().GetResult();
            VerifySoftwareStopAsync(dockDuringStop: "unused").GetAwaiter().GetResult();
            VerifySoftwareStopAsync(dockDuringStop: "dispatched").GetAwaiter().GetResult();
            VerifySoftwareStopAsync(dockDuringStop: "manual").GetAwaiter().GetResult();
            Console.WriteLine("R2 시리얼 모의 시험 30건 통과");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"R2 시리얼 모의 시험 실패 · {error.Message}");
            return 1;
        }
    }

    private static async Task VerifySoftwareStopAsync(bool trackSupply = false, bool twoWafers = false,
        string? resetInterruption = null, bool mqttLossBeforeButton = false, bool withClamp = false, string? dockDuringStop = null)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        var link = new ScriptedLink(FeedScenario.SoftwareStop, stopOnFeed: twoWafers ? 2 : 1,
            deferStopButton: mqttLossBeforeButton, withClamp: withClamp);
        using var dispatcher = new R2SerialDispatcher(() => link);
        while (dispatcher.Connected is not true)
            await Task.Delay(10, token);
        var r2 = new IntegratedSerialR2(new R2SerialSession(dispatcher, TimeSpan.FromSeconds(3)));
        string testPath = Path.Combine(Path.GetTempPath(), $"r1-software-stop-test-{Guid.NewGuid():N}");
        var settings = new RunSettings("localhost", 1883, false, true, true);
        using var storage = new MesPendingStore(testPath, settings);
        var line = new IntegratedLine(r2, new LineJournal(testPath), "모의 USB", storage, Stopwatch.StartNew(),
            allowConcurrentFeed: twoWafers, verifyActiveRecipes: !trackSupply && dockDuringStop is null);
        if (dockDuringStop is not null)
        {
            storage.SaveLineState("dock-reservation", JsonSerializer.SerializeToElement(
                new { jobId = "swap-A", dock = "A",
                    grantedRequestId = dockDuringStop switch
                    {
                        "manual" => null,
                        "unused" => "permit-fixture",
                        _ => "permit-before-stop",
                    },
                    manualOperatorId = dockDuringStop == "manual" ? "swap-A" : null }));
            line.RestoreDockReservation();
        }
        line.InitializeSoftwareStop();
        line.OpenMqttConnection("mqtt-a");
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        line.SoftwareStopSignaled += () => signal.TrySetResult();

        LineOutput[] Command(string id, string cmd, object? args = null) => Receive(LineTopics.Command,
            new { cmdId = id, ts = DateTimeOffset.UtcNow, user = "모의 작업자", cmd, args });
        LineOutput[] Receive(string topic, object body) => line.Receive(topic,
            JsonSerializer.SerializeToUtf8Bytes(body, LineMessageJson.Options), Stopwatch.GetTimestamp(), token).ToArray();
        void RequireReply(IEnumerable<LineOutput> output, string id, AckStatus status) =>
            WaferCycleDemo.Check(output.Any(item => item.Body is CommandAck ack && ack.CmdId == id && ack.Status == status),
                $"작업자 요청 {id}에 {status} 응답이 필요합니다.");
        void ReportDevicesReady(int sequence = 0)
        {
            foreach (var output in line.Tick(token))
            {
                var body = JsonSerializer.SerializeToElement(output.Body, LineMessageJson.Options);
                if (body.ValueKind != JsonValueKind.Object || body.Str("cmd") != "STATE?")
                    continue;
                string? cmdId = body.Str("cmdId");
                if (output.Topic == "line/r3/cmd")
                    Receive("line/r3/reply", new { cmdId, ready = true, healthy = true, zoneEmpty = true, sessionId = "cam1", lastPassSeq = sequence });
                else if (output.Topic == "line/r4/cmd")
                    Receive("line/r4/reply", JsonSerializer.SerializeToElement(new
                    {
                        type = "STATE", cmdId, ready = true, healthy = true, busy = false,
                        atStandby = true, gripperEmpty = true, activeCmdId = (string?)null,
                    }));
                else if (output.Topic == "line/r5/cmd")
                    Receive("line/r5/reply", JsonSerializer.SerializeToElement(new
                    {
                        cmdId, ready = true, healthy = true, penClear = true, activeCmdId = (string?)null, auxOccupied = false,
                    }));
                else if (output.Topic == "line/mes/cmd" && dockDuringStop is not null)
                    Receive("mes/line/reply", new { cmdId, mesOnline = true, dbWritable = true, agvState = "IDLE" });
            }
        }

        // 모의 UNO는 FEED의 ACK 뒤 cmdId 없는 눌림 이벤트를 보내고 FEED의 최종 응답은 보류한다.
        Task<R2Reply>? feed = null;
        string? cycleId = null;
        string? markingCycleId = null;
        if (trackSupply)
        {
            Receive("mes/lot", new { lot_no = "LOT-STOP", status = "RUN", recipe = new { name = "STD", version = 1 } });
            ReportDevicesReady();
            Receive("line/r4/event", new { type = "SLOT_STATE", slot = "A1", state = "EMPTY", palletPresent = true });
            Command("run-before-stop", "RUN");
            RequireReply(line.Tick(token), "run-before-stop", AckStatus.Done);
            var firstFeed = line.Tick(token);
            cycleId = storage.ReadLineState("line-clearance")?.GetProperty("unfinishedCycles")[0].GetString();
            WaferCycleDemo.Check(!string.IsNullOrEmpty(cycleId), "R1이 FEED 전에 만든 처리 건이 로컬 기록에 있어야 합니다.");
            if (twoWafers)
            {
                markingCycleId = cycleId;
                while (!firstFeed.Any(item => item.Body is IntegratedLine.RunCounters { Input: 1 }))
                {
                    await Task.Delay(10, token);
                    firstFeed = line.Tick(token);
                }
                Receive("line/r3/event", new
                {
                    type = "INSPECTED", sessionId = "cam1", passSeq = 1, inspectionId = "front-inspection", discNo = 4,
                    verdict = "NG", markFrame = "sticker-v0.2", defects = new[] { new { die = "D2", markMm = new { x = 5.25, y = 5.25 } } },
                });
                var pickup = Receive("line/r4/event", new { type = "STATION_ARRIVED", arrivalId = "front-pickup", discNo = 4 })
                    .Select(item => JsonSerializer.SerializeToElement(item.Body, LineMessageJson.Options))
                    .Single(body => body.ValueKind == JsonValueKind.Object && body.Str("cmd") == "PICK_NG");
                string? pickId = pickup.Str("cmdId");
                Receive("line/r4/event", new { type = "RELEASED", cmdId = pickId });
                Receive("line/r4/event", new { type = "CLEAR_AUX", cmdId = pickId });
                Receive("line/r4/reply", new { status = "DONE", cmdId = pickId });
                var check = Receive("line/r5/event", new { type = "AUX_AT_MARK", arrivalId = "front-mark", discNo = 4 })
                    .Select(item => JsonSerializer.SerializeToElement(item.Body, LineMessageJson.Options))
                    .Single(body => body.ValueKind == JsonValueKind.Object && body.Str("cmd") == "CHECK_DISC_STOP");
                Receive("line/r5/event", new { type = "AUX_DISC_STOPPED", cmdId = check.Str("cmdId"), arrivalId = "front-mark", stopped = true });
                if (withClamp)
                {
                    // 닫힌 고정부의 두 번째 CAM2 정지 확인까지 마쳐야 앞 원판이 마킹 단계에 들어간다.
                    string? recheckId;
                    do
                    {
                        await Task.Delay(10, token);
                        recheckId = line.Tick(token).Where(item => item.Topic == "line/r5/cmd")
                            .Select(item => JsonSerializer.SerializeToElement(item.Body, LineMessageJson.Options))
                            .Where(body => body.Str("cmd") == "CHECK_DISC_STOP").Select(body => body.Str("cmdId")).FirstOrDefault();
                    }
                    while (recheckId is null);
                    Receive("line/r5/event", new { type = "AUX_DISC_STOPPED", cmdId = recheckId, arrivalId = "front-mark", stopped = true });
                }
                Receive("line/r4/event", new { type = "STATION_EMPTY" });
                while (!signal.Task.IsCompleted && (!mqttLossBeforeButton || !link.InterruptedFeedStarted.IsCompleted))
                {
                    ReportDevicesReady(sequence: 1);
                    await Task.Delay(10, token);
                }
                if (mqttLossBeforeButton)
                {
                    line.HandleMqttDisconnect();
                    var beforeStop = line.ActiveAlarms.Single();
                    WaferCycleDemo.Check(beforeStop.CycleId is null &&
                        beforeStop.Code == (withClamp ? "AUX_CLAMP_UNCONFIRMED" : "COMM_LOST"),
                        "원판 두 장이 남은 MQTT 연결 단절에는 처리 건이 없는 통신 또는 고정부 알람이 먼저 발생해야 합니다.");
                    line.OpenMqttConnection("mqtt-a-reconnected");
                    link.PressDeferredStopButton();
                }
                cycleId = storage.ReadLineState("line-clearance")?.GetProperty("unfinishedCycles").EnumerateArray()
                    .Select(value => value.GetString()).Single(id => id != markingCycleId);
            }
        }
        else
        {
            if (dockDuringStop == "unused")
            {
                ReportDevicesReady();
                var grant = Receive("agv/line/dock/request", new
                {
                    type = "DOCK_ACCESS_REQUEST", jobId = "swap-A", dock = "A", requestId = "permit-before-stop",
                    resume = true, dockPosition = "OUTSIDE",
                }).Single(item => item.Topic == "line/agv/dock/reply");
                WaferCycleDemo.Check(JsonSerializer.SerializeToElement(grant.Body).IsTrue("granted"),
                    "라인 버튼 정지 전 발급된 허가를 실제로 저장해야 합니다.");
            }
            feed = r2.ExecuteAsync("active-feed", "FEED", token);
        }
        await signal.Task.WaitAsync(token);
        var stop = line.CurrentSoftwareStop!;
        var requests = IntegratedLine.SoftwareStopRequests(stop, mqttLossBeforeButton ? "mqtt-a-reconnected" : "mqtt-a");
        WaferCycleDemo.Check(feed?.IsCompleted != true && requests.Select(output => output.Topic)
            .SequenceEqual(["line/r4/cmd", "line/r5/cmd"]), "공급 최종 응답 없이 R4와 R5만 우선 정지해야 합니다.");
        var stopped = line.Tick(token);
        WaferCycleDemo.Check(stopped.Any(item => item.Body is LineStateInfo { Run: RunState.EStop }) &&
            storage.ReadLineState("software-stop") is not null,
            "버튼을 누르면 정지 잠금을 화면과 로컬 기록에 반영해야 합니다.");
        try
        {
            await r2.ExecuteAsync("blocked-belt", "MAIN_RUN", token);
            throw new InvalidOperationException("정지 잠금 중 벨트가 가동됐습니다.");
        }
        catch (InvalidOperationException error) when (error.Message.Contains("STOP_LOCKED", StringComparison.Ordinal)) { }

        JsonElement DockReply(string type, string requestId, string? reason = null) =>
            Receive("agv/line/dock/request", new { type, jobId = "swap-A", dock = "A", requestId, reason })
                .Where(item => item.Topic == "line/agv/dock/reply")
                .Select(item => JsonSerializer.SerializeToElement(item.Body, LineMessageJson.Options)).Single();

        RequireReply(Command("run-locked", "RUN"), "run-locked", AckStatus.Err);
        if (dockDuringStop is not null)
        {
            WaferCycleDemo.Check(!DockReply("DOCK_ACCESS_REQUEST", "permit-during-stop").IsTrue("granted"),
                "잠금 중에는 같은 작업에도 새 도크 허가를 내면 안 됩니다.");
            if (dockDuringStop == "dispatched")
            {
                WaferCycleDemo.Check(DockReply("DOCK_ACCESS_RELEASE", "permit-before-stop", "DISPATCHED").Str("status") == "ERR" &&
                    storage.ReadLineState("dock-reservation")?.Str("grantedRequestId") == "permit-before-stop",
                    "발행한 차량 명령의 기존 허가와 예약을 유지해야 합니다.");
                Receive("mes/line/reply", new { type = "SWAP_DONE", jobId = "swap-A", dock = "A", fullRemoved = true, emptyPlaced = true });
                WaferCycleDemo.Check(storage.ReadLineState("dock-reservation") is null,
                    "이미 출발한 AGV는 라인 잠금 중에도 최종 이탈 보고로 기존 작업을 마칠 수 있어야 합니다.");
            }
            else if (dockDuringStop == "unused")
            {
                WaferCycleDemo.Check(DockReply("DOCK_ACCESS_RELEASE", "wrong-permit", "NOT_DISPATCHED").Str("status") == "ERR",
                    "다른 요청 번호로 기존 허가를 해제할 수 없습니다.");
            }
        }
        RequireReply(Command("confirm-pressed", "CONFIRM_SOFTWARE_STOP", new { alarmId = stop.Id }), "confirm-pressed", AckStatus.Ack);
        RequireReply(line.Tick(token), "confirm-pressed", AckStatus.Err);
        link.ReleaseStopButton();
        for (int i = 0; i < requests.Length; i++)
        {
            string device = i == 0 ? "r4" : "r5";
            string id = JsonSerializer.SerializeToElement(requests[i].Body, LineMessageJson.Options).Str("cmdId")!;
            Receive($"line/{device}/reply", new { cmdId = id, stopId = stop.Id, status = "ACK", stopped = true, stopLocked = true });
        }
        Command("confirm-before-done", "CONFIRM_SOFTWARE_STOP", new { alarmId = stop.Id });
        RequireReply(line.Tick(token), "confirm-before-done", AckStatus.Err);

        // 재시작 뒤에도 잠금을 읽고, 이전 MQTT 연결의 정지 응답은 새 연결의 근거로 쓰지 않는다.
        IReadOnlyList<LineOutput> stopPoll = stopped;
        if (!trackSupply && dockDuringStop is null)
        {
            line = new IntegratedLine(r2, new LineJournal(testPath), "모의 USB", storage, Stopwatch.StartNew());
            line.InitializeSoftwareStop();
            line.OpenMqttConnection("mqtt-b");
            WaferCycleDemo.Check(line.SoftwareStopForPublish is null, "R1 재시작 직후에는 저장된 정지 번호를 내보내지 않습니다.");
            line.Tick(token);
            stopPoll = line.Tick(token);
            var oldStop = JsonSerializer.SerializeToElement(requests[0].Body, LineMessageJson.Options);
            Receive("line/r4/reply", new { cmdId = oldStop.Str("cmdId"), stopId = stop.Id, status = "DONE", stopped = true, stopLocked = true });
            Command("confirm-old-replies", "CONFIRM_SOFTWARE_STOP", new { alarmId = stop.Id });
            RequireReply(line.Tick(token), "confirm-old-replies", AckStatus.Err);
            var restored = line.CurrentSoftwareStop!;
            WaferCycleDemo.Check(restored.Id != stop.Id && restored.R2Token == stop.R2Token,
                "같은 UNO 토큰을 새 R1 정지 번호와 연결해야 합니다.");
            stop = restored;
            requests = IntegratedLine.SoftwareStopRequests(stop, "mqtt-b");
        }
        for (int i = 0; i < requests.Length; i++)
        {
            string device = i == 0 ? "r4" : "r5";
            string id = JsonSerializer.SerializeToElement(requests[i].Body, LineMessageJson.Options).Str("cmdId")!;
            Receive($"line/{device}/reply", new { cmdId = id, stopId = stop.Id, status = "DONE", stopped = true, stopLocked = true });
            string? stateId = stopPoll.Where(item => item.Topic == $"line/{device}/cmd").Select(item =>
                JsonSerializer.SerializeToElement(item.Body, LineMessageJson.Options)).First(body => body.Str("cmd") == "STATE?").Str("cmdId");
            Receive($"line/{device}/reply", new
            {
                cmdId = stateId, type = "STATE", stopId = stop.Id, stopped = true, stopLocked = true,
                healthy = true, ready = false, activeCmdId = (string?)null,
            });
        }
        Command("confirm-released", "CONFIRM_SOFTWARE_STOP", new { alarmId = stop.Id });
        var reset = line.Tick(token).Where(item => item.StopResetId == stop.Id).ToArray();
        WaferCycleDemo.Check(reset.Length == 2 && line.CurrentSoftwareStop is not null,
            "장치 해제 결과를 기다리는 동안 정지 상태를 유지해야 합니다.");
        void ReportResetDone(string device)
        {
            var item = reset.Single(output => output.Topic == $"line/{device}/cmd");
            string id = JsonSerializer.SerializeToElement(item.Body, LineMessageJson.Options).Str("cmdId")!;
            Receive($"line/{device}/reply", new { cmdId = id, stopId = stop.Id, status = "DONE", stopped = true, stopLocked = false });
        }

        ReportResetDone("r4");
        RequireReply(Command("run-after-r4-only", "RUN"), "run-after-r4-only", AckStatus.Err);
        var partial = line.Tick(token);
        WaferCycleDemo.Check(line.CurrentSoftwareStop?.Id == stop.Id &&
            !partial.Any(item => item.Body is CommandAck { CmdId: "confirm-released", Status: AckStatus.Done }) &&
            !link.Commands.Contains("SOFTWARE_STOP_RESET") && r2.SoftwareStopState(token).StopLocked == true,
            "R4만 해제된 동안에는 R2 잠금과 운전 차단을 유지해야 합니다.");

        if (resetInterruption is not null)
        {
            IReadOnlyList<LineOutput> interrupted;
            if (resetInterruption == "button")
            {
                link.RepressStopButton();
                r2.SoftwareStopState(token);
                interrupted = line.Tick(token);
            }
            else
            {
                string? stateId;
                do
                {
                    await Task.Delay(20, token);
                    stateId = line.Tick(token).Where(item => item.Topic == "line/r4/cmd")
                        .Select(item => JsonSerializer.SerializeToElement(item.Body, LineMessageJson.Options))
                        .Where(body => body.Str("cmd") == "STATE?")
                        .Select(body => body.Str("cmdId")).FirstOrDefault();
                }
                while (stateId is null);
                interrupted = Receive("line/r4/reply", new
                {
                    cmdId = stateId, type = "STATE", stopId = stop.Id, stopped = true, stopLocked = true,
                    healthy = true, ready = false, activeCmdId = (string?)null,
                });
            }
            RequireReply(interrupted, "confirm-released", AckStatus.Err);
            ReportResetDone("r5");
            line.Tick(token);
            RequireReply(Command("run-after-reset-interrupted", "RUN"), "run-after-reset-interrupted", AckStatus.Err);
            WaferCycleDemo.Check(line.CurrentSoftwareStop is { } current && current.Id != stop.Id &&
                !link.Commands.Contains("SOFTWARE_STOP_RESET") && r2.SoftwareStopState(token).StopLocked == true,
                "해제 도중 재정지되면 새 정지 건으로 복구하며 이전 DONE으로 R2를 해제하지 않아야 합니다.");
            Console.WriteLine(resetInterruption == "button"
                ? "H-018 · 해제 도중 정지 버튼 재누름과 이전 DONE 차단 검증"
                : "H-018 · 해제 DONE 이후 최신 STATE에서 다시 잠긴 경우 복구 재요청 검증");
            return;
        }
        ReportResetDone("r5");
        long queuedRunAt = Stopwatch.GetTimestamp();
        IReadOnlyList<LineOutput> final = [];
        while (line.CurrentSoftwareStop is not null)
        {
            final = line.Tick(token);
            await Task.Delay(10, token);
        }
        RequireReply(final, "confirm-released", AckStatus.Done);
        var recoveredRun = trackSupply ? RunState.Alarm : RunState.Idle;
        WaferCycleDemo.Check(final.Any(item => item.Body is LineStateInfo state && state.Run == recoveredRun) &&
            storage.ReadLineState("software-stop") is null &&
            link.Commands.Count(cmd => cmd == "MAIN_RUN") == (trackSupply ? 1 : 0) &&
            link.Commands.Count(cmd => cmd == "SOFTWARE_STOP_RESET") == 1,
            "잠금 해제는 한 번만 실행하고 별도의 운전 요청 없이 벨트를 시작하지 않아야 합니다.");
        RequireReply(line.Receive(LineTopics.Command, JsonSerializer.SerializeToUtf8Bytes(new
        {
            cmdId = "run-queued-before-reset", ts = DateTimeOffset.UtcNow, user = "모의 작업자", cmd = "RUN",
        }), queuedRunAt, token), "run-queued-before-reset", AckStatus.Err);
        if (feed is not null)
        {
            try { await feed; } catch (InvalidOperationException) { }
            if (dockDuringStop == "unused")
            {
                Receive("mes/lot", new { lot_no = "LOT-STOP", status = "RUN", recipe = new { name = "STD", version = 1 } });
                ReportDevicesReady();
                // 기존 허가가 남고 R4는 준비됨. 이때 늦은 새 요청이 원래 해제 대상을 바꾸면 안 된다.
                WaferCycleDemo.Check(!DockReply("DOCK_ACCESS_REQUEST", "permit-late-before-release").IsTrue("granted") &&
                    storage.ReadLineState("dock-reservation") is { } pendingGrant &&
                    pendingGrant.Str("grantedRequestId") == "permit-before-stop" && pendingGrant.IsTrue("waitForRun"),
                    "정지 해제 뒤 늦은 요청이 미확인 기존 허가를 덮어쓰면 안 됩니다.");
                WaferCycleDemo.Check(DockReply("DOCK_ACCESS_RELEASE", "permit-before-stop", "NOT_DISPATCHED").Str("status") == "DONE" &&
                    storage.ReadLineState("dock-reservation") is { } held && held.Str("jobId") == "swap-A" &&
                    held.Str("grantedRequestId") is null,
                    "원래 허가의 미발행 확인은 저장 후 해제하고 같은 교체 작업을 유지해야 합니다.");
                Receive("mes/line/reply", new { type = "SWAP_PROGRESS", jobId = "swap-A", dock = "A", stage = "PAUSED" });
                WaferCycleDemo.Check(!DockReply("DOCK_ACCESS_REQUEST", "permit-after-clear").IsTrue("granted"),
                    "정지 해제와 미발행 확인만으로 도크 허가를 발급하면 안 됩니다.");
                ReportDevicesReady();
                Command("run-for-dock-retry", "RUN");
                RequireReply(line.Tick(token), "run-for-dock-retry", AckStatus.Done);
                WaferCycleDemo.Check(!DockReply("DOCK_ACCESS_REQUEST", "permit-with-no-pallet-observation").IsTrue("granted"),
                    "교체 필요가 다시 확인되기 전에는 새 허가를 내면 안 됩니다.");
                var reoffers = new List<JsonElement>();
                for (int i = 1; i <= 4; i++)
                    reoffers.AddRange(Receive("line/r4/event", new { type = "SLOT_STATE", slot = $"A{i}", state = "OCCUPIED", palletPresent = true })
                        .Where(item => item.Topic == "line/mes/cmd")
                        .Select(item => JsonSerializer.SerializeToElement(item.Body, LineMessageJson.Options))
                        .Where(body => body.Str("cmd") == "SWAP_REQUEST"));
                WaferCycleDemo.Check(reoffers.Count == 1 && reoffers[0].Str("jobId") == "swap-A",
                    "만재를 다시 확인하면 처음 교체 요청이 유실됐어도 같은 작업 번호로 한 건만 알려야 합니다.");
                WaferCycleDemo.Check(!DockReply("DOCK_ACCESS_REQUEST", "permit-before-stop").IsTrue("granted") &&
                    DockReply("DOCK_ACCESS_REQUEST", "permit-after-run").IsTrue("granted"),
                    "별도 RUN과 만재 재확인 뒤에는 새 요청 번호만 허가해야 합니다.");
                WaferCycleDemo.Check(DockReply("DOCK_ACCESS_RELEASE", "permit-before-stop", "NOT_DISPATCHED").Str("status") == "DONE" &&
                    storage.ReadLineState("dock-reservation")?.Str("grantedRequestId") == "permit-after-run",
                    "이전 해제 요청의 중복 수신으로 새 허가를 취소하면 안 됩니다.");
            }
            if (dockDuringStop == "manual")
            {
                RequireReply(final, "swap-A", AckStatus.Err);
                WaferCycleDemo.Check(storage.ReadLineState("dock-reservation") is null &&
                    !DockReply("DOCK_ACCESS_REQUEST", "stale-manual-permit").IsTrue("granted"),
                    "출발 전 수동 교체는 종료하고 기존 도크 요청을 거절해야 합니다.");
            }
            Console.WriteLine(dockDuringStop is null
                ? "H-018 · 공급 응답 대기 중 버튼 알림, 장치 정지 확인, 재시작 잠금 유지, 별도 운전 시작 검증"
                : $"H-018-R6-1 · 도크 허가 미사용 해제와 진행 중 교체 유지 ({dockDuringStop})");
            return;
        }

        var alarm = line.ActiveAlarms.Single();
        if (twoWafers)
        {
            WaferCycleDemo.Check(alarm.CycleId == markingCycleId && alarm.Disc == 4,
                "정지 잠금을 풀면 먼저 마킹 위치의 원판을 안내해야 합니다.");
            if (mqttLossBeforeButton)
                WaferCycleDemo.Check(alarm.Detail.Contains("MQTT 연결이 끊겼습니다", StringComparison.Ordinal),
                    "마킹 원판의 복구 알람에 이전 통신 알람 사유를 남겨야 합니다.");
            ReportDevicesReady(sequence: 1);
            WaferCycleDemo.Check(line.ActiveAlarms.Single().ClearBlockReasons?.All(reason =>
                reason.Code != "R2_PUSHER_RETRACT_REQUIRED") == true, "앞 원판의 알람에 뒤 원판의 후퇴 버튼을 붙이면 안 됩니다.");
            Command("remove-rear-too-early", "DISC_REMOVED", new { cycleId, alarmId = alarm.AlarmId, allowPusherRetract = "true" });
            RequireReply(line.Tick(token), "remove-rear-too-early", AckStatus.Err);
            if (withClamp)
            {
                WaferCycleDemo.Check(alarm.Code == "AUX_CLAMP_UNCONFIRMED", "마킹 위치 원판은 기존 고정부 복구 절차를 따라야 합니다.");
                Command("open-front-clamp", "CONFIRM_AUX_CLAMP_OPEN", new { alarmId = alarm.AlarmId });
                IReadOnlyList<LineOutput> clampReply;
                do
                {
                    await Task.Delay(10, token);
                    clampReply = line.Tick(token);
                }
                while (!clampReply.Any(item => item.Body is CommandAck
                    { CmdId: "open-front-clamp", Status: AckStatus.Done or AckStatus.Err }));
                RequireReply(clampReply, "open-front-clamp", AckStatus.Done);
            }
            Command("remove-marking-first", "DISC_REMOVED", new { cycleId = markingCycleId, alarmId = alarm.AlarmId, disc = "4" });
            RequireReply(line.Tick(token), "remove-marking-first", AckStatus.Done);
            var frontAlarmId = alarm.AlarmId;
            alarm = line.ActiveAlarms.Single();
            WaferCycleDemo.Check(alarm.AlarmId != frontAlarmId && alarm.CycleId == cycleId,
                "마킹 원판 제거 뒤 공급 중단 원판의 새 알람을 발행해야 합니다.");
            ReportDevicesReady(sequence: 1);
            WaferCycleDemo.Check(line.ActiveAlarms.Single().ClearBlockReasons?.Any(reason =>
                reason.Code == "R2_PUSHER_RETRACT_REQUIRED") == true, "뒤 원판 알람에서만 밀대 후퇴 승인을 표시해야 합니다.");
        }
        WaferCycleDemo.Check(alarm.Code == (withClamp ? "AUX_CLAMP_UNCONFIRMED" : "SOFTWARE_STOP_RECOVERY") &&
            alarm.CycleId == cycleId && alarm.Disc is null,
            "원판 번호를 읽기 전 멈춘 공급의 기존 cycleId가 복구 알람에 있어야 합니다.");
        ReportDevicesReady();
        Command("remove-without-retract-approval", "DISC_REMOVED", new { cycleId, alarmId = alarm.AlarmId });
        RequireReply(line.Tick(token), "remove-without-retract-approval", AckStatus.Err);
        WaferCycleDemo.Check(!link.Commands.Contains("RECOVER_PUSHER"), "작업자의 승인 없이 밀대를 후퇴시키면 안 됩니다.");

        Command("remove-interrupted-supply", "DISC_REMOVED", new { cycleId, alarmId = alarm.AlarmId, allowPusherRetract = "true" });
        var removed = line.Tick(token);
        while (!removed.Any(item => item.Body is CommandAck { CmdId: "remove-interrupted-supply", Status: AckStatus.Done or AckStatus.Err }))
        {
            await Task.Delay(10, token);
            removed = line.Tick(token);
        }
        RequireReply(removed, "remove-interrupted-supply", AckStatus.Done);
        WaferCycleDemo.Check(storage.ReadLineState("line-clearance")?.GetProperty("unfinishedCycles").GetArrayLength() == 0 &&
            link.Commands.Count(cmd => cmd == "RECOVER_PUSHER") == 1 && link.Commands.Count(cmd => cmd == "MAIN_RUN") == 1,
            "같은 공급 건만 정리하고 밀대는 한 번 후퇴하며 주 벨트를 다시 시작하지 않아야 합니다.");
        Console.WriteLine(withClamp ? "H-018 · 고정부가 닫힌 경우 열기 승인 뒤 앞 원판 제거와 밀대 후퇴 검증"
            : mqttLossBeforeButton ? "H-018 · MQTT 끊김과 버튼 정지가 겹쳐도 앞 원판 제거 뒤 뒤 원판 밀대 후퇴 승인 검증"
            : "H-018 · 공급 중단 cycleId로 원판 제거와 승인된 밀대 후퇴 검증");
    }

    private static async Task VerifyRestoredSoftwareStopAsync(bool unoAlreadyUnlocked)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        var link = new ScriptedLink(FeedScenario.SoftwareStop);
        if (!unoAlreadyUnlocked)
            link.SetSoftwareStopLocked();
        using var dispatcher = new R2SerialDispatcher(() => link);
        while (dispatcher.Connected is not true)
            await Task.Delay(10, token);

        string dir = Path.Combine(Path.GetTempPath(), $"r1-stop-rebind-{Guid.NewGuid():N}");
        var r2 = new IntegratedSerialR2(new R2SerialSession(dispatcher, TimeSpan.FromSeconds(3)));
        using var storage = new MesPendingStore(dir, new RunSettings("localhost", 1883, false, true, true));
        storage.SaveLineState("software-stop", JsonSerializer.SerializeToElement(
            new IntegratedLine.SoftwareStopEpisode("previous-stop", "uno-1", 1), LineMessageJson.Options));
        var line = new IntegratedLine(r2, new LineJournal(dir), "모의 USB", storage, Stopwatch.StartNew());
        line.InitializeSoftwareStop();
        line.OpenMqttConnection("restart-connection");
        WaferCycleDemo.Check(line.SoftwareStopForPublish is null, "우선 발행 경로도 이전 정지 번호를 보내면 안 됩니다.");

        while (line.SoftwareStopForPublish is null)
        {
            var outputs = line.Tick(token);
            WaferCycleDemo.Check(!outputs.Any(output => output.Topic is "line/r4/cmd" or "line/r5/cmd" &&
                JsonSerializer.SerializeToElement(output.Body, LineMessageJson.Options).Str("stopId") == "previous-stop"),
                "일반 발행 경로도 이전 정지 번호를 보내면 안 됩니다.");
            await Task.Delay(15, token);
        }

        var rebound = line.SoftwareStopForPublish!;
        var stopState = r2.SoftwareStopState(token);
        WaferCycleDemo.Check(rebound.Id != "previous-stop" && rebound.R2Token == stopState.StopToken &&
            stopState.StopLocked == true && link.Commands.Count(cmd => cmd == "SOFTWARE_STOP") == (unoAlreadyUnlocked ? 1 : 0) &&
            !link.Commands.Contains("SOFTWARE_STOP_RESET"),
            "UNO가 이미 풀렸다면 정지만 한 번 다시 요청하고, 현재 잠금 토큰으로 새 R1 정지 건을 만들어야 합니다.");
        line.HandleMqttDisconnect();
        line.OpenMqttConnection("next-mqtt-connection");
        line.Tick(token);
        WaferCycleDemo.Check(line.SoftwareStopForPublish?.Id == rebound.Id, "같은 R1 프로세스의 MQTT 재접속은 정지 번호를 바꾸지 않습니다.");
        Console.WriteLine(unoAlreadyUnlocked
            ? "H-018 · 재시작 당시 UNO 해제 상태를 다시 잠그고 최신 토큰 연결 검증"
            : "H-018 · 저장된 이전 정지 번호 발행 차단과 새 번호로 재확인 검증");
    }

    private static async Task VerifyLcdSerialAsync()
    {
        var link = new ScriptedLink(FeedScenario.Normal);
        using var dispatcher = new R2SerialDispatcher(() => link);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (dispatcher.Connected is not true)
            await Task.Delay(10, deadline.Token);
        var session = new R2SerialSession(dispatcher, TimeSpan.FromSeconds(2));
        long? usbSession = session.Query(null, deadline.Token).UsbSession;
        var issued = await session.QueryInspectionDisplaySessionAsync(usbSession, deadline.Token);
        WaferCycleDemo.Check(issued is { Type: "LCD_SESSION", LcdSessionId: "lcd-17-2" } && issued.UsbSession == usbSession,
            "R2가 발급한 LCD 식별값과 현재 USB 연결을 확인해야 합니다.");
        const string lcdSessionId = "lcd-17-2";
        var initialized = await session.SetInspectionDisplayAsync("lcd-init", lcdSessionId, 0, "CLEAR", usbSession, deadline.Token);
        WaferCycleDemo.Check(initialized.Status == "DONE", "순번 0 비움이 완료돼야 판정을 전송할 수 있습니다.");
        var confirmed = await session.SetInspectionDisplayAsync("lcd-update", lcdSessionId, 1, "NG", usbSession, deadline.Token);
        WaferCycleDemo.Check(confirmed is { CmdId: "lcd-update", Status: "DONE" }, "LCD는 같은 명령의 DONE을 확인해야 합니다.");
        try
        {
            await session.SetInspectionDisplayAsync("lcd-old-usb", lcdSessionId, 2, "OK", usbSession - 1, deadline.Token);
            throw new InvalidOperationException("이전 USB 연결의 표시를 전송했습니다.");
        }
        catch (R2DisconnectedException)
        {
            // 이전 연결의 번호로 보낸 표시는 포트에 쓰기 전에 거절한다.
        }
        var pending = session.SetInspectionDisplayAsync("lcd-ack-only", lcdSessionId, 2, "NG", usbSession, deadline.Token);
        session.Execute("lcd-main-stop", "MAIN_STOP", deadline.Token).RequireBelt("MAIN", false);
        var cleared = await session.SetInspectionDisplayAsync("lcd-arrived", lcdSessionId, 3, "CLEAR", usbSession, deadline.Token);
        WaferCycleDemo.Check(!pending.IsCompleted && cleared is { CmdId: "lcd-arrived", Status: "DONE" },
            "이전 LCD 완료 대기 중에도 벨트 정지와 새 화면 비움 명령이 완료돼야 합니다.");
        try
        {
            await pending;
            throw new InvalidOperationException("ACK만으로 LCD 완료를 처리했습니다.");
        }
        catch (TimeoutException)
        {
            // DONE이 오지 않으면 표시가 미확인이다.
        }
        WaferCycleDemo.Check(link.Commands.SequenceEqual(
            ["STATE?", "LCD_SESSION?", "LCD_DISPLAY", "LCD_DISPLAY", "LCD_DISPLAY", "MAIN_STOP", "LCD_DISPLAY"]),
            "이전 LCD 명령 재전송 없이 주 벨트를 정지하고 새 화면을 비워야 합니다.");
    }

    private static void VerifyRecipe(FeedScenario scenario, bool expected)
    {
        var link = new ScriptedLink(scenario);
        var r2 = new IntegratedSerialR2(new R2SerialSession(link, TimeSpan.FromMilliseconds(100)));
        bool applied;
        try
        {
            applied = r2.TryApplyRecipe("LOT-R2", 1, 3, 35.5, CancellationToken.None);
        }
        catch (TimeoutException) when (scenario == FeedScenario.RecipeAckOnly)
        {
            applied = false;
        }
        WaferCycleDemo.Check(applied == expected && link.Commands.SequenceEqual(["APPLY_RECIPE"]),
            "속도 적용 시험에서 상이한 응답을 승인했거나 벨트 가동을 요청했습니다.");
    }

    private static void VerifyManualSpeed(FeedScenario scenario)
    {
        var link = new ScriptedLink(scenario);
        var r2 = new IntegratedSerialR2(new R2SerialSession(link, TimeSpan.FromMilliseconds(300)));
        try
        {
            var reply = r2.SetMainBeltSpeed("manual-speed", 25, CancellationToken.None);
            WaferCycleDemo.Check(scenario == FeedScenario.Normal && reply is
                { CmdId: "manual-speed", Status: "DONE", Belt: "MAIN", PulseOutput: false, BeltSpeedMmPerSecond: 25 },
                "수동 속도와 벨트 정지가 R2의 같은 명령 완료에 보고돼야 합니다.");
        }
        catch (R2CommandRejectedException error) when (scenario == FeedScenario.ManualSpeedError &&
            error.Reason == "BELT_RUNNING")
        {
            // R2가 가동 중 변경을 거절하면 시리얼 호출이 실패로 돌아온다.
        }
        WaferCycleDemo.Check(link.Commands.SequenceEqual(["MAIN_SET_SPEED"]),
            "수동 속도 변경 명령은 벨트 가동 없이 한 번만 보내야 합니다.");
    }

    private static void VerifyNgExitStatus()
    {
        var link = new ScriptedLink(FeedScenario.NgExitStatus);
        var session = new R2SerialSession(link, TimeSpan.FromMilliseconds(300));
        var status = session.Query(null, CancellationToken.None);
        WaferCycleDemo.Check(status.NgExitCount == 5 && status.NgExitBlocked == false &&
            link.Commands.SequenceEqual(["STATE?"]),
            "USB 상태에서 NG 수거 횟수와 현재 점유를 읽지 못했습니다.");
    }

    private static async Task VerifyInterleavedFeedStateAndStopAsync()
    {
        var link = new ScriptedLink(FeedScenario.ConcurrentStop);
        using var dispatcher = new R2SerialDispatcher(() => link);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        while (dispatcher.Connected is not true)
            await Task.Delay(10, deadline.Token);
        var session = new R2SerialSession(dispatcher, TimeSpan.FromSeconds(2));
        var feed = session.ExecuteAsync("pending-feed", "FEED", deadline.Token);
        var state = session.Query(null, deadline.Token);
        WaferCycleDemo.Check(state.ActiveCmdId == "pending-feed" && !feed.IsCompleted,
            "공급 완료가 오기 전에 R2 상태를 읽어야 합니다.");

        session.Execute("stop-while-feeding", "MAIN_STOP", deadline.Token).RequireBelt("MAIN", false);
        bool feedCancelled = false;
        try
        {
            await feed;
        }
        catch (InvalidOperationException error) when (error.Message.Contains("FEED_CANCELED", StringComparison.Ordinal))
        {
            feedCancelled = true;
        }
        WaferCycleDemo.Check(feedCancelled && link.Commands.SequenceEqual(["FEED", "STATE?", "MAIN_STOP"]),
            "정지 응답과 취소된 공급 응답이 섞였거나 공급이 재전송되었습니다.");
    }

    private static async Task VerifyDispatcherReconnectAsync()
    {
        var initial = new ScriptedLink(FeedScenario.Reconnect);
        var reopened = new ScriptedLink(FeedScenario.Normal);
        int openCount = 0;
        using var dispatcher = new R2SerialDispatcher(() => ++openCount == 1 ? initial : reopened);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var session = new R2SerialSession(dispatcher, TimeSpan.FromSeconds(2));
        while (dispatcher.Connected is not true)
            await Task.Delay(10, deadline.Token);

        bool disconnected = false;
        try
        {
            await session.ExecuteAsync("disconnected-feed", "FEED", deadline.Token);
        }
        catch (R2DisconnectedException)
        {
            disconnected = dispatcher.Connected is false;
        }
        WaferCycleDemo.Check(disconnected, "USB 단절을 기존 공급 결과로 처리하지 않아야 합니다.");

        while (dispatcher.Connected is not true)
            await Task.Delay(10, deadline.Token);
        var state = session.Query("disconnected-feed", deadline.Token);
        WaferCycleDemo.Check(state.UsbSession == 2 && state.TargetStatus == "UNKNOWN" && initial.Commands.SequenceEqual(["FEED"]) &&
            reopened.Commands.SequenceEqual(["STATE?"]), "재연결 뒤 이전 FEED를 다시 보내면 안 됩니다.");
    }

    private static async Task VerifyClampSerialAsync()
    {
        var link = new ScriptedLink(FeedScenario.ClampStatus);
        using var dispatcher = new R2SerialDispatcher(() => link);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(9));
        while (dispatcher.Connected is not true)
            await Task.Delay(10, deadline.Token);
        var r2 = new IntegratedSerialR2(new R2SerialSession(dispatcher, TimeSpan.FromSeconds(2)));
        var initial = r2.State(deadline.Token);
        var open = await r2.ExecuteClampAsync("clamp-open", "AUX_CLAMP_OPEN", deadline.Token);
        WaferCycleDemo.Check(initial is { ClampState: "UNKNOWN", ClampBasis: "UNKNOWN", UsbSession: not null } &&
            open is { CmdId: "clamp-open", Status: "DONE", ClampState: "OPEN", ClampBasis: "ESTIMATED" } &&
            open.UsbSession == initial.UsbSession, "R2 고정부 열림의 ID·추정 근거·USB 연결을 대조해야 합니다.");
        bool timedOut = false;
        try
        {
            await r2.ExecuteClampAsync("clamp-close", "AUX_CLAMP_CLOSE", deadline.Token);
        }
        catch (TimeoutException)
        {
            timedOut = true;
        }
        var prior = r2.QueryPrevious("clamp-close", deadline.Token);
        WaferCycleDemo.Check(timedOut && prior is
            { TargetCmdId: "clamp-close", TargetStatus: "DONE", ClampState: "CLOSED", ClampBasis: "ESTIMATED" } &&
            prior.UsbSession == initial.UsbSession &&
            link.Commands.SequenceEqual(["STATE?", "AUX_CLAMP_OPEN", "AUX_CLAMP_CLOSE", "STATE?"]),
            "고정부 ACK 유실 뒤에는 같은 USB 연결에서 원래 ID를 조회해야 합니다.");
    }

    private static void VerifyMainBelt(FeedScenario scenario, string? expectedError)
    {
        Console.WriteLine("\n[모의 R2] 메인 벨트 단독 시험");
        var link = new ScriptedLink(scenario);
        var session = new R2SerialSession(link, TimeSpan.FromMilliseconds(300));
        R2Reply initial = session.Query(null, CancellationToken.None);
        string? errorText = null;
        try
        {
            R2SerialBench.TestMainBeltAsync(session, initial, TimeSpan.Zero, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception error) when (error is TimeoutException or InvalidOperationException)
        {
            errorText = error.Message;
        }

        WaferCycleDemo.Check(expectedError is null ? errorText is null : errorText?.Contains(expectedError) == true,
            $"벨트 시험 결과가 예상과 다릅니다 · {errorText}");
        WaferCycleDemo.Check(link.Commands.SequenceEqual(["STATE?", "MAIN_RUN", "MAIN_STOP"]),
            "벨트 시험에서 공급 명령이 나갔거나 정지 요청이 누락됐습니다.");
    }

    private static void Verify(string title, FeedScenario scenario)
    {
        Console.WriteLine($"\n[모의 R2] {title}");
        var link = new ScriptedLink(scenario);
        var session = new R2SerialSession(link, TimeSpan.FromMilliseconds(300));
        R2Reply initial = session.Query(null, CancellationToken.None);
        if (scenario == FeedScenario.Reconnect)
        {
            VerifyReconnect(session, initial, link);
            return;
        }

        string? errorText = null;
        try
        {
            R2SerialBench.FeedOnce(session, initial, CancellationToken.None);
        }
        catch (Exception error) when (error is InvalidOperationException or InvalidDataException)
        {
            errorText = error.Message;
        }

        string? expectedError = scenario switch
        {
            FeedScenario.NoExitEvidence => "출구 IR 통과",
            FeedScenario.FeedError => "EXIT_STUCK",
            _ => null,
        };
        WaferCycleDemo.Check(expectedError is null ? errorText is null : errorText?.Contains(expectedError) == true,
            $"공급 결과가 예상과 다릅니다 · {errorText}");
        string[] expected = scenario is FeedScenario.LostDone or FeedScenario.NoExitEvidence
            ? ["STATE?", "MAIN_RUN", "FEED", "STATE?", "MAIN_STOP"]
            : ["STATE?", "MAIN_RUN", "FEED", "MAIN_STOP"];
        WaferCycleDemo.Check(link.Commands.SequenceEqual(expected), "공급이 중복됐거나 실패 후 메인 벨트 정지 요청이 누락됐습니다.");
    }

    private static void VerifyReconnect(R2SerialSession session, R2Reply initial, ScriptedLink link)
    {
        bool disconnected = false;
        try
        {
            R2SerialBench.FeedOnce(session, initial, CancellationToken.None);
        }
        catch (IOException)
        {
            disconnected = true;
        }

        WaferCycleDemo.Check(disconnected && link.FeedId is not null &&
            link.Commands.SequenceEqual(["STATE?", "MAIN_RUN", "FEED"]),
            "USB 단절을 공급 성공으로 처리했거나 공급을 다시 요청했습니다.");

        var reopened = new ScriptedLink(FeedScenario.Reconnect);
        var reconnected = new R2SerialSession(reopened, TimeSpan.FromMilliseconds(300));
        reconnected.Query(null, CancellationToken.None);
        R2Reply previous = reconnected.Query(link.FeedId, CancellationToken.None);
        WaferCycleDemo.Check(previous.TargetStatus == "UNKNOWN" && reopened.Commands.SequenceEqual(["STATE?", "STATE?"]),
            "재접속 상태 조회 중 이전 명령을 다시 실행했습니다.");
    }

    private enum FeedScenario
    {
        Normal, LostDone, NoExitEvidence, FeedError, Reconnect, BeltStartReplyLost, BeltStopUnconfirmed,
        RecipeMismatch, RecipeAckOnly, NgExitStatus, ManualSpeedError, ConcurrentStop, ClampStatus, SoftwareStop,
    }

    private sealed class ScriptedLink(FeedScenario scenario, int stopOnFeed = 1, bool deferStopButton = false,
        bool withClamp = false) : IR2SerialLink
    {
        private readonly Queue<byte> _bytes = new();
        private bool _disconnected;
        private string? _clampPosition = scenario == FeedScenario.ClampStatus ? "UNKNOWN" : withClamp ? "OPEN" : null;
        private string? _clampResultId;
        private volatile bool _stopPressed;
        private bool _stopLocked;
        private bool _softwareStopMainOn;
        private bool _softwareStopAuxOn;
        private int _softwareStopFeedCount;
        private bool _softwareStopFeedInterrupted;
        private readonly TaskCompletionSource _interruptedFeedStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _deferredStopButton;
        public Task InterruptedFeedStarted => _interruptedFeedStarted.Task;
        public void PressDeferredStopButton() => Interlocked.Exchange(ref _deferredStopButton, 1);
        public string? FeedId { get; private set; }
        public List<string> Commands { get; } = [];
        private volatile string _stopToken = "uno-1";
        public void SetSoftwareStopLocked() => _stopLocked = true;
        public void ReleaseStopButton() => _stopPressed = false;
        public void RepressStopButton()
        {
            _stopToken = "uno-2";
            _stopPressed = true;
        }

        public void Write(string line)
        {
            if (_disconnected)
                throw new IOException("모의 USB가 끊겼습니다.");

            using var json = JsonDocument.Parse(line);
            JsonElement root = json.RootElement;
            string id = root.GetProperty("cmdId").GetString()!;
            string cmd = root.GetProperty("cmd").GetString()!;
            Commands.Add(cmd);
            switch (cmd)
            {
                case "STATE?":
                    string? target = root.TryGetProperty("targetCmdId", out var value) ? value.GetString() : null;
                    WaferCycleDemo.Check(target is null || FeedId is null || target == FeedId, "기존 FEED와 조회 ID를 잘못 연결했습니다.");
                    Enqueue("R2 부팅 출력\r\n");
                    Reply(new
                    {
                        cmdId = id, type = "STATE", exitBlocked = false, pusherOutput = false,
                        returnState = _softwareStopFeedInterrupted ? "UNKNOWN" : "ESTIMATED",
                        mainPulseOutput = scenario == FeedScenario.SoftwareStop ? _softwareStopMainOn : FeedId is not null,
                        auxPulseOutput = _softwareStopAuxOn,
                        auxLoadOccupied = scenario == FeedScenario.SoftwareStop ? false : (bool?)null,
                        activeCmdId = scenario == FeedScenario.ConcurrentStop ? FeedId : null,
                        fault = (string?)null, targetCmdId = target,
                        targetStatus = target is null ? null : FeedId is not null || target == _clampResultId ? "DONE" : "UNKNOWN",
                        exitPassed = target is not null && scenario == FeedScenario.LostDone ? true : (bool?)null,
                        ngExitCount = scenario == FeedScenario.NgExitStatus ? 5 : (int?)null,
                        ngExitBlocked = scenario == FeedScenario.NgExitStatus ? false : (bool?)null,
                        clampState = _clampPosition,
                        clampBasis = _clampPosition is null ? null : _clampPosition == "UNKNOWN" ? "UNKNOWN" : "ESTIMATED",
                        stop = scenario == FeedScenario.SoftwareStop ? _stopPressed ? 2 : _stopLocked ? 1 : 0 : (int?)null,
                    });
                    break;
                case "AUX_CLAMP_OPEN":
                case "AUX_CLAMP_CLOSE":
                    _clampPosition = cmd == "AUX_CLAMP_OPEN" ? "OPEN" : "CLOSED";
                    _clampResultId = id;
                    if (cmd == "AUX_CLAMP_OPEN" || withClamp)
                    {
                        Reply(new { cmdId = id, status = "ACK" });
                        Reply(new { cmdId = id, status = "DONE", clampState = _clampPosition, clampBasis = "ESTIMATED" });
                    }
                    break;
                case "APPLY_RECIPE":
                    WaferCycleDemo.Check(root.GetProperty("lotNo").GetString() == "LOT-R2" &&
                        root.GetProperty("recipeId").GetInt32() == 1 && root.GetProperty("recipeVersion").GetInt32() == 3 &&
                        root.GetProperty("params").GetProperty("belt_speed_mm_s").GetDouble() == 35.5,
                        "R2가 속도 설정을 합의된 단위와 로트·버전으로 수신해야 합니다.");
                    Reply(new { cmdId = id, status = "ACK" });
                    if (scenario != FeedScenario.RecipeAckOnly)
                        Reply(new { cmdId = id, status = "DONE", lotNo = "LOT-R2", recipeId = 1,
                            recipeVersion = scenario == FeedScenario.RecipeMismatch ? 4 : 3 });
                    break;
                case "MAIN_SET_SPEED":
                    WaferCycleDemo.Check(id == "manual-speed" &&
                        root.GetProperty("params").GetProperty("belt_speed_mm_s").GetInt32() == 25,
                        "수동 속도는 WPF와 같은 요청 ID 및 mm/s 숫자로 R2에 보내야 합니다.");
                    Reply(new { cmdId = id, status = "ACK" });
                    if (scenario == FeedScenario.ManualSpeedError)
                        Reply(new { cmdId = id, status = "ERR", reason = "BELT_RUNNING" });
                    else
                        Reply(new { cmdId = id, status = "DONE", belt = "MAIN", pulseOutput = false, belt_speed_mm_s = 25 });
                    break;
                case "LCD_SESSION?":
                    WaferCycleDemo.Check(root.EnumerateObject().Count() == 2, "LCD 세션 조회는 명령 ID와 이름만 담습니다.");
                    Reply(new { cmdId = id, type = "LCD_SESSION", lcdSessionId = "lcd-17-2" });
                    break;
                case "LCD_DISPLAY":
                    (int expectedSequence, string expectedState) = id switch
                    {
                        "lcd-init" => (0, "CLEAR"),
                        "lcd-update" => (1, "NG"),
                        "lcd-ack-only" => (2, "NG"),
                        _ => (3, "CLEAR"),
                    };
                    WaferCycleDemo.Check(root.EnumerateObject().Count() == 5 &&
                        root.GetProperty("lcdSessionId").GetString() == "lcd-17-2" &&
                        root.GetProperty("displaySeq").GetInt32() == expectedSequence &&
                        root.GetProperty("state").GetString() == expectedState,
                        "LCD 요청은 명령 ID·이름·세션 식별값·순번·상태를 담아야 합니다.");
                    Reply(new { cmdId = id, status = "ACK" });
                    if (id != "lcd-ack-only")
                        Reply(new { cmdId = id, status = "DONE" });
                    break;
                case "MAIN_RUN":
                case "MAIN_STOP":
                    if (scenario == FeedScenario.SoftwareStop)
                        _softwareStopMainOn = cmd == "MAIN_RUN";
                    Reply(new { cmdId = id, status = "ACK" });
                    if (cmd == "MAIN_RUN" && scenario == FeedScenario.BeltStartReplyLost)
                        break;
                    if (cmd == "MAIN_STOP" && scenario == FeedScenario.ConcurrentStop)
                        Reply(new { cmdId = FeedId, status = "ERR", reason = "FEED_CANCELED" });
                    Reply(new { cmdId = id, status = "DONE", belt = "MAIN", pulseOutput = cmd == "MAIN_RUN" || scenario == FeedScenario.BeltStopUnconfirmed });
                    break;
                case "AUX_RUN" or "AUX_STOP" when scenario == FeedScenario.SoftwareStop:
                    _softwareStopAuxOn = cmd == "AUX_RUN";
                    Reply(new { cmdId = id, status = "DONE", belt = "AUX", pulseOutput = _softwareStopAuxOn });
                    break;
                case "FEED":
                    FeedId = id;
                    // 이전 작업의 완료를 섞어 보내 현재 작업의 완료로 잡는지 확인한다.
                    Reply(new { cmdId = "OLD", status = "DONE", exitPassed = true, pusherOutput = false, returnState = "ESTIMATED" });
                    Reply(new { cmdId = id, status = "ACK" });
                    if (scenario == FeedScenario.Normal)
                        Reply(new { cmdId = id, status = "DONE", exitPassed = true, pusherOutput = false, returnState = "ESTIMATED" });
                    if (scenario == FeedScenario.FeedError)
                        Reply(new { cmdId = id, status = "ERR", reason = "EXIT_STUCK" });
                    if (scenario == FeedScenario.SoftwareStop)
                    {
                        if (++_softwareStopFeedCount < stopOnFeed)
                        {
                            Reply(new { cmdId = id, status = "DONE", exitPassed = true, pusherOutput = false, returnState = "ESTIMATED" });
                            break;
                        }
                        _softwareStopFeedInterrupted = _softwareStopMainOn;
                        _interruptedFeedStarted.TrySetResult();
                        if (!deferStopButton)
                            PressStopButton();
                    }
                    break;
                case "RECOVER_PUSHER" when scenario == FeedScenario.SoftwareStop && _softwareStopFeedInterrupted && !_stopLocked:
                    _softwareStopFeedInterrupted = false;
                    Reply(new { cmdId = id, status = "DONE" });
                    break;
                case "SOFTWARE_STOP" when scenario == FeedScenario.SoftwareStop:
                    _stopLocked = true;
                    _stopToken = "uno-2";
                    Reply(new { cmdId = id, status = "DONE" });
                    break;
                case "SOFTWARE_STOP_RESET" when scenario == FeedScenario.SoftwareStop:
                    WaferCycleDemo.Check(root.Str("stopToken") == "uno-1" && !_stopPressed && _stopLocked,
                        "버튼 해제와 동일한 UNO 잠금 번호를 확인해야 합니다.");
                    _stopLocked = false;
                    Reply(new { cmdId = FeedId, status = "ERR", reason = "STOP_LOCKED" });
                    Reply(new { cmdId = id, status = "DONE", stopPressed = false, stopLocked = false, stopToken = "uno-1" });
                    break;
                case "SOFTWARE_STOP_STATE?" when scenario == FeedScenario.SoftwareStop:
                    Reply(new { cmdId = id, type = "STOP_STATE", stopPressed = _stopPressed, stopLocked = _stopLocked,
                        stopToken = _stopToken, mainPulseOutput = false, auxPulseOutput = false, pusherOutput = false,
                        activeCmdId = (string?)null, clampActiveCmdId = (string?)null });
                    break;
                default:
                    throw new InvalidOperationException($"예상하지 않은 시리얼 명령 · {cmd}");
            }
        }

        private void PressStopButton()
        {
            _softwareStopAuxOn = false;
            _softwareStopMainOn = false;
            _stopPressed = _stopLocked = true;
            Reply(new { type = "STOP_BUTTON", stopPressed = true, stopLocked = true, stopToken = "uno-1" });
        }

        public int Read(byte[] buffer)
        {
            if (Interlocked.Exchange(ref _deferredStopButton, 0) == 1)
                PressStopButton();

            if (_bytes.Count == 0 && scenario == FeedScenario.Reconnect && FeedId is not null)
            {
                _disconnected = true;
                throw new IOException("모의 USB가 끊겼습니다.");
            }

            if (_bytes.Count == 0)
                Thread.Sleep(5);

            // ACK와 DONE을 연달아 보내되 COM에서 여러 번 나뉘어 읽히는 상황을 재현한다.
            int count = Math.Min(24, _bytes.Count);
            for (int i = 0; i < count; i++)
                buffer[i] = _bytes.Dequeue();
            return count;
        }

        private void Reply<T>(T value) => Enqueue(JsonSerializer.Serialize(value) + "\r\n");

        private void Enqueue(string text)
        {
            foreach (byte value in Encoding.UTF8.GetBytes(text))
                _bytes.Enqueue(value);
        }
    }
}
