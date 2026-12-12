using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using MQTTnet;
using MQTTnet.Protocol;
using MQTTnet.Server;
using WpfHmi.Core.Models;
using WpfHmi.Core.Sources.Mqtt;
using WpfHmi.Core.Store;

int port = int.TryParse(Environment.GetEnvironmentVariable("R1_TEST_MQTT_PORT"), out int testPort) ? testPort : 21884;
const string cursor = "sim-CAM1";
// 착수 응답 유실, 장비 상태 만료, AGV 복구, CAM2 미도착과 공급 지연의 실제 대기를 포함한 시험 전체 제한이다.
using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(15));
var token = stop.Token;
var serverFactory = new MqttServerFactory();
using var server = serverFactory.CreateMqttServer(serverFactory.CreateServerOptionsBuilder()
    .WithDefaultEndpoint().WithDefaultEndpointBoundIPAddress(System.Net.IPAddress.Loopback)
    .WithDefaultEndpointBoundIPV6Address(System.Net.IPAddress.IPv6Loopback).WithDefaultEndpointPort(port).Build());
await server.StartAsync();
var factory = new MqttClientFactory();
using var client = factory.CreateMqttClient();
var incoming = Channel.CreateUnbounded<(string Topic, JsonElement Body)>();
string logDir = Path.Combine(Path.GetTempPath(), "r1-integrated-test-" + Guid.NewGuid().ToString("N"));
string pendingDir = Path.Combine(logDir, "mes-pending");
var seen = new List<(string Topic, JsonElement Body)>();
int pass = 0;
bool allowFeed = true;
bool markingReady = true;
bool? markingHealthy = null;
bool penParked = true;
bool markCommandReported = true;
bool legacyAuxLoadClear = false;
string? busyMarkId = null;
bool cam1Busy = false;
bool cam1Responds = true;
bool cam1Healthy = true;
bool cam1ReportsRecipe = true;
bool robotResponds = true;
bool reportRobotPallets = true;
bool robotHealthy = true;
bool robotReady = true;
string? recoveryInspectionLot = null;
string? recoveryMarkingLot = null;
bool expectRobotAlarm = false;
string? robotBusyId = null;
DateTimeOffset? robotStateSourceAt = null;
string? unconfirmedEventId = null;
string? conflictEventId = null;
bool storageMesWritable = true;
bool reportMesState = true;
bool r5AuxReported = false;      // R1-41: R5 STATE에 CAM2 점유 필드를 담을지(이전 R5는 필드 없음)
bool? r5AuxOccupied = null;      // true 보임 · false 비움 확인 · null 모름
string? r5AuxArrival = null;
string? lastAuxArrival = null;   // 시험이 마지막으로 보낸 AUX_AT_MARK 도착 ID
int? mesSpare = null;

client.ApplicationMessageReceivedAsync += evt =>
{
    var msg = evt.ApplicationMessage;
    using var json = JsonDocument.Parse(msg.Payload.ToArray());
    incoming.Writer.TryWrite((msg.Topic, json.RootElement.Clone()));
    return Task.CompletedTask;
};

await client.ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", port).Build(), token);
var filters = factory.CreateSubscribeOptionsBuilder().WithTopicFilter("line/#");
await client.SubscribeAsync(filters.Build(), token);
var info = new ProcessStartInfo("dotnet")
{
    RedirectStandardOutput = true,
    RedirectStandardError = true,
    UseShellExecute = false,
    CreateNoWindow = true,
};
info.ArgumentList.Add(Path.GetFullPath(args[0]));
info.ArgumentList.Add("--line");
info.Environment["R1_MQTT_HOST"] = "127.0.0.1";
info.Environment["R1_MQTT_PORT"] = port.ToString();
info.Environment["R1_MQTT_TLS"] = "false";
info.Environment["R1_SIM_R2_READY"] = "true";
info.Environment["R1_TEST_LEGACY_RECIPE_FIXTURE"] = "1";
info.Environment["R1_LOG_DIR"] = logDir;
info.Environment["R1_MES_PENDING_DIR"] = pendingDir;
info.Environment.Remove("R1_MQTT_USERNAME");
info.Environment.Remove("R1_MQTT_PASSWORD");
// H-012: LCD 송신은 기본 끔. 켜는 시험만 그 시험의 R1 자식 프로세스 환경에 넣는다(이 시험 프로세스 환경은 바꾸지 않음).
info.Environment.Remove("R1_ENABLE_LCD_DISPLAY");
using var process = Process.Start(info)!;
var stdout = process.StandardOutput.ReadToEndAsync();
var stderr = process.StandardError.ReadToEndAsync();
bool passed = false;

try
{
    bool lcdOnly = args.Contains("--lcd-only");
    bool clampOnly = args.Contains("--aux-clamp-only");
    bool removalOnly = args.Contains("--operator-removal-only");
    bool manualOnly = args.Contains("--manual-only");
    bool activeRecipeOnly = args.Contains("--active-recipe-only");
    bool palletStateOnly = args.Contains("--pallet-state-only");
    bool identityAndCountersOnly = args.Contains("--identity-and-counters-only");
    bool placementRecoveryOnly = args.Contains("--placement-recovery-only");
    bool pickupClearanceOnly = args.Contains("--pickup-clearance-only");
    bool parallelDockOnly = args.Contains("--parallel-dock-only");
    bool feedHandoffOnly = args.Contains("--feed-handoff-only");
    bool inspectionEventOnly = args.Contains("--inspection-event-only");
    if (clampOnly || lcdOnly || removalOnly || manualOnly || activeRecipeOnly || palletStateOnly ||
        identityAndCountersOnly || placementRecoveryOnly || pickupClearanceOnly || parallelDockOnly || feedHandoffOnly ||
        inspectionEventOnly)
    {
        await Wait("line/link", j => LinkIsConnected(j, "R1", true));
        process.Kill();
        await process.WaitForExitAsync(token);
        await Wait("line/link", j => LinkIsConnected(j, "R1", false));
        if (clampOnly)
        {
            await VerifyAuxClamp();
            Console.WriteLine("PASS H-013 / R1-32 and H-016 / R1-35: clamp motion, marking results, UNO reset, and local pen confirmation");
        }
        if (lcdOnly)
        {
            await VerifyInspectionDisplayDefaultOff();
            await VerifyInspectionDisplay();
        }
        if (removalOnly)
        {
            await VerifyOperatorRemoval();
            await VerifyOperatorRemoval(restartAfterWriteFailure: true);
            await VerifyRobotStoppedRemovalAndLateVerification();
        }
        if (placementRecoveryOnly)
            await VerifyPlacementRecoveryAfterRobotReturn();
        if (pickupClearanceOnly)
        {
            await SendReservation("LOT-PICKUP-CLEARANCE", null);
            await VerifyConcurrentMarking();
            await VerifyConcurrentNgQueue();
            await VerifyThreeWaferOverlap();
            await VerifyPickupClearanceOrder();
            await VerifyPickupAbove();
            await VerifyPickupSlotLifetime();
        }
        if (manualOnly)
        {
            await VerifyOperatorManual();
            await VerifyUnsupportedManualSpeed();
            await VerifyManualDeviceRoutes();
        }
        if (activeRecipeOnly)
            await VerifyActiveRecipeStartup();
        if (palletStateOnly)
            await VerifyPalletSlotStates();
        if (parallelDockOnly)
            await VerifyParallelDockSwaps();
        if (identityAndCountersOnly)
        {
            await VerifyCameraIdentityMismatch();
            await VerifyCounterRunRestore();
        }
        if (feedHandoffOnly)
        {
            await SendLot("LOT-H025-no-next-feed");
            await VerifyAuxMarkArrivalTimeout();
            await VerifyFeedRecoveryHandoff();
        }
        if (inspectionEventOnly)
            await VerifyInspectionEventKinds();
        passed = true;
        return;
    }
    if (args.Contains("--recovery-only"))
    {
        await Wait("line/link", j => LinkIsConnected(j, "R1", true));
        process.Kill();
        await process.WaitForExitAsync(token);
        await Wait("line/link", j => LinkIsConnected(j, "R1", false));
        await VerifyCameraRecovery();
        await VerifyMqttRobotRecovery();
        await VerifyMqttDockRecovery();
        await VerifyNgExitSensor();
        Console.WriteLine("H-009 operation recovery integration passed.");
        passed = true;
        return;
    }
    await Wait("line/equip/cam1", j => Str(j, "sub") == "검사 대기");
    var initialState = seen.First(x => x.Topic == "line/state").Body;
    Assert(HasCounters((await ReadRetained("line/counters"))["line/counters"], 0, 0, 0, 0), "Initial counters are retained zeroes");
    Assert(Str(initialState, "run") == "IDLE" && !initialState.GetProperty("drainCompleted").GetBoolean(),
        "Initial IDLE is not a completed drain");
    var initialPallets = (await ReadRetained("line/pallets"))["line/pallets"];
    Assert(!initialPallets.TryGetProperty("spare", out _) &&
        HasPallet(initialPallets, "A", "LOADING", null, null, null, null) &&
        HasPallet(initialPallets, "B", "LOADING", null, null, null, null),
        "R1 initially reports both docks and leaves unconfirmed inventory absent");
    for (int i = 1; i <= 4; i++)
        await Send("line/r4/event", new { type = "SLOT_STATE", slot = $"A{i}", state = "EMPTY", palletPresent = true });
    await Send("line/r4/event", new { type = "SLOT_STATE", slot = "B1", state = "EMPTY", palletPresent = true });
    await Wait("line/equip/marking", j => Str(j, "sub") == "마킹 대기");
    var initialClock = await Wait("line/state", j => Str(j, "run") == "IDLE" && Uptime(j) > Uptime(initialState));
    Assert(R2CommandCount(logDir, "MAIN_RUN") == 0, "Program uptime advances before any RUN");
    mesSpare = 2;
    await Wait("line/pallets", j => j.TryGetProperty("spare", out var value) && value.GetInt32() == 2);
    var knownStock = (await ReadRetained("line/pallets"))["line/pallets"];
    Assert(knownStock.GetProperty("spare").GetInt32() == 2 && HasPallet(knownStock, "A", "LOADING", null, null, null, null),
        "WPF receives the retained MES count alongside unchanged dock data");
    mesSpare = 0;
    await Wait("line/pallets", j => j.TryGetProperty("spare", out var value) && value.GetInt32() == 0);
    reportMesState = false;
    await Wait("line/pallets", j => !j.TryGetProperty("spare", out _));
    Assert(!(await ReadRetained("line/pallets"))["line/pallets"].TryGetProperty("spare", out _),
        "An expired count becomes unknown rather than remaining at zero");
    mesSpare = 1;
    reportMesState = true;
    await Wait("line/pallets", j => j.TryGetProperty("spare", out var value) && value.GetInt32() == 1);
    await Send("mes/lot", new { lot_no = "BAD-LOT", status = "RUN" });
    await Command("W-no-lot", "RUN");
    await WaitAck("W-no-lot", "ACK");
    var noLot = await WaitAck("W-no-lot", "ERR");
    Assert(Str(noLot, "reason")!.Contains("로트 없음") && R2CommandCount(logDir, "MAIN_RUN") == 0,
        "RUN without a valid MES lot must not start the belt");
    await Send("mes/lot", new { lot_no = (string?)null, next = new { lot_no = "LOT-NEXT", status = "PENDING" } },
        retain: true);
    await Wait("line/state", j => Str(j, "lot") == "" && Str(j, "nextLot") == "LOT-NEXT");
    await Command("W-pending-only", "RUN");
    Assert(Str(await WaitAck("W-pending-only", "ERR"), "reason")!.Contains("로트 없음") &&
        R2CommandCount(logDir, "MAIN_RUN") == 0, "A reservation alone must not start the belt");
    await SendLot("LOT-BOOT");
    await Wait("line/state", j => Str(j, "lot") == "LOT-BOOT");
    await TestLotStart();
    await Wait("line/state", j => Str(j, "lot") == "LOT-A" && Str(j, "recipe") == "STD" &&
        j.GetProperty("recipeVersion").GetInt32() == 1 && j.GetProperty("nextLot").ValueKind == JsonValueKind.Null);
    await WaitAck("W-lot-ok", "DONE");
    await SendReservation("LOT-A", "LOT-NEXT");
    await Wait("line/state", j => Str(j, "lot") == "LOT-A" && Str(j, "nextLot") == "LOT-NEXT");
    await Command("W1", "RUN");
    await WaitAck("W1", "ACK");
    await WaitAck("W1", "DONE");
    await Command("W1", "RUN");
    await WaitAck("W1", "DONE");

    string? runId = null;
    for (int disc = 1; disc <= 4; disc++)
    {
        await Fed(disc);
        if (disc == 1)
        {
            await Command("W-lot-running", "START_LOT", "LOT-NEXT");
            Assert(Str(await WaitAck("W-lot-running", "ERR"), "reason")!.Contains("벨트가 멈춘 뒤"),
                "START_LOT must reject an active line");
            await SendReservation("LOT-A", null);
            await Wait("line/state", j => Str(j, "run") == "RUNNING" && Str(j, "lot") == "LOT-A" &&
                j.GetProperty("nextLot").ValueKind == JsonValueKind.Null);
            var lotState = await ReadRetained("line/state");
            Assert(Str(lotState["line/state"], "lot") == "LOT-A" &&
                lotState["line/state"].GetProperty("nextLot").ValueKind == JsonValueKind.Null,
                "A new WPF subscriber must see the active lot with the canceled reservation cleared");
            robotReady = false;
            await WaitRobotPoll("not-ready");
        }
        if (disc == 2)
        {
            await Arrive(disc);
            await Send("mes/line/cmd", new { cmdId = "M-wrong-run", cmd = "HOLD_DISC", runId = "old-run", discNo = disc });
            await WaitMes("M-wrong-run", "ERR");
            await Send("mes/line/cmd", new { cmdId = "M-hold-2", cmd = "HOLD_DISC", runId, discNo = disc });
            await WaitMes("M-hold-2", "HOLD_APPLIED");
            await Inspect(disc, false, sendArrival: false);
            await Send("mes/line/cmd", new { cmdId = "M-wrong-release", cmd = "RELEASE_DISC", holdId = "old-hold", discNo = disc });
            await WaitMes("M-wrong-release", "ERR");
            Assert(FeedCount() == 2 && seen.Count(x => x.Topic == "line/r4/cmd" && Str(x.Body, "cmd") == "PICK_OK") == 1,
                "Holding disc 2 must block its pickup and the next feed");
            await Send("mes/line/cmd", new { cmdId = "M-release-2", cmd = "RELEASE_DISC", holdId = "M-hold-2", discNo = disc });
            await WaitMes("M-release-2", "DONE");
            await Command("W-resume-recheck", "RUN");
            await WaitAck("W-resume-recheck", "DONE");
            Assert(HasCounters((await ReadRetained("line/counters"))["line/counters"], 2, 2, 0, 0),
                "Resuming the same run after recheck must preserve the counters");
        }
        else
        {
            await Inspect(disc, false, sendArrival: disc != 1);
            if (disc == 1)
            {
                runId = Str(await Wait("line/mes/event", j => Str(j, "event") == "INSPECTION_RESULT"), "runId");
                await Checkpoint("disc-main");
                var onBelt = (await ReadRetained("line/discs"))["line/discs"];
                Assert(HasDiscPosition(onBelt, 1, "MAIN_BELT", 0.5, "OK"), "CAM1 places a numbered wafer on the main belt");
                await Arrive(disc);
            }
        }
        if (disc == 1)
        {
            await Checkpoint("pick-blocked");
            Assert(!seen.Any(x => x.Topic == "line/r4/cmd" && Str(x.Body, "cmd") == "PICK_OK"),
                "A healthy R4 that is not ready must wait for a new pickup");
            var atStation = (await ReadRetained("line/discs"))["line/discs"];
            Assert(HasDiscPosition(atStation, 1, "STATION", 0, "OK"), "CAM3 moves the wafer icon to the pickup station");
            robotReady = true;
        }
        var pick = await Wait("line/r4/cmd", j => Str(j, "cmd") == "PICK_OK");
        Assert(Str(pick, "slot") == $"A{disc}", "slot assignment");
        if (disc == 2)
        {
            await Send("mes/line/cmd", new { cmdId = "M-release-2", cmd = "RELEASE_DISC", holdId = "M-hold-2", discNo = disc });
            await WaitMes("M-release-2", "DONE");
            Assert(seen.Count(x => x.Topic == "line/r4/cmd" && Str(x.Body, "slot") == "A2" && Str(x.Body, "cmd") == "PICK_OK") == 1,
                "Release retry must only replay the reply");
        }
        string id = Str(pick, "cmdId")!;
        if (disc == 1)
        {
            robotBusyId = id;
            await WaitRobotPoll("busy");
            Assert(FeedCount() == 1 && seen.Count(x => x.Topic == "line/r4/cmd" && Str(x.Body, "cmd") == "PICK_OK") == 1,
                "A matching busy R4 must continue the current pickup without a new feed or command");
            Assert(LogOccurrenceCount(logDir, "\"kind\":\"r4-slots-invalidated\"") == 0,
                "A healthy busy R4 must retain the CAM3 empty-slot observations");
            var onRobot = (await ReadRetained("line/discs"))["line/discs"];
            Assert(HasDiscPosition(onRobot, 1, "ROBOT", 0, "OK"), "The matching R4 busy report moves the icon to the robot");
        }
        await Send("line/r4/event", new { type = "SLOT_VERIFIED", cmdId = id, slot = $"A{disc}", state = "OCCUPIED", angleResult = disc == 3 ? "NG" : "OK" });
        if (disc == 1)
        {
            await Checkpoint("pallet-waits-for-robot");
            var reservedPallet = (await ReadRetained("line/pallets"))["line/pallets"];
            Assert(HasPallet(reservedPallet, "A", "LOADING", null, null, null, null),
                "A slot must not show the reserved disc before the robot returns");
        }
        await Send("line/r4/reply", new { cmdId = id, status = "DONE" });
        robotBusyId = null;
        var placed = await Wait("line/event", j => Str(j, "type") == "PLACED");
        Assert(placed.GetProperty("disc").GetInt32() == disc && Str(placed, "to") == $"팔레트 A-{disc}", "WPF pallet destination");
        if (disc == 1)
        {
            await Checkpoint("pallet-first-loaded");
            var partialPallet = (await ReadRetained("line/pallets"))["line/pallets"];
            Assert(HasPallet(partialPallet, "A", "LOADING", 1, null, null, null),
                "A reconnecting WPF must receive the confirmed disc number in the correct slot");
        }
    }
    var swap = await Wait("line/mes/cmd", j => Str(j, "cmd") == "SWAP_REQUEST");
    Assert(Str(swap, "dock") == "A", "full A dock swap");
    string jobId = Str(swap, "jobId")!;
    await Send("mes/line/reply", new { type = "SWAP_DONE", dock = "A", jobId, fullRemoved = true, emptyPlaced = true });
    await Checkpoint("dock-completion-before-grant");
    Assert(!seen.Any(row => row.Topic == "line/event" && Str(row.Body, "type") == "AGV_SWAP"),
        "A swap completion before dock permission must not release the reservation");
    var swappingPallets = (await ReadRetained("line/pallets"))["line/pallets"];
    Assert(HasPallet(swappingPallets, "A", "SWAPPING", 1, 2, 3, 4) &&
        HasPallet(swappingPallets, "B", "LOADING", null, null, null, null),
        "An unverified swap cannot clear the loaded pallet or change the other dock");
    await WaitRobotPoll("dock-robot-standby");
    await DockAccess(jobId, "dock-initial", "A", granted: true);
    string persistedDock = Directory.GetFiles(pendingDir, "dock-reservation.state", SearchOption.AllDirectories).Single();
    string dockScope = Path.GetFileName(Path.GetDirectoryName(persistedDock))!;
    string dockState = File.ReadAllText(persistedDock);
    await Send("mes/line/reply", new { type = "SWAP_PROGRESS", jobId, dock = "A", stage = "PAUSED" });
    await DockAccess(jobId, "dock-initial", "A", granted: false);
    await DockAccess(jobId, "dock-unknown", "A", granted: false, position: "UNKNOWN");
    await DockAccess(jobId, "dock-resume", "A", granted: true, position: "INSIDE");
    string resumedDockState = File.ReadAllText(persistedDock);
    await Send("mes/line/reply", new { type = "SWAP_PROGRESS", jobId = "older-swap", dock = "A", stage = "DELAYED" });
    await Send("mes/line/reply", new { type = "SWAP_PROGRESS", jobId, dock = "B", stage = "DELAYED" });
    await Checkpoint("unrelated-swap-delay");
    Assert(LogOccurrenceCount(logDir, "\"kind\":\"swap-delayed\"") == 0,
        "Delay reports for the wrong job or dock must be ignored");

    await Send("mes/line/reply", new { type = "SWAP_PROGRESS", jobId, dock = "A", stage = "DELAYED", agvStep = "DROPPED" });
    await Wait("line/equip/agv", j => Str(j, "state") == "WARN" && Str(j, "sub") == "▲ A 도크 교체 지연");
    await Send("mes/line/reply", new { type = "SWAP_PROGRESS", jobId, dock = "A", stage = "DELAYED", agvStep = "DROPPED" });
    await Checkpoint("duplicate-swap-delay");
    Assert(LogOccurrenceCount(logDir, "\"kind\":\"swap-delayed\"") == 1 &&
        File.ReadAllText(persistedDock) == resumedDockState &&
        !seen.Any(row => row.Topic == "line/event" && Str(row.Body, "type") == "AGV_SWAP"),
        "Delay must log once and preserve the current swap and dock grant");
    await Send("mes/line/reply", new { type = "SWAP_PROGRESS", jobId, dock = "A", stage = "DELAYED", reason = "최종 이탈 대기" });
    await Wait("line/equip/agv", j => Str(j, "state") == "WARN" && Str(j, "sub") == "▲ A 도크 교체 지연 · 최종 이탈 대기");
    var swapWarning = await ReadRetained("line/equip/agv");
    Assert(Str(swapWarning["line/equip/agv"], "sub") == "▲ A 도크 교체 지연 · 최종 이탈 대기",
        "A reconnecting WPF must receive the current delay and its reported reason");

    await Send("mes/line/reply", new { type = "SWAP_DONE", dock = "A", jobId, fullRemoved = true, emptyPlaced = true });
    await Wait("line/event", j => Str(j, "type") == "AGV_SWAP" && Str(j, "to") == "A");
    await Wait("line/equip/agv", j => Str(j, "state") == "IDLE" && Str(j, "sub") == "운반 대기");
    Assert(Directory.GetFiles(pendingDir, "dock-reservation.state", SearchOption.AllDirectories).Length == 0,
        "A verified swap must release the persisted reservation");
    var exchangedPallets = (await ReadRetained("line/pallets"))["line/pallets"];
    Assert(HasPallet(exchangedPallets, "A", "LOADING", null, null, null, null) &&
        HasPallet(exchangedPallets, "B", "LOADING", null, null, null, null),
        "Only a verified swap publishes the replacement pallet as empty");

    await Fed(5);
    await Inspect(5, true);
    var ng = await Wait("line/r4/cmd", j => Str(j, "cmd") == "PICK_NG");
    var mesInspection = seen.Last(x => x.Topic == "line/mes/event" && Str(x.Body, "event") == "INSPECTION_RESULT").Body;
    var mesDie = mesInspection.GetProperty("dies").EnumerateArray().Single(die => Str(die, "die") == "D2");
    Assert(Str(mesInspection, "name") == "INSPECTED" && Str(mesInspection, "result") == "NG" &&
        Str(mesDie, "status") == "NG" && Str(mesDie, "type") == "OPEN" && mesDie.GetProperty("x_mm").GetDouble() == 5.25,
        "MES must receive the inspection name, verdict, and defect row used to create its disc record");
    var wpfInspection = seen.Last(x => x.Topic == "line/event" && Str(x.Body, "type") == "INSPECTED")
        .Body.GetProperty("inspection");
    var wpfDie = wpfInspection.GetProperty("dies").EnumerateArray().Single(die => Str(die, "name") == "D2");
    Assert(wpfInspection.GetProperty("disc").GetInt32() == 5 && Str(wpfInspection, "result") == "NG" &&
        Str(wpfDie, "state") == "OPEN" && wpfDie.GetProperty("xMm").GetDouble() == 5.25,
        "WPF must receive the inspection result, defect kind and die coordinates");
    await SendLot("LOT-B", "SLOW", 2);
    await Wait("line/event", j => Str(j, "type") == "ALARM" && Str(j, "level") == "WARN");
    var beforeDrain = await ReadRetained("line/state");
    Assert(Str(beforeDrain["line/state"], "lot") == "LOT-A" &&
        Str(beforeDrain["line/state"], "recipe") == "STD" && R2CommandCount(logDir, "MAIN_STOP") == 1,
        "A new MES lot cannot change the active NG recipe or stop the line");
    await Command("W2", "DRAIN");
    await WaitAck("W2", "ACK");
    await WaitAck("W2", "DONE");
    var draining = (await ReadRetained("line/state"))["line/state"];
    Assert(Str(draining, "run") == "DRAINING" && !draining.GetProperty("drainCompleted").GetBoolean(),
        "DRAIN acceptance does not establish completion");
    await Command("W2-resume", "RUN");
    await WaitAck("W2-resume", "ERR");
    var pickId = Str(ng, "cmdId");
    await Send("line/r4/event", new { type = "RELEASED", cmdId = pickId });
    await Send("line/r4/event", new { type = "CLEAR_AUX", cmdId = pickId });
    await Send("line/r5/event", new { type = "AUX_AT_MARK", arrivalId = "mark-arrival", discNo = 5 });
    await Wait("line/event", j => Str(j, "type") == "PLACED" && Str(j, "to") == "보조 벨트");
    var check = await Wait("line/r5/cmd", j => Str(j, "cmd") == "CHECK_DISC_STOP");
    await Send("line/r5/reply", new { type = "AUX_DISC_STOPPED", cmdId = Str(check, "cmdId"), arrivalId = "mark-arrival", stopped = true });
    var mark = await Wait("line/r5/cmd", j => Str(j, "cmd") == "MARK");
    string markId = Str(mark, "cmdId")!;
    Assert(mark.GetProperty("targets")[0].GetProperty("markMm").GetProperty("x").GetDouble() == 5.25, "mark coordinates");
    await Send("line/r5/reply", new { cmdId = markId, status = "DONE" });
    await Send("line/r5/event", new { type = "MARK_VERIFIED", cmdId = markId, results = new[] { new { die = "D2", result = "OK" } } });
    await Send("line/r5/event", new { type = "PEN_CLEAR", cmdId = markId });
    await Send("line/r5/event", new { type = "AUX_DISCHARGED", arrivalId = "mark-arrival" });
    var discharge = await Wait("line/mes/event", j => Str(j, "event") == "AUX_DISCHARGED");
    Assert(discharge.GetProperty("discNo").GetInt32() == 5 && Str(discharge, "cycleId") is not null,
        "Normal NG discharge must identify the wafer before a belt-empty observation");
    await Send("line/r5/event", new { type = "AUX_DISCHARGED", arrivalId = "mark-arrival" });
    await Send("line/r5/event", new { type = "AUX_EMPTY", arrivalId = "mark-arrival" });
    await Wait("line/event", j => Str(j, "type") == "BINNED" && j.GetProperty("disc").GetInt32() == 5 && Str(j, "detail") == "마킹 성공");
    Assert(seen.Count(row => row.Topic == "line/mes/event" && Str(row.Body, "event") == "AUX_DISCHARGED") == 1 &&
        seen.Any(row => row.Topic == "line/mes/event" && Str(row.Body, "event") == "AUX_EMPTY" &&
            !row.Body.TryGetProperty("cycleId", out _) && !row.Body.TryGetProperty("discNo", out _)),
        "Discharge duplicates count once and belt-empty reports no wafer identifiers");
    await Checkpoint("drain-waits-for-robot");
    Assert(!seen.Any(x => x.Topic == "line/event" && Str(x.Body, "type") == "DRAIN_DONE"),
        "Drain must wait for the R4 result even when the NG wafer reached the bin");
    await Send("line/r4/reply", new { cmdId = pickId, status = "DONE" });
    var drainFinished = await Wait("line/state", j => Str(j, "run") == "IDLE");
    Assert(drainFinished.GetProperty("drainCompleted").GetBoolean() && Str(drainFinished, "lot") == "LOT-B" &&
        Str(drainFinished, "recipe") == "SLOW" && drainFinished.GetProperty("recipeVersion").GetInt32() == 2,
        "The first IDLE after drain must already include completion");
    await Wait("line/event", j => Str(j, "type") == "DRAIN_DONE");
    var drainSnapshot = (await ReadRetained("line/state"))["line/state"];
    Assert(Str(drainSnapshot, "run") == "IDLE" && drainSnapshot.GetProperty("drainCompleted").GetBoolean(),
        "A WPF client subscribing after DRAIN_DONE must restore drain completion from state");
    var stoppedClock = await Wait("line/state", j => Str(j, "run") == "IDLE" && Uptime(j) > Uptime(drainSnapshot));
    Assert(stoppedClock.GetProperty("drainCompleted").GetBoolean() && Uptime(stoppedClock) > Uptime(initialClock),
        "Program uptime is not reset by drain and continues while stopped");
    await Send("line/cmd/result/get", new { cmdId = "W2" });
    await Wait("line/cmd/result", j => Str(j, "status") == "DONE");
    Assert(seen.Count(x => x.Topic == "line/mes/event" && Str(x.Body, "event") == "DISC_COMPLETED") == 5, "MES records");
    var exitRecords = seen.Where(x => x.Topic == "line/mes/event" && Str(x.Body, "event") == "EXIT_IR").Select(x => x.Body).ToArray();
    Assert(exitRecords.Length == 5 && exitRecords.Select(x => Str(x, "eventId")).Distinct().Count() == 5 &&
        exitRecords.All(x => Str(x, "equip") == "feeder" && x.GetProperty("value").GetInt32() == 1 &&
            Str(x, "discNo") is null && Str(x, "cycleId") is { Length: > 0 }),
        "MES needs one EXIT_IR per confirmed feed, with the original cycle and without guessing the disc number");
    var slots = seen.Where(x => x.Topic == "line/mes/event" && Str(x.Body, "event") == "SLOT_VERIFIED").Select(x => x.Body).ToArray();
    Assert(slots.Length == 4 && slots.All(x => Str(x, "equip") == "robot" && Str(x, "dock") == "A" &&
        x.GetProperty("occupied").GetBoolean() && Str(x, "slot") == $"A{x.GetProperty("discNo").GetInt32()}"),
        "MES needs a confirmed SLOT_VERIFIED with a dock and slot for every OK wafer");
    Assert(seen.Where(x => x.Topic == "line/mes/event").All(x =>
        Str(x.Body, "lotNo") == "LOT-A" && x.Body.GetProperty("recipeVersion").GetInt32() == 1),
        "Every result from the first run must keep the feed lot and recipe, including NG results produced during a change");
    Assert(seen.Any(x => x.Topic == "line/mes/event" && Str(x.Body, "event") == "MARK_RESULT"
        && Str(x.Body, "die") == "D2" && Str(x.Body, "markRequestId") == markId), "MES mark");
    Assert(seen.Any(x => x.Topic == "line/mes/event" && Str(x.Body, "angleResult") == "NG"), "angle defect record");
    Assert(FeedCount() == 5, "drain blocked next feed");
    Assert(HasCounters((await ReadRetained("line/counters"))["line/counters"], 5, 4, 1, 0),
        "The drained run must preserve per-cycle inspection totals for a reconnecting WPF");
    // 빈 슬롯이 있어도 투입을 막아 둔 상태에서 일시정지와 알람 확인을 따로 시험한다.
    allowFeed = false;
    await Wait("line/r3/cmd", j => Str(j, "cmd") == "STATE?");
    await Command("W3", "RUN");
    await WaitAck("W3", "ACK");
    await WaitAck("W3", "DONE");
    Assert(HasCounters(await Wait("line/counters", j => HasCounters(j, 0, 0, 0, 0)), 0, 0, 0, 0),
        "A new run must publish zeroed counters before a new wafer is admitted");
    var runningAgain = (await ReadRetained("line/state"))["line/state"];
    Assert(Str(runningAgain, "run") == "RUNNING" && !runningAgain.GetProperty("drainCompleted").GetBoolean() &&
        Uptime(runningAgain) >= Uptime(stoppedClock), "The next RUN clears drain completion and preserves program uptime");
    await Command("W4", "PAUSE");
    await WaitAck("W4", "ACK");
    await WaitAck("W4", "DONE");
    Assert(seen.Any(x => x.Topic == "line/state" && Str(x.Body, "run") == "PAUSED" &&
        !x.Body.GetProperty("drainCompleted").GetBoolean()), "PAUSE must not set drain completion");
    var pauseSnapshot = (await ReadRetained("line/state"))["line/state"];
    var pausedClock = await Wait("line/state", j => Str(j, "run") == "PAUSED" && Uptime(j) > Uptime(pauseSnapshot));
    var reconnectedClock = (await ReadRetained("line/state"))["line/state"];
    Assert(Str(reconnectedClock, "run") == "PAUSED" && Uptime(reconnectedClock) >= Uptime(pausedClock),
        "A reconnecting WPF must receive the latest program uptime during PAUSE");
    await Send("mes/lot", new { lot_no = (string?)null }, retain: true);
    await Wait("line/state", j => Str(j, "run") == "PAUSED" && Str(j, "lot") == "");
    await Command("W-closed-lot", "RUN");
    await WaitAck("W-closed-lot", "ERR");
    await SendLot("LOT-C");
    await Wait("line/state", j => Str(j, "run") == "PAUSED" && Str(j, "lot") == "LOT-C");
    await Command("W5", "RUN");
    await WaitAck("W5", "DONE");
    var resumedClock = (await ReadRetained("line/state"))["line/state"];
    Assert(Str(resumedClock, "run") == "RUNNING" && Uptime(resumedClock) >= Uptime(pausedClock),
        "Resuming from PAUSE must preserve program uptime");
    markingReady = false;
    var alarms = await Wait("line/alarm", j => j.ValueKind == JsonValueKind.Array && j.GetArrayLength() == 1);
    var alarm = alarms[0];
    string alarmId = alarm.GetProperty("alarmId").GetString()!;
    Assert(Str(alarm, "level") == "ALARM" && Str(alarm, "code") == "R5_UNHEALTHY"
        && Str(alarm, "detail")!.Contains("R5 마킹 장치 이상")
        && alarm.GetProperty("ts").TryGetDateTimeOffset(out _) && !string.IsNullOrWhiteSpace(Str(alarm, "title"))
        && !string.IsNullOrWhiteSpace(Str(alarm, "detail")), "WPF active alarm schema");
    await Wait("line/event", j => Str(j, "type") == "ALARM" && Str(j, "alarmId") == alarmId);
    await Send("line/cmd", new
    {
        cmdId = "W6",
        cmd = "ALARM_ACK",
        ts = DateTimeOffset.UtcNow,
        user = "test",
        args = new { alarmId }
    });
    await WaitAck("W6", "DONE");
    Assert(seen.Any(x => x.Topic == "line/event" && Str(x.Body, "type") == "OPERATOR"
        && Str(x.Body, "alarmId") == alarmId && Str(x.Body, "user") == "test"), "alarm ACK history");
    var snapshots = await ReadRetained("line/alarm", "line/equip/feeder", "line/equip/mainbelt", "line/link");
    Assert(Str(snapshots["line/alarm"][0], "alarmId") == alarmId &&
        snapshots["line/alarm"][0].GetProperty("acknowledged").GetBoolean() &&
        Str(snapshots["line/equip/feeder"], "state") == "IDLE" &&
        Str(snapshots["line/equip/mainbelt"], "state") == "IDLE", "WPF reconnect retained snapshots");
    var r5UnhealthyState = (await ReadRetained("line/state"))["line/state"];
    Assert(Str(r5UnhealthyState, "runHoldReason")?.Contains("R5 마킹 장치 이상") == true,
        "The WPF run hold must show the explicit R5 fault");
    var links = snapshots["line/link"];
    Assert(LinkIsConnected(links, "R1", true) && LinkIsConnected(links, "R2", true) && LinkIsConnected(links, "R5", true),
        "R1/R2 link missing or R5 not-ready response was treated as a disconnection");
    Assert(seen.Count(x => x.Topic == "line/event" && Str(x.Body, "type") == "PLACED") == 5 &&
        !seen.Any(x => x.Topic == "line/event" && Str(x.Body, "type") == "DISC_COMPLETED"), "WPF completion events were duplicated");
    Assert(FeedCount() == 5, "pause and alarm did not start a feed");
    int beltRunsBeforeRecovery = R2CommandCount(logDir, "MAIN_RUN");
    int alarmRecoveryCheckpoint = seen.Count;
    expectRobotAlarm = true;
    markingReady = true;
    await Wait("line/event", j => Str(j, "type") == "ALARM_CLEARED" && Str(j, "alarmId") == alarmId);
    await Wait("line/state", j => Str(j, "run") == "IDLE");
    expectRobotAlarm = false;
    Assert(seen.Skip(alarmRecoveryCheckpoint).Where(x => x.Topic == "line/alarm")
        .SelectMany(x => x.Body.EnumerateArray()).All(a => Str(a, "alarmId") == alarmId),
        "Recovery may update blockers on the same alarm only");
    Assert(R2CommandCount(logDir, "MAIN_RUN") == beltRunsBeforeRecovery, "Alarm clearance must leave the belt stopped");
    cam1Responds = false;
    var staleLinks = await Wait("line/link", j => LinkIsConnected(j, "R3", false));
    var staleCam1 = staleLinks.EnumerateArray().Single(row => Str(row, "owner") == "R3");
    Assert(staleCam1.TryGetProperty("lastSeen", out var lastSeen) && lastSeen.TryGetDateTimeOffset(out _) &&
        !staleCam1.TryGetProperty("latencyMs", out _), "expired R3 link must keep the last observation only");

    // 정상 종료 경로를 거치지 않고 프로세스를 끊어야 브로커의 LWT를 실제로 확인할 수 있다.
    process.Kill();
    await process.WaitForExitAsync(token);
    await Wait("line/link", j => LinkIsConnected(j, "R1", false));
    var afterLoss = await ReadRetained("line/link");
    Assert(afterLoss["line/link"].GetArrayLength() == 1 && LinkIsConnected(afterLoss["line/link"], "R1", false),
        "R1 LWT was not retained or left stale device states");
    await VerifyMesRestart();
    foreach (string code in new[] { "R4_COMMAND_MISMATCH", "R4_UNHEALTHY", "COMM_LOST" })
        await VerifyRobotFault(code);
    await VerifyMarkingExceptions();
    await VerifyAuxMarkArrivalTimeout();
    await VerifyOkLotChange();
    await VerifyDockRecovery(jobId, dockScope, dockState);
    await VerifyParallelDockSwaps();
    await VerifyDockRecoveryTimeout(dockScope);
    await VerifyConcurrentMarking();
    await VerifyConcurrentNgQueue();
    await VerifyThreeWaferOverlap();
    await VerifyPickupClearanceOrder();
    await VerifyPickupAbove();
    await VerifyLotStartRestart();
    await VerifyLateLotOccupancy();
    await VerifyLostLotActivation();
    await VerifyFirstLotClearanceRecovery();
    await VerifyNgExitSensor();
    await VerifyMqttRobotRecovery();
    await VerifyLotRollback();
    await VerifyRepeatedDiscHold();
    await VerifyNgPickupClearance();
    await VerifyRecheckAtAuxEntry();
    await VerifyRecheckAfterAuxEntry();
    await VerifyLineClearanceRestart();
    await VerifyCameraIdentityMismatch();
    await VerifyCounterRunRestore();
    await VerifyOperatorManual();
    await VerifyUnsupportedManualSpeed();
    await VerifyManualDeviceRoutes();
    await VerifyBinReportReplay();
    await VerifyOperatorRemoval();
    await VerifyOperatorRemoval(restartAfterWriteFailure: true);
    await VerifyFeedFaultRecovery();
    await VerifyInterruptedFeedRecovery();
    await VerifyPauseThenAlarmRun();
    await VerifyRestartFeedFaultRecovery();
    await VerifyRestartClampRecovery();
    await VerifyRestartClampAlarmAfterUsbDrop();
    await VerifyNgHandoffRestored();
    await VerifyNgClearedBeforeRemoval();
    await VerifyNgHandoffTimeoutRemoval();
    await VerifyRobotStoppedRemovalAndLateVerification();
    await VerifyMesStorageInitialThresholds();
    await VerifyMesStorageCapacity();
    await VerifyMesStorageDelayAndBatch();
    await VerifyMesStorageWriteFailure();
    // 저장 장애 시험의 최종 알람을 다음 실행의 레시피 시험으로 넘기지 않는다.
    await Wait("line/link", j => LinkIsConnected(j, "R1", false));
    await VerifyActiveRecipeStartup();
    await VerifyPalletSlotStates();
    await VerifyLongFeedKeepsStateCurrent();
    await VerifyUnavailableR2UsbAtStartup();
    await VerifyPlacementRecoveryAfterRobotReturn();
    await Wait("line/link", j => LinkIsConnected(j, "R1", false));
    await VerifyAuxClamp();
    await VerifyInspectionDisplayDefaultOff();
    await VerifyInspectionDisplay();
    await VerifyFeedRecoveryHandoff();
    await VerifyInspectionEventKinds();
    await VerifyPickupSlotLifetime();
    Console.WriteLine("PASS integrated MQTT: CIRCLE recipe, operator clamp recovery, two CAM2 stop checks, lost/unknown clamp results");
    Console.WriteLine("PASS integrated MQTT: link snapshots, device reply expiry, retained R1 LWT");
    Console.WriteLine("PASS integrated MQTT: PAUSE, explicit R5 fault distinct from connection and recipe status, ALARM_ACK while active");
    Console.WriteLine("PASS integrated MQTT: program uptime refreshes in IDLE and PAUSED and continues across new runs and WPF reconnect");
    Console.WriteLine("PASS integrated MQTT: retained disc snapshots follow confirmed stages and show both concurrent wafers");
    Console.WriteLine("PASS integrated MQTT: retained pallets confirm numbered slots, preserve them while swapping and clear them on verified exchange");
    Console.WriteLine("PASS integrated MQTT: MES spare count is relayed, distinguishes confirmed zero from stale data, and recovers");
    Console.WriteLine("PASS integrated MQTT: AGV recovery retries a lost status and stops after three queries while honoring late completion");
    Console.WriteLine("PASS integrated MQTT: RUN dedup, 4 OK, AGV swap, NG mark, 5 MES completions, DRAIN/result and retained completion");
    Console.WriteLine("PASS integrated MQTT: older-lot and legacy MES events replay unchanged after restart under a new lot");
    Console.WriteLine("PASS integrated MQTT: MES conflict is logged, retained on disk and excluded from retransmission");
    Console.WriteLine("PASS integrated MQTT: recheck stops at pickup, release remains stopped, and a separate RUN resumes the same cycle");
    Console.WriteLine("PASS integrated MQTT: recheck at NG load requires fresh R2 IR and R4 handoff, with no AUX_RUN or MARK");
    Console.WriteLine("PASS integrated MQTT: recheck during marking waits for pen park, while an already discharging wafer reaches the bin");
    Console.WriteLine("PASS integrated MQTT: R4 standby gate, matching busy pickup, stale or wrong query ID, mismatched pickup, unhealthy and expired state");
    Console.WriteLine("PASS integrated MQTT: R4 unhealthy after DONE keeps the slot reserved until matching clearance and operator removal without restarting R1");
    Console.WriteLine("PASS integrated MQTT: R5 retries only the missing die once, waits for PEN_CLEAR, and requires discharge and empty-belt reports");
    Console.WriteLine("PASS integrated MQTT: missing CAM2 arrival stops the auxiliary belt at 10s and rejects a late arrival");
    Console.WriteLine("PASS integrated MQTT: CAM1 inspection payloads align with the MES and WPF consumers");
    Console.WriteLine("PASS integrated MQTT: retained MES lot, no-lot RUN rejection, OK/NG before lot change, drain display through START_LOT and manual motion");
    Console.WriteLine("PASS integrated MQTT: reserved lot display, no RUN on reservation alone, current lot retained through cancellation");
    Console.WriteLine("PASS integrated MQTT: START_LOT waits for matched device and MES results, does not start the belt, blocks RUN after failure");
    Console.WriteLine("PASS integrated MQTT: camera occupancy and unconfirmed CAM1 clearance block START_LOT before any recipe is sent");
    Console.WriteLine("PASS integrated MQTT: late CAM2/CAM3 occupancy rejects START_LOT, blocks RUN, and preserves MES recovery");
    Console.WriteLine("PASS integrated MQTT: dock permission correlates job and request IDs, blocks unknown resume and restores reservation on restart");
    Console.WriteLine("PASS integrated MQTT: matching AGV delay warns WPF without releasing the dock and clears after completion");
    Console.WriteLine("PASS integrated MQTT: independent two-wafer mode, healthy busy R3/R5, and drain waits for both wafers");
    Console.WriteLine("PASS integrated MQTT: two NG wafers share the marking section one at a time");
    Console.WriteLine("PASS integrated MQTT: rejected lot start blocks belt after R1 restart until matching recipe and active lot are confirmed");
    Console.WriteLine("PASS integrated MQTT: lost MES activation response recovers only after current device recipes agree; RUN stays manual");
    Console.WriteLine("PASS integrated MQTT: first lot without clearance history requires an operator check before MES replay; RUN stays manual");
    Console.WriteLine("PASS integrated MQTT: R2 NG exit confirms one discharge and blocks an interrupted count");
    Console.WriteLine("PASS integrated MQTT: NG pickup uses R2 entry and belt status with R5 pen park");
    Console.WriteLine("PASS integrated MQTT: lot start observes 20s overall and 10s MES limits, rolls back confirmed failures and holds until three current recipes agree");
    Console.WriteLine("PASS integrated MQTT: confirmed feed and placement use MES event names, repeated disc numbers are held by cycle ID");
    Console.WriteLine("PASS integrated MQTT: stopped clearance persists, requires fresh observations after restart, and is invalidated before feed");
    Console.WriteLine("PASS integrated MQTT: restart recovery stores removals by cycle ID and replays them after MES becomes writable");
    Console.WriteLine("PASS integrated MQTT: manual mode links R2 and requires stopped equipment and tracked test disc removal before AUTO");
    Console.WriteLine("PASS integrated MQTT: recovery buttons report one blocker, alarms list all blockers, and verified removal clears the acknowledged alarm");
    Console.WriteLine("PASS integrated MQTT: one overdue record warns without feed hold, and insufficient drive space rejects RUN");
    Console.WriteLine("PASS integrated MQTT: MES spool capacity stops new feed while an admitted wafer completes, then recovers");
    Console.WriteLine("PASS integrated MQTT: old retained MES delay does not stop feed; retries are bounded to 50 without starvation");
    Console.WriteLine("PASS integrated MQTT: a real spool write failure stops the belt and preserves the failed payload until local recovery");
    Console.WriteLine("PASS integrated MQTT: active recipe startup and a live mismatch use fresh applied-state checks and safe stops");
    Console.WriteLine("PASS integrated MQTT: retained run counters count inputs and accepted inspections, preserve recheck, and reset on a new run");
    passed = true;
}
finally
{
    if (!process.HasExited) process.Kill();
    await process.WaitForExitAsync();
    if (!passed)
    {
        Console.WriteLine(await stdout);
        Console.WriteLine(await stderr);
    }
    await server.StopAsync();
}

Task VerifyRobotFault(string code) => WithFreshLine(code, async dir =>
{
    expectRobotAlarm = true;
    await WaitRobotPoll("trial-ready");
    await Inspect(1, false);
    var pickup = await Wait("line/r4/cmd", j => Str(j, "cmd") == "PICK_OK");
    robotBusyId = Str(pickup, "cmdId");
    await WaitRobotPoll("trial-busy");

    // 조회 ID가 다른 응답은 정상 상태를 덮어쓸 수 없다.
    await Send("line/r4/reply", new { type = "STATE", cmdId = "old-query", healthy = false,
        ready = false, busy = true, atStandby = false, activeCmdId = "wrong-pick" });
    int checkpoint = seen.Count;
    await Checkpoint("old-query");
    Assert(!seen.Skip(checkpoint).Any(x => x.Topic == "line/alarm" && x.Body.GetArrayLength() != 0),
        "Stale R4 query overwrote the current state");

    if (code == "R4_COMMAND_MISMATCH") robotBusyId = "wrong-pick";
    if (code == "R4_UNHEALTHY") robotHealthy = false;
    if (code == "COMM_LOST") robotResponds = false;
    int beforeFault = seen.Count;
    await Wait("line/alarm", j => j.ValueKind == JsonValueKind.Array && j.GetArrayLength() == 1
        && Str(j[0], "code") == code && Str(j[0], "detail")?.Contains("R4", StringComparison.Ordinal) == true);
    await Checkpoint("fault");
    Assert(!seen.Skip(beforeFault).Any(x => x.Topic == "line/r4/cmd" && Str(x.Body, "cmd") is "PICK_OK" or "PICK_NG"),
        "R4 fault allowed a new pickup");
    int invalidations = LogOccurrenceCount(dir, "\"kind\":\"r4-slots-invalidated\"");
    Assert(code == "R4_COMMAND_MISMATCH" ? invalidations == 0 : invalidations > 0,
        "CAM3 slots must be invalidated only for unhealthy R4 or expired replies");
});

// 실제 45초 대기를 두 번 재현하는 시험은 --recovery-only에서 실행한다.
async Task VerifyCameraRecovery()
{
    foreach (bool inspected in new[] { false, true })
    {
        await SendLot(inspected ? "LOT-ARRIVAL-TIMEOUT" : "LOT-INSPECTION-TIMEOUT");
        string code = inspected ? "STATION_ARRIVE_FAIL" : "CAM1_RESULT_TIMEOUT";
        await WithFreshLine(code, async dir =>
        {
            expectRobotAlarm = true;
            await Fed(1, dir);
            if (inspected)
                await Inspect(1, false, sendArrival: false);
            var alarm = (await Wait("line/alarm", j => j.GetArrayLength() == 1 && Str(j[0], "code") == code))[0];
            string? cycleId = Str(alarm, "cycleId");
            string? alarmId = Str(alarm, "alarmId");
            int checkpoint = seen.Count;
            if (!inspected)
                await Inspect(1, false, sendArrival: false);
            await Arrive(1);
            await Operate("camera-ack", "ALARM_ACK", args: new { alarmId });
            await Operate("camera-unverified-removal", "DISC_REMOVED", "ERR", new { cycleId });
            await WaitRobotPoll("camera-recovery-devices");
            await Send("line/r4/event", new { type = "STATION_EMPTY" });
            await Operate("camera-remove", "DISC_REMOVED", args: new { cycleId });
            await Wait("line/event", j => Str(j, "type") == "ALARM_CLEARED" && Str(j, "alarmId") == alarmId);
            Assert(R2CommandCount(dir, "MAIN_RUN") == 1 && !seen.Skip(checkpoint).Any(row =>
                row.Topic == "line/r4/cmd" && Str(row.Body, "cmd") == "PICK_OK"), "Late camera data cannot trigger a pick");
            await Operate("camera-recovery-run", "RUN");
            await Fed(2, dir);
        }, concurrent: inspected);
        await Wait("line/link", j => LinkIsConnected(j, "R1", false));
    }

}

async Task VerifyCameraIdentityMismatch()
{
    await SendLot("LOT-CAMERA-MISMATCH");
    await WithFreshLine("camera-number-mismatch", async dir =>
    {
        expectRobotAlarm = true;
        await Fed(1, dir);
        int firstMessage = seen.Count;
        await Inspect(4, false, sendArrival: false);
        await Arrive(7);
        var alarm = (await Wait("line/alarm", j => j.GetArrayLength() == 1 &&
            Str(j[0], "code") == "WAFER_IDENTITY_MISMATCH"))[0];
        string? alarmId = Str(alarm, "alarmId");
        string? cycleId = Str(alarm, "cycleId");
        Assert(Str(alarm, "detail") is { } detail && detail.Contains("04번") && detail.Contains("07번") &&
            alarm.GetProperty("disc").GetInt32() == 7 &&
            !seen.Skip(firstMessage).Any(row => row.Topic == "line/r4/cmd" && Str(row.Body, "cmd") is "PICK_OK" or "PICK_NG"),
            "Distinct CAM1/CAM3 numbers stop the line, report both numbers and never request pickup");
        await WaitRobotPoll("camera-number-recovery");
        await Operate("mismatch-ack", "ALARM_ACK", args: new { alarmId });
        await Operate("mismatch-occupied", "DISC_REMOVED", "ERR", new { alarmId, cycleId, disc = "7" });
        await Send("line/r4/event", new { type = "STATION_EMPTY" });
        await Operate("mismatch-removed", "DISC_REMOVED", args: new { alarmId, cycleId, disc = "7" });
        var removed = seen.Last(row => row.Topic == "line/mes/event" &&
            Str(row.Body, "event") == "DISC_REMOVED" && Str(row.Body, "cycleId") == cycleId).Body;
        Assert(removed.GetProperty("discNo").ValueKind == JsonValueKind.Null && R2CommandCount(dir, "MAIN_RUN") == 1,
            "Removal closes the original cycle without attributing it to an unverified number or restarting automatically");
        await Wait("line/event", j => Str(j, "type") == "ALARM_CLEARED" && Str(j, "alarmId") == alarmId);
        await Operate("mismatch-new-run", "RUN");
        await Fed(2, dir);
    });
    await Wait("line/link", j => LinkIsConnected(j, "R1", false));
    Console.WriteLine("PASS R1-22/29: CAM1/CAM3 mismatch blocks picking and recovers without restarting R1");
}

async Task VerifyCounterRunRestore()
{
    const string trial = "counter-run-restore";
    await SendLot("LOT-COUNTER-RECOVERY");
    string? runId = null;
    await WithFreshLine(trial, async dir =>
    {
        string pending = Path.GetDirectoryName(Directory.EnumerateFiles(Path.Combine(dir, "mes-pending"),
            "writer.lock", SearchOption.AllDirectories).Single())!;
        string checkpoint = Path.Combine(pending, "run-counters.state");
        // 수량 파일만 실패하도록 막는다. 원판 이력과 장비 시험용 파일은 기존 경로를 사용한다.
        string barrier = checkpoint + ".tmp";
        Directory.CreateDirectory(barrier);
        await Operate("counter-run-while-storage-blocked", "RUN");
        Assert(R2CommandCount(dir, "MAIN_RUN") == 1 && !File.Exists(checkpoint),
            "An unavailable counter file does not fail RUN or issue a second MAIN_RUN");
        await Fed(1, dir);
        await Command("counter-run-pause", "PAUSE");
        await WaitAck("counter-run-pause", "ACK");
        await Inspect(1, false);
        var picker = await Wait("line/r4/cmd", j => Str(j, "cmd") == "PICK_OK");
        string? cmdId = Str(picker, "cmdId");
        await Send("line/r4/event", new { type = "SLOT_VERIFIED", cmdId, slot = Str(picker, "slot"), state = "OCCUPIED" });
        await Send("line/r4/reply", new { cmdId, status = "DONE" });
        await WaitAck("counter-run-pause", "DONE");
        var complete = seen.LastOrDefault(row => row.Topic == "line/mes/event" &&
            Str(row.Body, "event") == "DISC_COMPLETED" && Str(row.Body, "lotNo") == "LOT-COUNTER-RECOVERY" &&
            row.Body.GetProperty("discNo").GetInt32() == 1).Body;
        if (complete.ValueKind == JsonValueKind.Undefined)
            complete = await Wait("line/mes/event", j => Str(j, "event") == "DISC_COMPLETED" &&
                Str(j, "lotNo") == "LOT-COUNTER-RECOVERY" && j.GetProperty("discNo").GetInt32() == 1);
        runId = Str(complete, "runId");
        Assert(runId is not null && HasCounters((await ReadRetained("line/counters"))["line/counters"], 1, 1, 0, 0) &&
            !File.Exists(checkpoint), "Counters still advance and publish while only their checkpoint is unavailable");
        Directory.Delete(barrier);
        using var retry = CancellationTokenSource.CreateLinkedTokenSource(token);
        retry.CancelAfter(TimeSpan.FromSeconds(6));
        while (!File.Exists(checkpoint))
            await Task.Delay(20, retry.Token);
        using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(checkpoint, retry.Token));
        Assert(Str(saved.RootElement, "runId") == runId && HasCounters(saved.RootElement.GetProperty("counters"), 1, 1, 0, 0),
            "Without a restart the retry saves the latest count, not the failed zero-count write");
    }, start: false);
    await Wait("line/link", j => LinkIsConnected(j, "R1", false));
    await WithFreshLine(trial, async dir =>
    {
        await Wait("line/state", j => Str(j, "lot") == "LOT-COUNTER-RECOVERY");
        Assert(HasCounters((await ReadRetained("line/counters"))["line/counters"], 1, 1, 0, 0) &&
            R2CommandCount(dir, "MAIN_RUN") == 1, "Restart restores the same run's counters while waiting for operator RUN");
        await Operate("counter-run-resume", "RUN");
        await Fed(2, dir);
        await Operate("counter-run-drain", "DRAIN");
        await Inspect(2, false);
        var picker = await Wait("line/r4/cmd", j => Str(j, "cmd") == "PICK_OK");
        string? cmdId = Str(picker, "cmdId");
        await Send("line/r4/event", new { type = "SLOT_VERIFIED", cmdId, slot = Str(picker, "slot"), state = "OCCUPIED" });
        await Send("line/r4/reply", new { cmdId, status = "DONE" });
        await Wait("line/event", j => Str(j, "type") == "DRAIN_DONE");
        var complete = seen.LastOrDefault(row => row.Topic == "line/mes/event" &&
            Str(row.Body, "event") == "DISC_COMPLETED" && Str(row.Body, "lotNo") == "LOT-COUNTER-RECOVERY" &&
            row.Body.GetProperty("discNo").GetInt32() == 2).Body;
        if (complete.ValueKind == JsonValueKind.Undefined)
            complete = await Wait("line/mes/event", j => Str(j, "event") == "DISC_COMPLETED" &&
                Str(j, "lotNo") == "LOT-COUNTER-RECOVERY" && j.GetProperty("discNo").GetInt32() == 2);
        Assert(Str(complete, "runId") == runId &&
            HasCounters((await ReadRetained("line/counters"))["line/counters"], 2, 2, 0, 0),
            "Manual RUN continues the same run ID and adds exactly one new wafer");
    }, start: false);
    await Wait("line/link", j => LinkIsConnected(j, "R1", false));
    await WithFreshLine(trial, async dir =>
    {
        await Wait("line/state", j => Str(j, "lot") == "LOT-COUNTER-RECOVERY");
        Assert(HasCounters((await ReadRetained("line/counters"))["line/counters"], 0, 0, 0, 0),
            "A run that completed DRAIN cannot be restored even if the lot is still active");
        await Operate("counter-run-new", "RUN");
        await Fed(3, dir);
        string? cycleId = ReadClearance(dir).GetProperty("unfinishedCycles")[0].GetString();
        // 재시작 직후 스풀에서 다시 보내는 이전 EXIT_IR과 새 투입을 처리 건 번호로 구분한다.
        bool IsNewFeed(JsonElement body) => Str(body, "event") == "EXIT_IR" && Str(body, "cycleId") == cycleId;
        var report = seen.LastOrDefault(row => row.Topic == "line/mes/event" && IsNewFeed(row.Body)).Body;
        if (report.ValueKind == JsonValueKind.Undefined)
            report = await Wait("line/mes/event", IsNewFeed);
        Assert(Str(report, "runId") is { } id && id != runId, "A new run uses a new run ID");
    }, start: false);
    await Wait("line/link", j => LinkIsConnected(j, "R1", false));
    await SendLot("LOT-COUNTER-NEXT");
    await WithFreshLine(trial, async dir =>
    {
        await Wait("line/state", j => Str(j, "lot") == "LOT-COUNTER-NEXT");
        Assert(HasCounters((await ReadRetained("line/counters"))["line/counters"], 0, 0, 0, 0) &&
            !Directory.EnumerateFiles(Path.Combine(dir, "mes-pending"), "run-counters.state", SearchOption.AllDirectories).Any(),
            "An open run from another lot is discarded rather than restoring its counts");
    }, start: false);
    await Wait("line/link", j => LinkIsConnected(j, "R1", false));
    Console.WriteLine("PASS R7-30: interrupted run restores count and run ID, completed and different lots start fresh");
}

async Task VerifyMqttRobotRecovery()
{
    await SendLot("LOT-MQTT-IN-FLIGHT");
    await WithFreshLine("mqtt-r4-lost-result", async dir =>
    {
        expectRobotAlarm = true;
        string? originalId = CurrentConnectionId((await ReadRetained("line/link"))["line/link"]);
        await Fed(1, dir);
        await Inspect(1, false);
        string? pickId = Str(await Wait("line/r4/cmd", j => Str(j, "cmd") == "PICK_OK"), "cmdId");
        robotBusyId = pickId;
        await WaitRobotPoll("before-broker-kick");

        var connection = (await server.GetClientsAsync()).Single(connected => connected.Id.StartsWith("r1-", StringComparison.Ordinal));
        await server.DisconnectClientAsync(connection.Id);
        var links = await Wait("line/link", j => LinkIsConnected(j, "R1", true) &&
            CurrentConnectionId(j) is { } onlineId && onlineId != originalId);
        Assert(CurrentConnectionId(links) is not null, "Reconnect must create a new R1 connection ID");
        var alarm = (await Wait("line/alarm", j => j.GetArrayLength() == 1 && Str(j[0], "code") == "COMM_LOST"))[0];
        await Send("line/cmd/result/get", new { cmdId = "trial-run" });
        var remembered = await Wait("line/cmd/result", j => Str(j, "cmdId") == "trial-run");
        Assert(Str(remembered, "status") == "DONE", "Reconnect must retain the same R1 command history");
        await Send("mes/line/cmd", new { cmd = "HOLD_DISC", cmdId = "stale-session-hold", discNo = 1, cycleId = Str(alarm, "cycleId"),
            r1ConnectionId = originalId });
        await WaitMes("stale-session-hold", "ERR");
        await Operate("mqtt-ack", "ALARM_ACK", args: new { alarmId = Str(alarm, "alarmId") });
        var query = seen.LastOrDefault(row => row.Topic == "line/r4/cmd" && Str(row.Body, "cmd") == "RESULT?" &&
            Str(row.Body, "targetCmdId") == pickId).Body;
        if (query.ValueKind == JsonValueKind.Undefined)
            query = await Wait("line/r4/cmd", j => Str(j, "cmd") == "RESULT?" && Str(j, "targetCmdId") == pickId);
        string? queryId = Str(query, "cmdId");
        Assert(Str(query, "targetCmdId") == pickId && queryId != pickId, "Result query must have its own request ID");
        robotBusyId = null;
        await WaitRobotPoll("mqtt-robot-idle");
        await Send("line/r4/event", new { type = "SLOT_STATE", slot = "A1", state = "OCCUPIED", palletPresent = true });
        var slotVerification = new { slot = "A1", state = "OCCUPIED", angleResult = "OK" };
        await Send("line/r4/reply", new { type = "RESULT", cmdId = queryId, targetCmdId = "different-pick", targetStatus = "DONE", slotVerification });
        await Checkpoint("wrong-target");
        Assert(!seen.Any(row => row.Topic == "line/mes/event" && Str(row.Body, "lotNo") == "LOT-MQTT-IN-FLIGHT" &&
            Str(row.Body, "event") == "SLOT_VERIFIED"), "A mismatched pickup result must not complete the slot");
        await Send("line/r4/reply", new { type = "RESULT", cmdId = queryId, targetCmdId = pickId, targetStatus = "DONE", slotVerification });
        await Wait("line/mes/event", j => Str(j, "lotNo") == "LOT-MQTT-IN-FLIGHT" && Str(j, "event") == "SLOT_VERIFIED");
        await Wait("line/event", j => Str(j, "type") == "ALARM_CLEARED");
        Assert(R2CommandCount(dir, "FEED") == 1 && R2CommandCount(dir, "MAIN_RUN") == 1,
            "Recovering a prior pickup must not feed or restart motion");
    });
    await Wait("line/link", j => LinkIsConnected(j, "R1", false));

}

static string? CurrentConnectionId(JsonElement links) =>
    Str(links.EnumerateArray().Single(row => Str(row, "owner") == "R1"), "r1ConnectionId");

async Task VerifyMqttDockRecovery()
{
    const string trial = "mqtt-dock-recovery";
    const string jobId = "test-agv-dock-a";
    string scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"False|127.0.0.1|{port}")));
    string storage = Path.Combine(logDir, trial, "mes-pending", scope);
    Directory.CreateDirectory(storage);
    string reservationFile = Path.Combine(storage, "dock-reservation.state");
    File.WriteAllText(reservationFile,
        """{"jobId":"test-agv-dock-a","dock":"A","grantedRequestId":"dock-before-disconnect"}""");

    await SendLot("LOT-MQTT-DOCK");
    await WithFreshLine(trial, async dir =>
    {
        expectRobotAlarm = true;
        string? originalId = CurrentConnectionId((await ReadRetained("line/link"))["line/link"]);
        var connection = (await server.GetClientsAsync()).Single(connected => connected.Id.StartsWith("r1-", StringComparison.Ordinal));
        await server.DisconnectClientAsync(connection.Id);
        await Wait("line/link", links => LinkIsConnected(links, "R1", true) &&
            CurrentConnectionId(links) is { } onlineId && onlineId != originalId);
        var alarm = (await ReadRetained("line/alarm"))["line/alarm"][0];
        Assert(Str(alarm, "code") == "COMM_LOST", "Reconnect must hold the line while the dock is reserved");
        await Operate("mqtt-dock-ack", "ALARM_ACK", args: new { alarmId = Str(alarm, "alarmId") });
        await WaitRobotPoll("dock-robot-standby");
        await DockAccess(jobId, "no-current-pause", "A", granted: false, position: "INSIDE");
        await Send("mes/line/reply", new { type = "SWAP_PROGRESS", jobId, dock = "A", stage = "PAUSED" });
        await DockAccess(jobId, "unknown-position", "A", granted: false, position: "UNKNOWN");
        await DockAccess(jobId, "dock-before-disconnect", "A", granted: false, position: "INSIDE");
        await DockAccess(jobId, "dock-after-disconnect", "A", granted: true, position: "INSIDE");

        var state = (await ReadRetained("line/state"))["line/state"];
        Assert(Str(state, "run") == "ALARM" && File.Exists(reservationFile),
            "Dock permission must leave the line stopped and preserve the reservation");
        await Send("mes/line/reply", new { type = "SWAP_DONE", jobId, dock = "A", fullRemoved = true, emptyPlaced = true });
        await Wait("line/event", j => Str(j, "type") == "AGV_SWAP" && Str(j, "to") == "A");
        await Wait("line/event", j => Str(j, "type") == "ALARM_CLEARED");
        Assert(!File.Exists(reservationFile) && R2CommandCount(dir, "MAIN_RUN") == 0 && R2CommandCount(dir, "FEED") == 0,
            "Finishing the recovered dock job must release its reservation without restarting the line");
    }, start: false);
    await Wait("line/link", links => LinkIsConnected(links, "R1", false));
    Console.WriteLine("PASS H-009: reconnect grants only the confirmed paused dock job and keeps the line stopped");
}

async Task VerifyPlacementRecoveryAfterRobotReturn()
{
    foreach (string verification in new[] { "EMPTY", "UNKNOWN", "UNKNOWN-THEN-OCCUPIED" })
    {
        await SendLot("LOT-PLACEMENT-RECOVERY");
        await WithFreshLine($"r1-23-placement-{verification}", async dir =>
        {
            await Fed(1, dir);
            await Inspect(15, false);
            var inspection = await Wait("line/mes/event", j => Str(j, "event") == "INSPECTION_RESULT");
            string? cycleId = Str(inspection, "cycleId");
            var pickup = await Wait("line/r4/cmd", j => Str(j, "cmd") == "PICK_OK" && Str(j, "slot") == "A1");
            string? pickId = Str(pickup, "cmdId");

            await Send("line/r4/reply", new { cmdId = pickId, status = "DONE" });
            await VerifySlot("other-pick-id", "A1", "EMPTY");
            await VerifySlot(pickId, "A2", "EMPTY");
            await Checkpoint("placement-wrong-id-or-slot");

            expectRobotAlarm = true;
            await VerifySlot(pickId, "A1", verification == "EMPTY" ? "EMPTY" : "UNKNOWN");
            var watch = Stopwatch.StartNew();
            var alarms = await Wait("line/alarm", j => j.GetArrayLength() == 1 && Str(j[0], "code") == "R4_PICK_FAILED");
            Assert(watch.Elapsed < TimeSpan.FromSeconds(10), "Placement verification must raise an immediate alarm, before the progress timeout");
            string? detail = Str(alarms[0], "detail");
            Assert(Str(alarms[0], "cycleId") == cycleId &&
                detail?.Contains("15번 원판의 목표 칸 A1", StringComparison.Ordinal) == true &&
                detail.Contains(verification == "EMPTY" ? "빈 칸" : "적재를 확인할 수 없습니다", StringComparison.Ordinal),
                "The alarm must name the wafer and slot and distinguish EMPTY from UNKNOWN");
            string? alarmId = Str(alarms[0], "alarmId");
            await Operate("placement-alarm-ack", "ALARM_ACK", args: new { alarmId });
            await WaitRobotPoll("placement-robot-ready");

            if (verification == "UNKNOWN-THEN-OCCUPIED")
            {
                await SlotState("A1", "OCCUPIED");
                await Checkpoint("placement-occupancy-only");
                Assert(!HasPlacementCompletion(), "SLOT_STATE alone does not identify the placed wafer");
                await VerifySlot(pickId, "A1", "OCCUPIED");
                await Wait("line/mes/event", j => Str(j, "event") == "SLOT_VERIFIED" && Str(j, "cycleId") == cycleId);
            }
            else
            {
                await SlotState("A1", "EMPTY");
                await Operate("placement-station-unconfirmed", "DISC_REMOVED", "ERR", new { cycleId },
                    "원판 처리 건, 로봇 대기 및 빈 그리퍼와 CAM3 받침 비움을 확인하세요.");
                await Send("line/r4/event", new { type = "STATION_EMPTY" });
                await SlotState("A1", "UNKNOWN");
                await SlotState("A2", "EMPTY");
                await VerifySlot("other-pick-id", "A1", "EMPTY");
                await Operate("placement-slot-unconfirmed", "DISC_REMOVED", "ERR", new { cycleId },
                    "CAM3에서 목표 칸 A1의 비움을 확인하세요.");

                await SlotState("A1", "EMPTY");
                await Operate("placement-remove", "DISC_REMOVED", args: new { cycleId, alarmId });
                Assert(!HasPlacementCompletion(), "An operator removal must not be recorded as a successful placement");
            }

            await Wait("line/event", j => Str(j, "type") == "ALARM_CLEARED" && Str(j, "alarmId") == alarmId);
            Assert(R2CommandCount(dir, "FEED") == 1 && R2CommandCount(dir, "MAIN_RUN") == 1,
                "Placement recovery must not restart the line");

            if (verification != "UNKNOWN-THEN-OCCUPIED")
            {
                await SlotState("A1", "EMPTY");
                await Operate("placement-run-again", "RUN");
                await Fed(2, dir);
                await Inspect(10, false, sequence: 16);
                var next = await Wait("line/r4/cmd", j => Str(j, "cmd") == "PICK_OK" && Str(j, "cmdId") != pickId);
                Assert(Str(next, "slot") == "A1", "Only a verified removal may make A1 available to the next cycle");
            }

            bool HasPlacementCompletion() => seen.Any(row => row.Topic == "line/mes/event" &&
                Str(row.Body, "event") == "SLOT_VERIFIED" && Str(row.Body, "cycleId") == cycleId);
        });
    }
    Console.WriteLine("PASS R1-23: immediate placement alarms, fresh CAM3 slot recheck, removal, and verified placement recovery");

    Task VerifySlot(string? cmdId, string slot, string state) => Send("line/r4/event",
        new { type = "SLOT_VERIFIED", cmdId, slot, state, angleResult = "UNKNOWN" });

    Task SlotState(string slot, string state) => Send("line/r4/event",
        new { type = "SLOT_STATE", slot, state, palletPresent = true });
}

async Task VerifyInspectionEventKinds()
{
    await SendLot("LOT-INSPECTION-EVENT");
    await WithFreshLine("inspection-event-kinds", async dir =>
    {
        await Fed(1, dir);
        await Send("line/r3/event", new
        {
            type = "INSPECTED", inspectionId = "field-disc-23", sessionId = cursor, passSeq = 1,
            discNo = 23, verdict = "NG", dies = new { D1 = "NG", D2 = "OK", D3 = "OK", D4 = "NG" },
            markFrame = "sticker-v0.2", procMs = 118,
            defects = new[]
            {
                new { die = "D1", type = "PAD_MISSING", markMm = new { x = -5.25, y = 5.25 } },
                new { die = "D4", type = "BRIDGE", markMm = new { x = 5.25, y = -5.25 } },
            },
        });

        var payload = await Wait("line/event", j => Str(j, "type") == "INSPECTED" &&
            j.GetProperty("disc").GetInt32() == 23);
        // R1이 실제 발행한 메시지를 WPF 수신·이벤트 기록 코드로 읽어 화면 문구를 검증한다.
        var message = LineMapper.Map("line/event", Encoding.UTF8.GetBytes(payload.GetRawText()));
        const string expectedRow = "#23 NG · D1 패드누락, D4 브리지";
        Assert(message is EventMessage evt && EventText.ToRow(evt.Event).Text == expectedRow,
            $"Unexpected WPF inspection event. Expected: {expectedRow}. Payload: {payload}");

        var mes = seen.Last(row => row.Topic == "line/mes/event" && Str(row.Body, "event") == "INSPECTION_RESULT").Body;
        var dies = mes.GetProperty("dies").EnumerateArray().ToDictionary(die => Str(die, "die")!);
        Assert(Str(mes, "result") == "NG" && Str(dies["D1"], "status") == "NG" &&
            Str(dies["D1"], "type") == "PAD_MISSING" && Str(dies["D4"], "status") == "NG" &&
            Str(dies["D4"], "type") == "BRIDGE" && Str(dies["D2"], "status") == "OK" && Str(dies["D3"], "status") == "OK",
            "MES must keep the existing overall verdict, per-die status and defect type");
        Console.WriteLine($"PASS integrated MQTT/WPF: {expectedRow}");
    });
}

// H-012 기본값: R1_ENABLE_LCD_DISPLAY가 없으면 연결 직후 CLEAR를 포함해 LCD 요청을 한 번도 보내지 않는다.
async Task VerifyInspectionDisplayDefaultOff()
{
    await SendLot("LOT-LCD-OFF");
    await WithFreshLine("lcd-default-off", async dir =>
    {
        await Fed(1, dir);
        await Inspect(1, false, sendArrival: false);
        await Wait("line/mes/event", j => Str(j, "event") == "INSPECTION_RESULT");
        await Arrive(1);
        await Wait("line/r4/cmd", j => Str(j, "cmd") == "PICK_OK");
        await Checkpoint("lcd-default-off");
        Assert(LogOccurrenceCount(dir, "\"kind\":\"r2-lcd-request\"") == 0,
            "Without R1_ENABLE_LCD_DISPLAY=true R1 must not send any LCD request, including the connection CLEAR.");
    });
    Console.WriteLine("PASS H-012 default: no LCD request after connection, inspection result, and CAM3 arrival");
}

async Task VerifyInspectionDisplay()
{
    await SendLot("LOT-LCD");
    foreach (string verdict in new[] { "OK", "NG", "UNKNOWN", "LATE" })
    {
        await WithFreshLine($"lcd-{verdict}", async dir =>
        {
            await Fed(1, dir);
            await WaitLcd(dir, 0, "CLEAR");
            Assert(LogOccurrenceCount(dir, "\"kind\":\"r2-lcd-initialization-retry\"") == (verdict == "NG" ? 1 : 0),
                "The missing initialization reply must be recovered with exactly one retry.");

            if (verdict == "LATE")
                await Arrive(1);
            await Inspection();
            if (verdict == "LATE")
            {
                await Wait("line/mes/event", j => Str(j, "event") == "INSPECTION_RESULT");
                Assert(LogOccurrenceCount(dir, "\"kind\":\"r2-lcd-request\"") == 1,
                    "A result received after the matching arrival must leave the LCD blank.");
                return;
            }

            await WaitLcd(dir, 1, verdict);
            await Inspection();
            await Checkpoint($"lcd-duplicate-{verdict}");
            Assert(LogOccurrenceCount(dir, "\"kind\":\"r2-lcd-request\"") == 2,
                "A duplicate inspection must keep the existing display without sending another request.");
            await Arrive(1);
            await WaitLcd(dir, 2, "CLEAR");

            Task Inspection()
            {
                if (verdict != "UNKNOWN")
                    return Inspect(1, verdict == "NG", sendArrival: false);
                pass = 1;
                return Send("line/r3/event", new { type = "INSPECT_FAIL", inspectionId = "lcd-failed",
                    sessionId = cursor, passSeq = pass, verdict = "UNKNOWN", reason = "NO_DISC_ID" });
            }
        }, concurrent: verdict == "NG", lcdDisplay: true, lcdInitializationReplyLost: verdict == "NG");
    }
    Console.WriteLine("PASS H-012: OK, NG, UNKNOWN, duplicate result, matching arrival, and a result after arrival");

    async Task WaitLcd(string dir, int sequence, string state)
    {
        var clock = Stopwatch.StartNew();
        while (LogOccurrenceCount(dir, "\"kind\":\"r2-lcd-done\"") < sequence + 1 ||
            LogOccurrenceCount(dir, $"\"displaySeq\":{sequence},\"state\":\"{state}\"") < 2)
        {
            Assert(clock.Elapsed < TimeSpan.FromSeconds(6), $"LCD did not confirm {state} at sequence {sequence}.");
            if (incoming.Reader.TryRead(out var message))
                await React(message);
            else
                await Task.Delay(20, token);
        }
    }
}

Task VerifyMarkingExceptions() => WithFreshLine("r5-marking", async dir =>
{
    const string arrivalId = "r5-marking-arrival";
    int firstMessage = seen.Count;
    await Fed(1, dir);
    await Inspect(1, true, failedDies: ["D1", "D2"]);
    string? pickId = Str(await Wait("line/r4/cmd", j => Str(j, "cmd") == "PICK_NG"), "cmdId");
    await Send("line/r4/event", new { type = "RELEASED", cmdId = pickId });
    await Send("line/r4/event", new { type = "CLEAR_AUX", cmdId = pickId });
    await Send("line/r4/reply", new { cmdId = pickId, status = "DONE" });
    await Send("line/r5/event", new { type = "AUX_AT_MARK", arrivalId, discNo = 1 });
    var check = await Wait("line/r5/cmd", j => Str(j, "cmd") == "CHECK_DISC_STOP");
    await Send("line/r5/reply", new { type = "AUX_DISC_STOPPED", cmdId = Str(check, "cmdId"), arrivalId, stopped = true });
    var first = await Wait("line/r5/cmd", j => Str(j, "cmd") == "MARK");
    string? firstId = Str(first, "cmdId");
    Assert(first.GetProperty("targets").EnumerateArray().Select(target => Str(target, "die")).SequenceEqual(["D1", "D2"]),
        "First attempt must contain both dies");
    await Send("line/r5/reply", new { cmdId = firstId, status = "DONE" });
    await Send("line/r5/event", new { type = "MARK_VERIFIED", cmdId = firstId,
        results = new[] { new { die = "D1", result = "OK" }, new { die = "D2", result = "MISSING" } } });
    await Checkpoint("r5-before-first-pen-clear");
    Assert(MarkCount() == 1 && R2CommandCount(dir, "AUX_RUN") == 1, "The first attempt must wait for PEN_CLEAR");

    await Send("line/r5/event", new { type = "PEN_CLEAR", cmdId = firstId });
    var retry = await Wait("line/r5/cmd", j => Str(j, "cmd") == "MARK");
    string? retryId = Str(retry, "cmdId");
    var retryTargets = retry.GetProperty("targets");
    Assert(retryId != firstId && retryTargets.GetArrayLength() == 1 && Str(retryTargets[0], "die") == "D2",
        "Only the missing die must be retried with a new ID");
    await Send("line/r5/reply", new { cmdId = retryId, status = "DONE" });
    await Send("line/r5/event", new { type = "MARK_VERIFIED", cmdId = retryId,
        results = new[] { new { die = "D2", result = "MISSING" } } });
    await Send("line/r5/event", new { type = "PEN_CLEAR", cmdId = firstId });
    await Checkpoint("r5-before-retry-pen-clear");
    Assert(R2CommandCount(dir, "AUX_RUN") == 1, "DONE and an old PEN_CLEAR must not start discharge");

    await Send("line/r5/event", new { type = "PEN_CLEAR", cmdId = retryId });
    await Checkpoint("r5-after-retry-pen-clear");
    Assert(MarkCount() == 2 && R2CommandCount(dir, "AUX_RUN") == 2,
        "A second missing result must start discharge after PEN_CLEAR with no third MARK");

    // 자동 운전 중이라 다음 장 투입 조건은 열려 있다. 수거 증거에 따라 투입이 차단되는지 확인한다.
    await Send("line/r5/event", new { type = "AUX_LEFT_MARK", arrivalId });
    await Checkpoint("r5-left-mark-only");
    AssertAwaitingCollection();
    await Send("line/r5/event", new { type = "AUX_DISCHARGED", arrivalId });
    await Checkpoint("r5-discharge-without-empty");
    AssertAwaitingCollection();
    await Send("line/r5/event", new { type = "AUX_EMPTY", arrivalId });
    await Wait("line/event", j => Str(j, "type") == "BINNED" && Str(j, "detail") == "마킹 실패");
    await Fed(2, dir);
    Assert(R2CommandCount(dir, "AUX_STOP") == 2, "Discharge must stop the auxiliary belt before the next feed");

    int MarkCount() => seen.Skip(firstMessage).Count(x => x.Topic == "line/r5/cmd" && Str(x.Body, "cmd") == "MARK");
    void AssertAwaitingCollection()
    {
        Assert(R2CommandCount(dir, "FEED") == 1 && R2CommandCount(dir, "AUX_STOP") == 1 &&
            !seen.Skip(firstMessage).Any(x =>
                (x.Topic == "line/event" && Str(x.Body, "type") == "BINNED") ||
                (x.Topic == "line/mes/event" && Str(x.Body, "event") == "DISC_COMPLETED")),
            "R1 treated insufficient R5 reports as collection or allowed another feed");
    }
});

Task VerifyAuxMarkArrivalTimeout() => WithFreshLine("r1-28-aux-mark-arrival", async dir =>
{
    expectRobotAlarm = true;
    int before = seen.Count;
    await Fed(1, dir);
    await Inspect(17, true, failedDies: ["D4"]);
    string? pickId = Str(await Wait("line/r4/cmd", j => Str(j, "cmd") == "PICK_NG"), "cmdId");
    await Send("line/r4/event", new { type = "RELEASED", cmdId = pickId });
    await Send("line/r4/event", new { type = "CLEAR_AUX", cmdId = pickId });
    await Send("line/r4/reply", new { cmdId = pickId, status = "DONE" });
    await Checkpoint("r1-28-aux-run");
    Assert(R2CommandCount(dir, "AUX_RUN") == 1 && R2CommandCount(dir, "AUX_STOP") == 0,
        "The auxiliary belt must run while CAM2 arrival is pending");
    var waiting = Stopwatch.StartNew();
    var alarms = await Wait("line/alarm", j => j.EnumerateArray().Any(a => Str(a, "code") == "AUX_MARK_ARRIVAL_TIMEOUT"));
    Assert(waiting.Elapsed > TimeSpan.FromSeconds(9) && waiting.Elapsed < TimeSpan.FromSeconds(13) &&
        alarms[0].GetProperty("disc").GetInt32() == 17, "The CAM2 timeout must identify the wafer at about 10 seconds");
    await Wait("line/equip/auxbelt", j => Str(j, "sub") == "펄스 출력 꺼짐");
    var belts = await ReadRetained("line/equip/auxbelt", "line/equip/mainbelt");
    Assert(belts.Values.All(belt => Str(belt, "state") == "IDLE" && Str(belt, "sub") == "펄스 출력 꺼짐"),
        "The CAM2 timeout must confirm that both belts stopped");
    await Send("line/r5/event", new { type = "AUX_AT_MARK", arrivalId = "cam2-after-timeout", discNo = 17 });
    await Checkpoint("r1-28-late-arrival");
    Assert(!seen.Skip(before).Any(row => (row.Topic == "line/r5/cmd" && Str(row.Body, "cmd") is "MARK" or "CHECK_DISC_STOP") ||
        (row.Topic == "line/mes/event" && Str(row.Body, "event") == "DISC_COMPLETED")),
        "A late arrival must never mark or complete the timed-out wafer");
    string? alarmId = Str(alarms[0], "alarmId"), cycleId = Str(alarms[0], "cycleId");
    await Send("line/r5/event", new { type = "AUX_EMPTY", arrivalId = "cam2-after-timeout" });
    await Operate("r1-28-ack", "ALARM_ACK", args: new { alarmId });
    await WaitRobotPoll("r1-28-ready-for-removal");
    await Operate("r1-28-remove", "DISC_REMOVED", args: new { cycleId, alarmId });
    await Wait("line/state", j => Str(j, "run") == "IDLE");
    Assert(!seen.Skip(before).Any(row => row.Topic == "line/alarm" &&
        row.Body.EnumerateArray().Any(alarm => Str(alarm, "code") == "R2_FEED_FAULT")),
        "Without a later FEED, removing the first wafer must clear the alarm without a fictitious field fix");
});

async Task VerifyFeedRecoveryHandoff()
{
    foreach (string scenario in new[] { "interrupted", "completed", "clamp" })
    {
        bool interrupted = scenario != "completed";
        bool clamp = scenario == "clamp";
        await SendLot($"LOT-H025-{scenario}");
        await WithFreshLine($"h025-{scenario}", async dir =>
        {
            expectRobotAlarm = true;
            await Fed(1, dir);
            await Inspect(21, true, sequence: 1);
            string? pickId = Str(await Wait("line/r4/cmd", j => Str(j, "cmd") == "PICK_NG"), "cmdId");
            await Send("line/r4/event", new { type = "RELEASED", cmdId = pickId });
            await Send("line/r4/event", new { type = "CLEAR_AUX", cmdId = pickId });
            await Send("line/r4/reply", new { cmdId = pickId, status = "DONE" });
            await Send("line/r4/event", new { type = "STATION_EMPTY" });
            await Fed(2, dir);
            string exitOccupied = Path.Combine(dir, "mock-feed-exit-occupied");
            if (interrupted)
                await File.WriteAllTextAsync(exitOccupied, "", token);

            const string markArrival = "h025-clamp-front";
            if (clamp)
            {
                await Send("line/r5/event", new { type = "AUX_AT_MARK", arrivalId = markArrival, discNo = 21 });
                var check = await Wait("line/r5/cmd", j => Str(j, "cmd") == "CHECK_DISC_STOP");
                await Send("line/r5/reply", new { type = "AUX_DISC_STOPPED", cmdId = Str(check, "cmdId"),
                    arrivalId = markArrival, stopped = true });
            }
            string firstCode = clamp ? "AUX_CLAMP_UNCONFIRMED" : "AUX_MARK_ARRIVAL_TIMEOUT";
            var first = (await Wait("line/alarm", j => j.GetArrayLength() == 1 &&
                Str(j[0], "code") == firstCode))[0];
            string firstCycle = Str(first, "cycleId")!;
            string? alarmId = Str(first, "alarmId");
            Assert(first.GetProperty("disc").GetInt32() == 21 && !string.IsNullOrEmpty(firstCycle),
                "The first card must identify disc 21");
            await Operate("h025-early-run", "RUN", "ERR");
            await Operate("h025-front-ack", "ALARM_ACK", args: new { alarmId });
            await WaitRobotPoll("h025-stopped");
            if (clamp)
            {
                await Operate("h025-front-clamp-closed", "DISC_REMOVED", "ERR", new { cycleId = firstCycle, alarmId });
                await Operate("h025-clamp-open", "CONFIRM_AUX_CLAMP_OPEN", args: new { alarmId });
                await Send("line/r5/event", new { type = "AUX_EMPTY", arrivalId = markArrival });
                await Checkpoint("h025-clamp-empty");
            }
            await Operate("h025-front-remove", "DISC_REMOVED", args: new { cycleId = firstCycle, alarmId });

            if (!interrupted)
            {
                await Checkpoint("h025-normal-feed-no-handoff");
                var alarm = (await ReadRetained("line/alarm"))["line/alarm"];
                Assert(alarm.GetArrayLength() == 1 && Str(alarm[0], "alarmId") == alarmId &&
                    R2CommandCount(dir, "CLEAR_FEED_FAULT") == 0,
                    "A completed feed must not be treated as a supply failure");
                return;
            }

            var next = (await Wait("line/alarm", j => j.GetArrayLength() == 1 &&
                Str(j[0], "code") == "R2_FEED_FAULT"))[0];
            string? nextId = Str(next, "alarmId"), cycleId = Str(next, "cycleId");
            Assert(nextId != alarmId && !string.IsNullOrEmpty(cycleId) && cycleId != firstCycle &&
                !next.TryGetProperty("disc", out _) && Str(next, "detail")!.Contains("EXIT_TIMEOUT"),
                "WPF must receive a fresh field-fix card with the unnumbered FEED ID and actual R2 fault");
            await Operate("h025-stale-approval", "DISC_REMOVED", "ERR",
                new { cycleId, alarmId, allowPusherRetract = "true" });
            await Operate("h025-rear-ack", "ALARM_ACK", args: new { alarmId = nextId });
            await Operate("h025-exit-occupied", "DISC_REMOVED", "ERR",
                new { cycleId, alarmId = nextId, allowPusherRetract = "true" });
            File.Delete(exitOccupied);
            await Operate("h025-no-approval", "DISC_REMOVED", "ERR", new { cycleId, alarmId = nextId });
            Assert(R2CommandCount(dir, "RECOVER_PUSHER") == 0 && R2CommandCount(dir, "CLEAR_FEED_FAULT") == 0,
                "The pusher must stay stopped for an occupied exit or missing approval");
            var approval = new { cycleId, alarmId = nextId, allowPusherRetract = "true" };
            await Operate("h025-approve", "DISC_REMOVED", args: approval);
            await Wait("line/state", j => Str(j, "run") == "IDLE");
            await Operate("h025-approve", "DISC_REMOVED", args: approval);
            await Checkpoint("h025-removed-twice");
            var removed = seen.Where(row => row.Topic == "line/mes/event" && Str(row.Body, "event") == "DISC_REMOVED" &&
                (Str(row.Body, "cycleId") == firstCycle || Str(row.Body, "cycleId") == cycleId)).Select(row => row.Body).ToArray();
            Assert(removed.Length == 2 && removed.Count(row => Str(row, "cycleId") == firstCycle) == 1 &&
                removed.Count(row => Str(row, "cycleId") == cycleId) == 1 &&
                R2CommandCount(dir, "RECOVER_PUSHER") == 1 && R2CommandCount(dir, "CLEAR_FEED_FAULT") == 1 &&
                R2CommandCount(dir, "MAIN_RUN") == 1 && R2CommandCount(dir, "FEED") == 2,
                "Only the acknowledged rear cycle may clear the latch once without restarting the belt");
            allowFeed = false;
            await Operate("h025-explicit-run", "RUN");
            Assert(R2CommandCount(dir, "MAIN_RUN") == 2, "The separate RUN must restart the same R1 instance");
        }, concurrent: true, interruptedFeedFixture: interrupted ? "second-interrupted" : null,
            clampFixture: clamp ? "close-unconfirmed" : null);
    }
    Console.WriteLine("PASS H-025: CAM2 timeout, clamp-first recovery, separate feed alarm, exit blocked and explicit RUN");
}

async Task VerifyOkLotChange() => await WithFreshLine("ok-lot-change", async dir =>
{
    await Fed(1, dir);
    await Inspect(1, false);
    var pickup = await Wait("line/r4/cmd", j => Str(j, "cmd") == "PICK_OK");
    string? id = Str(pickup, "cmdId");
    await SendLot("LOT-D", "SLOW", 3);
    await Wait("line/event", j => Str(j, "type") == "ALARM" && Str(j, "level") == "WARN");
    await Send("line/r4/event", new { type = "SLOT_VERIFIED", cmdId = id, slot = "A1", state = "OCCUPIED", angleResult = "OK" });
    await Send("line/r4/reply", new { cmdId = id, status = "DONE" });
    await Wait("line/event", j => Str(j, "type") == "PLACED" && Str(j, "to") == "팔레트 A-1");
    await Wait("line/mes/event", j => Str(j, "event") == "DISC_COMPLETED" && Str(j, "lotNo") == "LOT-C" &&
        j.GetProperty("recipeVersion").GetInt32() == 1);
    await Send("line/r4/event", new { type = "STATION_EMPTY" });
    await WaitRobotPoll("lot-change-no-new-feed");
    var beforeDrain = await ReadRetained("line/state");
    Assert(Str(beforeDrain["line/state"], "lot") == "LOT-C" && Str(beforeDrain["line/state"], "run") == "RUNNING"
        && R2CommandCount(dir, "FEED") == 1 && R2CommandCount(dir, "MAIN_STOP") == 0,
        "An early lot change must allow OK completion, prevent another feed and wait for DRAIN");
    await Command("ok-drain", "DRAIN");
    await Wait("line/state", j => Str(j, "run") == "IDLE" && Str(j, "lot") == "LOT-D");
    await Wait("line/event", j => Str(j, "type") == "DRAIN_DONE");
    Assert(R2CommandCount(dir, "MAIN_RUN") == 1 && R2CommandCount(dir, "MAIN_STOP") == 1,
        "A lot change must not start a new run by itself");

    await SendReservation("LOT-D", "LOT-D-NEXT");
    await WaitLotStartAllowed("LOT-D-NEXT");
    await Command("lot-after-drain", "START_LOT", "LOT-D-NEXT");
    foreach (string device in new[] { "r3", "r5" })
    {
        var apply = await Wait($"line/{device}/cmd", j => Str(j, "cmd") == "APPLY_RECIPE" && Str(j, "lotNo") == "LOT-D-NEXT");
        await Send($"line/{device}/reply", new { cmdId = Str(apply, "cmdId"), status = "DONE",
            lotNo = "LOT-D-NEXT", recipeId = 1, recipeVersion = 1 });
    }
    await WaitLotActivation("lot-after-drain", "LOT-D-NEXT");
    await SendLotActivated("lot-after-drain", "LOT-D-NEXT");
    await SendReservation("LOT-D-NEXT", null);
    var afterLotStart = await Wait("line/state", j => Str(j, "lot") == "LOT-D-NEXT");
    Assert(Str(afterLotStart, "run") == "IDLE" && afterLotStart.GetProperty("drainCompleted").GetBoolean() &&
        R2CommandCount(dir, "MAIN_RUN") == 1, "START_LOT while stopped must preserve drain completion");
    await WaitAck("lot-after-drain", "DONE");
    await Operate("drain-manual-mode", "SET_MODE", args: new { mode = "MANUAL" });
    var manualIdle = (await ReadRetained("line/state"))["line/state"];
    Assert(Str(manualIdle, "mode") == "MANUAL" && manualIdle.GetProperty("drainCompleted").GetBoolean(),
        "Mode selection alone does not move equipment");
    await Operate("drain-manual-belt", "MANUAL", args: new { device = "mainbelt", action = "run" });
    await Wait("line/state", j => Str(j, "mode") == "MANUAL" && !j.GetProperty("drainCompleted").GetBoolean());
    Assert(R2CommandCount(dir, "MAIN_RUN") == 2, "Manual belt motion clears drain completion");
    await Operate("drain-manual-stop", "MANUAL", args: new { device = "mainbelt", action = "stop" });
});

Task VerifyDockRecovery(string jobId, string scope, string state)
{
    const string name = "dock-recovery";
    string recovery = Path.Combine(logDir, name, "mes-pending", scope);
    Directory.CreateDirectory(recovery);
    string file = Path.Combine(recovery, "dock-reservation.state");
    File.WriteAllText(file, state);
    return WithFreshLine(name, async dir =>
    {
        bool IsRestoredQuery(JsonElement body) => IsSwapQuery(body, jobId);
        if (!seen.Any(row => row.Topic == "line/mes/cmd" && IsRestoredQuery(row.Body)))
            await Wait("line/mes/cmd", IsRestoredQuery);
        await Send("mes/line/reply", new { type = "SWAP_ACK", jobId, dock = "A" });
        await Send("mes/line/reply", new { type = "SWAP_PROGRESS", jobId, dock = "B", stage = "DISPATCHED" });
        await Wait("line/mes/cmd", IsRestoredQuery);
        await Send("mes/line/reply", new { type = "SWAP_PROGRESS", jobId, dock = "A", stage = "WAITING_DOCK_ACCESS" });
        await Wait("line/equip/agv", j => Str(j, "state") == "RUN" && Str(j, "sub") == "운반 작업 중");
        await Command("dock-recovery-blocks-run", "RUN");
        await WaitAck("dock-recovery-blocks-run", "ERR");
        await DockAccess(jobId, "dock-initial", "A", granted: false);
        await WaitRobotPoll("dock-recovered-robot-standby");
        await DockAccess(jobId, "dock-recovery-new", "A", granted: true, position: "OUTSIDE");
        await Send("mes/line/reply", new { type = "SWAP_DONE", jobId, dock = "A", fullRemoved = true, emptyPlaced = true });
        await Wait("line/event", j => Str(j, "type") == "AGV_SWAP" && Str(j, "to") == "A");
        Assert(!File.Exists(file) && R2CommandCount(dir, "MAIN_RUN") == 0 &&
            seen.Count(row => row.Topic == "line/mes/cmd" && IsRestoredQuery(row.Body)) == 2,
            "Dock recovery must remain blocked until verified completion and must not start the line");
    }, start: false);
}

Task VerifyDockRecoveryTimeout(string scope)
{
    const string name = "dock-recovery-timeout";
    const string jobId = "dock-recovery-timeout-job";
    string recovery = Path.Combine(logDir, name, "mes-pending", scope);
    Directory.CreateDirectory(recovery);
    string file = Path.Combine(recovery, "dock-reservation.state");
    File.WriteAllText(file, JsonSerializer.Serialize(new { jobId, dock = "A", grantedRequestId = "old-grant" }));
    int start = seen.Count;
    return WithFreshLine(name, async dir =>
    {
        bool IsRestoredQuery(JsonElement body) => IsSwapQuery(body, jobId);
        if (!seen.Skip(start).Any(row => row.Topic == "line/mes/cmd" && IsRestoredQuery(row.Body)))
            await Wait("line/mes/cmd", IsRestoredQuery);
        await Send("mes/line/reply", new { type = "SWAP_ERR", jobId, dock = "A", reason = "UNKNOWN_JOB" });
        await Wait("line/mes/cmd", IsRestoredQuery);
        await Send("mes/line/reply", new { type = "SWAP_DONE", jobId, dock = "A", fullRemoved = true, emptyPlaced = false });
        await Wait("line/mes/cmd", IsRestoredQuery);
        await Wait("line/equip/agv", j => Str(j, "state") == "WARN" && Str(j, "sub") == "▲ A 도크 교체 상태 미확인");
        await WaitRobotPoll("dock-timeout-still-blocked");
        var snapshot = await ReadRetained("line/equip/agv", "line/pallets");
        Assert(Str(snapshot["line/equip/agv"], "sub") == "▲ A 도크 교체 상태 미확인" && File.Exists(file) &&
            HasPallet(snapshot["line/pallets"], "A", "SWAPPING", null, null, null, null),
            "A reconnecting WPF must see the timeout and the dock must remain reserved");
        await Operate("dock-timeout-no-run", "RUN", "ERR");
        await Send("mes/line/reply", new { type = "SWAP_DONE", jobId, dock = "A", fullRemoved = true, emptyPlaced = true });
        await Wait("line/event", j => Str(j, "type") == "AGV_SWAP" && Str(j, "to") == "A");
        Assert(!File.Exists(file) && R2CommandCount(dir, "MAIN_RUN") == 0 &&
            seen.Skip(start).Count(row => row.Topic == "line/mes/cmd" && IsRestoredQuery(row.Body)) == 3 &&
            !seen.Skip(start).Any(row => row.Topic == "line/mes/cmd" && Str(row.Body, "cmd") == "SWAP_REQUEST"),
            "Timeout must cap the status queries, preserve the reservation and accept a later valid result");
    }, start: false);
}

static bool IsSwapQuery(JsonElement body, string jobId) =>
    Str(body, "cmd") == "SWAP_STATUS?" && Str(body, "jobId") == jobId && Str(body, "dock") == "A";

Task VerifyConcurrentMarking() => WithFreshLine("two-wafer", async dir =>
{
    await Fed(1, dir);
    var unnumbered = (await ReadRetained("line/discs"))["line/discs"];
    Assert(unnumbered.GetArrayLength() == 0, "Feed does not invent a disc number for the diagram");
    cam1Busy = true;
    await WaitRobotPoll("concurrent-cam1-busy");
    cam1Busy = false;
    await Inspect(1, true);
    var ng = await Wait("line/r4/cmd", j => Str(j, "cmd") == "PICK_NG");
    string? pickId = Str(ng, "cmdId");
    await Send("line/r4/event", new { type = "RELEASED", cmdId = pickId });
    await Send("line/r4/event", new { type = "CLEAR_AUX", cmdId = pickId });
    await Send("line/r4/reply", new { cmdId = pickId, status = "DONE" });
    const string arrivalId = "concurrent-mark-1";
    await Send("line/r5/event", new { type = "AUX_AT_MARK", arrivalId, discNo = 1 });
    var check = await Wait("line/r5/cmd", j => Str(j, "cmd") == "CHECK_DISC_STOP");
    await Send("line/r5/reply", new { type = "AUX_DISC_STOPPED", cmdId = Str(check, "cmdId"), arrivalId, stopped = true });
    var mark = await Wait("line/r5/cmd", j => Str(j, "cmd") == "MARK");
    busyMarkId = Str(mark, "cmdId");
    await WaitRobotPoll("concurrent-marking-without-clearance");
    Assert(R2CommandCount(dir, "FEED") == 1, "Entering MARK cannot replace CAM3 pickup clearance");
    await Send("line/r4/event", new { type = "STATION_EMPTY" });
    await Fed(2, dir);
    await WaitRobotPoll("concurrent-r5-busy");
    await Arrive(1);
    await Inspect(2, false);
    var ok = await Wait("line/r4/cmd", j => Str(j, "cmd") == "PICK_OK");
    Assert(Str(ok, "arrivalId") == "main-arrival-2", "A late arrival must not be bound to the next wafer");
    await Checkpoint("concurrent-disc-positions");
    var both = (await ReadRetained("line/discs"))["line/discs"];
    Assert(both.GetArrayLength() == 2 && HasDiscPosition(both, 1, "AUX_BELT", 0.5, "NG") &&
        HasDiscPosition(both, 2, "STATION", 0, "OK"), "WPF must be able to recover both icons without treating a pickup request as robot motion");
    string? id = Str(ok, "cmdId");
    await Command("concurrent-drain", "DRAIN");
    await WaitAck("concurrent-drain", "DONE");
    await Send("line/r4/event", new { type = "SLOT_VERIFIED", cmdId = id, slot = Str(ok, "slot"), state = "OCCUPIED", angleResult = "OK" });
    await Send("line/r4/reply", new { cmdId = id, status = "DONE" });
    var completedOk = await Wait("line/mes/event", j => Str(j, "event") == "DISC_COMPLETED" && Str(j, "outcome") == "LOADED");
    await Checkpoint("concurrent-drain-needs-marked-wafer");
    Assert(completedOk.GetProperty("discNo").GetInt32() == 2 && R2CommandCount(dir, "MAIN_STOP") == 0 &&
        R2CommandCount(dir, "FEED") == 2, "The OK wafer must finish before the still-marking NG wafer");
    var afterLoad = (await ReadRetained("line/discs"))["line/discs"];
    Assert(afterLoad.GetArrayLength() == 1 && HasDiscPosition(afterLoad, 1, "AUX_BELT", 0.5, "NG"),
        "Removing the loaded icon must preserve the wafer being marked");

    string? markId = busyMarkId;
    await Send("line/r5/reply", new { cmdId = markId, status = "DONE" });
    await Send("line/r5/event", new { type = "MARK_VERIFIED", cmdId = markId, results = new[] { new { die = "D2", result = "OK" } } });
    await Send("line/r5/event", new { type = "PEN_CLEAR", cmdId = markId });
    busyMarkId = null;
    await Send("line/r5/event", new { type = "AUX_DISCHARGED", arrivalId });
    await Send("line/r5/event", new { type = "AUX_EMPTY", arrivalId });
    var completedNg = await Wait("line/mes/event", j => Str(j, "event") == "DISC_COMPLETED" && Str(j, "outcome") == "OK");
    await Wait("line/event", j => Str(j, "type") == "DRAIN_DONE");
    await Checkpoint("concurrent-discs-empty");
    Assert((await ReadRetained("line/discs"))["line/discs"].GetArrayLength() == 0,
        "The final confirmed discharge must clear the retained list for reconnecting WPF");
    Assert(completedNg.GetProperty("discNo").GetInt32() == 1 && Str(completedNg, "cycleId") != Str(completedOk, "cycleId") &&
        R2CommandCount(dir, "MAIN_STOP") == 1 && R2CommandCount(dir, "FEED") == 2,
        "Both cycles must close under their own IDs before drain stops the line");
}, concurrent: true);

Task VerifyConcurrentNgQueue() => WithFreshLine("two-ng-wafers", async dir =>
{
    await Fed(1, dir);
    await Inspect(1, true);
    var firstMark = await StartNgMark(1);
    await Send("line/r4/event", new { type = "STATION_EMPTY" });
    await Fed(2, dir);
    await Inspect(2, true);
    await Checkpoint("second-ng-waits-for-auxiliary");
    Assert(!seen.Any(row => row.Topic == "line/r4/cmd" && Str(row.Body, "cmd") == "PICK_NG" &&
        Str(row.Body, "arrivalId") == "main-arrival-2"), "The second NG wafer must wait while the first occupies the auxiliary belt");
    await Command("two-ng-drain", "DRAIN");
    await WaitAck("two-ng-drain", "DONE");

    await FinishNgMark(firstMark);
    await Wait("line/mes/event", j => Str(j, "event") == "DISC_COMPLETED" && j.GetProperty("discNo").GetInt32() == 1);
    Assert(R2CommandCount(dir, "MAIN_STOP") == 0, "Drain must also wait for the second NG wafer");
    var secondMark = await StartNgMark(2);
    await FinishNgMark(secondMark);
    await Wait("line/mes/event", j => Str(j, "event") == "DISC_COMPLETED" && j.GetProperty("discNo").GetInt32() == 2);
    await Wait("line/event", j => Str(j, "type") == "DRAIN_DONE");
    Assert(R2CommandCount(dir, "MAIN_STOP") == 1 && R2CommandCount(dir, "FEED") == 2,
        "Drain must close both NG wafers without another feed");

    async Task<(string? CmdId, string ArrivalId)> StartNgMark(int disc)
    {
        var pick = await Wait("line/r4/cmd", j => Str(j, "cmd") == "PICK_NG" && Str(j, "arrivalId") == $"main-arrival-{disc}");
        string? cmdId = Str(pick, "cmdId");
        string arrivalId = $"two-ng-mark-{disc}";
        await Send("line/r4/event", new { type = "RELEASED", cmdId });
        await Send("line/r4/event", new { type = "CLEAR_AUX", cmdId });
        await Send("line/r4/reply", new { cmdId, status = "DONE" });
        await Send("line/r5/event", new { type = "AUX_AT_MARK", arrivalId, discNo = disc });
        var check = await Wait("line/r5/cmd", j => Str(j, "cmd") == "CHECK_DISC_STOP" && Str(j, "arrivalId") == arrivalId);
        await Send("line/r5/reply", new { type = "AUX_DISC_STOPPED", cmdId = Str(check, "cmdId"), arrivalId, stopped = true });
        var mark = await Wait("line/r5/cmd", j => Str(j, "cmd") == "MARK" && Str(j, "arrivalId") == arrivalId);
        return (Str(mark, "cmdId"), arrivalId);
    }

    async Task FinishNgMark((string? CmdId, string ArrivalId) mark)
    {
        await Send("line/r5/reply", new { cmdId = mark.CmdId, status = "DONE" });
        await Send("line/r5/event", new { type = "MARK_VERIFIED", cmdId = mark.CmdId, results = new[] { new { die = "D2", result = "OK" } } });
        await Send("line/r5/event", new { type = "PEN_CLEAR", cmdId = mark.CmdId });
        await Send("line/r5/event", new { type = "AUX_DISCHARGED", arrivalId = mark.ArrivalId });
        await Send("line/r5/event", new { type = "AUX_EMPTY", arrivalId = mark.ArrivalId });
    }
}, concurrent: true);

Task VerifyThreeWaferOverlap() => WithFreshLine("three-wafer-pickup-clear", async dir =>
{
    int startOfScenario = seen.Count;
    await Fed(1, dir);
    await Inspect(1, true);
    var first = await Wait("line/r4/cmd", j => Str(j, "cmd") == "PICK_NG" && Str(j, "arrivalId") == "main-arrival-1");
    string? firstId = Str(first, "cmdId");
    await Send("line/r4/event", new { type = "STATION_EMPTY" });
    await Checkpoint("first-empty-before-busy");
    robotBusyId = firstId;
    await WaitRobotPoll("first-pick-busy");
    Assert(R2CommandCount(dir, "FEED") == 1, "An empty report before the active pickup must not release the main belt");
    await Send("line/r4/event", new { type = "STATION_EMPTY" });
    await Fed(2, dir);
    await FinishNgTransfer(firstId);

    const string firstMarkArrival = "three-mark-first";
    string? firstMark = await StartMark(1, firstMarkArrival);
    busyMarkId = firstMark;
    await Inspect(2, false);
    var second = await Wait("line/r4/cmd", j => Str(j, "cmd") == "PICK_OK" && Str(j, "arrivalId") == "main-arrival-2");
    string? secondId = Str(second, "cmdId");
    robotBusyId = secondId;
    await WaitRobotPoll("second-pick-busy");
    for (int i = 1; i <= 4; i++)
        await Send("line/r4/event", new { type = "SLOT_STATE", slot = $"A{i}", state = "UNKNOWN" });
    await Send("line/r4/event", new { type = "SLOT_STATE", slot = "B1", state = "UNKNOWN" });
    await Send("line/r4/event", new { type = "STATION_EMPTY" });
    await Fed(3, dir);
    // 실제 받침에 3번이 도착해도 2번의 적재 결과는 2번 명령 ID에 연결해야 한다.
    await Inspect(3, true);
    await Checkpoint("three-wafer-positions");
    var positions = (await ReadRetained("line/discs"))["line/discs"];
    Assert(positions.GetArrayLength() == 3 && HasDiscPosition(positions, 1, "AUX_BELT", 0.5, "NG") &&
        HasDiscPosition(positions, 2, "ROBOT", 0, "OK") && HasDiscPosition(positions, 3, "STATION", 0, "NG"),
        "CAM2, robot, and pickup station must show three distinct wafers");
    Assert(R2CommandCount(dir, "FEED") == 3 &&
        !seen.Skip(startOfScenario).Any(row => row.Topic == "line/r4/cmd" && Str(row.Body, "arrivalId") == "main-arrival-3"),
        "The third NG must remain at the pickup station while the first is still marking");

    await Send("line/r4/event", new { type = "SLOT_VERIFIED", cmdId = secondId, slot = Str(second, "slot"), state = "OCCUPIED", angleResult = "OK" });
    robotBusyId = null;
    await Send("line/r4/reply", new { cmdId = secondId, status = "DONE" });
    await Wait("line/mes/event", j => Str(j, "event") == "DISC_COMPLETED" &&
        j.GetProperty("discNo").GetInt32() == 2 && Str(j, "outcome") == "LOADED");
    await Checkpoint("third-at-station-still-waiting");
    Assert(R2CommandCount(dir, "FEED") == 3 &&
        !seen.Skip(startOfScenario).Any(row => row.Topic == "line/r4/cmd" && Str(row.Body, "arrivalId") == "main-arrival-3"),
        "Robot return alone must not allow a new NG while the auxiliary belt is occupied");

    await FinishMark(firstMark, firstMarkArrival);
    await Wait("line/mes/event", j => Str(j, "event") == "DISC_COMPLETED" && j.GetProperty("discNo").GetInt32() == 1);
    var third = await Wait("line/r4/cmd", j => Str(j, "cmd") == "PICK_NG" && Str(j, "arrivalId") == "main-arrival-3");
    string? thirdId = Str(third, "cmdId");
    robotBusyId = thirdId;
    await WaitRobotPoll("third-pick-busy");
    Assert(R2CommandCount(dir, "FEED") == 3, "The next wafer must wait for the current NG to leave the pickup station");
    await Send("line/r4/event", new { type = "STATION_EMPTY" });
    await Fed(4, dir);
    await Command("three-wafer-drain", "DRAIN");
    await WaitAck("three-wafer-drain", "DONE");
    await FinishNgTransfer(thirdId);
    const string thirdMarkArrival = "three-mark-third";
    string? thirdMark = await StartMark(3, thirdMarkArrival);
    await Inspect(4, false);
    var fourth = await Wait("line/r4/cmd", j => Str(j, "cmd") == "PICK_OK" && Str(j, "arrivalId") == "main-arrival-4");
    string? fourthId = Str(fourth, "cmdId");
    await Send("line/r4/event", new { type = "SLOT_VERIFIED", cmdId = fourthId, slot = Str(fourth, "slot"), state = "OCCUPIED", angleResult = "OK" });
    await Send("line/r4/reply", new { cmdId = fourthId, status = "DONE" });
    await FinishMark(thirdMark, thirdMarkArrival);
    await Wait("line/event", j => Str(j, "type") == "DRAIN_DONE");
    Assert(R2CommandCount(dir, "FEED") == 4 && R2CommandCount(dir, "MAIN_STOP") == 1,
        "Drain must finish all tracked wafers and must not issue a fifth feed");

    async Task FinishNgTransfer(string? cmdId)
    {
        await Send("line/r4/event", new { type = "RELEASED", cmdId });
        await Send("line/r4/event", new { type = "CLEAR_AUX", cmdId });
        robotBusyId = null;
        await Send("line/r4/reply", new { cmdId, status = "DONE" });
    }

    async Task<string?> StartMark(int disc, string arrivalId)
    {
        await Send("line/r5/event", new { type = "AUX_AT_MARK", arrivalId, discNo = disc });
        var check = await Wait("line/r5/cmd", j => Str(j, "cmd") == "CHECK_DISC_STOP" && Str(j, "arrivalId") == arrivalId);
        await Send("line/r5/reply", new { type = "AUX_DISC_STOPPED", cmdId = Str(check, "cmdId"), arrivalId, stopped = true });
        var mark = await Wait("line/r5/cmd", j => Str(j, "cmd") == "MARK" && Str(j, "arrivalId") == arrivalId);
        return Str(mark, "cmdId");
    }

    async Task FinishMark(string? cmdId, string arrivalId)
    {
        busyMarkId = null;
        await Send("line/r5/reply", new { cmdId, status = "DONE" });
        await Send("line/r5/event", new { type = "MARK_VERIFIED", cmdId, results = new[] { new { die = "D2", result = "OK" } } });
        await Send("line/r5/event", new { type = "PEN_CLEAR", cmdId });
        await Send("line/r5/event", new { type = "AUX_DISCHARGED", arrivalId });
        await Send("line/r5/event", new { type = "AUX_EMPTY", arrivalId });
    }
}, concurrent: true);

async Task VerifyPickupClearanceOrder()
{
    foreach (string order in new[] { "done-before-empty", "empty-before-busy" })
        await WithFreshLine($"pickup-clearance-{order}", async dir =>
        {
            await Fed(1, dir);
            var first = order == "done-before-empty";
            await Inspect(11, first, sequence: 1);
            var pick = await Wait("line/r4/cmd", j => Str(j, "cmd") == (first ? "PICK_NG" : "PICK_OK"));
            var cmdId = Str(pick, "cmdId");

            if (first)
            {
                await Send("line/r4/event", new { type = "RELEASED", cmdId });
                await Send("line/r4/event", new { type = "CLEAR_AUX", cmdId });
                var doneAt = DateTimeOffset.UtcNow;
                await Send("line/r4/reply", new { cmdId, status = "DONE", ts = doneAt });
                await Checkpoint("pickup-done-without-empty");
                Assert(R2CommandCount(dir, "FEED") == 1, "DONE alone must not allow feed");
                // 늦게 도착했어도 발행 시각이 이송 완료보다 앞선 비움은 새 증거가 아니다.
                await Send("line/r4/event", new { type = "STATION_EMPTY", ts = doneAt.AddSeconds(-20) });
                await Checkpoint("pickup-stale-empty-after-done");
                Assert(R2CommandCount(dir, "FEED") == 1, "A delayed older empty must not satisfy the DONE path");
                await Send("line/r4/event", new { type = "STATION_EMPTY", ts = doneAt.AddMilliseconds(100) });
            }
            else
            {
                // R4에서 busy가 먼저 생성됐지만 MQTT 비움이 R1에 먼저 도착하는 경우다.
                var sourceAt = DateTimeOffset.UtcNow;
                robotStateSourceAt = sourceAt;
                await Send("line/r4/event", new { type = "STATION_EMPTY", ts = sourceAt.AddMilliseconds(100) });
                await Checkpoint("pickup-empty-without-busy");
                Assert(R2CommandCount(dir, "FEED") == 1, "Uncorroborated early empty must not allow feed");
                robotBusyId = cmdId;
            }

            await Fed(2, dir);
            await Send("line/r4/event", new { type = "STATION_EMPTY" });
            await Checkpoint("pickup-no-repeat-feed");
            Assert(R2CommandCount(dir, "FEED") == 2 &&
                (first ? R2CommandCount(dir, "AUX_STOP") == 0 : robotBusyId == cmdId),
                "A corroborated empty releases one feed before marking or robot return, even if the empty is repeated");
            string expected = first ? "DONE" : "BUSY";
            Assert(LogOccurrenceCount(dir, "\"kind\":\"pickup-supply-request\"") == 1 &&
                LogOccurrenceCount(dir, "\"basis\":\"" + expected + "\"") >= 1, "Pickup supply must log the correlated basis");
            Console.WriteLine($"PASS CAM3 pickup clearance: {order}");
        }, concurrent: true);
}

async Task VerifyPickupAbove()
{
    foreach (bool ng in new[] { false, true })
        await WithFreshLine($"pickup-above-{ng}", async dir =>
        {
            await Fed(1, dir);
            allowFeed = !ng;
            if (ng)
                await WaitRobotPoll("above-cam1-occupied");
            var arrivalAt = DateTimeOffset.UtcNow;
            await Inspect(11, ng, sendArrival: false, sequence: 1);
            await Send("line/r4/event", new { type = "STATION_ARRIVED", arrivalId = "main-arrival-1", discNo = 11, ts = arrivalAt });
            var pick = await Wait("line/r4/cmd", j => Str(j, "cmd") == (ng ? "PICK_NG" : "PICK_OK"));
            var cmdId = Str(pick, "cmdId");
            var aboveAt = DateTimeOffset.UtcNow;
            await Send("line/r4/event", new { type = "AT_HOLD", cmdId, ts = aboveAt });
            await Send("line/r4/event", new { type = "AT_PICK_ABOVE", cmdId = "previous-pickup", ts = aboveAt });
            await Send("line/r4/event", new { type = "AT_PICK_ABOVE", cmdId, ts = "bad" });
            await Send("line/r4/event", new { type = "AT_PICK_ABOVE", cmdId, ts = arrivalAt.AddSeconds(-1) });
            await Checkpoint("above-invalid-cannot-feed");
            Assert(R2CommandCount(dir, "FEED") == 1 &&
                LogOccurrenceCount(dir, "\"kind\":\"pickup-above-observed\"") == 0,
                "AT_HOLD and invalid ABOVE must not satisfy pickup clearance");

            if (ng)
            {
                // CAM1이 공급을 막는 동안 비움이 먼저 도착해도 같은 픽업의 ABOVE를 우선한다.
                robotBusyId = cmdId;
                await WaitRobotPoll("above-ng-busy");
                await Send("line/r4/event", new { type = "STATION_EMPTY" });
                await Checkpoint("above-empty-before-above");
            }
            await Send("line/r4/event", new { type = "AT_PICK_ABOVE", cmdId, ts = aboveAt });
            if (ng)
            {
                // CAM1에서 비움을 확인하기 전에는 R4 ABOVE를 받아도 공급하지 않는다.
                await Checkpoint("above-valid-cam1-still-occupied");
                Assert(R2CommandCount(dir, "FEED") == 1, "A valid ABOVE cannot bypass the CAM1 interlock");
                robotBusyId = cmdId;
                allowFeed = true;
            }
            await Fed(2, dir);
            Assert(R2CommandCount(dir, "AUX_RUN") == 0 &&
                LogOccurrenceCount(dir, "\"basis\":\"ABOVE\",\"elapsedMs\":") == 1,
                "One feed must use ABOVE before R4 handoff, whether or not EMPTY arrived first");

            robotBusyId = null;
            await Send("line/r4/event", new { type = "STATION_EMPTY" });
            await Send("line/r4/event", new { type = "AT_PICK_ABOVE", cmdId, ts = aboveAt });
            await Send("line/r4/reply", new { cmdId, status = "DONE" });
            await Checkpoint("above-no-repeat-feed");
            Assert(R2CommandCount(dir, "FEED") == 2 &&
                LogOccurrenceCount(dir, "\"kind\":\"pickup-above-observed\"") == 1 &&
                LogOccurrenceCount(dir, "\"kind\":\"pickup-supply-request\"") == 1,
                "Duplicate ABOVE, later EMPTY and DONE must not send another feed");
            Console.WriteLine($"PASS H-022 pickup ABOVE ({(ng ? "NG / CAM1 gate" : "OK / before busy")}): one FEED");
        }, concurrent: true);
}

async Task VerifyPickupSlotLifetime()
{
    reportRobotPallets = false;
    try
    {
        var cases = new[]
        {
            (Name: "after-old-expiry", DelaySec: 8, State: "UNKNOWN", PalletPresent: (bool?)null, CanFeed: true),
            (Name: "after-new-expiry", DelaySec: 21, State: "UNKNOWN", PalletPresent: (bool?)null, CanFeed: false),
            (Name: "occupied", DelaySec: 0, State: "OCCUPIED", PalletPresent: (bool?)true, CanFeed: false),
            (Name: "pallet-absent", DelaySec: 0, State: "UNKNOWN", PalletPresent: (bool?)false, CanFeed: false),
        };

        foreach (var scenario in cases)
        {
            await SendLot($"LOT-PICKUP-SLOT-{scenario.Name}");
            await WithFreshLine($"pickup-slot-{scenario.Name}", async dir =>
            {
                await Send("line/r4/event", new { type = "SLOT_STATE", slot = "A1", state = "EMPTY", palletPresent = true });
                await Send("line/r4/event", new { type = "SLOT_STATE", slot = "A2", state = "EMPTY", palletPresent = true });
                await Fed(1, dir);
                await Inspect(11, false, sendArrival: false, sequence: 1);
                await Send("line/r4/event", new { type = "STATION_ARRIVED", arrivalId = "main-arrival-1", discNo = 11,
                    ts = DateTimeOffset.UtcNow });
                var pick = await Wait("line/r4/cmd", j => Str(j, "cmd") == "PICK_OK");
                Assert(Str(pick, "slot") == "A1", "The next-feed candidate must be the separate A2 slot");
                var pickupAge = Stopwatch.StartNew();
                robotBusyId = Str(pick, "cmdId");
                await Send("line/r4/event", new { type = "SLOT_STATE", slot = "A2", state = scenario.State,
                    palletPresent = scenario.PalletPresent });
                // 가려진 동안에도 장비 상태 응답은 보낸다. 빈칸은 재보고하지 않는다.
                for (int poll = 0; pickupAge.Elapsed.TotalSeconds < scenario.DelaySec; poll++)
                    await WaitRobotPoll($"pickup-slot-{scenario.Name}-{poll}");

                var above = new { type = "AT_PICK_ABOVE", cmdId = robotBusyId, ts = DateTimeOffset.UtcNow };
                await Send("line/r4/event", above);
                await Checkpoint($"pickup-slot-{scenario.Name}-above");
                Assert(LogOccurrenceCount(dir, "\"kind\":\"pickup-above-observed\"") == 1,
                    $"{scenario.Name}: R1 must accept the current pickup's ABOVE");
                if (scenario.CanFeed)
                {
                    await Fed(2, dir);
                    await Send("line/r4/event", above);
                    await Checkpoint("pickup-slot-no-duplicate-feed");
                    Assert(R2CommandCount(dir, "FEED") == 2 &&
                        LogOccurrenceCount(dir, "\"basis\":\"ABOVE\",\"elapsedMs\":") == 1,
                        "The still-valid slot must allow exactly one feed while the robot is moving");
                }
                else
                {
                    Assert(R2CommandCount(dir, "FEED") == 1,
                        $"{scenario.Name}: the unavailable slot must block another feed");
                }
            }, concurrent: true);
            Console.WriteLine($"PASS pickup slot lifetime: {scenario.Name}");
        }
    }
    finally { reportRobotPallets = true; }
}

Task VerifyRepeatedDiscHold() => WithFreshLine("same-number-hold", async dir =>
{
    await Fed(1, dir);
    await Inspect(1, false);
    var firstPick = await Wait("line/r4/cmd", body => Str(body, "cmd") == "PICK_OK");
    string? firstPickId = Str(firstPick, "cmdId");
    await Send("line/r4/event", new { type = "SLOT_VERIFIED", cmdId = firstPickId, slot = Str(firstPick, "slot"), state = "OCCUPIED", angleResult = "OK" });
    await Send("line/r4/reply", new { cmdId = firstPickId, status = "DONE" });
    var first = await Wait("line/mes/event", body => Str(body, "event") == "DISC_COMPLETED");
    string runId = Str(first, "runId")!;
    string firstCycle = Str(first, "cycleId")!;

    await Fed(2, dir);
    // 픽업을 기다리는 동안 같은 번호의 두 처리 건에 대한 MES 보류를 비교한다.
    robotReady = false;
    await WaitRobotPoll("same-number-hold-before-pick");
    await Inspect(1, false, sendArrival: false, sequence: 2);
    var second = await Wait("line/mes/event", body => Str(body, "event") == "INSPECTION_RESULT" && Str(body, "cycleId") != firstCycle);
    string secondCycle = Str(second, "cycleId")!;
    Assert(Str(second, "runId") == runId && second.GetProperty("discNo").GetInt32() == 1,
        "Both passes must share a run and a disc number but have distinct cycle IDs");

    await Send("mes/line/cmd", new { cmdId = "same-number-first", cmd = "HOLD_DISC", runId, cycleId = firstCycle, discNo = 1 });
    var oldHold = await WaitMes("same-number-first", "ERR");
    Assert(Str(oldHold, "reason")!.Contains("이미 처리가 끝난") && R2CommandCount(dir, "MAIN_STOP") == 0 &&
        !(await ReadRetained("line/state"))["line/state"].GetProperty("runHold").GetBoolean(),
        "A new request for the completed pass must not stop the active pass with the same disc number");
    await Send("mes/line/cmd", new { cmdId = "same-number-legacy", cmd = "HOLD_DISC", runId, discNo = 1 });
    await WaitMes("same-number-legacy", "ERR");
    await Send("mes/line/cmd", new { cmdId = "same-number-second", cmd = "HOLD_DISC", runId, cycleId = secondCycle, discNo = 1 });
    await WaitMes("same-number-second", "IN_MOTION");
    await Checkpoint("same-number-await-pickup");
    Assert(R2CommandCount(dir, "MAIN_STOP") == 0, "The targeted wafer still needs the main belt to reach the pickup station");
    await Arrive(1, sequence: 2);
    robotReady = true;
    await WaitMes("same-number-second", "HOLD_APPLIED");
    await Send("mes/line/cmd", new { cmdId = "same-number-wrong-release", cmd = "RELEASE_DISC", holdId = "same-number-second", cycleId = firstCycle, discNo = 1 });
    await WaitMes("same-number-wrong-release", "ERR");
    await Send("mes/line/cmd", new { cmdId = "same-number-release", cmd = "RELEASE_DISC", holdId = "same-number-second", discNo = 1 });
    await WaitMes("same-number-release", "DONE");
});

async Task VerifyMesStorageInitialThresholds()
{
    const string trial = "storage-delay-single";
    SeedStorage(trial, 1, DateTimeOffset.UtcNow.AddSeconds(-31));
    await SendLot("LOT-STORAGE-SINGLE");
    await WithFreshLine(trial, async _ =>
    {
        var stored = Storage((await ReadRetained("line/state"))["line/state"]);
        Assert(stored.GetProperty("pendingCount").GetInt32() == 1 && stored.GetProperty("delayed").GetBoolean() &&
            !stored.GetProperty("feedHold").GetBoolean(), "One overdue record must raise a warning without holding feed");
        await Wait("line/mes/event", j => Str(j, "eventId") == "storage-delay-single-1");
        await Send("mes/line/event/result", new { type = "EVENT_SAVED", eventId = "storage-delay-single-1" });
        await Wait("line/state", j => Storage(j).GetProperty("pendingCount").GetInt32() == 0 &&
            !Storage(j).GetProperty("delayed").GetBoolean());
    }, start: false);

    info.Environment["R1_MES_SPOOL_MIN_FREE_MIB"] = int.MaxValue.ToString();
    try
    {
        await WithFreshLine("storage-free-space", async dir =>
        {
            var storage = Storage((await ReadRetained("line/state"))["line/state"]);
            Assert(storage.GetProperty("feedHold").GetBoolean() && storage.GetProperty("capacityWarning").GetBoolean() &&
                storage.GetProperty("pendingCount").GetInt32() == 0 &&
                Str(storage, "feedHoldReason")!.Contains("여유 공간"), "Space must hold new operations independently of event count");
            await Command("storage-no-space-run", "RUN");
            await WaitAck("storage-no-space-run", "ERR");
            Assert(R2CommandCount(dir, "MAIN_RUN") == 0, "A stopped line must not start below the spool volume threshold");
        }, start: false);
    }
    finally
    {
        info.Environment.Remove("R1_MES_SPOOL_MIN_FREE_MIB");
    }
}

async Task VerifyMesStorageCapacity()
{
    const string trial = "storage-capacity";
    SeedStorage(trial, 89, DateTimeOffset.UtcNow);
    await SendLot("LOT-STORAGE-CAPACITY");
    info.Environment["R1_MES_SPOOL_MAX_EVENTS"] = "100";
    storageMesWritable = false;
    try
    {
        await WithFreshLine(trial, async dir =>
        {
            await Fed(1, dir);
            await Wait("line/state", j => Storage(j).GetProperty("feedHold").GetBoolean());
            await Inspect(2, false, sequence: 1);
            var pick = await Wait("line/r4/cmd", j => Str(j, "cmd") == "PICK_OK");
            await Send("line/r4/event", new { type = "SLOT_VERIFIED", cmdId = Str(pick, "cmdId"),
                slot = Str(pick, "slot"), state = "OCCUPIED", angleResult = "OK" });
            await Send("line/r4/reply", new { cmdId = Str(pick, "cmdId"), status = "DONE" });
            await Wait("line/state", j => Storage(j).GetProperty("pendingCount").GetInt32() == 93);
            await WaitRobotPoll("storage-still-holding");
            Assert(R2CommandCount(dir, "FEED") == 1 && R2CommandCount(dir, "MAIN_STOP") == 0,
                "Capacity must stop new feeds and allow a wafer already on the belt to complete");

            allowFeed = false;
            await Wait("line/r3/cmd", j => Str(j, "cmd") == "STATE?");
            await Checkpoint("storage-pause-fixture");
            storageMesWritable = true;
            await Wait("line/mes/event", j => Str(j, "eventId") == "storage-capacity-1");
            for (int index = 1; index <= 4; index++)
                await Send("mes/line/event/result", new { type = "EVENT_SAVED", eventId = $"storage-capacity-{index}" });
            await Wait("line/state", j => !Storage(j).GetProperty("feedHold").GetBoolean() &&
                Storage(j).GetProperty("pendingCount").GetInt32() == 89);
            allowFeed = true;
            await Fed(2, dir);
        });
    }
    finally
    {
        info.Environment.Remove("R1_MES_SPOOL_MAX_EVENTS");
        storageMesWritable = true;
    }
}

async Task VerifyMesStorageDelayAndBatch()
{
    const string trial = "storage-delay";
    SeedStorage(trial, 53, DateTimeOffset.UtcNow.AddSeconds(-31));
    await SendLot("LOT-STORAGE-DELAY");
    storageMesWritable = false;
    try
    {
        await WithFreshLine(trial, async dir =>
        {
            var firstState = Storage((await ReadRetained("line/state"))["line/state"]);
            Assert(firstState.GetProperty("pendingCount").GetInt32() >= 53 &&
                firstState.GetProperty("delayed").GetBoolean() && !firstState.GetProperty("feedHold").GetBoolean(),
                "An old persisted event must warn on restart without blocking feed");
            await Fed(1, dir);
            storageMesWritable = true;
            await Wait("line/mes/event", j => Str(j, "eventId") == "storage-delay-50");
            await Checkpoint("storage-first-batch");
            Assert(!seen.Any(x => x.Topic == "line/mes/event" && Str(x.Body, "eventId") == "storage-delay-51"),
                "The first replay must contain at most 50 stored events");
            await Wait("line/mes/event", j => Str(j, "eventId") == "storage-delay-53");
            for (int index = 1; index <= 53; index++)
                await Send("mes/line/event/result", new { type = "EVENT_SAVED", eventId = $"storage-delay-{index}" });
            await Wait("line/state", j => Storage(j).GetProperty("pendingCount").GetInt32() == 0 &&
                !Storage(j).GetProperty("delayed").GetBoolean());
            Assert(R2CommandCount(dir, "FEED") == 1 && R2CommandCount(dir, "MAIN_STOP") == 0,
                "MES delay and recovery must not stop the belt");
        });
    }
    finally
    {
        storageMesWritable = true;
    }
}

async Task VerifyMesStorageWriteFailure()
{
    const string trial = "storage-write-failure";
    await SendLot("LOT-STORAGE-WRITE");
    await WithFreshLine(trial, async dir =>
    {
        expectRobotAlarm = true;
        await WaitRobotPoll("storage-write-ready");
        string blockedPath = Path.Combine(StorageFixtureDirectory(trial), "pending.tmp");
        // 파일 대신 디렉터리가 있으면 Windows에서도 생산 이벤트 파일 쓰기가 실제로 실패한다.
        Directory.CreateDirectory(blockedPath);
        await Command("storage-write-run", "RUN");
        await WaitAck("storage-write-run", "DONE");
        var alarms = await Wait("line/alarm", j => j.GetArrayLength() == 1);
        Assert(Str(alarms[0], "code") == "LOCAL_MES_WRITE_FAILED", "Local failure must get its own recovery alarm");
        var stopped = (await ReadRetained("line/state"))["line/state"];
        Assert(Str(stopped, "run") == "ALARM" && Storage(stopped).GetProperty("feedHold").GetBoolean(),
            "A new WPF subscriber must see the local storage hold during the alarm");
        Assert(R2CommandCount(dir, "FEED") == 1 &&
            !seen.Any(row => row.Topic == "line/mes/event" && Str(row.Body, "lotNo") == "LOT-STORAGE-WRITE"),
            "Publishing must wait until the event is durable");
        Directory.Delete(blockedPath);
        await Wait("line/mes/event", j => Str(j, "lotNo") == "LOT-STORAGE-WRITE" && Str(j, "event") == "EXIT_IR");
        await Wait("line/state", j => Str(j, "run") == "ALARM" &&
            !Storage(j).GetProperty("feedHold").GetBoolean());
        Assert(R2CommandCount(dir, "MAIN_RUN") == 1 && R2CommandCount(dir, "FEED") == 1,
            "Restoring local writes must not restart a stopped line");
    }, start: false);
}

static JsonElement Storage(JsonElement state) => state.GetProperty("mesStorage");

string StorageFixtureDirectory(string trial)
{
    string endpoint = $"False|127.0.0.1|{port}";
    string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint)));
    return Path.Combine(logDir, trial, "mes-pending", key);
}

void SeedStorage(string trial, int count, DateTimeOffset now)
{
    string dir = StorageFixtureDirectory(trial);
    Directory.CreateDirectory(dir);
    for (int index = 1; index <= count; index++)
        File.WriteAllText(Path.Combine(dir, $"{index:D20}.json"), JsonSerializer.Serialize(new
        {
            @event = "DISC_COMPLETED", eventId = $"{trial}-{index}", cycleId = $"test-{index}", ts = now,
        }));
}

async Task VerifyOperatorManual()
{
    await SendReservation("LOT-MANUAL", null, fullActiveRecipe: true);
    await WithFreshLine("manual-operations", async dir =>
    {
        await WaitRobotPoll("manual-ready");
        await Operate("manual-report-refilled", "MAG_REFILLED");
        int firstReportMessage = seen.Count;
        await Operate("manual-report-bin", "BIN_EMPTIED");
        // DONE과 설비 상태는 별도 메시지다. DONE을 기다리는 동안 이미 읽은 새 상태도 인정한다.
        bool IsBinReport(JsonElement body) => Str(body, "sub") == "작업자 비움 확인";
        if (!seen.Skip(firstReportMessage).Any(row => row.Topic == "line/equip/bin" && IsBinReport(row.Body)))
            await Wait("line/equip/bin", IsBinReport);
        await Operate("manual-on", "SET_MODE", args: new { mode = "MANUAL" });
        await Operate("manual-run-auto", "RUN", "ERR");
        // WPF 검사를 우회해도 허용 범위 밖의 값과 잘못된 문자열이 R2에 전달되지 않아야 한다.
        foreach (var (id, value, reason) in new[]
        {
            ("manual-speed-zero", "0", "10~60 mm/s"),
            ("manual-speed-low", "9", "10~60 mm/s"),
            ("manual-speed-high", "61", "10~60 mm/s"),
            ("manual-speed-fraction", "12.5", "10~60 mm/s"),
            ("manual-speed-invalid", "NaN", "10~60 mm/s"),
        })
        {
            await Send("line/cmd", new { cmdId = id, cmd = "MANUAL", ts = DateTimeOffset.UtcNow, user = "test",
                args = new { device = "mainbelt", action = "speed", value } });
            await WaitAck(id, "ACK");
            Assert(Str(await WaitAck(id, "ERR"), "reason")?.Contains(reason, StringComparison.Ordinal) == true,
                "An invalid manual speed must report the permitted range");
        }
        Assert(R2CommandCount(dir, "MAIN_SET_SPEED") == 0, "Invalid speeds must never reach R2");
        foreach (string value in new[] { "10", "25", "60" })
        {
            var args = new { device = "mainbelt", action = "speed", value };
            await Operate("manual-speed-" + value, "MANUAL", args: args);
            await Operate("manual-speed-" + value, "MANUAL", args: args);
        }
        Assert(R2CommandCount(dir, "MAIN_SET_SPEED") == 3 && R2CommandCount(dir, "MAIN_RUN") == 0,
            "Each valid manual speed must be sent once without starting the belt");
        await Operate("manual-removed-gate", "MANUAL", "ERR", new { device = "gate", action = "open" });
        var snapArgs = new { device = "cam1", action = "snapTest" };
        const string snapId = "manual-cam1-snap";
        await Send("line/cmd", new { cmdId = snapId, cmd = "MANUAL", ts = DateTimeOffset.UtcNow, user = "test", args = snapArgs });
        await WaitAck(snapId, "ACK");
        var snap = await Wait("line/r3/cmd", j => Str(j, "cmd") == "SNAP_TEST");
        string? cameraId = Str(snap, "cmdId");
        await Send("line/r3/reply", new { cmdId = cameraId, status = "ACK" });
        await Operate("manual-run-during-snap", "MANUAL", "ERR", new { device = "mainbelt", action = "run" });
        Assert(R2CommandCount(dir, "MAIN_RUN") == 0 && !seen.Any(row => row.Topic == "line/cmd/ack" &&
            Str(row.Body, "cmdId") == snapId && Str(row.Body, "status") == "DONE"),
            "A camera ACK must keep the operation pending and reject manual belt motion");
        await Send("line/r3/reply", new { cmdId = cameraId, status = "DONE",
            result = new { discNo = 4, verdict = "NG", dies = new { D2 = "NG" } } });
        var snapResult = (await WaitAck(snapId, "DONE")).GetProperty("result");
        Assert(snapResult.GetProperty("discNo").GetInt32() == 4 && Str(snapResult, "verdict") == "NG",
            "A completed NG test must return the original test result rather than an operational failure");
        await Send("line/cmd/result/get", new { cmdId = snapId });
        var queriedSnap = await Wait("line/cmd/result", j => Str(j, "cmdId") == snapId);
        Assert(queriedSnap.GetProperty("found").GetBoolean() && Str(queriedSnap, "status") == "DONE" &&
            queriedSnap.GetProperty("result").GetRawText() == snapResult.GetRawText(),
            "Test results must be recoverable by command ID");
        // 이전 시험에서 수신한 공정 이벤트와 섞이지 않도록 이번 실행의 기록만 확인한다.
        Assert(LogOccurrenceCount(dir, "\"event\":\"INSPECTION_RESULT\"") == 0,
            "Manual snapshots must stay out of production history");
        const string failedSnap = "manual-cam1-fail";
        await Send("line/cmd", new { cmdId = failedSnap, cmd = "MANUAL", ts = DateTimeOffset.UtcNow, user = "test", args = snapArgs });
        var failed = await Wait("line/r3/cmd", j => Str(j, "cmd") == "SNAP_TEST");
        await Send("line/r3/reply", new { cmdId = Str(failed, "cmdId"), status = "ERR", reason = "NO_FIDUCIAL" });
        Assert(Str(await WaitAck(failedSnap, "ERR"), "reason") == "NO_FIDUCIAL",
            "The CAM1 rejection must return to the matching WPF request");
        await Operate("manual-belt-on", "MANUAL", args: new { device = "mainbelt", action = "run" });
        await Operate("manual-speed-running", "MANUAL", "ERR", new { device = "mainbelt", action = "speed", value = "25" });
        Assert(R2CommandCount(dir, "MAIN_SET_SPEED") == 3, "Manual speed changes must never reach a running belt");
        await Operate("manual-feed", "MANUAL", args: new { device = "feeder", action = "feed" });
        string cycleId = Str(seen.Last(row => row.Topic == "line/event" &&
            Str(row.Body, "detail") == "수동 공급 시험 원판 · 주 벨트 확인 필요").Body, "cycleId")!;
        await Operate("manual-feed", "MANUAL", args: new { device = "feeder", action = "feed" });
        Assert(R2CommandCount(dir, "FEED") == 1, "Repeated command must not feed a second test wafer");
        await Operate("manual-still-running", "SET_MODE", "ERR", new { mode = "AUTO" });
        await Operate("manual-belt-stop", "MANUAL", args: new { device = "mainbelt", action = "stop" });
        await Operate("manual-unfinished", "SET_MODE", "ERR", new { mode = "AUTO" });
        await Operate("manual-remove", "DISC_REMOVED", args: new { cycleId });
        await Operate("manual-auto", "SET_MODE", args: new { mode = "AUTO" });
        var state = (await ReadRetained("line/state"))["line/state"];
        Assert(Str(state, "mode") == "AUTO" && Str(state, "run") == "IDLE" &&
            R2CommandCount(dir, "MAIN_RUN") == 1 &&
            LogOccurrenceCount(dir, "\"kind\":\"r2-manual-speed-restored\"") == 1,
            "AUTO selection must restore the active recipe and keep the belt stopped");
    }, start: false);
}

async Task VerifyManualDeviceRoutes()
{
    await SendLot("LOT-MANUAL-DEVICES");
    await WithFreshLine("manual-device-routes", async dir =>
    {
        await WaitRobotPoll("manual-device-ready");
        await Operate("manual-devices-on", "SET_MODE", args: new { mode = "MANUAL" });
        await Operate("pusher-forward", "MANUAL", args: new { device = "feeder", action = "push" });
        await Operate("pusher-forward", "MANUAL", args: new { device = "feeder", action = "push" });
        await Operate("aux-pusher-extended", "MANUAL", "ERR", new { device = "auxbelt", action = "run" });
        await Operate("manual-auto-pusher-extended", "SET_MODE", "ERR", new { mode = "AUTO" });
        await Operate("pusher-return", "MANUAL", args: new { device = "feeder", action = "retract" });
        Assert(R2CommandCount(dir, "PUSHER_EXTEND") == 1 && R2CommandCount(dir, "PUSHER_RETRACT") == 1 &&
            R2CommandCount(dir, "FEED") == 0, "Manual pusher commands must not cause a feed cycle or repeat");

        await Operate("manual-old-to-mark", "MANUAL", "ERR", new { device = "auxbelt", action = "toMark" });
        await Operate("manual-clamp-close", "MANUAL", args: new { device = "auxbelt", action = "clampClose" });
        await Operate("manual-auto-clamp-closed", "SET_MODE", "ERR", new { mode = "AUTO" });
        await Operate("manual-clamp-open", "MANUAL", args: new { device = "auxbelt", action = "clampOpen" });
        await Operate("manual-aux-start", "MANUAL", args: new { device = "auxbelt", action = "run" });
        await Operate("manual-clamp-while-aux-runs", "MANUAL", "ERR", new { device = "auxbelt", action = "clampClose" });
        await Operate("manual-aux-stop", "MANUAL", args: new { device = "auxbelt", action = "stop" });
        Assert(R2CommandCount(dir, "AUX_RUN") == 1 && R2CommandCount(dir, "AUX_CLAMP_CLOSE") == 1,
            "Only the explicit belt and clamp commands may cause these motions");

        await Operate("manual-gripper-no-target", "MANUAL", "ERR", new { device = "robot", action = "gripper" });
        await SendManual("manual-robot-pose", "robot", "movePose", "PICK_ABOVE");
        await WaitAck("manual-robot-pose", "ACK");
        var robot = await Wait("line/r4/cmd", j => Str(j, "cmd") == "ROBOT_MOVE_POSE");
        Assert(Str(robot.GetProperty("args"), "poseId") == "PICK_ABOVE", "WPF pose ID must be passed to R4 args");
        await Send("line/r4/reply", new { cmdId = "incorrect-id", status = "DONE" });
        await Send("line/r4/reply", new { cmdId = Str(robot, "cmdId"), status = "ACK" });
        await Operate("manual-plotter-blocked", "MANUAL", "ERR", new { device = "plotter", action = "home" });
        await Send("line/r4/reply", new { cmdId = Str(robot, "cmdId"), status = "DONE" });
        await WaitAck("manual-robot-pose", "DONE");
        await Operate("manual-robot-pose", "MANUAL", args: new { device = "robot", action = "movePose", value = "PICK_ABOVE" });
        Assert(LogOccurrenceCount(dir, "\"cmd\":\"ROBOT_MOVE_POSE\"") == 1, "Repeated WPF ID must not resend the movement");
        await WaitRobotPoll("manual-after-robot");

        await Operate("manual-pen-no-target", "MANUAL", "ERR", new { device = "plotter", action = "pen" });
        await SendManual("manual-trial-dot", "plotter", "testDot");
        var plotter = await Wait("line/r5/cmd", j => Str(j, "cmd") == "PLOTTER_TEST_DOT");
        await Send("line/r5/reply", new { cmdId = Str(plotter, "cmdId"), status = "DONE", result = new { pointVerified = (bool?)null } });
        Assert((await WaitAck("manual-trial-dot", "DONE")).GetProperty("result").GetProperty("pointVerified").ValueKind == JsonValueKind.Null &&
            LogOccurrenceCount(dir, "\"event\":\"MARK_RESULT\"") == 0, "A trial dot must preserve UNKNOWN and never enter production records");
        await Wait("line/r5/cmd", j => Str(j, "cmd") == "STATE?");
        await Checkpoint("manual-after-plotter");

        await SendManual("manual-agv-a", "agv", "swapA");
        await WaitAck("manual-agv-a", "ACK");
        var swap = await Wait("line/mes/cmd", j => Str(j, "cmd") == "SWAP_TEST");
        Assert(Str(swap, "dock") == "A" && Str(swap, "jobId") == "manual-agv-a",
            "Manual swap must be available before full and retain the request ID");
        await Send("mes/line/reply", new { type = "SWAP_DONE", jobId = "manual-agv-a", dock = "A", fullRemoved = true, emptyPlaced = true });
        await Checkpoint("manual-swap-premature");
        Assert(!seen.Any(row => row.Topic == "line/cmd/ack" && Str(row.Body, "cmdId") == "manual-agv-a" &&
            Str(row.Body, "status") == "DONE"), "Swap completion before dock grant must be rejected");
        await Send("agv/line/dock/request", new { type = "DOCK_ACCESS_REQUEST", jobId = "manual-agv-a", requestId = "permit-a", dock = "A" });
        await Wait("line/agv/dock/reply", j => Str(j, "requestId") == "permit-a" && j.GetProperty("granted").GetBoolean());
        await Operate("manual-agv-busy", "SET_MODE", "ERR", new { mode = "AUTO" });
        await Send("mes/line/reply", new { type = "SWAP_DONE", jobId = "manual-agv-a", dock = "A",
            fullRemoved = true, emptyPlaced = true, newPallet = "P3" });
        Assert(Str((await WaitAck("manual-agv-a", "DONE")).GetProperty("result"), "newPallet") == "P3",
            "The confirmed swap result must return to the original operator command");
        await Operate("manual-devices-auto", "SET_MODE", args: new { mode = "AUTO" });
        Assert(R2CommandCount(dir, "MAIN_RUN") == 0, "Returning to AUTO must not start the line");
    }, start: false, clampFixture: "manual");
    Console.WriteLine("PASS H-001 / R1-04: manual pusher, auxiliary/clamp, R4/R5 results and dock-authorized AGV swap");

    Task SendManual(string id, string device, string action, string? value = null) =>
        Send("line/cmd", new { cmdId = id, cmd = "MANUAL", ts = DateTimeOffset.UtcNow, user = "test",
            args = new { device, action, value } });
}

async Task VerifyUnsupportedManualSpeed()
{
    await Wait("line/link", j => LinkIsConnected(j, "R1", false));
    await SendReservation("LOT-MANUAL-UNSUPPORTED", null, fullActiveRecipe: true);
    await WithFreshLine("manual-speed-unsupported", async dir =>
    {
        await WaitRobotPoll("manual-unsupported-ready");
        await Operate("manual-unsupported-mode", "SET_MODE", args: new { mode = "MANUAL" });

        // 12-07 시험의 R2 펌웨어처럼 수동 속도만 지원하지 않는 경우를 재현한다.
        const string request = "manual-unsupported-speed";
        await Operate(request, "MANUAL", "ERR", new { device = "mainbelt", action = "speed", value = "25" },
            reason: "현재 R2 펌웨어는 주 벨트 수동 속도 변경을 지원하지 않습니다.");
        var snapshot = await ReadRetained("line/state", "line/alarm");
        Assert(Str(snapshot["line/state"], "mode") == "MANUAL" && Str(snapshot["line/state"], "run") == "IDLE" &&
            snapshot["line/alarm"].GetArrayLength() == 0 &&
            !File.Exists(Path.Combine(dir, "mes-pending", "manual-belt-speed.state")),
            "Unsupported speed must leave no global fault or new recovery record");

        await Operate("manual-unsupported-belt-test", "MANUAL", args: new { device = "mainbelt", action = "run" });
        await Operate("manual-unsupported-belt-stop", "MANUAL", args: new { device = "mainbelt", action = "stop" });
        await Operate("manual-unsupported-auto", "SET_MODE", args: new { mode = "AUTO" });
        Assert(R2CommandCount(dir, "MAIN_SET_SPEED") == 1 && R2CommandCount(dir, "MAIN_RUN") == 1 &&
            R2CommandCount(dir, "MAIN_STOP") == 1, "Other manual actions and return to AUTO must be available");
    }, start: false, manualSpeedUnsupported: true);
    await Wait("line/link", j => LinkIsConnected(j, "R1", false));
    Console.WriteLine("PASS R1-45: unsupported manual speed rejects only the matching command, leaving manual operation and AUTO available");
}

async Task VerifyBinReportReplay()
{
    const string trial = "operator-bin-report-replay";
    const string cmdId = "operator-bin-empty";
    const string eventId = "BIN_EMPTIED-operator-bin-empty";
    DateTimeOffset reportedAt = DateTimeOffset.UtcNow.AddSeconds(-8);
    var command = new { cmdId, ts = reportedAt, user = "현장 작업자", cmd = "BIN_EMPTIED" };
    string? savedBody = null;
    bool IsReport(JsonElement body) => Str(body, "event") == "BIN_EMPTIED" && Str(body, "eventId") == eventId;

    await SendLot("LOT-BIN-REPORT");
    try
    {
        storageMesWritable = false;
        await WithFreshLine(trial, async dir =>
        {
            int firstReportMessage = seen.Count;
            await Send("line/cmd", command);
            await WaitAck(cmdId, "DONE");
            await Send("line/cmd", command);
            await WaitAck(cmdId, "DONE");

            // MES가 닫혀 있어도 WPF에는 보고 처리 결과가 먼저 오고, 원래 시각이 담긴 파일 한 건이 남아야 한다.
            savedBody = Directory.EnumerateFiles(Path.Combine(dir, "mes-pending"), "*.json", SearchOption.AllDirectories)
                .Select(File.ReadAllText).Single(body => body.Contains(eventId, StringComparison.Ordinal));
            using var stored = JsonDocument.Parse(savedBody);
            var report = stored.RootElement;
            Assert(IsReport(report) && report.GetProperty("ts").GetDateTimeOffset() == reportedAt &&
                Str(report, "user") == command.user &&
                !seen.Skip(firstReportMessage).Any(row => row.Topic == "line/mes/event" && IsReport(row.Body)),
                "A bin-empty report must keep the worker's time and wait for MES without a duplicate");
        }, start: false);
        await Wait("line/link", links => LinkIsConnected(links, "R1", false));

        storageMesWritable = true;
        int firstReplayMessage = seen.Count;
        await WithFreshLine(trial, async dir =>
        {
            await Send("line/cmd", command);
            await WaitAck(cmdId, "DONE");
            var replay = seen.Skip(firstReplayMessage).FirstOrDefault(row =>
                row.Topic == "line/mes/event" && IsReport(row.Body)).Body;
            if (replay.ValueKind == JsonValueKind.Undefined)
                replay = await Wait("line/mes/event", IsReport);
            Assert(replay.GetRawText() == savedBody, "Replaying after reconnect must use the same payload and timestamp");
            await Checkpoint("operator-bin-mes-saved");
            Assert(!Directory.EnumerateFiles(Path.Combine(dir, "mes-pending"), "*.json", SearchOption.AllDirectories)
                .Any(path => File.ReadAllText(path).Contains(eventId, StringComparison.Ordinal)),
                "MES storage confirmation must clear the bin-empty report from the outbox");
        }, start: false);
        await Wait("line/link", links => LinkIsConnected(links, "R1", false));
    }
    finally
    {
        storageMesWritable = true;
    }
    Console.WriteLine("PASS integrated MQTT: operator bin-empty report keeps its original time through delayed MES delivery");
}

async Task VerifyOperatorRemoval(bool restartAfterWriteFailure = false)
{
    string trial = restartAfterWriteFailure ? "operator-removal-restart" : "operator-removal";
    string lot = restartAfterWriteFailure ? "LOT-REMOVAL-RESTART" : "LOT-REMOVAL";
    string storage = StorageFixtureDirectory(trial);
    string listBlock = Path.Combine(storage, "line-clearance.state.tmp");
    string spoolBlock = Path.Combine(storage, "pending.tmp");
    JsonElement savedRemoval = default;
    int SpoolCount(string eventId) => Directory.EnumerateFiles(storage, "*.json", SearchOption.AllDirectories)
        .Select(File.ReadAllText).Count(payload => payload.Contains($"\"eventId\":\"{eventId}\"", StringComparison.Ordinal));
    int Published(string eventId) => seen.Count(row => row.Topic == "line/mes/event" && Str(row.Body, "eventId") == eventId);
    await SendLot(lot);
    await WithFreshLine(trial, async dir =>
    {
        expectRobotAlarm = true;
        await Fed(1, dir);
        await Inspect(7, false, sendArrival: false);
        var record = await Wait("line/mes/event", j => Str(j, "event") == "INSPECTION_RESULT");
        string? cycleId = Str(record, "cycleId");
        robotReady = false;
        await WaitRobotPoll("remove-before-arrival");
        await Arrive(7);
        await Checkpoint("remove-arrived");
        penParked = false;
        robotHealthy = false;
        var alarms = await Wait("line/alarm", j => j.GetArrayLength() == 1 && Str(j[0], "code") == "R4_UNHEALTHY");
        string? alarmId = Str(alarms[0], "alarmId");
        Assert(Str(alarms[0], "cycleId") == cycleId, "The active alarm must expose the affected processing ID");
        await Operate("remove-ack", "ALARM_ACK", args: new { alarmId });
        // 같은 시점의 버튼은 로봇 한 가지를, 알람 화면은 로봇·펜·미완료 원판을 함께 보여 준다.
        await Wait("line/alarm", j => j.GetArrayLength() == 1 &&
            j[0].TryGetProperty("clearBlockReasons", out var blockers) &&
            blockers.EnumerateArray().Any(b => Str(b, "code") == "ROBOT_NOT_AT_STANDBY") &&
            blockers.EnumerateArray().Any(b => Str(b, "code") == "PEN_NOT_PARKED") &&
            blockers.EnumerateArray().Any(b => Str(b, "code") == "UNFINISHED_WAFER"));
        await Operate("remove-robot-first", "DISC_REMOVED", "ERR", new { cycleId, disc = "7" },
            "R4 로봇의 대기 자세를 확인하세요.");
        robotHealthy = robotReady = true;
        await WaitRobotPoll("remove-robot-standby");
        await Operate("remove-pen-next", "DISC_REMOVED", "ERR", new { cycleId, disc = "7" },
            "R5 펜의 대기 위치를 확인하세요.");
        penParked = true;
        await Wait("line/equip/plotter", j => Str(j, "sub") == "펜 대기 확인");
        await Operate("remove-wrong-cycle", "DISC_REMOVED", "ERR", new { cycleId = "other-cycle", disc = "7" });
        await Operate("remove-station-unknown", "DISC_REMOVED", "ERR", new { cycleId, disc = "7" });
        await Send("line/r4/event", new { type = "STATION_EMPTY" });
        // 3차 [1]: 목록 저장 실패 뒤 받침이 다시 점유되면 재시도는 최신 관측으로 다시 검사해 거부하고 목록을 지우지 않는다.
        // MES가 끊긴 동안 확정된 제거는 재연결 뒤 같은 cycleId의 DISC_REMOVED가 정확히 1건 발행된다.
        string removedId = $"{cycleId}-DISC_REMOVED";
        bool Listed() => ReadClearance(dir).GetProperty("unfinishedCycles").EnumerateArray().Any(c => c.GetString() == cycleId);
        storageMesWritable = false;
        await Wait("line/mes/cmd", j => Str(j, "cmd") == "STATE?");
        await Checkpoint("remove-mes-offline");
        Directory.CreateDirectory(listBlock);
        await Operate("remove-list-failed", "DISC_REMOVED", "ERR", new { cycleId, disc = "7" },
            "미완료 원판 목록을 R1 로컬 파일에 저장하지 못했습니다. 저장 공간·쓰기 권한을 확인한 뒤 같은 원판으로 다시 확인하세요.");
        Assert(Listed() && SpoolCount(removedId) == 0, "A failed list save keeps the wafer listed and records no removal");
        await Send("line/r4/event", new { type = "STATION_ARRIVED", arrivalId = "station-reoccupied", discNo = 7 });
        Directory.Delete(listBlock);
        await Operate("remove-reoccupied", "DISC_REMOVED", "ERR", new { cycleId, disc = "7" },
            "CAM3에서 픽업 받침이 비었는지 다시 확인하세요.");
        Assert(Listed() && SpoolCount(removedId) == 0 && Published(removedId) == 0,
            "A retry re-checks the latest observation; a reoccupied station keeps the disk list and records nothing");
        await Send("line/r4/event", new { type = "STATION_EMPTY" });
        Directory.CreateDirectory(spoolBlock);
        await Operate("remove-spool-failed", "DISC_REMOVED", "ERR", new { cycleId, disc = "7" },
            "원판 제거 기록을 R1 로컬 파일에 저장하지 못했습니다. 저장 공간·쓰기 권한을 확인한 뒤 같은 원판으로 다시 확인하세요.");
        if (restartAfterWriteFailure)
        {
            // 스풀 파일 쓰기를 계속 막아 둔 상태로 WithFreshLine이 R1 프로세스를 강제 종료한다.
            savedRemoval = ReadClearance(dir).GetProperty("pendingOperatorRemoval");
            Assert(!Listed() && SpoolCount(removedId) == 0 && Published(removedId) == 0 &&
                Str(savedRemoval, "eventId") == removedId && Str(savedRemoval, "lotNo") == lot &&
                Str(savedRemoval, "cycleId") == cycleId && Str(savedRemoval, "ts") is not null,
                "Before the kill the clearance file must carry the original removal beside the updated unfinished list");
            return;
        }
        Directory.Delete(spoolBlock);
        await WaitRobotPoll("remove-spool-restored");
        await Operate("remove-right-cycle", "DISC_REMOVED", args: new { cycleId, disc = "7" });
        Assert(!Listed() && SpoolCount(removedId) == 1 && SpoolCount($"{cycleId}-DISC_COMPLETED") == 1 && Published(removedId) == 0,
            "While MES is offline the confirmed removal is spooled exactly once and not yet published");
        storageMesWritable = true;
        var published = await Wait("line/mes/event", j => Str(j, "eventId") == removedId);
        await Send("mes/line/event/result", new { type = "EVENT_SAVED", eventId = removedId });
        await Task.Delay(TimeSpan.FromSeconds(7), token);
        await Checkpoint("remove-mes-replayed");
        Assert(Published(removedId) == 1 && SpoolCount(removedId) == 0 && Str(published, "cycleId") == cycleId,
            "After reconnecting, MES receives exactly one DISC_REMOVED for the cycle");
        Assert(seen.Any(row => row.Topic == "line/event" && Str(row.Body, "type") == "DISC_REMOVED" &&
            Str(row.Body, "cycleId") == cycleId), "Removal must publish the exact processing ID");
        if (!seen.Any(row => row.Topic == "line/event" && Str(row.Body, "type") == "ALARM_CLEARED" &&
                Str(row.Body, "alarmId") == alarmId))
            await Wait("line/event", j => Str(j, "type") == "ALARM_CLEARED");
        await Checkpoint("remove-finished");
        Assert(R2CommandCount(dir, "MAIN_RUN") == 1, "Paperwork and verified recovery must not restart the conveyor");
    });

    if (!restartAfterWriteFailure)
        return;

    string replayId = Str(savedRemoval, "eventId")!;
    await Wait("line/link", j => LinkIsConnected(j, "R1", false));
    Directory.Delete(spoolBlock);
    Directory.CreateDirectory(listBlock);
    storageMesWritable = true;
    await SendLot("LOT-AFTER-REMOVAL-RESTART");
    await WithFreshLine(trial, async dir =>
    {
        await WaitRobotPoll("remove-restart-journal-blocked");
        Assert(SpoolCount(replayId) == 1 && Published(replayId) == 0 &&
            ReadClearance(dir).GetProperty("pendingOperatorRemoval").GetRawText() == savedRemoval.GetRawText(),
            "If only the spool copy was written, the original removal must wait before publishing");
    }, start: false, expectStartupAlarm: true);

    await Wait("line/link", j => LinkIsConnected(j, "R1", false));
    Directory.Delete(listBlock);
    await WithFreshLine(trial, async dir =>
    {
        bool IsRemoval(JsonElement body) => Str(body, "eventId") == replayId;
        var replay = seen.FirstOrDefault(row => row.Topic == "line/mes/event" && IsRemoval(row.Body)).Body;
        if (replay.ValueKind == JsonValueKind.Undefined)
            replay = await Wait("line/mes/event", IsRemoval);
        Assert(replay.GetRawText() == savedRemoval.GetRawText() && SpoolCount(replayId) == 1 &&
            !ReadClearance(dir).TryGetProperty("pendingOperatorRemoval", out _) &&
            ReadClearance(dir).GetProperty("unfinishedCycles").GetArrayLength() == 0,
            "Recovery must reuse the original payload and remove the journal copy before publishing");
        await Send("mes/line/event/result", new { type = "EVENT_SAVED", eventId = replayId });
        await Task.Delay(TimeSpan.FromSeconds(7), token);
        await Checkpoint("remove-restart-acked");
        Assert(Published(replayId) == 1 && SpoolCount(replayId) == 0 && R2CommandCount(dir, "MAIN_RUN") == 1,
            "The same removal must be delivered once without starting the belt");
    }, start: false);
    Console.WriteLine("PASS R1-43: operator removal survives forced shutdown and publishes the original MES record once");
}

async Task Operate(string id, string cmd, string expected = "DONE", object? args = null, string? reason = null)
{
    await Send("line/cmd", new { cmdId = id, cmd, args, ts = DateTimeOffset.UtcNow, user = "test" });
    var reply = await WaitAck(id, expected);
    if (reason is not null)
        Assert(Str(reply, "reason") == reason, $"Expected only '{reason}' for {id}, received {reply}");
}

async Task VerifyFeedFaultRecovery()
{
    await SendLot("LOT-FEED-FAULT");
    await WithFreshLine("feed-fault-recovery", async dir =>
    {
        var alarms = await Wait("line/alarm", j => j.GetArrayLength() == 1 && Str(j[0], "code") == "R2_FEED_FAULT");
        string? alarmId = Str(alarms[0], "alarmId");
        string? cycleId = Str(alarms[0], "cycleId");
        Assert(cycleId is not null, "Supply failure must identify the unfinished cycle");
        await Operate("feed-fault-ack", "ALARM_ACK", args: new { alarmId });
        await Wait("line/alarm", j => j.GetArrayLength() == 1 && Str(j[0], "alarmId") == alarmId &&
            j[0].GetProperty("acknowledged").GetBoolean() &&
            j[0].TryGetProperty("clearBlockReasons", out var blockers) &&
            blockers.EnumerateArray().Any(b => Str(b, "code") == "R2_FEED_FAULT") &&
            blockers.EnumerateArray().Any(b => Str(b, "code") == "UNFINISHED_WAFER") &&
            blockers.EnumerateArray().All(b => Str(b, "code") != "ALARM_ACK_REQUIRED"));
        await Operate("feed-fault-wrong-wafer", "DISC_REMOVED", "ERR", new { cycleId = "other-cycle" });
        Assert(R2CommandCount(dir, "CLEAR_FEED_FAULT") == 0,
            "Acknowledgment and removal of another cycle must not clear the UNO feed latch");
        await Operate("feed-fault-clear-rejected", "DISC_REMOVED", "ERR", new { cycleId });
        Assert(R2CommandCount(dir, "CLEAR_FEED_FAULT") == 1 &&
            LogOccurrenceCount(dir, "\"type\":\"DISC_REMOVED\"") == 0,
            "Failure to clear the latch must keep the cycle recoverable");
        await Operate("feed-fault-clear-retry", "DISC_REMOVED", args: new { cycleId });
        await Wait("line/event", j => Str(j, "type") == "ALARM_CLEARED");
        Assert(seen.Last(x => x.Topic == "line/alarm").Body.GetArrayLength() == 0,
            "Cleared alarm must be removed from the retained list");
        await Operate("feed-fault-clear-retry", "DISC_REMOVED", args: new { cycleId });
        Assert(R2CommandCount(dir, "CLEAR_FEED_FAULT") == 2 && R2CommandCount(dir, "MAIN_RUN") == 1 &&
            LogOccurrenceCount(dir, "\"kind\":\"r2-feed-fault-clear-unconfirmed\"") == 1 &&
            LogOccurrenceCount(dir, "\"type\":\"DISC_REMOVED\"") == 1,
            "Fresh STATE must reconcile a lost DONE without repeating recovery or starting the belt");
    }, feedFaultFixture: true);
}

async Task VerifyInterruptedFeedRecovery()
{
    await SendLot("LOT-INTERRUPTED-FEED");
    await WithFreshLine("interrupted-feed-recovery", async dir =>
    {
        expectRobotAlarm = true;
        await Fed(1, dir);
        robotHealthy = false;
        var alarms = await Wait("line/alarm", j => j.GetArrayLength() == 1 && Str(j[0], "code") == "R4_UNHEALTHY");
        string? alarmId = Str(alarms[0], "alarmId");
        string? cycleId = Str(alarms[0], "cycleId");
        Assert(cycleId is not null, "R4 alarm must keep the interrupted feed cycle");
        await Operate("interrupted-ack", "ALARM_ACK", args: new { alarmId });
        await Wait("line/alarm", j => j.GetArrayLength() == 1 && Str(j[0], "alarmId") == alarmId &&
            j[0].TryGetProperty("clearBlockReasons", out var blockers) &&
            blockers.EnumerateArray().Any(b => Str(b, "code") == "R2_FEED_FAULT") &&
            blockers.EnumerateArray().Any(b => Str(b, "code") == "R2_PUSHER_RETRACT_REQUIRED"));
        Assert(LogOccurrenceCount(dir, "\"kind\":\"r2-stop-confirmed-by-state\"") == 1,
            "Missing STOP completion must be reconciled by a fresh R2 STATE");
        await Operate("interrupted-r4-still-faulted", "DISC_REMOVED", "ERR", new { cycleId, allowPusherRetract = "true" });
        robotHealthy = true;
        await WaitRobotPoll("interrupted-r4-recovered");
        await Operate("interrupted-no-consent", "DISC_REMOVED", "ERR", new { cycleId });
        Assert(R2CommandCount(dir, "RECOVER_PUSHER") == 0, "R4 recovery and old WPF requests must not retract the pusher");
        await Operate("interrupted-no-alarm-id", "DISC_REMOVED", "ERR", new { cycleId, allowPusherRetract = "true" });
        Assert(R2CommandCount(dir, "RECOVER_PUSHER") == 0, "A retract approval without the current alarm ID must not move the pusher");
        var approval = new { cycleId, allowPusherRetract = "true", alarmId };
        var recoveryRequest = new { cmdId = "interrupted-recover", cmd = "DISC_REMOVED",
            ts = DateTimeOffset.UtcNow, user = "test", args = approval };
        await Send("line/cmd", recoveryRequest);
        await WaitAck("interrupted-recover", "ACK");
        await Wait("line/alarm", j => j.GetArrayLength() == 1 &&
            j[0].GetProperty("clearBlockReasons").EnumerateArray().Any(b => Str(b, "code") == "R2_PUSHER_RECOVERY_PENDING"));
        await Send("line/cmd", recoveryRequest);
        await WaitAck("interrupted-recover", "ACK");
        await Operate("interrupted-other-id", "DISC_REMOVED", "ERR", approval);
        await WaitAck("interrupted-recover", "DONE");
        await Wait("line/event", j => Str(j, "type") == "ALARM_CLEARED");
        await Operate("interrupted-recover", "DISC_REMOVED", args: approval);
        Assert(R2CommandCount(dir, "RECOVER_PUSHER") == 1 && R2CommandCount(dir, "CLEAR_FEED_FAULT") == 1 &&
            R2CommandCount(dir, "FEED") == 1 && R2CommandCount(dir, "MAIN_RUN") == 1 &&
            LogOccurrenceCount(dir, "\"type\":\"DISC_REMOVED\"") == 1,
            "Do not repeat the pusher motion, mark removal twice or resume production automatically");
    }, interruptedFeedFixture: "return-unknown");
    await WithFreshLine("interrupted-feed-still-running", async dir =>
    {
        expectRobotAlarm = true;
        await Fed(1, dir);
        robotHealthy = false;
        var alarms = await Wait("line/alarm", j => j.GetArrayLength() == 1 && Str(j[0], "code") == "R4_UNHEALTHY");
        string? alarmId = Str(alarms[0], "alarmId");
        string? cycleId = Str(alarms[0], "cycleId");
        await Operate("interrupted-still-running-ack", "ALARM_ACK", args: new { alarmId });
        robotHealthy = true;
        await WaitRobotPoll("interrupted-still-running-r4-ready");
        await Operate("interrupted-still-running", "DISC_REMOVED", "ERR", new { cycleId, allowPusherRetract = "true" });
        Assert(R2CommandCount(dir, "RECOVER_PUSHER") == 0 &&
            LogOccurrenceCount(dir, "\"kind\":\"r2-stop-confirmed-by-state\"") == 0,
            "A STATE with main pulse output still on must preserve the stop hold and reject pusher motion");
    }, interruptedFeedFixture: "stop-still-on");
    Console.WriteLine("PASS integrated MQTT: R4 fault during feed, explicit one-shot retract, lost STOP and retract replies, output still on");
}

// R1-36: [일시정지] 처리 중 알람으로 끝나면 일시정지 대기 표시도 지워져, 알람 해제 뒤 [운전]이 바로 받아들여진다.
async Task VerifyPauseThenAlarmRun()
{
    await SendLot("LOT-PAUSE-ALARM");
    await WithFreshLine("pause-then-alarm", async dir =>
    {
        expectRobotAlarm = true;
        await Fed(1, dir);
        await Command("pause-before-alarm", "PAUSE");
        robotHealthy = false;
        await WaitAck("pause-before-alarm", "ERR");
        var alarms = await Wait("line/alarm", j => j.GetArrayLength() == 1 && Str(j[0], "code") == "R4_UNHEALTHY");
        string? alarmId = Str(alarms[0], "alarmId");
        string? cycleId = Str(alarms[0], "cycleId");
        await Operate("pause-alarm-ack", "ALARM_ACK", args: new { alarmId });
        robotHealthy = true;
        await WaitRobotPoll("pause-alarm-r4-ready");
        await Operate("pause-alarm-wrong-alarm", "DISC_REMOVED", "ERR",
            new { cycleId, allowPusherRetract = "true", alarmId = "old-alarm" },
            "알람이 바뀌었습니다. 새 알람에서 원판 위치를 다시 확인하세요.");
        Assert(R2CommandCount(dir, "RECOVER_PUSHER") == 0, "A request approved on another alarm must not retract the pusher");
        await Operate("pause-alarm-recover", "DISC_REMOVED", args: new { cycleId, allowPusherRetract = "true", alarmId });
        await Wait("line/event", j => Str(j, "type") == "ALARM_CLEARED");
        await WaitRobotPoll("pause-alarm-before-run");
        await Operate("pause-alarm-run", "RUN");
        Assert(R2CommandCount(dir, "MAIN_RUN") == 2, "RUN after the alarm must start the belt again");
    }, interruptedFeedFixture: "return-unknown");
    Console.WriteLine("PASS integrated MQTT: PAUSE ended by alarm clears the pause hold (R1-36), alarm ID check on removal");
}

// R1-17: R1 재시작 뒤 UNO가 공급 고장·밀대 복귀 미확인이면 [복구 확인]이 승인된 후퇴와 고장 해제를 거쳐 끝난다.
async Task VerifyRestartFeedFaultRecovery()
{
    const string trial = "restart-feed-fault";
    await SendLot("LOT-RESTART-FEED");
    await WithFreshLine(trial, async dir => await Fed(1, dir));
    await WithFreshLine(trial, async dir =>
    {
        await WaitRobotPoll("restart-feed-polled");
        await Send("line/r4/event", new { type = "STATION_EMPTY" });
        await Send("line/r5/event", new { type = "AUX_EMPTY", arrivalId = LastAuxArrival() });
        var recovery = (await ReadRetained("line/state"))["line/state"].GetProperty("restartRecovery");
        string recoveryId = Str(recovery, "id")!;
        int retracts = R2CommandCount(dir, "RECOVER_PUSHER"), clears = R2CommandCount(dir, "CLEAR_FEED_FAULT");
        await Operate("restart-feed-no-consent", "CONFIRM_RESTART_RECOVERY", "ERR", new { recoveryId },
            "밀대 복귀가 미확인입니다. 원판 제거와 손이 밀대 구역 밖인지 확인한 뒤 후퇴를 승인하세요.");
        Assert(R2CommandCount(dir, "RECOVER_PUSHER") == retracts, "Recovery without approval must never retract the pusher");
        await Operate("restart-feed-approved", "CONFIRM_RESTART_RECOVERY",
            args: new { recoveryId, allowPusherRetract = "true" });
        await Wait("line/state", j => !j.TryGetProperty("restartRecovery", out _));
        Assert(R2CommandCount(dir, "RECOVER_PUSHER") == retracts + 1 && R2CommandCount(dir, "CLEAR_FEED_FAULT") == clears + 1 &&
            LogOccurrenceCount(dir, "\"kind\":\"restart-recovery-confirmed\"") == 1,
            "One approved retraction, one fault clear, then the original restart recovery completes");
    }, start: false, interruptedFeedFixture: "boot-return-unknown");
    Console.WriteLine("PASS integrated MQTT: restart recovery clears the R2 feed fault after an approved retraction (R1-17)");
}

// R1-39·R1-41·U13: UNO만 리셋(fault 없음·복귀 UNKNOWN)되고 고정부에 원판이 낀 채 R1을 재시작한 경우.
async Task VerifyRestartClampRecovery()
{
    const string trial = "restart-clamp";
    await SendLot("LOT-RESTART-CLAMP");
    await WithFreshLine(trial, async dir => await Fed(1, dir));
    await WithFreshLine(trial, async dir =>
    {
        r5AuxReported = true;
        r5AuxOccupied = true;
        r5AuxArrival = "cam2-held";   // 재시작 뒤 새 CAM2 관측(R5 STATE)
        await WaitRobotPoll("restart-clamp-polled");
        await Wait("line/r5/cmd", j => Str(j, "cmd") == "STATE?");
        await Checkpoint("restart-clamp-r5-seen");
        await Send("line/r4/event", new { type = "STATION_EMPTY" });
        string recoveryId = Str((await ReadRetained("line/state"))["line/state"].GetProperty("restartRecovery"), "id")!;
        await Operate("restart-clamp-no-consent", "CONFIRM_RESTART_RECOVERY", "ERR", new { recoveryId },
            "밀대 복귀가 미확인입니다. 원판 제거와 손이 밀대 구역 밖인지 확인한 뒤 후퇴를 승인하세요.");
        await Operate("restart-clamp-retract", "CONFIRM_RESTART_RECOVERY", "ERR", new { recoveryId, allowPusherRetract = "true" },
            "CAM2 마킹 구역에 원판이 있고 NG 고정부가 닫혀 있거나 위치 미확인입니다. 고정부 먼저 열기를 승인하세요.");
        await Operate("restart-clamp-open", "CONFIRM_RESTART_RECOVERY", args: new { recoveryId, openClamp = "true" });
        Assert(R2CommandCount(dir, "RECOVER_PUSHER") == 1 && R2CommandCount(dir, "AUX_CLAMP_OPEN") == 1 &&
            ReadClearance(dir).GetProperty("unfinishedCycles").GetArrayLength() == 1,
            "One approved retraction and clamp opening; the unfinished record stays until the line is confirmed");
        await Send("line/r5/event", new { type = "AUX_EMPTY", arrivalId = "other-arrival" });
        await Operate("restart-clamp-still-seen", "CONFIRM_RESTART_RECOVERY", "ERR", new { recoveryId },
            "CAM2 마킹 구역에서 원판이 감지됩니다. 제거한 뒤 다시 확인하세요.");
        r5AuxOccupied = null;          // R5가 "모름"을 보내면 비움 근거가 아니다
        r5AuxArrival = null;
        await Wait("line/r5/cmd", j => Str(j, "cmd") == "STATE?");
        await Checkpoint("restart-clamp-r5-unknown");
        await Operate("restart-clamp-unknown", "CONFIRM_RESTART_RECOVERY", "ERR", new { recoveryId },
            "CAM2 점유를 확인할 수 없습니다. R5 영상 상태를 확인한 뒤 다시 확인하세요.");
        r5AuxOccupied = false;
        r5AuxArrival = null;
        await Wait("line/r5/cmd", j => Str(j, "cmd") == "STATE?");
        await Checkpoint("restart-clamp-r5-empty");
        await Operate("restart-clamp-done", "CONFIRM_RESTART_RECOVERY", args: new { recoveryId });
        await Wait("line/state", j => !j.TryGetProperty("restartRecovery", out _));
        Assert(R2CommandCount(dir, "RECOVER_PUSHER") == 1 && R2CommandCount(dir, "AUX_CLAMP_OPEN") == 1 &&
            ReadClearance(dir).GetProperty("unfinishedCycles").GetArrayLength() == 0,
            "Recovery completes with the same recoveryId after the wafer leaves CAM2, without repeating motion");
    }, start: false, interruptedFeedFixture: "boot-reset-unknown", clampFixture: "recover");
    Console.WriteLine("PASS integrated MQTT: UNO reset (UNKNOWN, no fault) and clamp-held wafer restart recovery (U13, R1-39, R1-41)");
}

// R1-39·U13: 닫힌 고정부로 재시작 → 펜 미대기면 열기 0회 → 같은 R1에서 R2 USB 단절로 실제 ALARM → 복귀 뒤 같은 recoveryId로 완료.
async Task VerifyRestartClampAlarmAfterUsbDrop()
{
    const string trial = "restart-clamp-usb";
    string usbDrop = Path.Combine(logDir, trial + "-usb-drop");
    await SendLot("LOT-RESTART-USB");
    await WithFreshLine(trial, async dir => await Fed(1, dir));
    info.Environment["R1_TEST_R2_USB_DROP_FILE"] = usbDrop;
    try
    {
        await WithFreshLine(trial, async dir =>
        {
            r5AuxReported = true;
            r5AuxOccupied = true;
            r5AuxArrival = "cam2-closed-clamp";
            await WaitRobotPoll("usb-clamp-polled");
            await Wait("line/r5/cmd", j => Str(j, "cmd") == "STATE?");
            await Checkpoint("usb-clamp-r5-seen");
            await Send("line/r4/event", new { type = "STATION_EMPTY" });
            string recoveryId = Str((await ReadRetained("line/state"))["line/state"].GetProperty("restartRecovery"), "id")!;
            await Operate("usb-clamp-closed", "CONFIRM_RESTART_RECOVERY", "ERR", new { recoveryId },
                "CAM2 마킹 구역에 원판이 있고 NG 고정부가 닫혀 있거나 위치 미확인입니다. 고정부 먼저 열기를 승인하세요.");
            penParked = false;
            await Wait("line/r5/cmd", j => Str(j, "cmd") == "STATE?");
            await Checkpoint("usb-clamp-pen-up");
            await Operate("usb-clamp-pen-not-parked", "CONFIRM_RESTART_RECOVERY", "ERR", new { recoveryId, openClamp = "true" });
            Assert(R2CommandCount(dir, "AUX_CLAMP_OPEN") == 0, "An unparked pen must not open the clamp");
            penParked = true;

            File.WriteAllText(usbDrop, "drop");
            await Wait("line/state", j => Str(j, "run") == "ALARM");
            File.Delete(usbDrop);
            await WaitRobotPoll("usb-clamp-after-reconnect");
            await Wait("line/r5/cmd", j => Str(j, "cmd") == "STATE?");
            await Checkpoint("usb-clamp-r5-after-reconnect");
            await Operate("usb-clamp-open-in-alarm", "CONFIRM_RESTART_RECOVERY", args: new { recoveryId, openClamp = "true" });
            r5AuxOccupied = false;
            r5AuxArrival = null;
            await Wait("line/r5/cmd", j => Str(j, "cmd") == "STATE?");
            await Checkpoint("usb-clamp-r5-empty");
            await Operate("usb-clamp-done-in-alarm", "CONFIRM_RESTART_RECOVERY", args: new { recoveryId });
            await Wait("line/state", j => !j.TryGetProperty("restartRecovery", out _));
            Assert(R2CommandCount(dir, "AUX_CLAMP_OPEN") == 1 && ReadClearance(dir).GetProperty("unfinishedCycles").GetArrayLength() == 0,
                "After the USB returns, the same recoveryId opens once and completes even in ALARM");
            await Checkpoint("usb-clamp-finished");
        }, start: false, clampFixture: "closed");
    }
    finally
    {
        info.Environment.Remove("R1_TEST_R2_USB_DROP_FILE");
        if (File.Exists(usbDrop)) File.Delete(usbDrop);
    }
    Console.WriteLine("PASS integrated MQTT: closed clamp restart, pen guard, R2 USB drop ALARM and same recoveryId completion (R1-39, U13)");
}

// 보완 5: PICK_NG 원 DONE 뒤 RELEASED·CLEAR_AUX가 유실되면 RESULT?와 최신 R2 시작 IR로 인계를 복원한다.
// R1-42: 로봇 복구 객체가 없어도 시작 IR이 원판을 보면 NG 제거를 거부한다.
async Task VerifyNgHandoffRestored()
{
    await SendLot("LOT-NG-HANDOFF");
    await WithFreshLine("ng-handoff-restored", async dir =>
    {
        expectRobotAlarm = true;
        await Fed(1, dir);
        await Inspect(1, true);
        string? pickId = Str(await Wait("line/r4/cmd", j => Str(j, "cmd") == "PICK_NG"), "cmdId");
        await Send("line/r4/reply", new { cmdId = pickId, status = "DONE" });   // RELEASED·CLEAR_AUX 유실
        robotHealthy = false;
        var alarm = (await Wait("line/alarm", j => j.GetArrayLength() == 1))[0];
        await Operate("ng-handoff-ack", "ALARM_ACK", args: new { alarmId = Str(alarm, "alarmId") });
        robotHealthy = true;
        await WaitRobotPoll("ng-handoff-robot-back");
        await Operate("ng-handoff-ir-occupied", "DISC_REMOVED", "ERR", new { cycleId = Str(alarm, "cycleId") },
            "보조 벨트 투입부의 시작 IR에서 원판이 감지됩니다. 제거한 뒤 다시 확인하세요.");
        var query = await Wait("line/r4/cmd", j => Str(j, "cmd") == "RESULT?" && Str(j, "targetCmdId") == pickId);
        // 첫 응답에 released·clearAux가 빠지면 인계를 확정하지 않고 다시 묻는다.
        await Send("line/r4/reply", new { type = "RESULT", cmdId = Str(query, "cmdId"), targetCmdId = pickId, targetStatus = "DONE" });
        await Checkpoint("ng-handoff-partial");
        Assert(LogOccurrenceCount(dir, "\"kind\":\"r4-handoff-restored\"") == 0, "A RESULT without released/clearAux must not restore the handoff");
        var requery = await Wait("line/r4/cmd", j => Str(j, "cmd") == "RESULT?" && Str(j, "targetCmdId") == pickId &&
            Str(j, "cmdId") != Str(query, "cmdId"));
        await Send("line/r4/reply", new { type = "RESULT", cmdId = Str(requery, "cmdId"), targetCmdId = pickId, targetStatus = "DONE",
            released = true, clearAux = true });
        await Checkpoint("ng-handoff-result");
        Assert(LogOccurrenceCount(dir, "\"kind\":\"r4-handoff-restored\"") == 1,
            "RESULT? released/clearAux with a fresh occupied start IR and stopped aux belt restores the handoff");
        await Checkpoint("ng-handoff-finished");
    }, auxLoadScenario: "occupied-after-main-stop");
    Console.WriteLine("PASS integrated MQTT: NG handoff restored by RESULT? after DONE, start IR blocks removal without robot recovery (R1-42)");
}

// 3차 [2]: PICK_NG 원 DONE만 오고 인계가 유실된 채 알람 → 작업자가 시작부 원판을 먼저 치움 → [원판 뺌]으로 확정·알람 해제.
async Task VerifyNgClearedBeforeRemoval()
{
    await SendLot("LOT-NG-CLEARED");
    await WithFreshLine("ng-cleared-before-removal", async dir =>
    {
        expectRobotAlarm = true;
        await Fed(1, dir);
        await Inspect(1, true);
        string? pickId = Str(await Wait("line/r4/cmd", j => Str(j, "cmd") == "PICK_NG"), "cmdId");
        await Send("line/r4/reply", new { cmdId = pickId, status = "DONE" });   // RELEASED·CLEAR_AUX 유실
        robotHealthy = false;
        var alarm = (await Wait("line/alarm", j => j.GetArrayLength() == 1))[0];
        string? alarmId = Str(alarm, "alarmId");
        await Operate("ng-cleared-ack", "ALARM_ACK", args: new { alarmId });
        robotHealthy = true;
        await WaitRobotPoll("ng-cleared-robot-back");
        await Send("line/r4/event", new { type = "STATION_EMPTY" });
        await WaitRobotPoll("ng-cleared-station-empty");
        await Operate("ng-cleared-remove", "DISC_REMOVED", args: new { cycleId = Str(alarm, "cycleId"), alarmId });
        if (!seen.Any(row => row.Topic == "line/event" && Str(row.Body, "type") == "ALARM_CLEARED" && Str(row.Body, "alarmId") == alarmId))
            await Wait("line/event", j => Str(j, "type") == "ALARM_CLEARED" && Str(j, "alarmId") == alarmId);
        await Checkpoint("ng-cleared-finished");
    });
    Console.WriteLine("PASS integrated MQTT: NG handoff lost, operator cleared the start first, removal confirmed and alarm cleared");
}

// 4차 ②: PICK_NG 원 DONE 뒤 인계가 끝까지 오지 않고 R4는 정상 → 45 s 시간 초과 알람 → 작업자가 원판을 치우고 [원판 뺌]
// → 알람이 풀리고 [운전]을 받아야 한다(진단 필요로 남지 않음).
async Task VerifyNgHandoffTimeoutRemoval()
{
    await SendLot("LOT-NG-TIMEOUT");
    await WithFreshLine("ng-handoff-timeout", async dir =>
    {
        expectRobotAlarm = true;
        await Fed(1, dir);
        await Inspect(1, true);
        string? pickId = Str(await Wait("line/r4/cmd", j => Str(j, "cmd") == "PICK_NG"), "cmdId");
        await Send("line/r4/reply", new { cmdId = pickId, status = "DONE" });   // RELEASED·CLEAR_AUX는 끝까지 오지 않음
        var alarm = (await Wait("line/alarm", j => j.GetArrayLength() == 1))[0];
        Assert(Str(alarm, "code") == "AUX_RECOVERY_REQUIRED",
            $"A timed-out NG handoff after DONE must be an aux recovery alarm, received {alarm}");
        string? alarmId = Str(alarm, "alarmId");
        await Operate("ng-timeout-ack", "ALARM_ACK", args: new { alarmId });
        await Send("line/r4/event", new { type = "STATION_EMPTY" });
        await WaitRobotPoll("ng-timeout-parked");
        await Operate("ng-timeout-remove", "DISC_REMOVED", args: new { cycleId = Str(alarm, "cycleId"), alarmId });
        if (!seen.Any(row => row.Topic == "line/event" && Str(row.Body, "type") == "ALARM_CLEARED" && Str(row.Body, "alarmId") == alarmId))
            await Wait("line/event", j => Str(j, "type") == "ALARM_CLEARED" && Str(j, "alarmId") == alarmId);
        await WaitRobotPoll("ng-timeout-before-run");
        await Operate("ng-timeout-run", "RUN");
        await Checkpoint("ng-timeout-finished");
    });
    Console.WriteLine("PASS integrated MQTT: NG handoff timeout after DONE is aux recovery; removal clears the alarm and RUN is accepted");
}

// R1-42·#139: 로봇이 멈췄지만 이송 결과가 미확정이면 [원판 뺌]을 받는다. 원 DONE 뒤 칸 검증이 없으면 RESULT?로 다시 묻는다.
async Task VerifyRobotStoppedRemovalAndLateVerification()
{
    await SendLot("LOT-ROBOT-STOPPED");
    await WithFreshLine("robot-stopped-removal", async dir =>
    {
        expectRobotAlarm = true;
        await Fed(1, dir);
        await Inspect(1, false);
        var pick = await Wait("line/r4/cmd", j => Str(j, "cmd") == "PICK_OK");
        robotHealthy = false;
        var alarm = (await Wait("line/alarm", j => j.GetArrayLength() == 1 && Str(j[0], "code") == "R4_UNHEALTHY"))[0];
        string? alarmId = Str(alarm, "alarmId");
        string? cycleId = Str(alarm, "cycleId");
        await Operate("robot-stopped-ack", "ALARM_ACK", args: new { alarmId });
        robotHealthy = true;
        await WaitRobotPoll("robot-stopped-parked");
        const string stoppedText = "정지 확인 · 이송 결과 미확정";
        if (Str(seen.Last(row => row.Topic == "line/equip/robot").Body, "sub") != stoppedText)
            await Wait("line/equip/robot", j => Str(j, "sub") == stoppedText);
        await Send("line/r4/event", new { type = "STATION_EMPTY" });
        await Send("line/r4/event", new { type = "SLOT_STATE", slot = Str(pick, "slot"), state = "EMPTY", palletPresent = true });
        await WaitRobotPoll("robot-stopped-slot-fresh");
        await Operate("robot-stopped-remove", "DISC_REMOVED", args: new { cycleId, alarmId });
        Assert(seen.Count(row => row.Topic == "line/mes/event" && Str(row.Body, "event") == "DISC_COMPLETED" &&
            Str(row.Body, "cycleId") == cycleId) == 1, "A stopped robot with an unknown result allows one manual removal");
        await Wait("line/event", j => Str(j, "type") == "ALARM_CLEARED" && Str(j, "alarmId") == alarmId);
    });
    await SendLot("LOT-LATE-VERIFY");
    await WithFreshLine("late-slot-verification", async dir =>
    {
        expectRobotAlarm = true;
        await Fed(1, dir);
        await Inspect(1, false);
        string? pickId = Str(await Wait("line/r4/cmd", j => Str(j, "cmd") == "PICK_OK"), "cmdId");
        await Send("line/r4/reply", new { cmdId = pickId, status = "DONE" });   // SLOT_VERIFIED는 유실
        var query = await Wait("line/r4/cmd", j => Str(j, "cmd") == "RESULT?" && Str(j, "targetCmdId") == pickId);
        await Send("line/r4/event", new { type = "SLOT_STATE", slot = "A1", state = "OCCUPIED", palletPresent = true });
        await Send("line/r4/reply", new { type = "RESULT", cmdId = Str(query, "cmdId"), targetCmdId = pickId, targetStatus = "DONE",
            slotVerification = new { slot = "A1", state = "OCCUPIED", angleResult = "OK" } });
        await Wait("line/mes/event", j => Str(j, "lotNo") == "LOT-LATE-VERIFY" && Str(j, "event") == "SLOT_VERIFIED");
    });
    Console.WriteLine("PASS integrated MQTT: stopped robot manual removal (R1-42) and RESULT? after DONE without slot verification (#139)");
}

async Task VerifyLineClearanceRestart()
{
    const string trial = "line-clearance-restart";
    const string feedLot = "LOT-CLEARANCE";
    const string activeLotAfterRestart = "LOT-CLEARANCE-CURRENT";
    const string legacyCycle = "legacy-cycle-without-lot";
    const string station = "line/r4/event";
    const string marking = "line/r5/event";
    string? removalEventId = null;
    string? pendingRemoval = null;
    await SendLot(feedLot);
    await WithFreshLine(trial, async dir =>
    {
        await Fed(1, dir);
        Assert(!ReadClearance(dir).GetProperty("confirmedEmpty").GetBoolean(), "FEED must invalidate stored clearance");
        await Command("clearance-drain", "DRAIN");
        await WaitAck("clearance-drain", "DONE");
        await Inspect(1, false);
        var pickup = await Wait("line/r4/cmd", j => Str(j, "cmd") == "PICK_OK");
        string? cmdId = Str(pickup, "cmdId");
        string? slot = Str(pickup, "slot");
        await Send(station, new { type = "SLOT_VERIFIED", cmdId, slot, state = "OCCUPIED", angleResult = "OK" });
        await Send("line/r4/reply", new { cmdId, status = "DONE" });
        await Wait("line/event", j => Str(j, "type") == "DRAIN_DONE");
        await WaitRobotPoll("clearance-stopped");
        await Send(marking, new { type = "AUX_EMPTY", arrivalId = LastAuxArrival() });
        await Checkpoint("clearance-station-missing");
        Assert(!ReadClearance(dir).GetProperty("confirmedEmpty").GetBoolean(), "A missing CAM3 observation must prevent clearance");
        await Send(station, new { type = "STATION_EMPTY" });
        await Checkpoint("clearance-station-seen");
        var confirmed = ReadClearance(dir);
        Assert(confirmed.GetProperty("confirmedEmpty").GetBoolean() &&
            confirmed.GetProperty("unfinishedCycles").GetArrayLength() == 0, "Confirmed drain should persist empty with no cycles");
    });

    await WithFreshLine(trial, async dir =>
    {
        await WaitRobotPoll("clearance-restored");
        var restarted = (await ReadRetained("line/state"))["line/state"];
        Assert(Str(restarted, "run") == "IDLE" && !restarted.GetProperty("drainCompleted").GetBoolean(),
            "Restarting R1 must replace the retained completion with regular IDLE");
        Assert(LogOccurrenceCount(dir, "\"kind\":\"line-clearance\",\"entry\":{\"confirmed\":true") == 1,
            "Restart must not trust saved clearance without current CAM3 and auxiliary evidence");
        await Send(station, new { type = "STATION_EMPTY" });
        await Send(marking, new { type = "AUX_EMPTY", arrivalId = LastAuxArrival() });
        await Checkpoint("clearance-reconfirmed");
        Assert(LogOccurrenceCount(dir, "\"kind\":\"line-clearance\",\"entry\":{\"confirmed\":true") == 2,
            "Current observations should restore clearance after restart");

        string cam1Reason = JsonSerializer.Serialize("CAM1 검사 구역 비움을 확인하세요.");
        int staleCount = LogOccurrenceCount(dir, cam1Reason);
        cam1Responds = false;
        await Wait("line/link", j => LinkIsConnected(j, "R3", false));
        Assert(LogOccurrenceCount(dir, cam1Reason) > staleCount,
            "Expired CAM1 evidence must withdraw clearance");
        cam1Responds = true;
        await Wait("line/link", j => LinkIsConnected(j, "R3", true));
        await WaitRobotPoll("clearance-before-next-run");
        Assert(R2CommandCount(dir, "MAIN_RUN") == 1, "Restart must never start the belt on its own");
        await Command("clearance-next-run", "RUN");
        await WaitAck("clearance-next-run", "DONE");
        await Fed(2, dir);
        var unconfirmed = ReadClearance(dir);
        Assert(!unconfirmed.GetProperty("confirmedEmpty").GetBoolean() &&
            unconfirmed.GetProperty("unfinishedCycles").GetArrayLength() == 1, "New FEED must persist its unfinished cycle before motion");
        string cycleId = unconfirmed.GetProperty("unfinishedCycles")[0].GetString()!;
        Assert(Str(unconfirmed.GetProperty("lotNosByCycle"), cycleId) == feedLot,
            "New FEED must persist its original lot before motion");
        await Inspect(1, false, sendArrival: false);
        await Wait("line/mes/event", j => Str(j, "event") == "INSPECTION_RESULT");
    }, start: false);

    // 예전 복구 기록처럼 처리 건 ID만 있는 원판도 같은 파일에서 읽을 수 있어야 한다.
    string clearanceFile = Directory.GetFiles(Path.Combine(logDir, trial, "mes-pending"),
        "line-clearance.state", SearchOption.AllDirectories).Single();
    var priorClearance = JsonNode.Parse(File.ReadAllText(clearanceFile))!.AsObject();
    priorClearance["unfinishedCycles"]!.AsArray().Add(legacyCycle);
    File.WriteAllText(clearanceFile, priorClearance.ToJsonString());
    await SendLot(activeLotAfterRestart);
    await WithFreshLine(trial, async dir =>
    {
        await WaitRobotPoll("clearance-incomplete-restart");
        await Send(station, new { type = "STATION_EMPTY" });
        await Send(marking, new { type = "AUX_EMPTY", arrivalId = LastAuxArrival() });
        await Command("clearance-incomplete-run", "RUN");
        var error = await WaitAck("clearance-incomplete-run", "ERR");
        Assert(Str(error, "reason")!.Contains("원판의 위치") && R2CommandCount(dir, "MAIN_RUN") == 2 &&
            ReadClearance(dir).GetProperty("unfinishedCycles").GetArrayLength() == 2,
            "CAM1-only disc remains unresolved after restart, even if visible zones report clear");
        await SendReservation(activeLotAfterRestart, "LOT-CLEARANCE-NEXT");
        await Wait("line/state", j => Str(j, "lot") == activeLotAfterRestart && Str(j, "nextLot") == "LOT-CLEARANCE-NEXT");
        await Command("clearance-incomplete-lot", "START_LOT", "LOT-CLEARANCE-NEXT");
        var lotError = await WaitAck("clearance-incomplete-lot", "ERR");
        Assert(Str(lotError, "reason")!.Contains("기존 원판"), "An unresolved cycle must prevent START_LOT after restart");

        var recovery = (await ReadRetained("line/state"))["line/state"].GetProperty("restartRecovery");
        string recoveryId = Str(recovery, "id")!;
        Assert(recovery.GetProperty("unfinishedCount").GetInt32() == 2, "Restart clearance must show both unresolved cycles");
        await ConfirmRecovery("clearance-stale-request", "from-previous-session");
        await WaitAck("clearance-stale-request", "ERR");

        await Send(station, new { type = "STATION_ARRIVED", arrivalId = "observed-during-recovery", discNo = 1 });
        await Send(marking, new { type = "AUX_AT_MARK", arrivalId = "aux-during-recovery" });
        await ConfirmRecovery("clearance-occupied-request", recoveryId);
        var occupied = await WaitAck("clearance-occupied-request", "ERR");
        Assert(Str(occupied, "reason") == "CAM3 픽업 받침에서 원판이 감지됩니다. 제거한 뒤 다시 확인하세요." &&
            ReadClearance(dir).GetProperty("unfinishedCycles").GetArrayLength() == 2,
            "Operator recovery must reject known physical occupancy and preserve the record");

        await Send(station, new { type = "STATION_EMPTY" });
        await ConfirmRecovery("clearance-aux-still-occupied", recoveryId);
        var auxOccupied = await WaitAck("clearance-aux-still-occupied", "ERR");
        Assert(Str(auxOccupied, "reason") == "CAM2 마킹 구역에서 원판이 감지됩니다. 제거한 뒤 다시 확인하세요.",
            "After clearing the station, the next recovery response must report the remaining CAM2 occupancy");
        await Send(marking, new { type = "AUX_EMPTY", arrivalId = "other-arrival" });
        await ConfirmRecovery("clearance-aux-other-empty", recoveryId);
        Assert(Str(await WaitAck("clearance-aux-other-empty", "ERR"), "reason") ==
            "CAM2 마킹 구역에서 원판이 감지됩니다. 제거한 뒤 다시 확인하세요.",
            "R1-41: an AUX_EMPTY for another arrival must not clear the occupied CAM2 zone");
        await Send(marking, new { type = "AUX_EMPTY", arrivalId = "aux-during-recovery" });
        storageMesWritable = false;
        await Wait("line/mes/cmd", j => Str(j, "cmd") == "STATE?");
        await Checkpoint("clearance-mes-offline-before-confirm");
        await ConfirmRecovery("clearance-operator-confirmed", recoveryId);
        await WaitAck("clearance-operator-confirmed", "DONE");
        await Wait("line/state", j => Str(j, "run") == "IDLE" && !j.TryGetProperty("restartRecovery", out _));
        await ConfirmRecovery("clearance-operator-confirmed", recoveryId);
        await WaitAck("clearance-operator-confirmed", "DONE");
        var saved = ReadClearance(dir);
        var check = saved.GetProperty("lastRestartCheck");
        Assert(saved.GetProperty("confirmedEmpty").GetBoolean() && saved.GetProperty("unfinishedCycles").GetArrayLength() == 0 &&
            Str(check, "user") == "test" && check.GetProperty("confirmedAt").TryGetDateTimeOffset(out _) &&
            check.GetProperty("cycleIds").GetArrayLength() == 2 &&
            LogOccurrenceCount(dir, "\"kind\":\"restart-recovery-confirmed\"") == 1 && R2CommandCount(dir, "MAIN_RUN") == 2,
            "Confirmed recovery persists the operator and cycle without automatic motion or duplicate confirmation");
        string cycleId = check.GetProperty("cycleIds").EnumerateArray()
            .Select(id => id.GetString()!).Single(id => id != legacyCycle);
        removalEventId = $"{cycleId}-RECOVERY_DISC_REMOVED";
        await Wait("line/mes/cmd", j => Str(j, "cmd") == "STATE?");
        await Checkpoint("clearance-removal-saved-offline");
        pendingRemoval = Directory.EnumerateFiles(Path.Combine(dir, "mes-pending"), "*.json", SearchOption.AllDirectories)
            .Select(File.ReadAllText).Single(payload => payload.Contains(removalEventId, StringComparison.Ordinal));
        using var removal = JsonDocument.Parse(pendingRemoval);
        Assert(Str(removal.RootElement, "event") == "DISC_REMOVED" && Str(removal.RootElement, "cycleId") == cycleId &&
            Str(removal.RootElement, "lotNo") == feedLot &&
            !seen.Any(row => row.Topic == "line/mes/event" && Str(row.Body, "eventId") == removalEventId),
            "Recovered wafer removal must keep the original cycle and lot while MES is unavailable");
        using var legacyRemoval = JsonDocument.Parse(Directory.EnumerateFiles(Path.Combine(dir, "mes-pending"), "*.json",
            SearchOption.AllDirectories).Select(File.ReadAllText).Single(payload =>
                payload.Contains($"{legacyCycle}-RECOVERY_DISC_REMOVED", StringComparison.Ordinal)));
        Assert(Str(legacyRemoval.RootElement, "cycleId") == legacyCycle && !legacyRemoval.RootElement.TryGetProperty("lotNo", out _),
            "Legacy recovery must not assign the current lot to a wafer with no known lot");
    }, start: false);

    storageMesWritable = true;
    int beforeReplay = seen.Count;
    await WithFreshLine(trial, async dir =>
    {
        await WaitRobotPoll("clearance-restart-after-operator");
        var afterRecovery = (await ReadRetained("line/state"))["line/state"];
        Assert(!afterRecovery.TryGetProperty("restartRecovery", out _) && R2CommandCount(dir, "MAIN_RUN") == 2,
            "Confirmed recovery must stay cleared after restarting R1 without automatic RUN");
        var removal = seen.Skip(beforeReplay).FirstOrDefault(row =>
            row.Topic == "line/mes/event" && Str(row.Body, "eventId") == removalEventId).Body;
        if (removal.ValueKind == JsonValueKind.Undefined)
            removal = await Wait("line/mes/event", j => Str(j, "eventId") == removalEventId);
        Assert(removal.GetRawText() == pendingRemoval, "R1 must replay the saved recovery removal without changing the event");
        await Checkpoint("clearance-removal-saved-by-mes");
        await Command("clearance-run-after-operator", "RUN");
        await WaitAck("clearance-run-after-operator", "DONE");
        Assert(R2CommandCount(dir, "MAIN_RUN") == 3, "After recovery only a separate RUN starts the belt");
    }, start: false);
}

// R1-41: R1은 같은 arrivalId의 AUX_EMPTY만 CAM2 점유 해제로 본다. 실제 R5처럼 직전 도착 ID를 붙인다.
string? LastAuxArrival() => lastAuxArrival;

static JsonElement ReadClearance(string dir)
{
    string file = Directory.GetFiles(Path.Combine(dir, "mes-pending"), "line-clearance.state", SearchOption.AllDirectories).Single();
    using var document = JsonDocument.Parse(File.ReadAllBytes(file));
    return document.RootElement.Clone();
}

async Task VerifyActiveRecipeStartup()
{
    const string trial = "active-recipe-startup", lot = "LOT-RECIPE-CURRENT";
    string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"False|127.0.0.1|{port}")));
    string recovery = Path.Combine(logDir, trial, "mes-pending", key);
    Directory.CreateDirectory(recovery);
    File.WriteAllText(Path.Combine(recovery, "line-clearance.state"),
        "{\"confirmedEmpty\":true,\"coverageKnown\":true,\"unfinishedCycles\":[]}");
    recoveryInspectionLot = "LOT-RECIPE-STALE";
    recoveryMarkingLot = lot;
    await SendReservation(lot, null, fullActiveRecipe: true);
    try
    {
        await WithFreshLine(trial, async dir =>
        {
            int start = seen.Count;
            cam1Responds = false;
            await WaitForCam1RecipeReason("최신 상태 응답 없음");
            cam1Healthy = false;
            cam1Responds = true;
            await WaitForCam1RecipeReason("장비 미준비");
            cam1Healthy = true;
            cam1ReportsRecipe = false;
            await WaitForCam1RecipeReason("레시피 값 누락 또는 형식 오류");
            cam1ReportsRecipe = true;
            await Command("recipe-early-run", "RUN");
            await WaitAck("recipe-early-run", "ERR");
            await WaitRobotPoll("recipe-no-clearance");
            Assert(R2CommandCount(dir, "MAIN_RUN") == 0 &&
                LogOccurrenceCount(dir, "\"kind\":\"active-recipe-apply\"") == 0,
                "Restored empty history alone must not apply a recipe or permit a RUN");

            await Send("line/r4/event", new { type = "STATION_EMPTY" });
            await Send("line/r5/event", new { type = "AUX_EMPTY", arrivalId = LastAuxArrival() });
            var apply = await Wait("line/r3/cmd", j => Str(j, "cmd") == "APPLY_RECIPE" && Str(j, "lotNo") == lot);
            Assert(apply.GetProperty("params").GetProperty("inspect").GetProperty("open_px").GetInt32() == 5 &&
                LogOccurrenceCount(dir, "\"kind\":\"active-recipe-apply\"") == 2 &&
                !seen.Skip(start).Any(row => row.Topic == "line/r5/cmd" && Str(row.Body, "cmd") == "APPLY_RECIPE"),
                "Only unapplied R2 and mismatched R3 should receive a recipe");
            await Send("line/r3/reply", new { cmdId = Str(apply, "cmdId"), status = "ACK" });
            await Command("recipe-run-while-applying", "RUN");
            await WaitAck("recipe-run-while-applying", "ERR");
            recoveryInspectionLot = lot;
            await Wait("line/state", j => Str(j, "lot") == lot && !j.GetProperty("runHold").GetBoolean());
            Assert(R2CommandCount(dir, "MAIN_RUN") == 0 &&
                !seen.Skip(start).Any(row => row.Topic == "line/mes/lot/activate"),
                "A fresh STATE? can replace a lost DONE without activating a lot or running a belt");

            await Command("recipe-operator-run", "RUN");
            await WaitAck("recipe-operator-run", "DONE");
            await Wait("line/counters", j => HasCounters(j, 1, 0, 0, 0));
            await Inspect(1, false);
            var pick = await Wait("line/r4/cmd", j => Str(j, "cmd") == "PICK_OK");
            string? cmdId = Str(pick, "cmdId");
            await Inspect(1, false);
            await Checkpoint("recipe-after-duplicate-inspect");
            Assert(HasCounters((await ReadRetained("line/counters"))["line/counters"], 1, 1, 0, 0),
                "Accepted inspection cannot increment twice after duplicate CAM1 input");
            int beforeMismatch = seen.Count;
            expectRobotAlarm = true;
            recoveryInspectionLot = "LOT-RECIPE-RESET";
            await Wait("line/alarm", j => j.ValueKind == JsonValueKind.Array &&
                j.EnumerateArray().Any(row => Str(row, "code") == "ACTIVE_RECIPE_UNCONFIRMED"));
            await Wait("line/equip/mainbelt", j => Str(j, "state") == "IDLE" && Str(j, "sub") == "펄스 출력 꺼짐");
            await Send("line/r4/event", new { type = "SLOT_VERIFIED", cmdId, slot = Str(pick, "slot"), state = "OCCUPIED", angleResult = "OK" });
            await Send("line/r4/reply", new { cmdId, status = "DONE" });
            await Wait("line/mes/event", j => Str(j, "event") == "DISC_COMPLETED");
            Assert(R2CommandCount(dir, "FEED") == 1 &&
                seen.Skip(beforeMismatch).Any(row => row.Topic == "line/state" && Str(row.Body, "run") == "ALARM" &&
                    Str(row.Body, "runHoldReason")?.Contains("R3 불일치") == true) &&
                !seen.Skip(beforeMismatch).Any(row => Str(row.Body, "cmd") is "PICK_OK" or "PICK_NG" or "MARK" or "APPLY_RECIPE"),
                "A live recipe mismatch stops new motions and accepts the already-issued robot completion");
        }, start: false, verifyActiveRecipe: true);
        await Wait("line/link", j => LinkIsConnected(j, "R1", false));
    }
    finally
    {
        cam1Responds = cam1Healthy = cam1ReportsRecipe = true;
        recoveryInspectionLot = null;
        recoveryMarkingLot = null;
        expectRobotAlarm = false;
    }
    Console.WriteLine("PASS R1-38: recipe reply missing, device not ready, and missing recipe fields give separate hold reasons");

    Task<JsonElement> WaitForCam1RecipeReason(string reason) =>
        Wait("line/state", j => Str(j, "lot") == lot && j.GetProperty("runHold").GetBoolean() &&
            Str(j, "runHoldReason")?.Contains($"R3 미확인({reason})", StringComparison.Ordinal) == true);
}

async Task VerifyParallelDockSwaps()
{
    reportRobotPallets = false;
    try
    {
        foreach ((string first, string second) in new[] { ("A", "B"), ("B", "A") })
        {
            await SendLot($"LOT-PARALLEL-{first}");
            string trial = $"parallel-dock-{first}";
            await WithFreshLine(trial, async dir =>
            {
                await ReportDockSlots(first, "EMPTY", true);
                for (int disc = 1; disc <= 4; disc++)
                    await FinishPick(await StartPick(disc, $"{first}{disc}", dir), disc);

                string job = Str(await Wait("line/mes/cmd", j => Str(j, "cmd") == "SWAP_REQUEST" &&
                    Str(j, "dock") == first), "jobId")!;
                await ReportDockSlots(first, "UNKNOWN", null);
                await ReportDockSlots(second, "EMPTY", true);
                var oppositePick = await StartPick(5, $"{second}1", dir);
                robotBusyId = Str(oppositePick, "cmdId");
                await WaitRobotPoll($"{trial}-busy");
                await DockAccess(job, $"{trial}-original", first, granted: true);
                await DockAccess(job, $"{trial}-retry", first, granted: true);
                await DockAccess(job, $"{trial}-original", first, granted: false);
                await Send("mes/line/reply", new { type = "SWAP_PROGRESS", jobId = job, dock = first, stage = "DELAYED" });
                await FinishPick(oppositePick, 5);

                await Fed(6, dir);
                await Inspect(6, true);
                var ng = await Wait("line/r4/cmd", j => Str(j, "cmd") == "PICK_NG" && Str(j, "arrivalId") == "main-arrival-6");
                string? ngId = Str(ng, "cmdId");
                await ReportDockSlots(second, "UNKNOWN", false);
                await Send("line/r4/event", new { type = "RELEASED", cmdId = ngId });
                await Send("line/r4/event", new { type = "CLEAR_AUX", cmdId = ngId });
                await Send("line/r4/reply", new { cmdId = ngId, status = "DONE" });
                await Send("line/r4/event", new { type = "STATION_EMPTY" });
                string markArrival = $"{trial}-mark";
                await Send("line/r5/event", new { type = "AUX_AT_MARK", arrivalId = markArrival, discNo = 6 });
                var check = await Wait("line/r5/cmd", j => Str(j, "cmd") == "CHECK_DISC_STOP" && Str(j, "arrivalId") == markArrival);
                await Send("line/r5/reply", new { type = "AUX_DISC_STOPPED", cmdId = Str(check, "cmdId"), arrivalId = markArrival, stopped = true });
                var mark = await Wait("line/r5/cmd", j => Str(j, "cmd") == "MARK");
                string? markId = Str(mark, "cmdId");
                await Send("line/r5/reply", new { cmdId = markId, status = "DONE" });
                await Send("line/r5/event", new { type = "MARK_VERIFIED", cmdId = markId, results = new[] { new { die = "D2", result = "OK" } } });
                await Send("line/r5/event", new { type = "PEN_CLEAR", cmdId = markId });
                await Send("line/r5/event", new { type = "AUX_DISCHARGED", arrivalId = markArrival });
                await Send("line/r5/event", new { type = "AUX_EMPTY", arrivalId = markArrival });
                await Wait("line/event", j => Str(j, "type") == "BINNED" && j.GetProperty("disc").GetInt32() == 6);

                // 교체 중 도착한 빈칸은 완료 뒤까지 보관하지 않는다. 반대편도 안 보이면 새 FEED가 없어야 한다.
                await ReportDockSlots(first, "EMPTY", true);
                await Send("mes/line/reply", new { type = "SWAP_DONE", dock = first, jobId = job,
                    fullRemoved = true, emptyPlaced = true });
                await Wait("line/event", j => Str(j, "type") == "AGV_SWAP" && Str(j, "to") == first);
                await Checkpoint($"{trial}-no-slots");
                var pallets = (await ReadRetained("line/pallets"))["line/pallets"];
                Assert(HasPallet(pallets, second, "LOADING", 5, null, null, null) &&
                    HasSlotStates(pallets, first, "UNKNOWN", "UNKNOWN", "UNKNOWN", "UNKNOWN"),
                    "Swap completion must preserve opposite placement and require a fresh empty observation");
                await ReportDockSlots(first, "EMPTY", true);
                await Checkpoint($"{trial}-current-dock-unknown");
                Assert(R2CommandCount(dir, "FEED") == 6, "Unobserved current dock must not cause a switch or extra feed");

                await ReportDockSlots(second, "EMPTY", true);
                for (int disc = 7; disc <= 9; disc++)
                    await FinishPick(await StartPick(disc, $"{second}{disc - 5}", dir), disc);
                string secondJob = Str(await Wait("line/mes/cmd", j => Str(j, "cmd") == "SWAP_REQUEST" &&
                    Str(j, "dock") == second), "jobId")!;
                var tenth = await StartPick(10, $"{first}1", dir);
                await ReportDockSlots(first, "UNKNOWN", null);
                await FinishPick(tenth, 10);
                await WaitRobotPoll($"{trial}-end-of-placement");
                await DockAccess(secondJob, $"{trial}-second-swap", second, granted: true);
                await Send("mes/line/reply", new { type = "SWAP_DONE", dock = second, jobId = secondJob,
                    fullRemoved = true, emptyPlaced = true });
                await Wait("line/event", j => Str(j, "type") == "AGV_SWAP" && Str(j, "to") == second);
                await Checkpoint($"{trial}-before-restart");
            }, concurrent: true);
            await Wait("line/link", j => LinkIsConnected(j, "R1", false));
            await WithFreshLine(trial, async dir =>
            {
                Assert(Str((await ReadRetained("line/state"))["line/state"], "run") == "IDLE",
                    "Restoring the loading dock must not start the line");
                // 반대편 빈 팔레트가 먼저 보여도, 복구된 도크의 유효한 관측을 기다린다.
                await ReportDockSlots(second, "EMPTY", true);
                await Operate($"{trial}-restart-run", "RUN");
                await Checkpoint($"{trial}-restart-no-current-slot");
                Assert(R2CommandCount(dir, "FEED") == 10, "Restart must retain the current dock and wait for fresh slot evidence");
                await Send("line/r4/event", new { type = "SLOT_STATE", slot = $"{first}1", state = "OCCUPIED", palletPresent = true });
                await FinishPick(await StartPick(11, $"{first}2", dir), 11);
            }, concurrent: true, start: false);
            await Wait("line/link", j => LinkIsConnected(j, "R1", false));
        }
        Console.WriteLine("PASS integrated MQTT: parallel A/B swap, NG completion, fresh slots, dock preference and restart");
    }
    finally
    {
        reportRobotPallets = true;
    }

    async Task ReportDockSlots(string dock, string state, bool? present)
    {
        for (int i = 1; i <= 4; i++)
            await Send("line/r4/event", new { type = "SLOT_STATE", slot = $"{dock}{i}", state, palletPresent = present });
    }

    async Task<JsonElement> StartPick(int disc, string slot, string dir)
    {
        await Send("line/r4/event", new { type = "SLOT_STATE", slot, state = "EMPTY", palletPresent = true });
        await Fed(disc, dir);
        await Send("line/r4/event", new { type = "SLOT_STATE", slot, state = "EMPTY", palletPresent = true });
        await Inspect(disc, false);
        var pick = await Wait("line/r4/cmd", j => Str(j, "cmd") == "PICK_OK" && Str(j, "arrivalId") == $"main-arrival-{disc}");
        Assert(Str(pick, "slot") == slot, $"Expected wafer {disc} in {slot}: {pick}");
        return pick;
    }

    async Task FinishPick(JsonElement pick, int disc)
    {
        string? cmdId = Str(pick, "cmdId");
        await Send("line/r4/event", new { type = "SLOT_VERIFIED", cmdId, slot = Str(pick, "slot"),
            state = "OCCUPIED", angle = "OK" });
        robotBusyId = null;
        await Send("line/r4/reply", new { cmdId, status = "DONE" });
        await Send("line/r4/event", new { type = "STATION_EMPTY" });
        await Wait("line/event", j => Str(j, "type") == "PLACED" && j.GetProperty("disc").GetInt32() == disc);
    }
}

async Task VerifyPalletSlotStates()
{
    reportRobotPallets = false;
    try
    {
        await WithFreshLine("camera-pallet-state", async _ =>
        {
            var initial = (await ReadRetained("line/pallets"))["line/pallets"];
            Assert(HasSlotStates(initial, "A", "UNKNOWN", "UNKNOWN", "UNKNOWN", "UNKNOWN") &&
                HasSlotStates(initial, "B", "UNKNOWN", "UNKNOWN", "UNKNOWN", "UNKNOWN"),
                "A fresh R1 cannot show unobserved pallet slots as empty");
            await Send("line/r4/event", new { type = "SLOT_STATE", slot = "A1", state = "OCCUPIED", palletPresent = true });
            await Send("line/r4/event", new { type = "SLOT_STATE", slot = "A2", state = "EMPTY", palletPresent = true });
            await Send("line/r4/event", new { type = "SLOT_STATE", slot = "B1", state = "OCCUPIED", palletPresent = true });
            var observed = await Wait("line/pallets", j => HasSlotStates(j, "A", "OCCUPIED", "EMPTY", "UNKNOWN", "UNKNOWN") &&
                HasSlotStates(j, "B", "OCCUPIED", "UNKNOWN", "UNKNOWN", "UNKNOWN"));
            Assert(HasPallet(observed, "A", "LOADING", null, null, null, null),
                "Camera occupancy needs no invented disc number and does not change the existing dock state");

            await Send("line/r4/event", new { type = "SLOT_STATE", slot = "A1", state = "UNKNOWN", palletPresent = true });
            await Send("line/r4/event", new { type = "SLOT_STATE", slot = "B1", state = "OCCUPIED", palletPresent = false });
            await Wait("line/pallets", j => HasSlotStates(j, "A", "UNKNOWN", "EMPTY", "UNKNOWN", "UNKNOWN") &&
                HasSlotStates(j, "B", "UNKNOWN", "UNKNOWN", "UNKNOWN", "UNKNOWN"));
            await Wait("line/pallets", j => HasSlotStates(j, "A", "UNKNOWN", "UNKNOWN", "UNKNOWN", "UNKNOWN"));
        }, start: false);
        await Wait("line/link", j => LinkIsConnected(j, "R1", false));

        await SendLot("LOT-PALLET-WAIT");
        await WithFreshLine("camera-pallet-supply-wait", async dir =>
        {
            for (int i = 1; i <= 4; i++)
                await Send("line/r4/event", new { type = "SLOT_STATE", slot = $"A{i}", state = "OCCUPIED", palletPresent = true });

            // 12-07 시험과 같이 A는 만재고 B는 관측이 없다. 주 벨트는 돌고 새 공급만 기다린다.
            await Wait("line/state", j => Str(j, "run") == "RUNNING" && j.GetProperty("runHold").GetBoolean() &&
                Str(j, "runHoldReason") == "새 원판 공급 대기 · A 만재 · B 인식 미확인");
            Assert(R2CommandCount(dir, "FEED") == 0 && R2CommandCount(dir, "MAIN_STOP") == 0 &&
                (await ReadRetained("line/alarm"))["line/alarm"].GetArrayLength() == 0,
                "Full and unobserved pallets must hold new feed without stopping a running line or raising an alarm");

            await Send("line/r4/event", new { type = "SLOT_STATE", slot = "A1", state = "EMPTY", palletPresent = true });
            await Fed(1, dir);
            await Wait("line/state", j => Str(j, "run") == "RUNNING" && !j.GetProperty("runHold").GetBoolean() &&
                Str(j, "runHoldReason") is null);
            await Checkpoint("pallet-supply-resumed");
            Assert(R2CommandCount(dir, "FEED") == 1 && R2CommandCount(dir, "MAIN_RUN") == 1,
                "A fresh eligible empty slot must clear the wait and resume supply once under the same RUN");
        });
        await Wait("line/link", j => LinkIsConnected(j, "R1", false));
    }
    finally
    {
        reportRobotPallets = true;
    }
    Console.WriteLine("PASS R1-37: current pallet occupancy is retained without inventing disc numbers and expires to UNKNOWN");
    Console.WriteLine("PASS R1-44: a full/unconfirmed pallet holds only supply, sends the reason, and resumes with verified space");
}

async Task VerifyNgPickupClearance()
{
    foreach (string scenario in new[] { "occupied", "unknown", "moving" })
    {
        await SendLot("LOT-AUX-ENTRY");
        await WithFreshLine($"ng-entry-{scenario}", async dir =>
        {
            // R5 모의 실행본이 빈 자리라고 보내도 R2의 투입부와 보조 벨트 상태가 우선이다.
            legacyAuxLoadClear = true;
            await Fed(1, dir);
            int start = seen.Count;
            await Inspect(1, true);
            await WaitRobotPoll($"ng-entry-{scenario}-checked");
            Assert(!seen.Skip(start).Any(row => row.Topic == "line/r4/cmd" && Str(row.Body, "cmd") == "PICK_NG") &&
                R2CommandCount(dir, "FEED") == 1 && R2CommandCount(dir, "AUX_RUN") == 0,
                $"R2 scenario {scenario} must keep the wafer at the pickup station");
        }, auxLoadScenario: scenario);
        await Wait("line/link", j => LinkIsConnected(j, "R1", false));
    }

    await SendLot("LOT-AUX-ENTRY");
    await WithFreshLine("ng-entry-pen-park", async dir =>
    {
        await Fed(1, dir);
        penParked = false;
        await Wait("line/equip/plotter", j => Str(j, "sub") == "펜 위치 미확인");
        int start = seen.Count;
        await Inspect(1, true);
        await Checkpoint("ng-entry-before-pen-park");
        Assert(!seen.Skip(start).Any(row => row.Topic == "line/r4/cmd" && Str(row.Body, "cmd") == "PICK_NG"),
            "A ready R5 without a parked pen must block NG pickup");
        penParked = true;
        await Wait("line/r4/cmd", j => Str(j, "cmd") == "PICK_NG" && Str(j, "arrivalId") == "main-arrival-1");
        Assert(R2CommandCount(dir, "AUX_RUN") == 0, "NG pickup waits for the robot handoff before moving the auxiliary belt");
    });
    await Wait("line/link", j => LinkIsConnected(j, "R1", false));
}

async Task VerifyRecheckAtAuxEntry()
{
    foreach (bool? occupied in new bool?[] { null, true })
    {
        await SendLot("LOT-RECHECK");
        await WithFreshLine(occupied == true ? "recheck-entry" : "recheck-entry-no-ir", async dir =>
        {
            await Fed(1, dir);
            await Inspect(1, true);
            var pick = await Wait("line/r4/cmd", j => Str(j, "cmd") == "PICK_NG");
            string? cmdId = Str(pick, "cmdId");
            if (occupied == true)
            {
                robotBusyId = cmdId;
                await Wait("line/discs", j => HasDiscPosition(j, 1, "ROBOT", 0, "NG"));
            }
            await Send("mes/line/cmd", new { cmdId = "recheck-ng", cmd = "HOLD_DISC", cycleId = cmdId![..^"-reject-pick".Length], discNo = 1 });
            await WaitMes("recheck-ng", "IN_MOTION");
            await Send("mes/line/cmd", new { cmdId = "recheck-ng-early-release", cmd = "RELEASE_DISC", holdId = "recheck-ng", discNo = 1 });
            await WaitMes("recheck-ng-early-release", "ERR");
            Assert((await ReadRetained("line/state"))["line/state"].GetProperty("runHold").GetBoolean(),
                "Releasing before the recheck stop is confirmed must not clear the hold");
            await Send("line/r4/event", new { type = "RELEASED", cmdId });
            int beforeClear = seen.Count;
            await Checkpoint("recheck-before-robot-clear");
            Assert(!seen.Skip(beforeClear).Any(row => Str(row.Body, "result") == "HOLD_APPLIED"),
                "RELEASED alone must not confirm the recheck position");
            await Send("line/r4/event", new { type = "CLEAR_AUX", cmdId });
            robotBusyId = null;
            await Send("line/r4/reply", new { status = "DONE", cmdId });
            if (occupied == true)
            {
                var hold = await WaitMes("recheck-ng", "HOLD_APPLIED");
                Assert(Str(hold, "holdPoint") == "AUX_ENTRY", "The NG wafer must stop at the entry, before marking");
                await Wait("line/discs", j => HasDiscPosition(j, 1, "AUX_BELT", 0, "NG"));
                Assert(HasDiscPosition((await ReadRetained("line/discs"))["line/discs"], 1, "AUX_BELT", 0, "NG"),
                    "A WPF reconnect must see the recheck wafer at the auxiliary entry");
                var stopped = (await ReadRetained("line/state"))["line/state"];
                Assert(Str(stopped, "run") == "PAUSED" && stopped.GetProperty("runHold").GetBoolean(),
                    "Both belts and device standby must be confirmed before PAUSED");
                await Command("recheck-run-held", "RUN");
                await WaitAck("recheck-run-held", "ERR");
                await Send("mes/line/cmd", new { cmdId = "recheck-ng-release", cmd = "RELEASE_DISC", holdId = "recheck-ng", discNo = 1 });
                await WaitMes("recheck-ng-release", "DONE");
            }
            else
            {
                await WaitRobotPoll("recheck-entry-without-sensor");
                var state = (await ReadRetained("line/state"))["line/state"];
                Assert(Str(state, "run") != "PAUSED" && state.GetProperty("runHold").GetBoolean() &&
                    !seen.Skip(beforeClear).Any(row => Str(row.Body, "result") == "HOLD_APPLIED"),
                    "An absent R2 IR reading must leave the entry unconfirmed");
            }
            Assert(R2CommandCount(dir, "MAIN_STOP") == 1 && R2CommandCount(dir, "MAIN_RUN") == 1 &&
                R2CommandCount(dir, "AUX_RUN") == 0 && R2CommandCount(dir, "FEED") == 1 &&
                !seen.Skip(beforeClear).Any(row => Str(row.Body, "cmd") == "MARK"),
                "The recheck and its release must never start another feed, move the auxiliary belt, or mark the wafer");
        }, auxLoadScenario: occupied == true ? "occupied-after-main-stop" : "unknown-after-main-stop");
        await Wait("line/link", j => LinkIsConnected(j, "R1", false));
    }
}

async Task VerifyRecheckAfterAuxEntry()
{
    foreach (bool discharging in new[] { false, true })
    {
        await SendLot("LOT-RECHECK-MARK");
        await WithFreshLine(discharging ? "recheck-discharge" : "recheck-mark", async dir =>
        {
            await Fed(1, dir);
            await Inspect(1, true);
            var pick = await Wait("line/r4/cmd", j => Str(j, "cmd") == "PICK_NG");
            string? cmdId = Str(pick, "cmdId");
            string cycleId = cmdId![..^"-reject-pick".Length];
            await Send("line/r4/event", new { type = "RELEASED", cmdId });
            await Send("line/r4/event", new { type = "CLEAR_AUX", cmdId });
            await Send("line/r4/reply", new { status = "DONE", cmdId });
            const string arrivalId = "recheck-mark-arrival";
            await Send("line/r5/event", new { type = "AUX_AT_MARK", arrivalId, discNo = 1 });
            var check = await Wait("line/r5/cmd", j => Str(j, "cmd") == "CHECK_DISC_STOP");
            await Send("line/r5/reply", new { type = "AUX_DISC_STOPPED", cmdId = Str(check, "cmdId"), arrivalId, stopped = true });
            var mark = await Wait("line/r5/cmd", j => Str(j, "cmd") == "MARK");
            string? markId = Str(mark, "cmdId");
            if (!discharging)
            {
                await Send("mes/line/cmd", new { cmdId = "hold-at-mark", cmd = "HOLD_DISC", cycleId, discNo = 1 });
                await WaitMes("hold-at-mark", "IN_MOTION");
            }
            busyMarkId = markId;
            await Send("line/r5/reply", new { status = "DONE", cmdId = markId });
            await Send("line/r5/event", new { type = "MARK_VERIFIED", cmdId = markId, results = new[] { new { die = "D2", result = "OK" } } });
            await Checkpoint("recheck-await-pen");
            Assert(R2CommandCount(dir, "AUX_RUN") == 1, "The auxiliary belt is stopped while the pen is still busy");
            await Send("line/r5/event", new { type = "PEN_CLEAR", cmdId = markId });
            busyMarkId = null;
            if (discharging)
            {
                await Wait("line/equip/auxbelt", j => Str(j, "state") == "RUN");
                await Send("mes/line/cmd", new { cmdId = "hold-at-discharge", cmd = "HOLD_DISC", cycleId, discNo = 1 });
                await WaitMes("hold-at-discharge", "IN_MOTION");
                await Send("line/r5/event", new { type = "AUX_DISCHARGED", arrivalId });
                await Send("line/r5/event", new { type = "AUX_EMPTY", arrivalId });
                await Wait("line/mes/event", j => Str(j, "event") == "AUX_DISCHARGED" && Str(j, "cycleId") == cycleId);
                var completed = await WaitMes("hold-at-discharge", "ALREADY_FINISHED");
                Assert(Str(completed, "holdPoint") == "DESTINATION" && R2CommandCount(dir, "AUX_RUN") == 2,
                    "An already discharging wafer must close its destination without reversing");
            }
            else
            {
                var held = await WaitMes("hold-at-mark", "HOLD_APPLIED");
                Assert(Str(held, "holdPoint") == "MARK" && R2CommandCount(dir, "AUX_RUN") == 1,
                    "A recheck during marking must keep the finished wafer at the mark station");
            }
            Assert(R2CommandCount(dir, "MAIN_STOP") == 1 && R2CommandCount(dir, "FEED") == 1,
                "Recheck must stop the main belt and keep new feed blocked");
        });
        await Wait("line/link", j => LinkIsConnected(j, "R1", false));
    }
}

async Task VerifyLongFeedKeepsStateCurrent()
{
    const string trial = "slow-feed-state-poll", lot = "LOT-SLOW-FEED";
    string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"False|127.0.0.1|{port}")));
    string recovery = Path.Combine(logDir, trial, "mes-pending", key);
    Directory.CreateDirectory(recovery);
    File.WriteAllText(Path.Combine(recovery, "line-clearance.state"),
        "{\"confirmedEmpty\":true,\"coverageKnown\":true,\"unfinishedCycles\":[]}");
    recoveryInspectionLot = recoveryMarkingLot = lot;
    await SendReservation(lot, null, fullActiveRecipe: true);
    try
    {
        await WithFreshLine(trial, async dir =>
        {
            await Wait("line/state", j => Str(j, "lot") == lot);
            await Send("line/r4/event", new { type = "STATION_EMPTY" });
            await Send("line/r5/event", new { type = "AUX_EMPTY", arrivalId = LastAuxArrival() });
            await Wait("line/state", j => Str(j, "lot") == lot && !j.GetProperty("runHold").GetBoolean());
            await Command("slow-feed-run", "RUN");
            await WaitAck("slow-feed-run", "DONE");
            await Fed(1, dir);
            for (int poll = 0; poll < 2; poll++)
            {
                await Wait("line/r3/cmd", j => Str(j, "cmd") == "STATE?");
                var robotPoll = await Wait("line/r4/cmd", j => Str(j, "cmd") == "STATE?");
                await Wait("line/r5/cmd", j => Str(j, "cmd") == "STATE?");
                string? robotPollId = Str(robotPoll, "cmdId");
                bool RobotReplied(JsonElement j) => Str(j, "type") == "STATE" && Str(j, "cmdId") == robotPollId;
                if (!seen.Any(row => row.Topic == "line/r4/reply" && RobotReplied(row.Body)))
                    await Wait("line/r4/reply", RobotReplied);
                await Checkpoint($"slow-feed-poll-{poll}");
            }
            Assert(LogOccurrenceCount(dir, "\"kind\":\"exit-ir\"") == 0,
                "R3, R4 and R5 should receive state polls and WPF commands should respond while the serial feed is pending");
            await Inspect(1, false, sendArrival: false);
            await Checkpoint("early-inspection-pending-feed");
            Assert(HasCounters((await ReadRetained("line/counters"))["line/counters"], 0, 0, 0, 0),
                "An early CAM1 result must not count before the R2 exit is confirmed");
            await Wait("line/counters", j => HasCounters(j, 1, 1, 0, 0));
            var current = (await ReadRetained("line/state"))["line/state"];
            Assert(Str(current, "run") == "RUNNING" && !current.GetProperty("runHold").GetBoolean() &&
                R2CommandCount(dir, "FEED") == 1,
                "Completing a feed over seven seconds later must retain a valid RUN and one feed request");
        }, start: false, verifyActiveRecipe: true, slowFeedFixture: true);
        Console.WriteLine("PASS integrated MQTT: >7s FEED keeps device state polling, WPF requests and fresh active recipe");
    }
    finally
    {
        recoveryInspectionLot = recoveryMarkingLot = null;
    }
}

async Task VerifyUnavailableR2UsbAtStartup()
{
    await WithFreshLine("r2-usb-unavailable", async _ =>
    {
        static bool IsUsbAlarm(JsonElement j) =>
            j.EnumerateArray().Any(a => Str(a, "code") == "R2_USB_UNAVAILABLE");
        if (!IsUsbAlarm((await ReadRetained("line/alarm"))["line/alarm"]))
            await Wait("line/alarm", IsUsbAlarm);
        var status = await ReadRetained("line/link", "line/equip/feeder");
        Assert(LinkIsConnected(status["line/link"], "R1", true) && LinkIsConnected(status["line/link"], "R2", false),
            "R1 must remain online when the R2 port cannot open");
        Assert(Str(status["line/equip/feeder"], "state") == "DOWN" && Str(status["line/equip/feeder"], "sub")!.Contains("USB"),
            "WPF feeder text must show the USB error");
        await Command("missing-port-run", "RUN");
        await WaitAck("missing-port-run", "ERR");
    }, start: false, r2Port: "COM4095");
    Console.WriteLine("PASS integrated MQTT: startup remains online with missing USB, flags R2 offline and rejects RUN");
}

async Task WithFreshLine(string name, Func<string, Task> exercise, bool concurrent = false, bool start = true,
    string? auxLoadScenario = null, bool verifyActiveRecipe = false, string? ngExitFixture = null, bool feedFaultFixture = false,
    string? r2Port = null, bool slowFeedFixture = false, string? interruptedFeedFixture = null, string? clampFixture = null,
    bool expectStartupAlarm = false, bool lcdDisplay = false, bool manualSpeedUnsupported = false,
    bool lcdInitializationReplyLost = false)
{
    allowFeed = true;
    markingReady = true;
    penParked = true;
    markCommandReported = true;
    markingHealthy = null;
    legacyAuxLoadClear = false;
    busyMarkId = null;
    cam1Busy = false;
    cam1Responds = true;
    robotResponds = true;
    robotHealthy = true;
    robotReady = true;
    robotBusyId = null;
    robotStateSourceAt = null;
    r5AuxReported = false;
    r5AuxOccupied = null;
    r5AuxArrival = null;
    pass = 0;
    expectRobotAlarm = expectStartupAlarm || r2Port is not null || feedFaultFixture || clampFixture is not null;
    string dir = Path.Combine(logDir, name);
    info.Environment["R1_LOG_DIR"] = dir;
    info.Environment["R1_MES_PENDING_DIR"] = Path.Combine(dir, "mes-pending");
    if (verifyActiveRecipe)
        info.Environment.Remove("R1_TEST_LEGACY_RECIPE_FIXTURE");
    else
        info.Environment["R1_TEST_LEGACY_RECIPE_FIXTURE"] = "1";
    info.ArgumentList[1] = concurrent ? "--line-multi" : "--line";
    if (auxLoadScenario is not null)
        info.Environment["R1_SIM_AUX_LOAD_OCCUPIED"] = auxLoadScenario;
    else
        info.Environment.Remove("R1_SIM_AUX_LOAD_OCCUPIED");
    if (ngExitFixture is null)
        info.Environment.Remove("R1_TEST_NG_EXIT_IR");
    else
        info.Environment["R1_TEST_NG_EXIT_IR"] = ngExitFixture;
    if (feedFaultFixture)
        info.Environment["R1_TEST_FEED_FAULT"] = "1";
    else
        info.Environment.Remove("R1_TEST_FEED_FAULT");
    if (slowFeedFixture)
        info.Environment["R1_TEST_SLOW_FEED"] = "1";
    else
        info.Environment.Remove("R1_TEST_SLOW_FEED");
    if (interruptedFeedFixture is null)
        info.Environment.Remove("R1_TEST_INTERRUPTED_FEED");
    else
        info.Environment["R1_TEST_INTERRUPTED_FEED"] = interruptedFeedFixture;
    if (clampFixture is null)
        info.Environment.Remove("R1_TEST_AUX_CLAMP");
    else
        info.Environment["R1_TEST_AUX_CLAMP"] = clampFixture;
    if (manualSpeedUnsupported)
        info.Environment["R1_TEST_MANUAL_SPEED_UNSUPPORTED"] = "1";
    else
        info.Environment.Remove("R1_TEST_MANUAL_SPEED_UNSUPPORTED");
    // H-012: 이 R1 자식 프로세스에만 LCD 송신을 켠다. 기본은 변수를 지워 끈 상태로 시험한다.
    if (lcdDisplay)
        info.Environment["R1_ENABLE_LCD_DISPLAY"] = "true";
    else
        info.Environment.Remove("R1_ENABLE_LCD_DISPLAY");
    if (lcdInitializationReplyLost)
        info.Environment["R1_TEST_LCD_INITIAL_REPLY_LOST"] = "1";
    else
        info.Environment.Remove("R1_TEST_LCD_INITIAL_REPLY_LOST");
    if (r2Port is not null)
        info.ArgumentList.Add(r2Port);
    using var trial = Process.Start(info)!;
    if (r2Port is not null)
        info.ArgumentList.RemoveAt(info.ArgumentList.Count - 1);
    var trialOutput = trial.StandardOutput.ReadToEndAsync();
    var trialError = trial.StandardError.ReadToEndAsync();
    bool ok = false;
    try
    {
        await Wait("line/link", j => LinkIsConnected(j, "R1", true));
        await Wait("line/equip/marking", j => Str(j, "sub") == "마킹 대기");
        if (start)
        {
            await Command("trial-run", "RUN");
            await WaitAck("trial-run", "DONE");
        }
        await exercise(dir);
        ok = true;
    }
    finally
    {
        if (!trial.HasExited) trial.Kill();
        await trial.WaitForExitAsync();
        if (!ok)
        {
            Console.WriteLine(await trialOutput);
            Console.WriteLine(await trialError);
        }
    }
}

async Task WaitRobotPoll(string checkpoint)
{
    await Wait("line/r4/cmd", j => Str(j, "cmd") == "STATE?");
    await Checkpoint(checkpoint);
}

async Task Checkpoint(string id)
{
    await Send("line/cmd/result/get", new { cmdId = id });
    await Wait("line/cmd/result", j => Str(j, "cmdId") == id);
}

async Task VerifyMesRestart()
{
    Assert(unconfirmedEventId is not null, "No unconfirmed MES event captured");
    Assert(conflictEventId is not null, "No conflicting MES event captured");
    string eventId = unconfirmedEventId!;
    var original = seen.First(x => x.Topic == "line/mes/event" && Str(x.Body, "eventId") == eventId).Body;
    Assert(Str(original, "lotNo") == "LOT-A" && original.GetProperty("recipeVersion").GetInt32() == 1,
        "The event queued for retry must retain the original feed lot");
    var conflictMessages = seen.Where(x => x.Topic == "line/mes/event" && Str(x.Body, "eventId") == conflictEventId).ToArray();
    Assert(conflictMessages.Length == 1, "A conflicting event was retransmitted before restart");
    var files = Directory.GetFiles(pendingDir, "*.json", SearchOption.AllDirectories);
    var held = Directory.GetFiles(pendingDir, "*.conflict", SearchOption.AllDirectories);
    Assert(files.Length == 1 && File.ReadAllText(files[0]) == original.GetRawText(),
        "EVENT_FAILED must leave the original payload on disk and confirmed events must be removed");
    Assert(held.Length == 1 && File.ReadAllText(held[0]) == conflictMessages[0].Body.GetRawText(),
        "EVENT_CONFLICT did not preserve the original payload");
    Assert(Directory.EnumerateFiles(logDir, "*.log").SelectMany(File.ReadLines).Any(line =>
        line.Contains("mes-event-conflict", StringComparison.Ordinal) &&
        line.Contains(conflictEventId!, StringComparison.Ordinal) &&
        line.Contains("fixture-conflicting-body", StringComparison.Ordinal)), "Conflict event ID and reason were not logged");

    // 예전 R1이 로트 번호 없이 보관한 기록도 새 로트를 추정하여 덧붙이지 않고 다시 보내야 한다.
    const string legacyId = "legacy-lot-missing";
    const string legacyJson = """{"event":"DISC_COMPLETED","eventId":"legacy-lot-missing","runId":"old-run","cycleId":"old-cycle","discNo":9,"ts":"2026-11-18T09:00:00Z","outcome":"LOADED"}""";
    string legacyPath = Path.Combine(Path.GetDirectoryName(files[0])!, "00000000000000999999.json");
    File.WriteAllText(legacyPath, legacyJson);
    int seenBeforeRestart = seen.Count;
    using var restarted = Process.Start(info)!;
    var restartedStdout = restarted.StandardOutput.ReadToEndAsync();
    var restartedStderr = restarted.StandardError.ReadToEndAsync();
    bool passedRestart = false;
    try
    {
        await Wait("line/link", j => LinkIsConnected(j, "R1", true));
        await Wait("line/state", j => Str(j, "lot") == "LOT-C");
        var replay = await Wait("line/mes/event");
        Assert(replay.GetRawText() == original.GetRawText(), "Restart replay changed the saved MES event or replayed a confirmed event");

        await Send("mes/line/event/result", new { type = "EVENT_SAVED", eventId = eventId + "-wrong" });
        await Send("mes/line/event/result", new { type = "EVENT_SAVED", eventId = conflictEventId });
        // 결과 조회는 같은 연결로 보낸 앞선 응답의 처리 완료를 확인하는 용도로 사용한다.
        await Send("line/cmd/result/get", new { cmdId = "restart-check" });
        await Wait("line/cmd/result", j => Str(j, "cmdId") == "restart-check");
        Assert(File.Exists(files[0]), "An unrelated EVENT_SAVED removed the pending event");
        Assert(File.Exists(held[0]), "A late EVENT_SAVED deleted the held conflict");
        await Send("mes/line/event/result", new { type = "EVENT_SAVED", eventId });
        await Send("line/cmd/result/get", new { cmdId = "restart-saved" });
        await Wait("line/cmd/result", j => Str(j, "cmdId") == "restart-saved");
        var legacy = seen.Skip(seenBeforeRestart).First(x =>
            x.Topic == "line/mes/event" && Str(x.Body, "eventId") == legacyId).Body;
        Assert(legacy.GetRawText() == legacyJson && !File.Exists(legacyPath),
            "The legacy event was enriched with the current lot or was not confirmed");
        Assert(!File.Exists(files[0]) && seen.Skip(seenBeforeRestart)
            .Where(x => x.Topic == "line/mes/event").All(x => Str(x.Body, "eventId") is { } id &&
                (id == eventId || id == legacyId)),
            "Restart kept a confirmed event or replayed a previously confirmed event");
        Assert(File.Exists(held[0]), "Confirming another event removed the held conflict");
        passedRestart = true;
    }
    finally
    {
        if (!restarted.HasExited) restarted.Kill();
        await restarted.WaitForExitAsync();
        if (!passedRestart)
        {
            Console.WriteLine(await restartedStdout);
            Console.WriteLine(await restartedStderr);
        }
    }
}

async Task Inspect(int disc, bool ng, bool sendArrival = true, string[]? failedDies = null, int? sequence = null)
{
    pass = sequence ?? disc;
    string[] defects = ng ? failedDies ?? ["D2"] : [];
    await Send("line/r3/event", new
    {
        type = "INSPECTED",
        inspectionId = $"inspection-{pass}",
        sessionId = cursor,
        passSeq = pass,
        discNo = disc,
        verdict = ng ? "NG" : "OK",
        dies = new[] { "D1", "D2", "D3", "D4" }.ToDictionary(die => die, die => defects.Contains(die) ? "NG" : "OK"),
        markFrame = "sticker-v0.2",
        defects = defects.Select(die => new { die, type = "OPEN",
            markMm = new { x = die == "D1" ? -5.25 : 5.25, y = 5.25 } }).ToArray()
    });
    if (sendArrival) await Arrive(disc, pass);
}

Task Arrive(int disc, int? sequence = null) => Send("line/r4/event", new { type = "STATION_ARRIVED", arrivalId = $"main-arrival-{sequence ?? disc}", discNo = disc });
async Task Fed(int count, string? dir = null)
{
    while (R2CommandCount(dir ?? logDir, "FEED") < count)
    {
        if (incoming.Reader.TryRead(out var msg)) await React(msg);
        else await Task.Delay(20, token);
    }
}

int FeedCount() => R2CommandCount(logDir, "FEED");

static int R2CommandCount(string dir, string command)
    => LogOccurrenceCount(dir, $"\"command\":\"{command}\"");

static int LogOccurrenceCount(string dir, string text)
{
    if (!Directory.Exists(dir)) return 0;
    string? path = Directory.GetFiles(dir, "*.log").SingleOrDefault();
    if (path is null) return 0;
    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
    using var reader = new StreamReader(stream);
    return reader.ReadToEnd().Split(text).Length - 1;
}

async Task<JsonElement> Wait(string topic, Func<JsonElement, bool>? condition = null)
{
    while (true)
    {
        var msg = await incoming.Reader.ReadAsync(token);
        await React(msg);
        if (msg.Topic == topic && (condition?.Invoke(msg.Body) ?? true)) return msg.Body;
    }
}

async Task React((string Topic, JsonElement Body) msg)
{
    seen.Add(msg);
    var (topic, body) = msg;
    if (topic == "line/alarm" && (body.ValueKind != JsonValueKind.Array ||
            (markingReady && !expectRobotAlarm && body.GetArrayLength() != 0)))
        throw new Exception("Unexpected alarm list " + body);
    if (topic.StartsWith("line/equip/", StringComparison.Ordinal))
        Assert(Str(body, "state") is "RUN" or "IDLE" or "WARN" or "DOWN" && !string.IsNullOrWhiteSpace(Str(body, "sub")),
            "WPF equipment payload");
    if (Str(body, "cmd") == "STATE?")
    {
        var cmdId = Str(body, "cmdId");
        if (topic == "line/r3/cmd" && cam1Responds)
        {
            var r3Reply = new JsonObject
            {
                ["cmdId"] = cmdId, ["healthy"] = cam1Healthy, ["ready"] = cam1Healthy && !cam1Busy,
                ["zoneEmpty"] = allowFeed && !cam1Busy, ["sessionId"] = cursor, ["lastPassSeq"] = pass,
            };
            if (cam1ReportsRecipe)
            {
                r3Reply["lotNo"] = recoveryInspectionLot;
                r3Reply["recipeId"] = 1;
                r3Reply["recipeVersion"] = 1;
            }
            await Send("line/r3/reply", r3Reply);
        }
        if (topic == "line/r4/cmd" && robotResponds)
        {
            await Send("line/r4/reply", new { type = "STATE", cmdId, healthy = robotHealthy,
                ready = robotReady && robotBusyId is null, busy = robotBusyId is not null,
                atStandby = robotBusyId is null, gripperEmpty = robotHealthy && robotReady && robotBusyId is null,
                activeCmdId = robotBusyId, ts = robotStateSourceAt });
            if (reportRobotPallets)
            {
                for (int i = pass + 1; i <= 4; i++) await Send("line/r4/event", new { type = "SLOT_STATE", slot = $"A{i}", state = "EMPTY", palletPresent = true });
                await Send("line/r4/event", new { type = "SLOT_STATE", slot = "B1", state = "EMPTY", palletPresent = true });
            }
        }
        if (topic == "line/r5/cmd")
        {
            var r5Reply = new JsonObject
            {
                ["cmdId"] = cmdId, ["healthy"] = markingHealthy ?? markingReady, ["ready"] = markingReady && busyMarkId is null,
                ["activeCmdId"] = busyMarkId, ["penClear"] = penParked && busyMarkId is null, ["loadPositionClear"] = legacyAuxLoadClear,
                ["lotNo"] = recoveryMarkingLot, ["recipeId"] = 1, ["recipeVersion"] = 1,
            };
            if (!markCommandReported)
                r5Reply.Remove("activeCmdId");
            if (r5AuxReported)
            {
                r5Reply["auxOccupied"] = r5AuxOccupied;
                r5Reply["auxArrivalId"] = r5AuxArrival;
            }
            await Send("line/r5/reply", r5Reply);
        }
        if (topic == "line/mes/cmd" && reportMesState)
            await Send("mes/line/reply", new
            {
                type = "STATE", cmdId, reqId = cmdId, mesOnline = true, dbWritable = storageMesWritable, agvState = "IDLE", spare = mesSpare,
            });
    }
    if (topic == "line/mes/event")
    {
        var eventId = Str(body, "eventId");
        if (eventId is not null && (eventId.StartsWith("storage-capacity-", StringComparison.Ordinal) ||
            eventId.StartsWith("storage-delay-", StringComparison.Ordinal)))
            return;
        int? discNo = body.TryGetProperty("discNo", out var discValue) && discValue.ValueKind == JsonValueKind.Number
            ? discValue.GetInt32() : null;
        if (Str(body, "event") == "SLOT_VERIFIED" && discNo == 4)
        {
            conflictEventId = eventId;
            await Send("mes/line/event/result", new { type = "EVENT_CONFLICT", eventId, reason = "fixture-conflicting-body" });
        }
        else if (Str(body, "event") == "DISC_COMPLETED" && discNo == 5)
        {
            if (unconfirmedEventId is null)
                await Send("mes/line/event/result", new { type = "EVENT_FAILED", eventId, reason = "시험용 DB 저장 실패" });
            unconfirmedEventId = eventId;
        }
        else
            await Send("mes/line/event/result", new { type = "EVENT_SAVED", eventId });
    }
}

async Task TestLotStart()
{
    await Command("W-lot-none", "START_LOT", "LOT-A");
    Assert(Str(await WaitAck("W-lot-none", "ERR"), "reason") == "MES에서 다음 로트를 예약해 주세요.",
        "WPF must distinguish a missing reservation");
    foreach (var (lot, speed) in new[] { ("LOT-LOW", 9m), ("LOT-HIGH", 61m), ("LOT-FRACTION", 12.5m) })
    {
        await SendReservation("LOT-BOOT", lot, pendingBeltSpeed: speed);
        await Wait("line/state", j => Str(j, "nextLot") == lot &&
            !j.GetProperty("startLotAllowed").GetBoolean() && Str(j, "startLotBlockReason")?.Contains("10~60 mm/s") == true);
        await Command("start-" + lot, "START_LOT", lot);
        Assert(Str(await WaitAck("start-" + lot, "ERR"), "reason")?.Contains("10~60 mm/s") == true &&
            !seen.Any(row => Str(row.Body, "cmd") == "APPLY_RECIPE") &&
            LogOccurrenceCount(logDir, "\"kind\":\"r2-recipe-applied\"") == 0,
            "An invalid belt speed must block START_LOT before applying any device recipe");
    }
    await SendReservation("LOT-BOOT", "LOT-A");
    await WaitLotStartAllowed("LOT-A");
    await Command("W-lot-mismatch", "START_LOT", "LOT-B");
    Assert(Str(await WaitAck("W-lot-mismatch", "ERR"), "reason") == "화면의 다음 로트 번호를 확인해 주세요." &&
        !seen.Any(row => Str(row.Body, "cmd") == "APPLY_RECIPE"),
        "A mismatched reservation must get a separate reason and must not apply a recipe");
    var rejectedState = (await ReadRetained("line/state"))["line/state"];
    Assert(rejectedState.GetProperty("runHold").ValueKind == JsonValueKind.False &&
        !rejectedState.TryGetProperty("runHoldReason", out _),
        "A rejection before device application must not lock a reconnecting WPF");

    await VerifyLotCam1Clearance();

    await Command("W-lot-fail", "START_LOT", "LOT-A");
    await WaitAck("W-lot-fail", "ACK");
    await Wait("line/r3/cmd", j => Str(j, "cmd") == "APPLY_RECIPE");
    var failedMark = await Wait("line/r5/cmd", j => Str(j, "cmd") == "APPLY_RECIPE");
    await Send("line/r5/reply", new { cmdId = Str(failedMark, "cmdId"), status = "ERR", reason = "UNSUPPORTED_MARKING" });
    Assert(Str(await WaitAck("W-lot-fail", "ERR"), "reason")!.Contains("UNSUPPORTED_MARKING"),
        "WPF must receive the device failure reason");
    await Command("W-run-after-lot-fail", "RUN");
    var runRejected = await WaitAck("W-run-after-lot-fail", "ERR");
    var heldState = (await ReadRetained("line/state"))["line/state"];
    Assert(Str(heldState, "run") == "IDLE" && heldState.GetProperty("runHold").GetBoolean() &&
        Str(heldState, "runHoldReason") == Str(runRejected, "reason"),
        "A reconnecting WPF must receive the same active hold and reason as a rejected RUN");
    Assert(!seen.Any(row => row.Topic == "line/mes/lot/activate" || Str(row.Body, "cmd") == "LOT_ACTIVATE") &&
        R2CommandCount(logDir, "MAIN_RUN") == 0,
        "Partial recipe application must not activate MES or permit RUN");

    await Command("W-lot-mes-fail", "START_LOT", "LOT-A");
    await WaitAck("W-lot-mes-fail", "ACK");
    var pendingInspection = await Wait("line/r3/cmd", j => Str(j, "cmd") == "APPLY_RECIPE");
    var pendingMark = await Wait("line/r5/cmd", j => Str(j, "cmd") == "APPLY_RECIPE");
    await Send("line/r3/reply", new { cmdId = Str(pendingInspection, "cmdId"), status = "DONE",
        lotNo = "LOT-A", recipeId = 1, recipeVersion = 1 });
    await Send("line/r5/reply", new { cmdId = Str(pendingMark, "cmdId"), status = "DONE",
        lotNo = "LOT-A", recipeId = 1, recipeVersion = 1 });
    await WaitLotActivation("W-lot-mes-fail", "LOT-A");
    await Send("mes/line/lot/activate/result", new { status = "ERR", cmdId = "W-lot-mes-fail", reason = "LOT_MISMATCH" });
    string? mesFailure = Str(await WaitAck("W-lot-mes-fail", "ERR"), "reason");
    Assert(mesFailure == "MES의 대기 로트 번호가 바뀌었습니다. 화면의 다음 로트 번호를 확인해 주세요.",
        "A MES error code must have an actionable WPF reason");

    // 같은 착수에 늦은 성공 보고가 와도 이미 기록한 실패와 운전 보류를 유지한다.
    await SendLotActivated("W-lot-mes-fail", "LOT-A");
    await SendReservation("LOT-A", null, legacyNextLot: "LOT-STALE");
    await Wait("line/state", j => Str(j, "lot") == "LOT-BOOT" && j.GetProperty("nextLot").ValueKind == JsonValueKind.Null);
    await Send("line/cmd/result/get", new { cmdId = "W-lot-mes-fail" });
    await Wait("line/cmd/result", j => Str(j, "cmdId") == "W-lot-mes-fail" && Str(j, "status") == "ERR" &&
        Str(j, "reason") == mesFailure);
    await Command("W-run-after-mes-fail", "RUN");
    await WaitAck("W-run-after-mes-fail", "ERR");
    Assert(R2CommandCount(logDir, "MAIN_RUN") == 0 &&
        !seen.Any(row => row.Topic == "line/cmd/ack" && Str(row.Body, "cmdId") == "W-lot-mes-fail" &&
            Str(row.Body, "status") == "DONE"), "Late MES success must not clear the previous failure or start the belt");

    // 시험용 MES를 기존 로트와 유효한 예약 상태로 복구한 뒤 작업자가 다시 착수한다.
    await SendReservation("LOT-BOOT", "LOT-A");
    await Wait("line/state", j => Str(j, "lot") == "LOT-BOOT" && Str(j, "nextLot") == "LOT-A");
    await Command("W-lot-ok", "START_LOT", "LOT-A");
    await WaitAck("W-lot-ok", "ACK");
    var inspect = await Wait("line/r3/cmd", j => Str(j, "cmd") == "APPLY_RECIPE");
    var mark = await Wait("line/r5/cmd", j => Str(j, "cmd") == "APPLY_RECIPE");
    Assert(inspect.GetProperty("params").GetProperty("inspect").GetProperty("open_px").GetInt32() == 7 &&
        mark.GetProperty("params").GetProperty("marking").GetString() == "DOT", "Device-specific recipe parameters");
    await Command("W-lot-ok", "START_LOT", "LOT-A");
    await WaitAck("W-lot-ok", "ACK");
    await Send("line/r3/reply", new { cmdId = Str(inspect, "cmdId"), status = "DONE",
        lotNo = "LOT-A", recipeId = 1, recipeVersion = 1 });
    await Send("line/r5/reply", new { cmdId = Str(mark, "cmdId"), status = "ACK" });
    await Checkpoint("lot-needs-device-done");
    Assert(!seen.Any(row => row.Topic == "line/mes/lot/activate" && Str(row.Body, "cmdId") == "W-lot-ok"),
        "R5 ACK alone must not activate MES");
    await Send("line/r5/reply", new { cmdId = Str(mark, "cmdId"), status = "DONE",
        lotNo = "LOT-A", recipeId = 1, recipeVersion = 1 });
    await WaitLotActivation("W-lot-ok", "LOT-A");
    Assert(seen.Count(row => Str(row.Body, "cmd") == "APPLY_RECIPE") == 6,
        "Each attempt must submit one request to each device");
    await SendReservation("LOT-A", null, activeRecipeId: 2);
    await SendLotActivated("W-unrelated", "LOT-A");
    await Checkpoint("lot-needs-mes-reply");
    var before = await ReadRetained("line/state");
    Assert(Str(before["line/state"], "lot") == "LOT-BOOT" && R2CommandCount(logDir, "MAIN_RUN") == 0,
        "An active-lot snapshot alone must not change the displayed lot or start the belt");
    await SendLotActivated("W-lot-ok", "LOT-A");
    await Checkpoint("lot-needs-matching-recipe-id");
    before = await ReadRetained("line/state");
    Assert(Str(before["line/state"], "lot") == "LOT-BOOT" && R2CommandCount(logDir, "MAIN_RUN") == 0,
        "Even a matching DONE cannot complete activation while the published active recipe ID differs");
    await SendReservation("LOT-A", null);
}

async Task VerifyLotCam1Clearance()
{
    const string lot = "LOT-A";
    const string cam1Command = "line/r3/cmd", cam1Reply = "line/r3/reply";
    const string waitReason = "착수 전 CAM1 검사 구역 비움을 확인 중입니다.";
    int firstMessage = seen.Count;
    try
    {
        await Wait("line/state", IsStartAllowed);
        cam1Responds = false;
        var occupiedPoll = await Wait(cam1Command, j => Str(j, "cmd") == "STATE?");
        await Send(cam1Reply, new { cmdId = Str(occupiedPoll, "cmdId"), healthy = true, ready = true, zoneEmpty = false,
            sessionId = cursor, lastPassSeq = pass });
        await Checkpoint("lot-cam1-occupied-state");
        var blocked = (await ReadRetained("line/state"))["line/state"];
        Assert(!IsStartAllowed(blocked) && Str(blocked, "startLotBlockReason")?.Contains("CAM1") == true,
            "An occupied CAM1 must immediately disable the START_LOT button");
        await Command("lot-cam1-occupied", "START_LOT", lot);
        Assert(Str(await WaitAck("lot-cam1-occupied", "ERR"), "reason")?.Contains("CAM1") == true,
            "START_LOT must independently reject known CAM1 occupancy");

        cam1Responds = true;
        await Wait("line/state", IsStartAllowed);
        foreach (var (camera, topic, occupied, empty) in new[]
        {
            ("CAM2", "line/r5/event", "AUX_AT_MARK", "AUX_EMPTY"),
            ("CAM3", "line/r4/event", "STATION_ARRIVED", "STATION_EMPTY"),
        })
        {
            string blockId = $"lot-{camera}-occupied", awaitingId = $"lot-{camera}-during-check";
            var observation = new { type = occupied, arrivalId = blockId, discNo = 1 };
            await Send(topic, observation);
            await Checkpoint(blockId + "-display");
            var occupiedState = (await ReadRetained("line/state"))["line/state"];
            string? occupiedReason = Str(occupiedState, "startLotBlockReason");
            Assert(!IsStartAllowed(occupiedState) && occupiedReason?.Contains(camera) == true,
                $"{camera} occupancy must disable START_LOT even when CAM1 is empty");
            await Command(blockId, "START_LOT", lot);
            Assert(Str(await WaitAck(blockId, "ERR"), "reason") == occupiedReason,
                $"{camera} occupancy must also reject a direct START_LOT request");

            await Send(topic, new { type = empty, arrivalId = empty == "AUX_EMPTY" ? LastAuxArrival() : null });
            await Wait("line/state", IsStartAllowed);
            var pending = await RequestWhileCam1Silent(awaitingId);
            await Send(topic, observation);
            await Checkpoint(awaitingId + "-reported");
            await Send(cam1Reply, new { cmdId = pending, healthy = true, ready = true, zoneEmpty = true,
                sessionId = cursor, lastPassSeq = pass });
            Assert(Str(await WaitAck(awaitingId, "ERR"), "reason") == occupiedReason && !RecipesSent(),
                $"{camera} occupancy reported while CAM1 is being checked must prevent recipe application");
            cam1Responds = true;
            await Send(topic, new { type = empty, arrivalId = empty == "AUX_EMPTY" ? LastAuxArrival() : null });
            await Wait("line/state", IsStartAllowed);
        }
        var fresh = await RequestWhileCam1Silent("lot-cam1-fresh-check");
        await Send(cam1Reply, new { cmdId = "old-cam1-poll", healthy = true, ready = true, zoneEmpty = true,
            sessionId = cursor, lastPassSeq = pass });
        await Checkpoint("lot-cam1-old-reply");
        Assert(!RecipesSent(), "An unrelated CAM1 response must not authorize START_LOT");
        await Command("lot-cam1-run-while-checking", "RUN");
        await WaitAck("lot-cam1-run-while-checking", "ERR");
        await Send(cam1Reply, new { cmdId = fresh, healthy = true, ready = true, zoneEmpty = false,
            sessionId = cursor, lastPassSeq = pass });
        Assert(Str(await WaitAck("lot-cam1-fresh-check", "ERR"), "reason")?.Contains("CAM1 검사 구역 비움") == true &&
            !RecipesSent(), "A new occupied reply must override the empty snapshot that enabled START_LOT");

        cam1Responds = true;
        await Wait("line/state", IsStartAllowed);
        var unknown = await RequestWhileCam1Silent("lot-cam1-unknown");
        await Send(cam1Reply, new { cmdId = unknown, healthy = true, ready = true, sessionId = cursor, lastPassSeq = pass });
        Assert(Str(await WaitAck("lot-cam1-unknown", "ERR"), "reason")?.Contains("CAM1 검사 구역 비움") == true,
            "The START_LOT query must explicitly confirm zoneEmpty");

        cam1Responds = true;
        await Wait("line/state", IsStartAllowed);
        var unanswered = await RequestWhileCam1Silent("lot-cam1-timeout");
        Assert(Str(await WaitAck("lot-cam1-timeout", "ERR"), "reason")?.Contains("응답을 확인하지 못했습니다") == true,
            "An unanswered CAM1 query must time out before recipe application");
        await Send(cam1Reply, new { cmdId = unanswered, healthy = true, ready = true, zoneEmpty = true,
            sessionId = cursor, lastPassSeq = pass });
        await Checkpoint("lot-cam1-late-reply");
        var expired = (await ReadRetained("line/state"))["line/state"];
        Assert(!IsStartAllowed(expired) && !RecipesSent() &&
            !seen.Skip(firstMessage).Any(row => row.Topic == "line/mes/lot/activate") &&
            LogOccurrenceCount(logDir, "\"kind\":\"r2-recipe-applied\"") == 0,
            "Blocked START_LOT cases must send no R2, R3, or R5 recipe and must ignore late replies");
    }
    finally
    {
        cam1Responds = true;
    }
    await Wait("line/state", IsStartAllowed);
    return;

    bool IsStartAllowed(JsonElement body) => Str(body, "nextLot") == lot &&
        body.GetProperty("startLotAllowed").GetBoolean();

    bool RecipesSent() => seen.Skip(firstMessage).Any(row => Str(row.Body, "cmd") == "APPLY_RECIPE");

    async Task<string> RequestWhileCam1Silent(string id)
    {
        cam1Responds = false;
        int before = seen.Count;
        await Command(id, "START_LOT", lot);
        await WaitAck(id, "ACK");
        await Wait("line/state", j => !IsStartAllowed(j) && Str(j, "startLotBlockReason") == waitReason);
        return Str(seen.Skip(before).Last(row => row.Topic == cam1Command && Str(row.Body, "cmd") == "STATE?").Body, "cmdId")!;
    }
}

async Task VerifyLateLotOccupancy()
{
    foreach (var (camera, topic, occupied, empty, sentToMes) in new[]
    {
        ("CAM2", "line/r5/event", "AUX_AT_MARK", "AUX_EMPTY", false),
        ("CAM3", "line/r4/event", "STATION_ARRIVED", "STATION_EMPTY", false),
        ("CAM3", "line/r4/event", "STATION_ARRIVED", "STATION_EMPTY", true),
    })
    {
        string suffix = $"{camera}-{(sentToMes ? "mes" : "recipe")}";
        string oldLot = $"LOT-OLD-{suffix}", newLot = $"LOT-NEXT-{suffix}", startId = $"start-{suffix}";
        await SendReservation(oldLot, newLot, fullActiveRecipe: true);
        try
        {
            await WithFreshLine(suffix, async dir =>
            {
                int firstMessage = seen.Count;
                await WaitLotStartAllowed(newLot);
                await Command(startId, "START_LOT", newLot);
                await WaitAck(startId, "ACK");
                var inspection = await Wait("line/r3/cmd", j => Str(j, "cmd") == "APPLY_RECIPE");
                var marking = await Wait("line/r5/cmd", j => Str(j, "cmd") == "APPLY_RECIPE");
                await SendApplied("r3", inspection, newLot);

                if (sentToMes)
                {
                    await SendApplied("r5", marking, newLot);
                    await WaitLotActivation(startId, newLot);
                }
                await Send(topic, new { type = occupied, arrivalId = suffix, discNo = 1 });
                await Checkpoint($"occupied-{suffix}");
                Assert(seen.Skip(firstMessage).Any(row => row.Topic == "line/cmd/ack" && Str(row.Body, "cmdId") == startId &&
                    Str(row.Body, "status") == "ERR" && Str(row.Body, "reason")?.Contains(camera) == true),
                    $"Late {camera} occupancy must reject START_LOT immediately ({suffix})");

                if (sentToMes)
                {
                    recoveryInspectionLot = recoveryMarkingLot = newLot;
                    await SendLotActivated(startId, newLot);
                    await SendReservation(newLot, null);
                    await Wait("line/r5/cmd", j => Str(j, "cmd") == "STATE?");
                    await Wait("line/r5/cmd", j => Str(j, "cmd") == "STATE?");
                }
                else
                    await SendApplied("r5", marking, newLot);

                await Command($"run-occupied-{suffix}", "RUN");
                await WaitAck($"run-occupied-{suffix}", "ERR");
                var state = (await ReadRetained("line/state"))["line/state"];
                Assert(Str(state, "lot") == oldLot && Str(state, "run") == "IDLE" && state.GetProperty("runHold").GetBoolean() &&
                    !seen.Skip(firstMessage).Any(row => row.Topic == "line/cmd/ack" && Str(row.Body, "cmdId") == startId &&
                        Str(row.Body, "status") == "DONE") && R2CommandCount(dir, "MAIN_RUN") == 0,
                    "Late DONE must not complete the rejected START_LOT or start the belt while occupied");

                if (!sentToMes)
                {
                    Assert(!seen.Skip(firstMessage).Any(row => row.Topic == "line/mes/lot/activate"),
                        "Occupancy before device DONE must prevent MES activation");
                    recoveryInspectionLot = recoveryMarkingLot = oldLot;
                }

                await Send(topic, new { type = empty, arrivalId = suffix });
                await Wait("line/state", j => Str(j, "lot") == (sentToMes ? newLot : oldLot) &&
                    Str(j, "run") == "IDLE" && !j.GetProperty("runHold").GetBoolean());
                if (!sentToMes)
                    Assert(LogOccurrenceCount(dir, "\"kind\":\"lot-recipe-restored\"") == 1,
                        "Devices must confirm the previous recipe before releasing the RUN hold");
                Assert(R2CommandCount(dir, "MAIN_RUN") == 0, "Clearance and recipe recovery must not start the belt");
            }, start: false);
            await Wait("line/link", j => LinkIsConnected(j, "R1", false));
        }
        finally
        {
            recoveryInspectionLot = recoveryMarkingLot = null;
        }
    }

    Task SendApplied(string device, JsonElement request, string lot) => Send($"line/{device}/reply",
        new { cmdId = Str(request, "cmdId"), status = "DONE", lotNo = lot, recipeId = 1, recipeVersion = 1 });
}

async Task VerifyLotStartRestart()
{
    const string trial = "lot-recipe-hold-restart";
    const string oldLot = "LOT-RESTART-OLD", nextLot = "LOT-RESTART-NEXT";
    await SendLot(oldLot);
    await WithFreshLine(trial, async dir =>
    {
        await SendReservation(oldLot, nextLot);
        await Wait("line/state", j => Str(j, "lot") == oldLot && Str(j, "nextLot") == nextLot);
        await ApplyDeviceRecipes("restart-st-err");
        Assert(Directory.GetFiles(dir, "lot-recipe-hold.state", SearchOption.AllDirectories).Length == 1,
            "The pending-recipe hold must be saved before MES activates the lot");
        await Send("mes/line/lot/activate/result", new { cmdId = "restart-st-err", status = "ERR", reason = "RECIPE_MISMATCH" });
        await WaitAck("restart-st-err", "ERR");
    }, start: false);
    await Wait("line/link", j => LinkIsConnected(j, "R1", false));

    // 같은 디스크 경로에서 새 R1 프로세스를 띄운다. 보류 여부는 메모리에서 이어받을 수 없다.
    await WithFreshLine(trial, async dir =>
    {
        await WaitRobotPoll("restart-lot-ready");
        var snapshots = await ReadRetained("line/state");
        Assert(Str(snapshots["line/state"], "lot") == oldLot && Str(snapshots["line/state"], "nextLot") == nextLot,
            "The restarted R1 should show the old active and reserved lot while on hold");
        Assert(snapshots["line/state"].GetProperty("runHold").GetBoolean() &&
            !string.IsNullOrWhiteSpace(Str(snapshots["line/state"], "runHoldReason")),
            "The hold and its reason must still be available to a new WPF after R1 also restarts");
        await Command("restart-run-held", "RUN");
        var rejected = await WaitAck("restart-run-held", "ERR");
        Assert(Str(rejected, "reason")!.Contains("운전을 보류") && R2CommandCount(dir, "MAIN_RUN") == 0,
            "RUN after restart must be rejected for the saved hold before MAIN_RUN");

        await ApplyDeviceRecipes("restart-st-ok");
        await SendLotActivated("restart-st-ok", nextLot);
        await Checkpoint("restart-awaiting-active-lot");
        Assert(Directory.GetFiles(dir, "lot-recipe-hold.state", SearchOption.AllDirectories).Length == 1,
            "The hold must remain until the active lot is confirmed too");
        await SendReservation(nextLot, null);
        await WaitAck("restart-st-ok", "DONE");
        var released = (await ReadRetained("line/state"))["line/state"];
        Assert(Str(released, "run") == "IDLE" && Str(released, "lot") == nextLot &&
            released.GetProperty("runHold").ValueKind == JsonValueKind.False &&
            !released.TryGetProperty("runHoldReason", out _),
            "After recovery WPF must see the new active lot and a cleared hold while the line stays stopped");
        Assert(Directory.GetFiles(dir, "lot-recipe-hold.state", SearchOption.AllDirectories).Length == 0 &&
            R2CommandCount(dir, "MAIN_RUN") == 0, "Confirmed activation must release the hold without starting the belt");
        allowFeed = false;
        await Command("restart-run-confirmed", "RUN");
        await WaitAck("restart-run-confirmed", "DONE");
        Assert(R2CommandCount(dir, "MAIN_RUN") == 1, "The operator's RUN after verified activation must start the belt exactly once");
    }, start: false);

    async Task ApplyDeviceRecipes(string id)
    {
        await WaitLotStartAllowed(nextLot);
        await Command(id, "START_LOT", nextLot);
        await WaitAck(id, "ACK");
        foreach (string device in new[] { "r3", "r5" })
        {
            var apply = await Wait($"line/{device}/cmd", j => Str(j, "cmd") == "APPLY_RECIPE" && Str(j, "lotNo") == nextLot);
            await Send($"line/{device}/reply", new { cmdId = Str(apply, "cmdId"), status = "DONE", lotNo = nextLot,
                recipeId = 1, recipeVersion = 1 });
        }
        await WaitLotActivation(id, nextLot);
    }
}

async Task VerifyLotRollback()
{
    const string oldLot = "LOT-RESTORE-OLD", nextLot = "LOT-RESTORE-NEXT";
    await SendReservation(oldLot, nextLot, fullActiveRecipe: true);
    try
    {
        await WithFreshLine("lot-rollback", async dir =>
        {
            await Wait("line/state", j => Str(j, "lot") == oldLot && Str(j, "nextLot") == nextLot);
            var (inspection, marking) = await Begin("restore-partial");
            await SendApplied("r3", inspection, nextLot);
            await Send("line/r5/reply", new { cmdId = Str(marking, "cmdId"), status = "ERR", reason = "UNSUPPORTED_MARKING" });
            await WaitAck("restore-partial", "ERR");
            await ConfirmRollback("restore-partial-held");

            var whole = Stopwatch.StartNew();
            await Begin("restore-device-timeout");
            var deviceTimeout = await WaitAck("restore-device-timeout", "ERR");
            Assert(whole.Elapsed >= TimeSpan.FromSeconds(19) && whole.Elapsed < TimeSpan.FromSeconds(24) &&
                Str(deviceTimeout, "reason")!.Contains("장비 레시피 적용"),
                "The device phase must be bounded by the 20s overall timer");
            await ConfirmRollback("restore-device-timeout-held");

            (inspection, marking) = await Begin("restore-mes-timeout");
            await SendApplied("r3", inspection, nextLot);
            await SendApplied("r5", marking, nextLot);
            await WaitLotActivation("restore-mes-timeout", nextLot);
            var mes = Stopwatch.StartNew();
            int beforeTimeout = seen.Count;
            var mesTimeout = await WaitAck("restore-mes-timeout", "ERR");
            Assert(mes.Elapsed >= TimeSpan.FromSeconds(9) && mes.Elapsed < TimeSpan.FromSeconds(14) &&
                Str(mesTimeout, "reason")!.Contains("MES 활성화 결과 미확인"),
                "A missing MES reply must be reported after the 10s MES timer");
            await Command("restore-mes-unknown-run", "RUN");
            await WaitAck("restore-mes-unknown-run", "ERR");
            await Command("restore-mes-unknown-start", "START_LOT", nextLot);
            await WaitAck("restore-mes-unknown-start", "ERR");
            Assert(!seen.Skip(beforeTimeout).Any(row => Str(row.Body, "cmd") is "APPLY_RECIPE" or "ACTIVATE_LOT"),
                "An active snapshot of the old lot alone must neither order rollback nor activate a pending lot");
            await Send("mes/line/lot/activate/result", new { cmdId = "restore-mes-timeout", status = "ERR",
                reason = "RECIPE_MISMATCH" });
            await ConfirmRollback("restore-late-rejection-held");
            Assert(R2CommandCount(dir, "MAIN_RUN") == 0 &&
                LogOccurrenceCount(dir, "\"kind\":\"lot-recipe-restored\"") == 3,
                "Automatic rollback must restore each confirmed failure without starting the belt");
            allowFeed = false;
            await Command("restore-manual-run", "RUN");
            await WaitAck("restore-manual-run", "DONE");
            Assert(R2CommandCount(dir, "MAIN_RUN") == 1, "Only a separate operator RUN starts the belt");
        }, start: false);
        await Wait("line/link", j => LinkIsConnected(j, "R1", false));
    }
    finally
    {
        recoveryInspectionLot = null;
        recoveryMarkingLot = null;
    }

    async Task<(JsonElement Inspection, JsonElement Marking)> Begin(string id)
    {
        await WaitLotStartAllowed(nextLot);
        await Command(id, "START_LOT", nextLot);
        await WaitAck(id, "ACK");
        return (await ApplyRequest("r3", nextLot), await ApplyRequest("r5", nextLot));
    }

    Task<JsonElement> ApplyRequest(string device, string lot) =>
        Wait($"line/{device}/cmd", j => Str(j, "cmd") == "APPLY_RECIPE" && Str(j, "lotNo") == lot);

    async Task ConfirmRollback(string runId)
    {
        var inspection = await ApplyRequest("r3", oldLot);
        var marking = await ApplyRequest("r5", oldLot);
        Assert(inspection.GetProperty("params").GetProperty("inspect").GetProperty("open_px").GetInt32() == 5 &&
            marking.GetProperty("params").GetProperty("marking").GetString() == "OLD_DOT",
            "Rollback must send the previous lot's own parameters");
        await SendApplied("r3", inspection, oldLot);
        await SendApplied("r5", marking, oldLot);
        recoveryInspectionLot = oldLot;
        recoveryMarkingLot = nextLot;
        await Command(runId, "RUN");
        Assert(Str(await WaitAck(runId, "ERR"), "reason")!.Contains("복구 중"),
            "Matching APPLY_RECIPE replies are insufficient until the current devices agree");
        recoveryMarkingLot = oldLot;
        await Wait("line/state", j => Str(j, "lot") == oldLot && Str(j, "nextLot") == nextLot &&
            j.GetProperty("runHold").ValueKind == JsonValueKind.False);
    }

    Task SendApplied(string device, JsonElement request, string lot) =>
        Send($"line/{device}/reply", new { cmdId = Str(request, "cmdId"), status = "DONE",
            lotNo = lot, recipeId = 1, recipeVersion = 1 });
}

async Task VerifyLostLotActivation()
{
    const string trial = "lot-activation-lost";
    const string oldLot = "LOT-BEFORE-LOSS", nextLot = "LOT-AFTER-LOSS", id = "W-activation-lost";
    await SendLot(oldLot);
    string? savedHold = null;
    const string restartTrial = "lot-activation-lost-restart";
    try
    {
        await VerifyFirstActivationRequestNotDelivered();
        await SendLot(oldLot);
        await WithFreshLine(trial, async dir =>
        {
            await SendReservation(oldLot, nextLot);
            await WaitLotStartAllowed(nextLot);
            await Command(id, "START_LOT", nextLot);
            await WaitAck(id, "ACK");
            foreach (string device in new[] { "r3", "r5" })
            {
                var apply = await Wait($"line/{device}/cmd", j => Str(j, "cmd") == "APPLY_RECIPE");
                await Send($"line/{device}/reply", new { cmdId = Str(apply, "cmdId"), status = "DONE", lotNo = nextLot,
                    recipeId = 1, recipeVersion = 1 });
            }
            var original = await Wait("line/mes/lot/activate", j => Str(j, "cmdId") == id);
            savedHold = Directory.GetFiles(dir, "lot-recipe-hold.state", SearchOption.AllDirectories).Single();
            string leaf = Path.GetRelativePath(dir, savedHold);
            savedHold = Path.Combine(logDir, restartTrial, leaf);
            Directory.CreateDirectory(Path.GetDirectoryName(savedHold)!);
            File.Copy(Path.Combine(dir, leaf), savedHold);

            // MES의 DB에는 새 로트가 활성화됐지만 최초 DONE은 전달되지 않았다.
            recoveryInspectionLot = nextLot;
            recoveryMarkingLot = oldLot;
            await SendReservation(nextLot, null);
            await WaitAck(id, "ERR");
            var replay = await Wait("line/mes/lot/activate", j => Str(j, "cmdId") == id);
            Assert(replay.GetRawText() == original.GetRawText(), "Recovery must replay the original MES request unchanged");
            await SendLotActivated(id, nextLot, again: true);
            await Wait("line/r5/cmd", j => Str(j, "cmd") == "STATE?");
            await Command("run-recovery-mismatch", "RUN");
            Assert(Str(await WaitAck("run-recovery-mismatch", "ERR"), "reason")!.Contains("현재 적용 레시피") &&
                R2CommandCount(dir, "MAIN_RUN") == 0, "A mismatched current recipe must keep RUN held");

            recoveryMarkingLot = nextLot;
            await Wait("line/state", j => Str(j, "lot") == nextLot && Str(j, "run") == "IDLE");
            Assert(Directory.GetFiles(dir, "lot-recipe-hold.state", SearchOption.AllDirectories).Length == 0 &&
                R2CommandCount(dir, "MAIN_RUN") == 0, "Recovery may clear the hold without starting the belt");
            await Send("line/cmd/result/get", new { cmdId = id });
            await Wait("line/cmd/result", j => Str(j, "cmdId") == id && Str(j, "status") == "ERR");
            allowFeed = false;
            await Command("run-recovery-confirmed", "RUN");
            await WaitAck("run-recovery-confirmed", "DONE");
            Assert(R2CommandCount(dir, "MAIN_RUN") == 1, "Only a new operator RUN may start the belt");
        }, start: false);
        await Wait("line/link", j => LinkIsConnected(j, "R1", false));

        await SendReservation(oldLot, nextLot);
        int restartOutput = seen.Count;
        await WithFreshLine(restartTrial, async dir =>
        {
            var previous = (await ReadRetained("line/state"))["line/state"];
            Assert(Str(previous, "lot") == oldLot && Str(previous, "nextLot") == nextLot,
                "The old lot must stay active while the new lot is only reserved");
            await WaitRobotPoll("restart-old-lot-before-replay");
            Assert(!seen.Skip(restartOutput).Any(row => row.Topic == "line/mes/lot/activate"),
                "A pending lot must not be reactivated automatically after restart");
            await SendReservation(nextLot, null);
            await WaitLotActivation(id, nextLot);
            await SendLotActivated(id, nextLot, again: true);
            await Wait("line/r5/cmd", j => Str(j, "cmd") == "STATE?");
            await Command("run-recovery-restarted", "RUN");
            Assert(File.Exists(savedHold) &&
                Str(await WaitAck("run-recovery-restarted", "ERR"), "reason")!.Contains("현재 적용 레시피") &&
                R2CommandCount(dir, "MAIN_RUN") == 0,
                "After restart the original request is recovered, but a reset mock R2 must keep RUN held");
        }, start: false);
        await Wait("line/link", j => LinkIsConnected(j, "R1", false));
    }
    finally
    {
        recoveryInspectionLot = null;
        recoveryMarkingLot = null;
    }
}

async Task VerifyFirstActivationRequestNotDelivered()
{
    const string name = "lot-activation-first-request-not-delivered";
    const string previous = "LOT-BEFORE-DROP", target = "LOT-AFTER-DROP", id = "W-activation-drop";
    string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"False|127.0.0.1|{port}")));
    string recovery = Path.Combine(logDir, name, "mes-pending", key);
    Directory.CreateDirectory(recovery);
    File.WriteAllText(Path.Combine(recovery, "line-clearance.state"),
        "{\"confirmedEmpty\":true,\"coverageKnown\":true,\"unfinishedCycles\":[]}");
    await SendReservation(previous, target);
    await WithFreshLine(name, async dir =>
    {
        await WaitLotStartAllowed(target);
        await Command(id, "START_LOT", target);
        await WaitAck(id, "ACK");
        foreach (string device in new[] { "r3", "r5" })
        {
            var apply = await Wait($"line/{device}/cmd", j => Str(j, "cmd") == "APPLY_RECIPE");
            await Send($"line/{device}/reply", new { cmdId = Str(apply, "cmdId"), status = "DONE", lotNo = target,
                recipeId = 1, recipeVersion = 1 });
        }
        var original = await Wait("line/mes/lot/activate", j => Str(j, "cmdId") == id);
        // 모의 MES가 첫 발행을 처리하지 않아 활성 로트와 예약이 그대로 남는다.
        int sent = seen.Count;
        await WaitAck(id, "ERR");
        await Send("line/r4/event", new { type = "STATION_EMPTY" });
        await Send("line/r5/event", new { type = "AUX_EMPTY", arrivalId = LastAuxArrival() });
        recoveryInspectionLot = target;
        recoveryMarkingLot = previous;
        await WaitRobotPoll("activation-drop-wrong-device-recipe");
        Assert(!seen.Skip(sent).Any(row => row.Topic == "line/mes/lot/activate"),
            "A mismatched device recipe must prevent a pending activation replay");

        recoveryMarkingLot = target;
        await SendReservation(previous, "LOT-OTHER-RESERVATION");
        await Wait("line/state", j => Str(j, "nextLot") == "LOT-OTHER-RESERVATION");
        await WaitRobotPoll("activation-drop-reservation-changed");
        Assert(!seen.Skip(sent).Any(row => row.Topic == "line/mes/lot/activate"),
            "A changed reservation must prevent a replay");
        await SendReservation(previous, target);
        await Wait("line/state", j => Str(j, "nextLot") == target);
        await Send("line/r4/event", new { type = "STATION_EMPTY" });
        await Send("line/r5/event", new { type = "AUX_EMPTY", arrivalId = LastAuxArrival() });
        var replay = await Wait("line/mes/lot/activate", j => Str(j, "cmdId") == id);
        Assert(replay.GetRawText() == original.GetRawText(), "A dropped request must be replayed with the same ID and payload");
        await SendLotActivated(id, target);
        await SendReservation(target, null);
        await Wait("line/state", j => Str(j, "lot") == target && Str(j, "run") == "IDLE" &&
            !j.GetProperty("runHold").GetBoolean());
        Assert(R2CommandCount(dir, "MAIN_RUN") == 0, "Successful activation recovery must never start the belt");
    }, start: false);
    await Wait("line/link", j => LinkIsConnected(j, "R1", false));
    recoveryInspectionLot = null;
    recoveryMarkingLot = null;
}

async Task VerifyFirstLotClearanceRecovery()
{
    const string trial = "first-lot-line-clearance";
    const string target = "LOT-FIRST-START", replacement = "LOT-REPLACED-RESERVATION", id = "W-first-start-lost";
    const string station = "line/r4/event";
    const string activation = "line/mes/lot/activate";
    await SendReservation(null, target);
    try
    {
        await WithFreshLine(trial, async dir =>
        {
            await Wait("line/state", j => Str(j, "lot") == "" && Str(j, "nextLot") == target &&
                j.GetProperty("startLotAllowed").GetBoolean() && !j.TryGetProperty("startLotBlockReason", out _));
            Assert(Directory.GetFiles(dir, "line-clearance.state", SearchOption.AllDirectories).Length == 0,
                "The first-lot scenario must start with no line clearance history");
            await Command(id, "START_LOT", target);
            await WaitAck(id, "ACK");
            foreach (string device in new[] { "r3", "r5" })
            {
                var apply = await Wait($"line/{device}/cmd", j => Str(j, "cmd") == "APPLY_RECIPE");
                await Send($"line/{device}/reply", new { cmdId = Str(apply, "cmdId"), status = "DONE", lotNo = target,
                    recipeId = 1, recipeVersion = 1 });
            }

            var original = await Wait(activation, j => Str(j, "cmdId") == id);
            int firstPublished = seen.Count;
            // 첫 요청을 무시해 MES의 활성 로트와 대기 로트가 바뀌지 않은 상태를 재현한다.
            recoveryInspectionLot = recoveryMarkingLot = target;
            await WaitAck(id, "ERR");
            await WaitRobotPoll("first-lot-device-status");
            await Send(station, new { type = "STATION_EMPTY" });
            await Send("line/r5/event", new { type = "AUX_EMPTY", arrivalId = LastAuxArrival() });
            var recovery = await Wait("line/state", j => j.TryGetProperty("restartRecovery", out _));
            var request = recovery.GetProperty("restartRecovery");
            string recoveryId = Str(request, "id")!;
            Assert(!string.IsNullOrWhiteSpace(recoveryId) && request.GetProperty("unfinishedCount").GetInt32() == 0 &&
                recovery.GetProperty("runHold").GetBoolean() && Str(recovery, "run") == "IDLE" &&
                !recovery.GetProperty("startLotAllowed").GetBoolean() &&
                Str(recovery, "startLotBlockReason")?.Contains("첫 착수") == true,
                "The missing first-lot request must expose an operator check with zero unfinished wafers");
            await Checkpoint("first-lot-before-confirm");
            Assert(!seen.Skip(firstPublished).Any(row => row.Topic == activation),
                "A first lot without clearance history must not replay before operator confirmation");

            await ConfirmRecovery("first-lot-stale-check", "from-previous-recovery");
            await WaitAck("first-lot-stale-check", "ERR");
            await Send(station, new { type = "STATION_ARRIVED", arrivalId = "first-lot-occupied", discNo = 1 });
            await ConfirmRecovery("first-lot-occupied-check", recoveryId);
            var occupied = await WaitAck("first-lot-occupied-check", "ERR");
            Assert(Str(occupied, "reason")!.Contains("감지"),
                "The first-lot recovery must not override a station occupancy report");
            await Send(station, new { type = "STATION_EMPTY" });

            await SendReservation(null, replacement);
            await Wait("line/state", j => Str(j, "nextLot") == replacement && !j.TryGetProperty("restartRecovery", out _));
            await ConfirmRecovery("first-lot-replaced-check", recoveryId);
            await WaitAck("first-lot-replaced-check", "ERR");
            Assert(!seen.Skip(firstPublished).Any(row => row.Topic == activation),
                "Stale, occupied, and replaced-lot confirmations must not send MES activation");

            await SendReservation(null, target);
            var renewed = await Wait("line/state", j => Str(j, "nextLot") == target && j.TryGetProperty("restartRecovery", out _));
            string currentId = Str(renewed.GetProperty("restartRecovery"), "id")!;
            Assert(currentId != recoveryId, "Restoring a reservation must not reuse an invalidated operator check");
            await ConfirmRecovery("first-lot-confirmed", currentId);
            await WaitAck("first-lot-confirmed", "DONE");
            await Wait("line/state", j => j.GetProperty("runHold").GetBoolean() && !j.TryGetProperty("restartRecovery", out _));
            var replay = await Wait(activation, j => Str(j, "cmdId") == id);
            Assert(replay.GetRawText() == original.GetRawText() && R2CommandCount(dir, "MAIN_RUN") == 0,
                "Confirmation must replay the original MES command while the belt stays stopped");
            await Command("first-lot-run-before-mes", "RUN");
            await WaitAck("first-lot-run-before-mes", "ERR");
            await SendLotActivated(id, target);
            await Send("mes/lot", new
            {
                lot_no = target, status = "RUN", recipe = ReservationRecipe(), next_lot = (object?)null,
            }, retain: true);
            await Wait("line/state", j => Str(j, "lot") == target && Str(j, "run") == "IDLE" &&
                !j.GetProperty("runHold").GetBoolean());
            Assert(R2CommandCount(dir, "MAIN_RUN") == 0 && R2CommandCount(dir, "AUX_RUN") == 0 &&
                R2CommandCount(dir, "FEED") == 0, "First-lot recovery completion must not start production");
        }, start: false, verifyActiveRecipe: true);
        await Wait("line/link", j => LinkIsConnected(j, "R1", false));
    }
    finally
    {
        recoveryInspectionLot = recoveryMarkingLot = null;
    }
}

async Task VerifyAuxClamp()
{
    const string alarmCode = "AUX_CLAMP_UNCONFIRMED";
    foreach (string fixture in new[] { "mark-unknown", "recover", "close-ack-lost", "close-lost", "close-unconfirmed", "open-unconfirmed",
        "reset-close", "reset-open", "reset-after-approval", "operator-pen-confirm" })
    {
        string lot = $"LOT-CLAMP-{fixture}";
        var recipe = new { id = 1, name = "CIRCLE-TEST", version = 1, belt_speed_mm_s = 25,
            @params = new { inspect = new { open_px = 7 }, marking = "CIRCLE" } };
        bool resetFixture = fixture.StartsWith("reset-", StringComparison.Ordinal);
        bool useLotStart = fixture == "recover" || resetFixture;
        await Send("mes/lot", new { lot_no = useLotStart ? null : lot, status = "RUN", recipe,
            next_lot = useLotStart ? new { lot_no = lot, status = "PENDING", recipe } : null }, retain: true);
        await WithFreshLine($"clamp-{fixture}", async dir =>
        {
            string suffix = fixture;
            if (useLotStart)
            {
                string startId = $"clamp-lot-{suffix}";
                await WaitLotStartAllowed(lot);
                await Command(startId, "START_LOT", lot);
                var inspection = await Wait("line/r3/cmd", j => Str(j, "cmd") == "APPLY_RECIPE" && Str(j, "lotNo") == lot);
                var marking = await Wait("line/r5/cmd", j => Str(j, "cmd") == "APPLY_RECIPE" && Str(j, "lotNo") == lot);
                Assert(Str(marking.GetProperty("params"), "marking") == "CIRCLE", "R5 must receive the MES CIRCLE recipe");
                await Send("line/r3/reply", new { cmdId = Str(inspection, "cmdId"), status = "DONE", lotNo = lot,
                    recipeId = 1, recipeVersion = 1 });
                await Send("line/r5/reply", new { cmdId = Str(marking, "cmdId"), status = "DONE", lotNo = lot,
                    recipeId = 1, recipeVersion = 1 });
                await WaitLotActivation(startId, lot);
                recoveryInspectionLot = recoveryMarkingLot = lot;
                await Send("mes/lot", new { lot_no = lot, status = "RUN", recipe, next_lot = (string?)null }, retain: true);
                await SendLotActivated(startId, lot);
                await WaitAck(startId, "DONE");
            }

            if (fixture == "recover")
            {
                var alarm = await Wait("line/alarm", j => HasClampCondition(j, "AUX_CLAMP_OPEN_REQUIRED"));
                var approval = new { alarmId = Str(alarm[0], "alarmId") };
                await Operate("clamp-run-blocked", "RUN", "ERR");
                await Operate("clamp-stale-alarm", "CONFIRM_AUX_CLAMP_OPEN", "ERR", new { alarmId = "old" });
                penParked = false;
                await Wait("line/alarm", j => !HasClampCondition(j, "AUX_CLAMP_OPEN_REQUIRED") &&
                    HasClampCondition(j, "PEN_NOT_PARKED"));
                await Operate("clamp-pen-down", "CONFIRM_AUX_CLAMP_OPEN", "ERR", approval);
                Assert(R2CommandCount(dir, "AUX_CLAMP_OPEN") == 0 && R2CommandCount(dir, "MAIN_RUN") == 0,
                    "An old approval or unparked pen must not move the clamp or belt");
                penParked = true;
                await Wait("line/alarm", j => HasClampCondition(j, "AUX_CLAMP_OPEN_REQUIRED"));
                const string approveId = "clamp-approved";
                var request = new { cmdId = approveId, cmd = "CONFIRM_AUX_CLAMP_OPEN", args = approval,
                    ts = DateTimeOffset.UtcNow, user = "test" };
                await Send("line/cmd", request);
                await WaitAck(approveId, "ACK");
                await Send("line/cmd", request);
                await Operate("clamp-duplicate-different-id", "CONFIRM_AUX_CLAMP_OPEN", "ERR", approval);
                await WaitAck(approveId, "DONE");
                await Send("line/cmd/result/get", new { cmdId = approveId });
                var query = await Wait("line/cmd/result", j => Str(j, "cmdId") == approveId);
                Assert(Str(query, "status") == "DONE" && query.GetProperty("found").GetBoolean() &&
                    R2CommandCount(dir, "AUX_CLAMP_OPEN") == 1 && R2CommandCount(dir, "MAIN_RUN") == 0,
                    "Approval recovery must be queryable and move the clamp once without starting the belt");
                await Wait("line/state", j => Str(j, "run") == "IDLE" && !j.GetProperty("runHold").GetBoolean());
            }
            if (resetFixture)
                await Wait("line/state", j => Str(j, "lot") == lot && Str(j, "run") == "IDLE" &&
                    !j.GetProperty("runHold").GetBoolean());
            await Operate($"clamp-run-{suffix}", "RUN");
            await Fed(1, dir);
            bool markUnknown = fixture == "mark-unknown";
            await Inspect(1, true, failedDies: markUnknown ? ["D2", "D4"] : null);
            string? pickId = Str(await Wait("line/r4/cmd", j => Str(j, "cmd") == "PICK_NG"), "cmdId");
            await Send("line/r4/event", new { type = "RELEASED", cmdId = pickId });
            await Send("line/r4/event", new { type = "CLEAR_AUX", cmdId = pickId });
            await Send("line/r4/reply", new { cmdId = pickId, status = "DONE" });
            string arrivalId = $"clamp-arrival-{suffix}";
            await Send("line/r5/event", new { type = "AUX_AT_MARK", arrivalId, discNo = 1 });
            var before = await Wait("line/r5/cmd", j => Str(j, "cmd") == "CHECK_DISC_STOP" && Str(j, "arrivalId") == arrivalId);
            Assert(R2CommandCount(dir, "AUX_STOP") == 1 && R2CommandCount(dir, "AUX_CLAMP_CLOSE") == 0,
                "The auxiliary belt must stop before the first CAM2 check and before closing the clamp");
            int from = seen.Count;
            await StopConfirmed(before);
            if (fixture is "reset-close" or "reset-after-approval")
            {
                await VerifyClampRemoval(dir, lot, fixture);
                Assert(!seen.Skip(from).Any(row => Str(row.Body, "cmd") == "MARK"),
                    "An interrupted close must not start marking");
                return;
            }
            if (fixture == "close-unconfirmed")
            {
                await Wait("line/alarm", j => j.GetArrayLength() == 1 && Str(j[0], "code") == alarmCode);
                Assert(!seen.Skip(from).Any(row => Str(row.Body, "cmd") is "CHECK_DISC_STOP" or "MARK") &&
                    R2CommandCount(dir, "AUX_CLAMP_CLOSE") == 1 && R2CommandCount(dir, "AUX_RUN") == 1,
                    "An unknown close result must neither repeat the motion nor release marking");
                return;
            }
            var after = await Wait("line/r5/cmd", j => Str(j, "cmd") == "CHECK_DISC_STOP" && Str(j, "arrivalId") == arrivalId);
            Assert(Str(before, "cmdId") != Str(after, "cmdId") && R2CommandCount(dir, "AUX_CLAMP_CLOSE") == 1,
                "The second check must have a fresh ID after one confirmed close");
            await StopConfirmed(before);
            await Checkpoint($"clamp-stale-stop-{suffix}");
            Assert(!seen.Skip(from).Any(row => Str(row.Body, "cmd") == "MARK"),
                "The first stop result cannot authorize marking after closing");
            await StopConfirmed(after);
            string? markId = Str(await Wait("line/r5/cmd", j => Str(j, "cmd") == "MARK"), "cmdId");
            if (fixture == "operator-pen-confirm")
            {
                await VerifyOperatorPenConfirmation(dir, lot, markId!);
                return;
            }
            await Send("line/r5/reply", new { cmdId = markId, status = "DONE" });
            int openCount = fixture == "recover" ? 1 : 0;
            if (markUnknown)
            {
                // 잘못된 값은 결과가 빠진 것으로 본다. 명시적인 UNKNOWN과 같은 명령의 펜 복귀가 필요하다.
                await Send("line/r5/event", new { type = "MARK_VERIFIED", cmdId = markId,
                    results = new[] { new { die = "D2", result = "UNKNOWN" }, new { die = "D4", result = "INVALID" } } });
                await Send("line/r5/event", new { type = "PEN_CLEAR", cmdId = "previous-mark" });
            }
            else
                await Send("line/r5/event", new { type = "MARK_VERIFIED", cmdId = markId,
                    results = new[] { new { die = "D2", result = "OK" } } });
            await Checkpoint($"clamp-await-pen-{suffix}");
            Assert(R2CommandCount(dir, "AUX_CLAMP_OPEN") == openCount && R2CommandCount(dir, "AUX_RUN") == 1,
                "Marking DONE and verification must still wait for the pen to park");
            await Send("line/r5/event", new { type = "PEN_CLEAR", cmdId = markId });
            if (markUnknown)
            {
                await Checkpoint("clamp-await-missing-die-result");
                Assert(R2CommandCount(dir, "AUX_CLAMP_OPEN") == openCount && R2CommandCount(dir, "AUX_RUN") == 1 &&
                    !seen.Skip(from).Any(row => row.Topic == "line/mes/event" && Str(row.Body, "event") == "MARK_RESULT"),
                    "A missing valid result must still hold the clamp and withhold MES marking results");
                await Send("line/r5/event", new { type = "MARK_VERIFIED", cmdId = markId,
                    results = new[] { new { die = "D2", result = "UNKNOWN" }, new { die = "D4", result = "UNKNOWN" } } });
            }
            if (fixture == "reset-open")
            {
                await VerifyClampRemoval(dir, lot, fixture);
                return;
            }
            if (fixture == "open-unconfirmed")
            {
                await Wait("line/alarm", j => j.GetArrayLength() == 1 && Str(j[0], "code") == alarmCode);
                Assert(R2CommandCount(dir, "AUX_CLAMP_OPEN") == 1 && R2CommandCount(dir, "AUX_RUN") == 1,
                    "An unknown open result must prevent discharge and automatic reopen");
                return;
            }
            await Wait("line/mes/event", j => Str(j, "event") == "DISC_COMPLETED" && Str(j, "lotNo") == lot);
            Assert(R2CommandCount(dir, "AUX_CLAMP_OPEN") == openCount + 1 && R2CommandCount(dir, "AUX_RUN") == 2,
                "The auxiliary belt must discharge only after confirmed reopening");
            if (markUnknown)
            {
                var messages = seen.Skip(from).ToArray();
                var marks = messages.Where(row => row.Topic == "line/mes/event" && Str(row.Body, "event") == "MARK_RESULT" &&
                    Str(row.Body, "markRequestId") == markId).Select(row => row.Body).ToArray();
                Assert(marks.Select(j => Str(j, "die")).Order().SequenceEqual(new[] { "D2", "D4" }) &&
                    marks.All(j => Str(j, "result") == "UNKNOWN" && Str(j, "lotNo") == lot) &&
                    messages.Count(row => row.Topic == "line/r5/cmd" && Str(row.Body, "cmd") == "MARK") == 1 &&
                    messages.Any(row => row.Topic == "line/mes/event" && Str(row.Body, "event") == "AUX_DISCHARGED" &&
                        Str(row.Body, "cycleId") == Str(marks[0], "cycleId")),
                    "Explicit UNKNOWN must be recorded per die and discharged without re-marking");
            }

            Task StopConfirmed(JsonElement check) => Send("line/r5/reply",
                new { type = "AUX_DISC_STOPPED", cmdId = Str(check, "cmdId"), arrivalId, stopped = true });
        }, start: false, verifyActiveRecipe: useLotStart, ngExitFixture: "pass", clampFixture: fixture);
        await Wait("line/link", j => LinkIsConnected(j, "R1", false));
        recoveryInspectionLot = recoveryMarkingLot = null;
    }

    async Task VerifyClampRemoval(string dir, string lot, string fixture)
    {
        const string openRequired = "AUX_CLAMP_OPEN_REQUIRED";
        var alarm = (await Wait("line/alarm", j => HasClampCondition(j, openRequired)))[0];
        string? alarmId = Str(alarm, "alarmId");
        string? cycleId = Str(alarm, "cycleId");
        Assert(!string.IsNullOrWhiteSpace(cycleId), "The clamp alarm must identify the original wafer");
        var removal = new { cycleId };
        int resumePoint = seen.Count;
        await Operate("clamp-remove-before-open", "DISC_REMOVED", "ERR", removal);
        await Operate("clamp-reset-approve", "CONFIRM_AUX_CLAMP_OPEN", args: new { alarmId });
        if (fixture == "reset-after-approval")
        {
            var previousId = alarmId;
            var renewed = (await Wait("line/alarm", j => HasClampCondition(j, openRequired) &&
                Str(j[0], "alarmId") != previousId))[0];
            alarmId = Str(renewed, "alarmId");
            Assert(!string.IsNullOrWhiteSpace(alarmId) && Str(renewed, "cycleId") == cycleId,
                "A second loss after approval must use a new alarm ID but retain the original wafer");
            await Operate("clamp-prior-alarm-id", "CONFIRM_AUX_CLAMP_OPEN", "ERR", new { alarmId = previousId });
            await Operate("clamp-remove-after-second-reset", "DISC_REMOVED", "ERR", removal);
            await Operate("clamp-renewed-approval", "CONFIRM_AUX_CLAMP_OPEN", args: new { alarmId });
        }

        await Operate("clamp-run-before-removal", "RUN", "ERR");
        string r2Reapply = $"\"kind\":\"active-recipe-apply\",\"entry\":{{\"device\":\"r2\",\"lotNo\":\"{lot}\"";
        Assert(LogOccurrenceCount(dir, r2Reapply) == 0,
            "R2 recipe must not be applied while the clamp wafer is still tracked");
        await Operate("clamp-wrong-cycle", "DISC_REMOVED", "ERR", new { cycleId = "other-cycle" });
        // R1-41: CAM2가 아직 원판을 보고 있으면 기록 전에 거부하고, 제거 기록도 만들지 않는다.
        await Operate("clamp-remove-still-seen", "DISC_REMOVED", "ERR", removal,
            "CAM2 마킹 구역에 원판 있음 · 원판을 제거한 뒤 다시 확인하세요.");
        Assert(!seen.Skip(resumePoint).Any(row => row.Topic == "line/mes/event" && Str(row.Body, "event") == "DISC_REMOVED"),
            "A wafer still seen by CAM2 must not be recorded as removed");
        string? clampArrival = Str(seen.Last(row => row.Topic == "line/r5/event" && Str(row.Body, "type") == "AUX_AT_MARK").Body, "arrivalId");
        await Send("line/r5/event", new { type = "AUX_EMPTY", arrivalId = "another-arrival" });
        await Operate("clamp-remove-other-empty", "DISC_REMOVED", "ERR", removal,
            "CAM2 마킹 구역에 원판 있음 · 원판을 제거한 뒤 다시 확인하세요.");
        // R5가 다시 켜져 새 도착 ID로 계속 점유를 보고하면 고정부 제거를 거부한다(1장 운전).
        r5AuxReported = true;
        r5AuxOccupied = true;
        r5AuxArrival = "cam2-after-r5-restart";
        await Wait("line/r5/cmd", j => Str(j, "cmd") == "STATE?");
        await Checkpoint("clamp-r5-restarted");
        await Operate("clamp-remove-r5-restarted", "DISC_REMOVED", "ERR", removal,
            "CAM2 마킹 구역에 원판 있음 · 원판을 제거한 뒤 다시 확인하세요.");
        r5AuxOccupied = false;
        r5AuxArrival = null;
        await Wait("line/r5/cmd", j => Str(j, "cmd") == "STATE?");
        await Checkpoint("clamp-r5-empty");
        await Send("line/r5/event", new { type = "AUX_EMPTY", arrivalId = clampArrival });
        // R1-40: 고정부 제거도 미완료 목록 저장이 실패하면 ERR, 같은 처리 건 재시도로 끝내며 기록은 한 번.
        string clampListBlock = Path.Combine(Directory.GetDirectories(Path.Combine(dir, "mes-pending")).Single(), "line-clearance.state.tmp");
        Directory.CreateDirectory(clampListBlock);
        await Operate("clamp-remove-list-failed", "DISC_REMOVED", "ERR", removal,
            "미완료 원판 목록을 R1 로컬 파일에 저장하지 못했습니다. 저장 공간·쓰기 권한을 확인한 뒤 같은 원판으로 다시 확인하세요.");
        Directory.Delete(clampListBlock);
        await Operate("clamp-remove", "DISC_REMOVED", args: removal);
        bool IsRemoval(JsonElement j) => Str(j, "event") == "DISC_REMOVED" && Str(j, "cycleId") == cycleId;
        var saved = seen.Skip(resumePoint).FirstOrDefault(row => row.Topic == "line/mes/event" && IsRemoval(row.Body)).Body;
        if (saved.ValueKind == JsonValueKind.Undefined)
            saved = await Wait("line/mes/event", IsRemoval);
        Assert(Str(saved, "lotNo") == lot && Str(saved, "eventId") == $"{cycleId}-DISC_REMOVED",
            "Removal must retain the wafer's original lot and a stable event ID");
        await Operate("clamp-remove", "DISC_REMOVED", args: removal);
        await Operate("clamp-remove-new-id", "DISC_REMOVED", "ERR", removal);
        bool IsRecovered(JsonElement j) => Str(j, "run") == "IDLE" && !j.GetProperty("runHold").GetBoolean();
        if (!seen.Skip(resumePoint).Any(row => row.Topic == "line/state" && IsRecovered(row.Body)))
            await Wait("line/state", IsRecovered);
        Assert(LogOccurrenceCount(dir, r2Reapply) == 1 &&
            R2CommandCount(dir, "MAIN_RUN") == 1 && R2CommandCount(dir, "AUX_RUN") == 1 &&
            seen.Skip(resumePoint).Count(row => row.Topic == "line/mes/event" && Str(row.Body, "event") == "DISC_REMOVED") == 1 &&
            !seen.Skip(resumePoint).Any(row => row.Topic == "line/mes/event" &&
                Str(row.Body, "event") is "AUX_DISCHARGED" or "AUX_EMPTY" or "DISC_COMPLETED"),
            "Only one operator removal and one R2 reapply should occur, with no discharge or automatic restart");
        await Operate("clamp-run-after-restore", "RUN");
        await Fed(2, dir);
    }

    async Task VerifyOperatorPenConfirmation(string dir, string lot, string markId)
    {
        const string penRequired = "AUX_CLAMP_PEN_CONFIRM_REQUIRED";
        const string removalRequired = "AUX_CLAMP_REMOVAL_REQUIRED";
        markingReady = penParked = false;
        busyMarkId = markId;
        expectRobotAlarm = true;
        int since = seen.Count;
        await Send("line/r5/reply", new { cmdId = markId, status = "ERR", reason = "test mark failure", penClear = false });
        var alarm = (await Wait("line/alarm", j => HasClampCondition(j, "PEN_NOT_PARKED")))[0];
        string? alarmId = Str(alarm, "alarmId");
        string? cycleId = Str(alarm, "cycleId");
        Assert(cycleId is not null, "The manual confirmation must identify the marking wafer");
        var approval = new { alarmId, penParkConfirmed = "true" };
        await Operate("operator-pen-mark-active", "CONFIRM_AUX_CLAMP_OPEN", "ERR", approval);

        markCommandReported = false;
        await Wait("line/r5/cmd", j => Str(j, "cmd") == "STATE?");
        await Checkpoint("operator-pen-missing-active-id");
        await Operate("operator-pen-id-missing", "CONFIRM_AUX_CLAMP_OPEN", "ERR", approval);
        markCommandReported = true;
        busyMarkId = null;
        await Wait("line/alarm", j => HasClampCondition(j, penRequired));
        await Operate("operator-pen-legacy", "CONFIRM_AUX_CLAMP_OPEN", "ERR", new { alarmId });
        await Operate("operator-pen-before-open", "DISC_REMOVED", "ERR", new { cycleId });
        Assert(R2CommandCount(dir, "AUX_CLAMP_OPEN") == 0, "Missing confirmation or an active mark must hold the clamp");

        await Operate("operator-pen-open", "CONFIRM_AUX_CLAMP_OPEN", args: approval);
        if (!seen.Skip(since).Any(row => row.Topic == "line/alarm" && HasClampCondition(row.Body, removalRequired)))
            await Wait("line/alarm", j => HasClampCondition(j, removalRequired));
        await Operate("operator-pen-open", "CONFIRM_AUX_CLAMP_OPEN", args: approval);
        await Operate("operator-pen-repeat", "CONFIRM_AUX_CLAMP_OPEN", "ERR", approval);
        await Operate("operator-pen-wrong-cycle", "DISC_REMOVED", "ERR", new { cycleId = "other-cycle" });

        // 열기 뒤 새 마킹 동작이 보고되면 이 원판의 작업자 확인도 다시 받아야 한다.
        busyMarkId = "new-mark";
        var renewed = (await Wait("line/alarm", j => j.GetArrayLength() == 1 && Str(j[0], "alarmId") != alarmId))[0];
        await Operate("operator-pen-stale-removal", "DISC_REMOVED", "ERR", new { cycleId });
        await Operate("operator-pen-stale-alarm", "CONFIRM_AUX_CLAMP_OPEN", "ERR", approval);
        busyMarkId = null;
        await Wait("line/alarm", j => HasClampCondition(j, penRequired));
        await Operate("operator-pen-reconfirm", "CONFIRM_AUX_CLAMP_OPEN",
            args: new { alarmId = Str(renewed, "alarmId"), penParkConfirmed = "true" });

        // 현장 펜 확인은 고정부 승인에만 사용한다. 원판 제거 전 CAM2 비움 확인은 별도로 필요하다.
        r5AuxReported = true;
        r5AuxOccupied = null;
        await Wait("line/r5/cmd", j => Str(j, "cmd") == "STATE?");
        await Checkpoint("operator-pen-cam2-unknown");
        await Operate("operator-pen-remove-unknown", "DISC_REMOVED", "ERR", new { cycleId },
            "CAM2 점유를 확인할 수 없습니다. R5 영상 상태를 확인한 뒤 다시 확인하세요.");
        // CAM2가 응답 가능한 상태로 돌아와도 펜은 자동 대기 확인되지 않은 상황을 사용한다.
        markingHealthy = true;
        r5AuxOccupied = true;
        r5AuxArrival = lastAuxArrival;
        await Wait("line/r5/cmd", j => Str(j, "cmd") == "STATE?");
        await Checkpoint("operator-pen-cam2-occupied");
        await Operate("operator-pen-remove-occupied", "DISC_REMOVED", "ERR", new { cycleId },
            "CAM2 마킹 구역에 원판 있음 · 원판을 제거한 뒤 다시 확인하세요.");
        Assert(!seen.Skip(since).Any(row => row.Topic == "line/mes/event" && Str(row.Body, "event") == "DISC_REMOVED"),
            "Manual pen confirmation must not bypass the CAM2 removal check");
        r5AuxOccupied = false;
        r5AuxArrival = null;
        await Wait("line/r5/cmd", j => Str(j, "cmd") == "STATE?");
        await Checkpoint("operator-pen-cam2-empty");
        await Operate("operator-pen-remove", "DISC_REMOVED", args: new { cycleId });
        await Operate("operator-pen-remove", "DISC_REMOVED", args: new { cycleId });
        await Operate("operator-pen-run-unready", "RUN", "ERR");
        bool IsRemoval(JsonElement j) => Str(j, "event") == "DISC_REMOVED" && Str(j, "cycleId") == cycleId;
        if (!seen.Skip(since).Any(row => row.Topic == "line/mes/event" && IsRemoval(row.Body)))
            await Wait("line/mes/event", IsRemoval);
        Assert(seen.Skip(since).Count(row => row.Topic == "line/mes/event" && IsRemoval(row.Body) &&
                Str(row.Body, "lotNo") == lot && Str(row.Body, "eventId") == $"{cycleId}-DISC_REMOVED") == 1 &&
            !seen.Skip(since).Any(row => row.Topic == "line/mes/event" && Str(row.Body, "event") == "AUX_DISCHARGED") &&
            R2CommandCount(dir, "AUX_CLAMP_OPEN") == 1 && R2CommandCount(dir, "MAIN_RUN") == 1 &&
            R2CommandCount(dir, "AUX_RUN") == 1,
            "The original cycle must be removed once, with no reopen, discharge or restart");
    }

    static bool HasClampCondition(JsonElement alarms, string code) =>
        alarms.GetArrayLength() == 1 && Str(alarms[0], "code") == "AUX_CLAMP_UNCONFIRMED" &&
        alarms[0].TryGetProperty("clearBlockReasons", out var reasons) &&
        reasons.EnumerateArray().Any(reason => Str(reason, "code") == code);
}

async Task VerifyNgExitSensor()
{
    foreach (string fixture in new[] { "pass", "reset" })
    {
        string lot = $"LOT-NG-IR-{fixture}";
        await SendLot(lot);
        await WithFreshLine($"ng-exit-ir-{fixture}", async dir =>
        {
            await Fed(1, dir);
            await Inspect(1, true);
            var pick = await Wait("line/r4/cmd", j => Str(j, "cmd") == "PICK_NG");
            string? pickId = Str(pick, "cmdId");
            await Send("line/r4/event", new { type = "RELEASED", cmdId = pickId });
            await Send("line/r4/event", new { type = "CLEAR_AUX", cmdId = pickId });
            await Send("line/r4/reply", new { cmdId = pickId, status = "DONE" });
            const string arrivalId = "ng-ir-arrival";
            await Send("line/r5/event", new { type = "AUX_AT_MARK", arrivalId, discNo = 1 });
            var stop = await Wait("line/r5/cmd", j => Str(j, "cmd") == "CHECK_DISC_STOP");
            await Send("line/r5/reply", new { type = "AUX_DISC_STOPPED", cmdId = Str(stop, "cmdId"), arrivalId, stopped = true });
            var mark = await Wait("line/r5/cmd", j => Str(j, "cmd") == "MARK");
            string? markId = Str(mark, "cmdId");
            expectRobotAlarm = fixture == "reset";
            int start = seen.Count;
            await Send("line/r5/reply", new { cmdId = markId, status = "DONE" });
            await Send("line/r5/event", new { type = "MARK_VERIFIED", cmdId = markId, results = new[] { new { die = "D2", result = "OK" } } });
            await Send("line/r5/event", new { type = "PEN_CLEAR", cmdId = markId });
            // 신형 R2 실행에서는 R5의 예전 수거 응답만으로 완료할 수 없다.
            await Send("line/r5/event", new { type = "AUX_DISCHARGED", arrivalId });
            await Send("line/r5/event", new { type = "AUX_EMPTY", arrivalId });
            if (fixture == "reset")
            {
                var alarm = (await Wait("line/alarm", j => j.GetArrayLength() == 1 &&
                    Str(j[0], "code") == "AUX_DISCHARGE_UNCONFIRMED"))[0];
                await Checkpoint("ng-exit-stopped");
                // 알람 정지는 공정 명령 로그를 거치지 않으므로 R2가 확인한 출력 OFF를 본다.
                var stopped = await ReadRetained("line/state", "line/equip/auxbelt");
                Assert(Str(stopped["line/state"], "run") == "ALARM" &&
                    Str(stopped["line/equip/auxbelt"], "sub") == "펄스 출력 꺼짐",
                    "The counter alarm must confirm that the auxiliary belt is stopped");
                Assert(R2CommandCount(dir, "AUX_RUN") == 2 &&
                    !seen.Skip(start).Any(row => row.Topic == "line/mes/event" &&
                        Str(row.Body, "event") == "AUX_DISCHARGED" && Str(row.Body, "lotNo") == lot),
                    "A reset exit counter must stop the auxiliary belt without recording discharge");
                var recovery = new { cycleId = Str(alarm, "cycleId"), alarmId = Str(alarm, "alarmId") };
                await Operate("ng-exit-ack", "ALARM_ACK", args: new { alarmId = recovery.alarmId });
                await WaitRobotPoll("ng-exit-device-states");
                await Operate("ng-exit-wrong-cycle", "CONFIRM_AUX_DISCHARGE", "ERR", new { cycleId = "wrong", recovery.alarmId });
                await Operate("ng-exit-manual", "CONFIRM_AUX_DISCHARGE", args: recovery);
                var confirmed = seen.Last(row => row.Topic == "line/mes/event" && Str(row.Body, "event") == "AUX_DISCHARGE_CONFIRMED").Body;
                Assert(Str(confirmed, "lotNo") == lot && Str(confirmed, "cycleId") == recovery.cycleId,
                    "Operator collection confirmation must record the original wafer and lot");
                await Operate("ng-exit-manual", "CONFIRM_AUX_DISCHARGE", args: recovery);
                await Checkpoint("ng-exit-no-duplicate");
                Assert(seen.Skip(start).Count(row => row.Topic == "line/mes/event" &&
                    Str(row.Body, "event") == "AUX_DISCHARGE_CONFIRMED" && Str(row.Body, "lotNo") == lot) == 1,
                    "Repeating an operator confirmation must not double-count a collection");
            }
            else
            {
                await Wait("line/mes/event", j => Str(j, "event") == "DISC_COMPLETED" && Str(j, "lotNo") == lot);
                Assert(seen.Skip(start).Count(row => row.Topic == "line/mes/event" &&
                    Str(row.Body, "event") == "AUX_DISCHARGED" && Str(row.Body, "lotNo") == lot) == 1 &&
                    seen.Skip(start).Any(row => row.Topic == "line/mes/event" &&
                    Str(row.Body, "event") == "AUX_EMPTY" && Str(row.Body, "lotNo") == lot),
                    "Exactly one discharge and independent auxiliary clearance must be recorded");
            }
        }, ngExitFixture: fixture);
        await Wait("line/link", j => LinkIsConnected(j, "R1", false));
    }
}

async Task WaitLotActivation(string id, string lotNo)
{
    var command = await Wait("line/mes/lot/activate", j => Str(j, "cmdId") == id);
    Assert(Str(command, "cmd") == "ACTIVATE_LOT" && Str(command, "lotNo") == lotNo &&
        command.GetProperty("recipeId").GetInt32() == 1 && command.GetProperty("recipeVersion").GetInt32() == 1 &&
        !seen.Any(row => row.Topic == "line/mes/cmd" && Str(row.Body, "cmd") == "LOT_ACTIVATE"),
        "R6 activation contract requires its new topic, message name, lot and recipe identity");
}

Task SendLotActivated(string id, string lotNo, bool again = false) => Send("mes/line/lot/activate/result", new
    { cmdId = id, status = "DONE", lotNo, recipeId = 1, recipeVersion = 1, again });

Task Command(string cmdId, string cmd, string? lotNo = null) => Send("line/cmd", new
    { cmdId, cmd, ts = DateTimeOffset.UtcNow, user = "test", args = lotNo is null ? null : new { lotNo } });
Task ConfirmRecovery(string cmdId, string recoveryId) => Send("line/cmd", new
    { cmdId, cmd = "CONFIRM_RESTART_RECOVERY", ts = DateTimeOffset.UtcNow, user = "test", args = new { recoveryId } });
// 실제 WPF처럼 대기 로트 표시와 착수 가능 여부가 함께 갱신된 뒤에 요청한다.
Task<JsonElement> WaitLotStartAllowed(string lot) => Wait("line/state", j => Str(j, "nextLot") == lot &&
    j.GetProperty("startLotAllowed").GetBoolean());

Task<JsonElement> WaitAck(string id, string status) => Wait("line/cmd/ack", p => Str(p, "cmdId") == id && Str(p, "status") == status);
Task<JsonElement> WaitMes(string id, string result) => Wait("line/mes/cmd/result", p => Str(p, "cmdId") == id && Str(p, "result") == result);
async Task DockAccess(string jobId, string requestId, string dock, bool granted, string? position = null)
{
    await Send("agv/line/dock/request", new { type = "DOCK_ACCESS_REQUEST", jobId, requestId, dock,
        resume = position is not null, dockPosition = position });
    var reply = await Wait("line/agv/dock/reply", j => Str(j, "requestId") == requestId && Str(j, "jobId") == jobId);
    Assert(Str(reply, "type") == "DOCK_ACCESS_RESULT" && Str(reply, "dock") == dock &&
        reply.GetProperty("granted").GetBoolean() == granted, "Unexpected dock permission: " + reply);
}
Task SendLot(string lot, string recipe = "STD", int version = 1) =>
    Send("mes/lot", new { lot_no = lot, status = "RUN", recipe = new { name = recipe, version } }, retain: true);
Task SendReservation(string? lot, string? nextLot, int activeRecipeId = 1, string? legacyNextLot = null, bool fullActiveRecipe = false,
    decimal pendingBeltSpeed = 35) =>
    Send("mes/lot", new
    {
        lot_no = lot, status = "RUN", recipe = fullActiveRecipe
            ? (object)new { id = activeRecipeId, name = "STD", version = 1, belt_speed_mm_s = 32,
                @params = new { inspect = new { open_px = 5 }, marking = "OLD_DOT" } }
            : new { id = activeRecipeId, name = "STD", version = 1 },
        next_lot = PendingLot(nextLot, pendingBeltSpeed),
        next = PendingLot(legacyNextLot, pendingBeltSpeed),
    }, retain: true);
static object? PendingLot(string? lotNo, decimal beltSpeed = 35) => lotNo is null ? null : new
        {
            lot_no = lotNo, status = "PENDING",
            recipe = ReservationRecipe(beltSpeed),
        };
static object ReservationRecipe(decimal beltSpeed = 35) => new
    { id = 1, name = "STD", version = 1, belt_speed_mm_s = beltSpeed, @params = new { inspect = new { open_px = 7 }, marking = "DOT" } };

async Task Send(string topic, object payload, bool retain = false)
{
    var message = JsonSerializer.SerializeToNode(payload);
    if (topic == "line/r5/event" && message is JsonObject sentEvent && sentEvent["type"]?.GetValue<string>() == "AUX_AT_MARK")
        lastAuxArrival = sentEvent["arrivalId"]?.GetValue<string>();
    if (topic == "mes/line/cmd" && message is JsonObject request &&
        request["cmd"]?.GetValue<string>() == "HOLD_DISC" && !request.ContainsKey("r1ConnectionId"))
    {
        // 모의 R6도 현재 R1 연결에서 만든 재검 요청임을 함께 보낸다.
        var links = (await ReadRetained("line/link"))["line/link"];
        var r1 = links.EnumerateArray().Single(row => Str(row, "owner") == "R1");
        request["r1ConnectionId"] = Str(r1, "r1ConnectionId") ?? throw new InvalidOperationException("R1 connection ID missing");
    }
    await client.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(topic).WithRetainFlag(retain)
        .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).WithPayload(message!.ToJsonString()).Build(), token);
}
async Task<Dictionary<string, JsonElement>> ReadRetained(params string[] topics)
{
    using var reconnect = factory.CreateMqttClient();
    var retained = Channel.CreateUnbounded<(string Topic, JsonElement Body)>();
    reconnect.ApplicationMessageReceivedAsync += evt =>
    {
        var message = evt.ApplicationMessage;
        if (message.Retain)
        {
            using var json = JsonDocument.Parse(message.Payload.ToArray());
            retained.Writer.TryWrite((message.Topic, json.RootElement.Clone()));
        }
        return Task.CompletedTask;
    };
    await reconnect.ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", port).Build(), token);
    var subscriptions = factory.CreateSubscribeOptionsBuilder();
    foreach (string topic in topics)
        subscriptions.WithTopicFilter(topic);
    await reconnect.SubscribeAsync(subscriptions.Build(), token);
    var snapshots = new Dictionary<string, JsonElement>();
    while (snapshots.Count < topics.Length)
    {
        var msg = await retained.Reader.ReadAsync(token);
        snapshots[msg.Topic] = msg.Body;
    }
    return snapshots;
}

static bool LinkIsConnected(JsonElement links, string owner, bool connected) =>
    links.ValueKind == JsonValueKind.Array && links.EnumerateArray().Any(row => Str(row, "owner") == owner
        && row.TryGetProperty("connected", out var value) &&
        value.ValueKind == (connected ? JsonValueKind.True : JsonValueKind.False));

static string? Str(JsonElement j, string k) =>
    j.ValueKind == JsonValueKind.Object && j.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
static double Uptime(JsonElement body) => body.GetProperty("uptimeSec").GetDouble();
static bool HasCounters(JsonElement body, int input, int ok, int ng, int unknown) =>
    body.GetProperty("input").GetInt32() == input && body.GetProperty("ok").GetInt32() == ok &&
    body.GetProperty("ng").GetInt32() == ng && body.GetProperty("unknown").GetInt32() == unknown;
static bool HasDiscPosition(JsonElement list, int disc, string location, double pos, string result) =>
    list.EnumerateArray().Any(row => row.GetProperty("disc").GetInt32() == disc &&
        Str(row, "location") == location && row.GetProperty("pos").GetDouble() == pos && Str(row, "result") == result);
static bool HasPallet(JsonElement snapshot, string dock, string state, params int?[] slots)
{
    var pallet = snapshot.GetProperty("pallets").EnumerateArray().Single(row => Str(row, "dock") == dock);
    return Str(pallet, "state") == state &&
        pallet.GetProperty("slots").EnumerateArray().Select(slot => slot.ValueKind == JsonValueKind.Null
            ? (int?)null : slot.GetInt32()).SequenceEqual(slots);
}
static bool HasSlotStates(JsonElement snapshot, string dock, params string[] states)
{
    var pallet = snapshot.GetProperty("pallets").EnumerateArray().Single(row => Str(row, "dock") == dock);
    return pallet.TryGetProperty("slotStates", out var slots) &&
        slots.EnumerateArray().Select(slot => slot.GetString()).SequenceEqual(states);
}
static void Assert(bool check, string message) { if (!check) throw new Exception(message); }
