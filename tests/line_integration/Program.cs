using System.Buffers;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using MQTTnet;
using MQTTnet.Protocol;
using MQTTnet.Server;

int port = 21884;
const string cursor = "sim-CAM1";
// 순차·도크 재시작·동시 운전은 각각 새 프로세스에서 상태 조회를 기다린다.
using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(120));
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
string? busyMarkId = null;
bool cam1Busy = false;
bool cam1Responds = true;
bool robotResponds = true;
bool robotHealthy = true;
bool robotReady = true;
bool expectRobotAlarm = false;
string? robotBusyId = null;
string? unconfirmedEventId = null;
string? conflictEventId = null;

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
info.Environment["R1_LOG_DIR"] = logDir;
info.Environment["R1_MES_PENDING_DIR"] = pendingDir;
info.Environment.Remove("R1_MQTT_USERNAME");
info.Environment.Remove("R1_MQTT_PASSWORD");
using var process = Process.Start(info)!;
var stdout = process.StandardOutput.ReadToEndAsync();
var stderr = process.StandardError.ReadToEndAsync();
bool passed = false;

try
{
    await Wait("line/equip/cam1", j => Str(j, "sub") == "검사 대기");
    Assert(seen.Count(x => x.Topic == "line/state" && Str(x.Body, "run") == "IDLE") == 1, "initial IDLE");
    for (int i = 1; i <= 4; i++)
        await Send("line/r4/event", new { type = "SLOT_STATE", slot = $"A{i}", state = "EMPTY", palletPresent = true });
    await Send("line/r4/event", new { type = "SLOT_STATE", slot = "B1", state = "EMPTY", palletPresent = true });
    await Wait("line/equip/marking", j => Str(j, "sub") == "마킹 대기");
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
        }
        else
        {
            await Inspect(disc, false);
            if (disc == 1)
                runId = Str(await Wait("line/mes/event", j => Str(j, "event") == "INSPECTION_RESULT"), "runId");
        }
        if (disc == 1)
        {
            await Checkpoint("pick-blocked");
            Assert(!seen.Any(x => x.Topic == "line/r4/cmd" && Str(x.Body, "cmd") == "PICK_OK"),
                "A healthy R4 that is not ready must wait for a new pickup");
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
        }
        await Send("line/r4/event", new { type = "SLOT_VERIFIED", cmdId = id, slot = $"A{disc}", state = "OCCUPIED", angleResult = disc == 3 ? "NG" : "OK" });
        await Send("line/r4/reply", new { cmdId = id, status = "DONE" });
        robotBusyId = null;
        var placed = await Wait("line/event", j => Str(j, "type") == "PLACED");
        Assert(placed.GetProperty("disc").GetInt32() == disc && Str(placed, "to") == $"팔레트 A-{disc}", "WPF pallet destination");
    }
    var swap = await Wait("line/mes/cmd", j => Str(j, "cmd") == "SWAP_REQUEST");
    Assert(Str(swap, "dock") == "A", "full A dock swap");
    string jobId = Str(swap, "jobId")!;
    await Send("mes/line/reply", new { type = "SWAP_DONE", dock = "A", jobId, fullRemoved = true, emptyPlaced = true });
    await Checkpoint("dock-completion-before-grant");
    Assert(!seen.Any(row => row.Topic == "line/event" && Str(row.Body, "type") == "AGV_SWAP"),
        "A swap completion before dock permission must not release the reservation");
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
        Str(wpfDie, "state") == "NG" && wpfDie.GetProperty("xMm").GetDouble() == 5.25,
        "WPF must receive the inspection and die coordinates in its event format");
    await Send("mes/line/cmd", new { cmdId = "M-in-motion-5", cmd = "HOLD_DISC", runId, discNo = 5 });
    await WaitMes("M-in-motion-5", "IN_MOTION");
    await SendLot("LOT-B", "SLOW", 2);
    await Wait("line/event", j => Str(j, "type") == "ALARM" && Str(j, "level") == "WARN");
    var beforeDrain = await ReadRetained("line/state");
    Assert(Str(beforeDrain["line/state"], "lot") == "LOT-A" &&
        Str(beforeDrain["line/state"], "recipe") == "STD" && R2CommandCount(logDir, "MAIN_STOP") == 0,
        "A new MES lot cannot change the active NG recipe or stop the line");
    await Command("W2", "DRAIN");
    await WaitAck("W2", "ACK");
    await WaitAck("W2", "DONE");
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
    await Send("line/r5/event", new { type = "AUX_EMPTY", arrivalId = "mark-arrival" });
    await Wait("line/event", j => Str(j, "type") == "BINNED" && j.GetProperty("disc").GetInt32() == 5 && Str(j, "detail") == "마킹 성공");
    await Wait("line/mes/event", j => Str(j, "event") == "SEPARATE_FAILED" && Str(j, "holdId") == "M-in-motion-5");
    await WaitMes("M-in-motion-5", "ALREADY_FINISHED");
    await Checkpoint("drain-waits-for-robot");
    Assert(!seen.Any(x => x.Topic == "line/event" && Str(x.Body, "type") == "DRAIN_DONE"),
        "Drain must wait for the R4 result even when the NG wafer reached the bin");
    await Send("line/r4/reply", new { cmdId = pickId, status = "DONE" });
    await Wait("line/state", j => Str(j, "run") == "IDLE" && Str(j, "lot") == "LOT-B" &&
        Str(j, "recipe") == "SLOW" && j.GetProperty("recipeVersion").GetInt32() == 2);
    await Wait("line/event", j => Str(j, "type") == "DRAIN_DONE");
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
    // 빈 슬롯이 있어도 투입을 막아 둔 상태에서 일시정지와 알람 확인을 따로 시험한다.
    allowFeed = false;
    await Wait("line/r3/cmd", j => Str(j, "cmd") == "STATE?");
    await Command("W3", "RUN");
    await WaitAck("W3", "ACK");
    await WaitAck("W3", "DONE");
    await Command("W4", "PAUSE");
    await WaitAck("W4", "ACK");
    await WaitAck("W4", "DONE");
    Assert(seen.Any(x => x.Topic == "line/state" && Str(x.Body, "run") == "PAUSED"), "pause state");
    await Send("mes/lot", new { lot_no = (string?)null }, retain: true);
    await Wait("line/state", j => Str(j, "run") == "PAUSED" && Str(j, "lot") == "");
    await Command("W-closed-lot", "RUN");
    await WaitAck("W-closed-lot", "ERR");
    await SendLot("LOT-C");
    await Wait("line/state", j => Str(j, "run") == "PAUSED" && Str(j, "lot") == "LOT-C");
    await Command("W5", "RUN");
    await WaitAck("W5", "DONE");
    markingReady = false;
    var alarms = await Wait("line/alarm", j => j.ValueKind == JsonValueKind.Array && j.GetArrayLength() == 1);
    var alarm = alarms[0];
    string alarmId = alarm.GetProperty("alarmId").GetString()!;
    Assert(Str(alarm, "level") == "ALARM" && Str(alarm, "code") == "COMM_LOST"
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
    await WaitAck("W6", "ERR");
    Assert(seen.Any(x => x.Topic == "line/event" && Str(x.Body, "type") == "OPERATOR"
        && Str(x.Body, "alarmId") == alarmId && Str(x.Body, "user") == "test"), "alarm ACK history");
    var snapshots = await ReadRetained("line/alarm", "line/equip/feeder", "line/equip/mainbelt", "line/link");
    Assert(Str(snapshots["line/alarm"][0], "alarmId") == alarmId &&
        Str(snapshots["line/equip/feeder"], "state") == "IDLE" &&
        Str(snapshots["line/equip/mainbelt"], "state") == "IDLE", "WPF reconnect retained snapshots");
    var links = snapshots["line/link"];
    Assert(LinkIsConnected(links, "R1", true) && LinkIsConnected(links, "R2", true) && LinkIsConnected(links, "R5", true),
        "R1/R2 link missing or R5 not-ready response was treated as a disconnection");
    Assert(seen.Count(x => x.Topic == "line/event" && Str(x.Body, "type") == "PLACED") == 5 &&
        !seen.Any(x => x.Topic == "line/event" && Str(x.Body, "type") == "DISC_COMPLETED"), "WPF completion events were duplicated");
    Assert(FeedCount() == 5, "pause and alarm did not start a feed");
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
    await VerifyOkLotChange();
    await VerifyDockRecovery(jobId, dockScope, dockState);
    await VerifyConcurrentMarking();
    await VerifyConcurrentNgQueue();
    await VerifyLotStartRestart();
    await VerifyRepeatedDiscHold();
    Console.WriteLine("PASS integrated MQTT: link snapshots, device reply expiry, retained R1 LWT");
    Console.WriteLine("PASS integrated MQTT: PAUSE, R5 readiness loss, ALARM_ACK while active");
    Console.WriteLine("PASS integrated MQTT: RUN dedup, 4 OK, AGV swap, NG mark, 5 MES completions, DRAIN/result");
    Console.WriteLine("PASS integrated MQTT: older-lot and legacy MES events replay unchanged after restart under a new lot");
    Console.WriteLine("PASS integrated MQTT: MES conflict is logged, retained on disk and excluded from retransmission");
    Console.WriteLine("PASS integrated MQTT: MES holds at the pickup station, releases once, and leaves active transfer running");
    Console.WriteLine("PASS integrated MQTT: R4 standby gate, matching busy pickup, stale or wrong query ID, mismatched pickup, unhealthy and expired state");
    Console.WriteLine("PASS integrated MQTT: R5 retries only the missing die once, waits for PEN_CLEAR, and requires discharge and empty-belt reports");
    Console.WriteLine("PASS integrated MQTT: CAM1 inspection payloads align with the MES and WPF consumers");
    Console.WriteLine("PASS integrated MQTT: retained MES lot, no-lot RUN rejection, OK/NG completion before a lot change");
    Console.WriteLine("PASS integrated MQTT: reserved lot display, no RUN on reservation alone, current lot retained through cancellation");
    Console.WriteLine("PASS integrated MQTT: START_LOT waits for matched device and MES results, does not start the belt, blocks RUN after failure");
    Console.WriteLine("PASS integrated MQTT: dock permission correlates job and request IDs, blocks unknown resume and restores reservation on restart");
    Console.WriteLine("PASS integrated MQTT: matching AGV delay warns WPF without releasing the dock and clears after completion");
    Console.WriteLine("PASS integrated MQTT: independent two-wafer mode, healthy busy R3/R5, and drain waits for both wafers");
    Console.WriteLine("PASS integrated MQTT: two NG wafers share the marking section one at a time");
    Console.WriteLine("PASS integrated MQTT: rejected lot start blocks belt after R1 restart until matching recipe and active lot are confirmed");
    Console.WriteLine("PASS integrated MQTT: confirmed feed and placement use MES event names, repeated disc numbers are held by cycle ID");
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
        bool IsRestoredQuery(JsonElement body) => Str(body, "cmd") == "SWAP_STATUS?" && Str(body, "jobId") == jobId;
        if (!seen.Any(row => row.Topic == "line/mes/cmd" && IsRestoredQuery(row.Body)))
            await Wait("line/mes/cmd", IsRestoredQuery);
        await Command("dock-recovery-blocks-run", "RUN");
        await WaitAck("dock-recovery-blocks-run", "ERR");
        await DockAccess(jobId, "dock-initial", "A", granted: false);
        await WaitRobotPoll("dock-recovered-robot-standby");
        await DockAccess(jobId, "dock-recovery-new", "A", granted: true, position: "OUTSIDE");
        await Send("mes/line/reply", new { type = "SWAP_DONE", jobId, dock = "A", fullRemoved = true, emptyPlaced = true });
        await Wait("line/event", j => Str(j, "type") == "AGV_SWAP" && Str(j, "to") == "A");
        Assert(!File.Exists(file) && R2CommandCount(dir, "MAIN_RUN") == 0,
            "Dock recovery must remain blocked until verified completion and must not start the line");
    }, start: false);
}

Task VerifyConcurrentMarking() => WithFreshLine("two-wafer", async dir =>
{
    await Fed(1, dir);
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
    await Fed(2, dir);
    await WaitRobotPoll("concurrent-r5-busy");
    await Arrive(1);
    await Inspect(2, false);
    var ok = await Wait("line/r4/cmd", j => Str(j, "cmd") == "PICK_OK");
    Assert(Str(ok, "arrivalId") == "main-arrival-2", "A late arrival must not be bound to the next wafer");
    string? id = Str(ok, "cmdId");
    await Command("concurrent-drain", "DRAIN");
    await WaitAck("concurrent-drain", "DONE");
    await Send("line/r4/event", new { type = "SLOT_VERIFIED", cmdId = id, slot = Str(ok, "slot"), state = "OCCUPIED", angleResult = "OK" });
    await Send("line/r4/reply", new { cmdId = id, status = "DONE" });
    var completedOk = await Wait("line/mes/event", j => Str(j, "event") == "DISC_COMPLETED" && Str(j, "outcome") == "LOADED");
    await Checkpoint("concurrent-drain-needs-marked-wafer");
    Assert(completedOk.GetProperty("discNo").GetInt32() == 2 && R2CommandCount(dir, "MAIN_STOP") == 0 &&
        R2CommandCount(dir, "FEED") == 2, "The OK wafer must finish before the still-marking NG wafer");

    string? markId = busyMarkId;
    await Send("line/r5/reply", new { cmdId = markId, status = "DONE" });
    await Send("line/r5/event", new { type = "MARK_VERIFIED", cmdId = markId, results = new[] { new { die = "D2", result = "OK" } } });
    await Send("line/r5/event", new { type = "PEN_CLEAR", cmdId = markId });
    busyMarkId = null;
    await Send("line/r5/event", new { type = "AUX_DISCHARGED", arrivalId });
    await Send("line/r5/event", new { type = "AUX_EMPTY", arrivalId });
    var completedNg = await Wait("line/mes/event", j => Str(j, "event") == "DISC_COMPLETED" && Str(j, "outcome") == "OK");
    await Wait("line/event", j => Str(j, "type") == "DRAIN_DONE");
    Assert(completedNg.GetProperty("discNo").GetInt32() == 1 && Str(completedNg, "cycleId") != Str(completedOk, "cycleId") &&
        R2CommandCount(dir, "MAIN_STOP") == 1 && R2CommandCount(dir, "FEED") == 2,
        "Both cycles must close under their own IDs before drain stops the line");
}, concurrent: true);

Task VerifyConcurrentNgQueue() => WithFreshLine("two-ng-wafers", async dir =>
{
    await Fed(1, dir);
    await Inspect(1, true);
    var firstMark = await StartNgMark(1);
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
    await Arrive(1, sequence: 2);
    await Inspect(1, false, sendArrival: false, sequence: 2);
    var second = await Wait("line/mes/event", body => Str(body, "event") == "INSPECTION_RESULT" && Str(body, "cycleId") != firstCycle);
    string secondCycle = Str(second, "cycleId")!;
    Assert(Str(second, "runId") == runId && second.GetProperty("discNo").GetInt32() == 1,
        "Both passes must share a run and a disc number but have distinct cycle IDs");

    await Send("mes/line/cmd", new { cmdId = "same-number-first", cmd = "HOLD_DISC", runId, cycleId = firstCycle, discNo = 1 });
    await WaitMes("same-number-first", "ALREADY_FINISHED");
    await Send("mes/line/cmd", new { cmdId = "same-number-legacy", cmd = "HOLD_DISC", runId, discNo = 1 });
    await WaitMes("same-number-legacy", "ERR");
    await Send("mes/line/cmd", new { cmdId = "same-number-second", cmd = "HOLD_DISC", runId, cycleId = secondCycle, discNo = 1 });
    await WaitMes("same-number-second", "HOLD_APPLIED");
    await Send("mes/line/cmd", new { cmdId = "same-number-wrong-release", cmd = "RELEASE_DISC", holdId = "same-number-second", cycleId = firstCycle, discNo = 1 });
    await WaitMes("same-number-wrong-release", "ERR");
    await Send("mes/line/cmd", new { cmdId = "same-number-release", cmd = "RELEASE_DISC", holdId = "same-number-second", discNo = 1 });
    await WaitMes("same-number-release", "DONE");
});

async Task WithFreshLine(string name, Func<string, Task> exercise, bool concurrent = false, bool start = true)
{
    allowFeed = true;
    markingReady = true;
    busyMarkId = null;
    cam1Busy = false;
    cam1Responds = true;
    robotResponds = true;
    robotHealthy = true;
    robotReady = true;
    robotBusyId = null;
    pass = 0;
    expectRobotAlarm = false;
    string dir = Path.Combine(logDir, name);
    info.Environment["R1_LOG_DIR"] = dir;
    info.Environment["R1_MES_PENDING_DIR"] = Path.Combine(dir, "mes-pending");
    info.ArgumentList[1] = concurrent ? "--line-multi" : "--line";
    using var trial = Process.Start(info)!;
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
            await Send("line/r3/reply", new { cmdId, healthy = true, ready = !cam1Busy, zoneEmpty = allowFeed && !cam1Busy, sessionId = cursor, lastPassSeq = pass });
        if (topic == "line/r4/cmd" && robotResponds)
        {
            await Send("line/r4/reply", new { type = "STATE", cmdId, healthy = robotHealthy,
                ready = robotReady && robotBusyId is null, busy = robotBusyId is not null,
                atStandby = robotBusyId is null, activeCmdId = robotBusyId });
            for (int i = pass + 1; i <= 4; i++) await Send("line/r4/event", new { type = "SLOT_STATE", slot = $"A{i}", state = "EMPTY", palletPresent = true });
            await Send("line/r4/event", new { type = "SLOT_STATE", slot = "B1", state = "EMPTY", palletPresent = true });
        }
        if (topic == "line/r5/cmd") await Send("line/r5/reply", new { cmdId, healthy = markingReady, ready = markingReady && busyMarkId is null,
            activeCmdId = busyMarkId, penClear = busyMarkId is null, loadPositionClear = true });
        if (topic == "line/mes/cmd") await Send("mes/line/reply", new { cmdId, mesOnline = true, dbWritable = true, agvState = "IDLE" });
    }
    if (topic == "line/mes/event")
    {
        var eventId = Str(body, "eventId");
        if (Str(body, "event") == "SLOT_VERIFIED" && body.GetProperty("discNo").GetInt32() == 4)
        {
            conflictEventId = eventId;
            await Send("mes/line/event/result", new { type = "EVENT_CONFLICT", eventId, reason = "fixture-conflicting-body" });
        }
        else if (Str(body, "event") == "DISC_COMPLETED" && body.GetProperty("discNo").GetInt32() == 5)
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
    await SendReservation("LOT-BOOT", "LOT-A");
    await Wait("line/state", j => Str(j, "nextLot") == "LOT-A");
    await Command("W-lot-mismatch", "START_LOT", "LOT-B");
    Assert(Str(await WaitAck("W-lot-mismatch", "ERR"), "reason") == "화면의 다음 로트 번호를 확인해 주세요." &&
        !seen.Any(row => Str(row.Body, "cmd") == "APPLY_RECIPE"),
        "A mismatched reservation must get a separate reason and must not apply a recipe");

    await Command("W-lot-fail", "START_LOT", "LOT-A");
    await WaitAck("W-lot-fail", "ACK");
    await Wait("line/r3/cmd", j => Str(j, "cmd") == "APPLY_RECIPE");
    var failedMark = await Wait("line/r5/cmd", j => Str(j, "cmd") == "APPLY_RECIPE");
    await Send("line/r5/reply", new { cmdId = Str(failedMark, "cmdId"), status = "ERR", reason = "UNSUPPORTED_MARKING" });
    Assert(Str(await WaitAck("W-lot-fail", "ERR"), "reason")!.Contains("UNSUPPORTED_MARKING"),
        "WPF must receive the device failure reason");
    await Command("W-run-after-lot-fail", "RUN");
    await WaitAck("W-run-after-lot-fail", "ERR");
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
        Assert(Directory.GetFiles(dir, "lot-recipe-hold.state", SearchOption.AllDirectories).Length == 0 &&
            R2CommandCount(dir, "MAIN_RUN") == 0, "Confirmed activation must release the hold without starting the belt");
        allowFeed = false;
        await Command("restart-run-confirmed", "RUN");
        await WaitAck("restart-run-confirmed", "DONE");
        Assert(R2CommandCount(dir, "MAIN_RUN") == 1, "The operator's RUN after verified activation must start the belt exactly once");
    }, start: false);

    async Task ApplyDeviceRecipes(string id)
    {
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

async Task WaitLotActivation(string id, string lotNo)
{
    var command = await Wait("line/mes/lot/activate", j => Str(j, "cmdId") == id);
    Assert(Str(command, "cmd") == "ACTIVATE_LOT" && Str(command, "lotNo") == lotNo &&
        command.GetProperty("recipeId").GetInt32() == 1 && command.GetProperty("recipeVersion").GetInt32() == 1 &&
        !seen.Any(row => row.Topic == "line/mes/cmd" && Str(row.Body, "cmd") == "LOT_ACTIVATE"),
        "R6 activation contract requires its new topic, message name, lot and recipe identity");
}

Task SendLotActivated(string id, string lotNo) => Send("mes/line/lot/activate/result", new
    { cmdId = id, status = "DONE", lotNo, recipeId = 1, recipeVersion = 1 });

Task Command(string cmdId, string cmd, string? lotNo = null) => Send("line/cmd", new
    { cmdId, cmd, ts = DateTimeOffset.UtcNow, user = "test", args = lotNo is null ? null : new { lotNo } });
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
Task SendReservation(string lot, string? nextLot, int activeRecipeId = 1, string? legacyNextLot = null) =>
    Send("mes/lot", new
    {
        lot_no = lot, status = "RUN", recipe = new { id = activeRecipeId, name = "STD", version = 1 },
        next_lot = PendingLot(nextLot),
        next = PendingLot(legacyNextLot),
    }, retain: true);
static object? PendingLot(string? lotNo) => lotNo is null ? null : new
        {
            lot_no = lotNo, status = "PENDING",
            recipe = new { id = 1, name = "STD", version = 1, belt_speed_mm_s = 35,
                @params = new { inspect = new { open_px = 7 }, marking = "DOT" } },
        };

async Task Send(string topic, object payload, bool retain = false) =>
    await client.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(topic).WithRetainFlag(retain)
        .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).WithPayload(JsonSerializer.Serialize(payload)).Build(), token);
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
static void Assert(bool check, string message) { if (!check) throw new Exception(message); }
