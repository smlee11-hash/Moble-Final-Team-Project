using System.Buffers;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using MQTTnet;
using MQTTnet.Protocol;
using MQTTnet.Server;

int port = 21884;
const string cursor = "sim-CAM1";
using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(40));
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
var seen = new List<(string Topic, JsonElement Body)>();
int pass = 0;
bool allowFeed = true;
bool markingReady = true;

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
    await Command("W1", "RUN");
    await WaitAck("W1", "ACK");
    await WaitAck("W1", "DONE");
    await Command("W1", "RUN");
    await WaitAck("W1", "DONE");

    for (int disc = 1; disc <= 4; disc++)
    {
        await Fed(disc);
        await Inspect(disc, false);
        var pick = await Wait("line/r4/cmd", j => Str(j, "cmd") == "PICK_OK");
        Assert(Str(pick, "slot") == $"A{disc}", "slot assignment");
        string id = Str(pick, "cmdId")!;
        await Send("line/r4/event", new { type = "SLOT_VERIFIED", cmdId = id, slot = $"A{disc}", state = "OCCUPIED", angleResult = disc == 3 ? "NG" : "OK" });
        await Send("line/r4/reply", new { cmdId = id, status = "DONE" });
        var placed = await Wait("line/event", j => Str(j, "type") == "PLACED");
        Assert(placed.GetProperty("disc").GetInt32() == disc && Str(placed, "to") == $"팔레트 A-{disc}", "WPF pallet destination");
    }
    var swap = await Wait("line/mes/cmd", j => Str(j, "cmd") == "SWAP_REQUEST");
    Assert(Str(swap, "dock") == "A", "full A dock swap");
    await Send("mes/line/reply", new { type = "SWAP_DONE", dock = "A", jobId = Str(swap, "jobId"), fullRemoved = true, emptyPlaced = true });
    await Wait("line/event", j => Str(j, "type") == "AGV_SWAP" && Str(j, "to") == "A");

    await Fed(5);
    await Inspect(5, true);
    var ng = await Wait("line/r4/cmd", j => Str(j, "cmd") == "PICK_NG");
    await Command("W2", "DRAIN");
    await WaitAck("W2", "ACK");
    await WaitAck("W2", "DONE");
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
    await Wait("line/event", j => Str(j, "type") == "DRAIN_DONE");
    await Send("line/cmd/result/get", new { cmdId = "W2" });
    await Wait("line/cmd/result", j => Str(j, "status") == "DONE");
    Assert(seen.Count(x => x.Topic == "line/mes/event" && Str(x.Body, "event") == "DISC_COMPLETED") == 5, "MES records");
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
    await CheckRetainedWpf(alarmId);
    Assert(seen.Count(x => x.Topic == "line/event" && Str(x.Body, "type") == "PLACED") == 5 &&
        !seen.Any(x => x.Topic == "line/event" && Str(x.Body, "type") == "DISC_COMPLETED"), "WPF completion events were duplicated");
    Assert(FeedCount() == 5, "pause and alarm did not start a feed");
    Console.WriteLine("PASS integrated MQTT: PAUSE, R5 readiness loss, ALARM_ACK while active");
    Console.WriteLine("PASS integrated MQTT: RUN dedup, 4 OK, AGV swap, NG mark, 5 MES completions, DRAIN/result");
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

async Task Inspect(int disc, bool ng)
{
    pass = disc;
    await Send("line/r3/event", new
    {
        type = "INSPECTED",
        inspectionId = $"inspection-{disc}",
        sessionId = cursor,
        passSeq = disc,
        discNo = disc,
        verdict = ng ? "NG" : "OK",
        markFrame = "sticker-v0.2",
        defects = ng ? new[] { new { die = "D2", type = "OPEN", markMm = new { x = 5.25, y = 5.25 } } } : []
    });
    await Send("line/r4/event", new { type = "STATION_ARRIVED", arrivalId = $"main-arrival-{disc}", discNo = disc });
}
async Task Fed(int count)
{
    while (FeedCount() < count)
    {
        if (incoming.Reader.TryRead(out var msg)) await React(msg);
        else await Task.Delay(20, token);
    }
}

int FeedCount()
{
    if (!Directory.Exists(logDir)) return 0;
    string? path = Directory.GetFiles(logDir, "*.log").SingleOrDefault();
    if (path is null) return 0;
    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
    using var reader = new StreamReader(stream);
    return reader.ReadToEnd().Split("\"command\":\"FEED\"").Length - 1;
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
    if (topic == "line/alarm" && (body.ValueKind != JsonValueKind.Array || (markingReady && body.GetArrayLength() != 0)))
        throw new Exception("Unexpected alarm list " + body);
    if (topic.StartsWith("line/equip/", StringComparison.Ordinal))
        Assert(Str(body, "state") is "RUN" or "IDLE" or "WARN" or "DOWN" && !string.IsNullOrWhiteSpace(Str(body, "sub")),
            "WPF equipment payload");
    if (Str(body, "cmd") == "STATE?")
    {
        var cmdId = Str(body, "cmdId");
        if (topic == "line/r3/cmd") await Send("line/r3/reply", new { cmdId, ready = true, zoneEmpty = allowFeed, sessionId = cursor, lastPassSeq = pass });
        if (topic == "line/r4/cmd")
        {
            await Send("line/r4/reply", new { cmdId, ready = true });
            for (int i = pass + 1; i <= 4; i++) await Send("line/r4/event", new { type = "SLOT_STATE", slot = $"A{i}", state = "EMPTY", palletPresent = true });
            await Send("line/r4/event", new { type = "SLOT_STATE", slot = "B1", state = "EMPTY", palletPresent = true });
        }
        if (topic == "line/r5/cmd") await Send("line/r5/reply", new { cmdId, ready = markingReady, penClear = true, loadPositionClear = true });
        if (topic == "line/mes/cmd") await Send("mes/line/reply", new { cmdId, mesOnline = true, dbWritable = true, agvState = "IDLE" });
    }
    if (topic == "line/mes/event") await Send("mes/line/event/result", new { type = "EVENT_SAVED", eventId = Str(body, "eventId") });
}

Task Command(string cmdId, string cmd) => Send("line/cmd", new { cmdId, cmd, ts = DateTimeOffset.UtcNow, user = "test" });
Task<JsonElement> WaitAck(string id, string status) => Wait("line/cmd/ack", p => Str(p, "cmdId") == id && Str(p, "status") == status);
async Task Send(string topic, object payload) => await client.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(topic)
    .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).WithPayload(JsonSerializer.Serialize(payload)).Build(), token);
async Task CheckRetainedWpf(string alarmId)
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
    var subscriptions = factory.CreateSubscribeOptionsBuilder().WithTopicFilter("line/alarm")
        .WithTopicFilter("line/equip/feeder").WithTopicFilter("line/equip/mainbelt");
    await reconnect.SubscribeAsync(subscriptions.Build(), token);
    var snapshots = new Dictionary<string, JsonElement>();
    while (snapshots.Count < 3)
    {
        var msg = await retained.Reader.ReadAsync(token);
        snapshots[msg.Topic] = msg.Body;
    }
    Assert(Str(snapshots["line/alarm"][0], "alarmId") == alarmId &&
        Str(snapshots["line/equip/feeder"], "state") == "IDLE" &&
        Str(snapshots["line/equip/mainbelt"], "state") == "IDLE", "WPF reconnect retained snapshots");
}

static string? Str(JsonElement j, string k) =>
    j.ValueKind == JsonValueKind.Object && j.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
static void Assert(bool check, string message) { if (!check) throw new Exception(message); }
