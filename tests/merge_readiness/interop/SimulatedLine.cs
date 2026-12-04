using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using MQTTnet;
using MQTTnet.Protocol;
using MQTTnet.Server;
using WaferMes;
using WaferMes.Data;
using WaferMes.Services;
using Xunit;

namespace MergeReadiness.Interop;

internal sealed class SimulatedLine : IAsyncDisposable
{
    private const int Disc = 1;
    private const string FixtureLot = "INTEROP-LOT";
    private const string Cam1Session = "interop-CAM1";
    private readonly string directory = Directory.CreateTempSubdirectory("r1-mes-interop-").FullName;
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(35));
    private readonly Channel<(string Topic, JsonElement Body)> received =
        Channel.CreateUnbounded<(string, JsonElement)>();
    private readonly MqttClientFactory clients = new();
    private readonly CapturedMesOutput output = new();
    private MqttServer? broker;
    private IMqttClient? client;
    private Process? process;
    private Task<string>? stdout;
    private Task<string>? stderr;
    private Db? database;
    private MesService? mes;
    private int cam1Pass;
    private bool holdMesInbox;
    private readonly Queue<(string Topic, JsonElement Body)> mesInbox = new();

    /// <summary>시험 중 본 모든 메시지(순서대로). 특정 시점 전에 어떤 명령이 나갔는지 확인할 때 쓴다.</summary>
    public List<(string Topic, JsonElement Body)> Seen { get; } = new();

    /// <summary>마지막으로 받은 line/state의 run 값.</summary>
    public string? LastRun { get; private set; }

    public async Task StartAsync()
    {
        var mesOptions = new MesOptions
        {
            TestMode = true,
            KpiPublishIntervalS = 0,
            Database = new DatabaseOptions { SqliteFile = Path.Combine(directory, "mes.db") },
        };
        database = new Db(mesOptions.Database);
        database.Init(mesOptions, () => DateTime.Now);
        mes = new MesService(mesOptions, database, output, new LiveHub());

        var port = ReserveLoopbackPort();
        var servers = new MqttServerFactory();
        broker = servers.CreateMqttServer(servers.CreateServerOptionsBuilder()
            .WithDefaultEndpoint()
            .WithDefaultEndpointBoundIPAddress(IPAddress.Loopback)
            .WithDefaultEndpointBoundIPV6Address(IPAddress.IPv6Loopback)
            .WithDefaultEndpointPort(port)
            .Build());
        await broker.StartAsync();

        client = clients.CreateMqttClient();
        client.ApplicationMessageReceivedAsync += message =>
        {
            var applicationMessage = message.ApplicationMessage;
            using var document = JsonDocument.Parse(applicationMessage.Payload);
            received.Writer.TryWrite((applicationMessage.Topic, document.RootElement.Clone()));
            return Task.CompletedTask;
        };
        await client.ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", port).Build(), timeout.Token);
        await client.SubscribeAsync(clients.CreateSubscribeOptionsBuilder().WithTopicFilter("line/#").Build(), timeout.Token);
        await SendAsync("mes/lot", new { lot_no = FixtureLot, status = "RUN", recipe = new { name = "STD", version = 1 } }, retain: true);

        StartLineController(port);
        await WaitAsync("line/equip/marking", body => body.Text("sub") == "마킹 대기");
        await RunAsync("interop-run");
        await WaitAsync("line/mes/event", body => body.Text("event") == "EXIT_IR");
    }

    /// <summary>WPF와 같은 line/cmd RUN을 보내고 DONE을 기다린다.</summary>
    public async Task RunAsync(string cmdId)
    {
        await SendAsync("line/cmd", new { cmdId, cmd = "RUN", user = "interop", ts = DateTimeOffset.UtcNow });
        var response = await WaitAsync("line/cmd/ack", body => body.Text("cmdId") == cmdId && body.Text("status") != "ACK");
        Assert.True(response.Text("status") == "DONE", response.GetRawText());
    }

    /// <summary>R1→MES 메시지를 MES에 넘기지 않고 쌓아 둔다. MES 접수와 R1 도착 사이에 처리가 끝나는 경우를 만든다.</summary>
    public void HoldMesInbox() => holdMesInbox = true;

    /// <summary>쌓아 둔 R1→MES 메시지를 받은 순서대로 MES에 넘긴다.</summary>
    public async Task DeliverMesInboxAsync()
    {
        holdMesInbox = false;
        while (mesInbox.TryDequeue(out var message))
        {
            await mes!.HandleAsync(message.Topic, message.Body.GetRawText());
            await FlushMesAsync();
        }
    }

    /// <summary>MES가 화면에서 선택한 원판 번호로 새 재검을 요청한다. 거절이면 null.</summary>
    public async Task<string?> TryRequestHoldAsync()
    {
        var result = await mes!.HoldDiscAsync(Disc, "interop", "확인 필요");
        await FlushMesAsync();
        return result.Ok ? CurrentHold().CmdId : null;
    }

    public async Task InspectDiscAsync()
    {
        cam1Pass++;
        await SendAsync("line/r3/event", new
        {
            type = "INSPECTED",
            inspectionId = "interop-inspection",
            sessionId = Cam1Session,
            passSeq = cam1Pass,
            discNo = Disc,
            verdict = "OK",
            dies = new Dictionary<string, string> { ["D1"] = "OK", ["D2"] = "OK", ["D3"] = "OK", ["D4"] = "OK" },
        });
        await WaitAsync("line/mes/event", body => body.Text("event") == "INSPECTION_RESULT");
    }

    public Task ArriveAtPickupAsync() =>
        SendAsync("line/r4/event", new { type = "STATION_ARRIVED", arrivalId = "interop-arrival", discNo = Disc });

    public async Task<string> RequestHoldAsync()
    {
        var result = await mes!.HoldDiscAsync(Disc, "interop", "확인 필요");
        Assert.True(result.Ok, result.ToString());
        await FlushMesAsync();
        return CurrentHold().CmdId!;
    }

    public async Task<string> ReleaseHoldAsync()
    {
        var result = await mes!.ReleaseHoldAsync(CurrentHold().Id, "interop", "시험 해제");
        Assert.True(result.Ok, result.ToString());
        await FlushMesAsync();
        return CurrentHold().ReleaseCmdId!;
    }

    public Hold CurrentHold()
    {
        using var transaction = database!.Begin();
        return transaction.One<Hold>("SELECT * FROM holds WHERE disc_no = @discNo ORDER BY id DESC LIMIT 1", new { discNo = Disc })!;
    }

    public long HoldCount()
    {
        using var transaction = database!.Begin();
        return transaction.Scalar<long>("SELECT COUNT(*) FROM holds WHERE disc_no = @discNo", new { discNo = Disc });
    }

    public WaferMes.Data.Disc CurrentDisc()
    {
        using var transaction = database!.Begin();
        return transaction.One<WaferMes.Data.Disc>("SELECT * FROM discs WHERE disc_no = @discNo ORDER BY id DESC LIMIT 1", new { discNo = Disc })!;
    }

    public Task SendAsync(string topic, object body, bool retain = false) =>
        PublishAsync(topic, JsonSerializer.Serialize(body), retain);

    public Task<JsonElement> WaitAsync(string topic, Func<JsonElement, bool>? matches = null) =>
        WaitAsync((receivedTopic, body) => receivedTopic == topic && (matches?.Invoke(body) ?? true));

    public async Task<JsonElement> WaitAsync(Func<string, JsonElement, bool> matches)
    {
        try
        {
            while (true)
            {
                var message = await received.Reader.ReadAsync(timeout.Token);
                Seen.Add(message);
                if (message.Topic == "line/state" && message.Body.Text("run") is { } run)
                    LastRun = run;
                await RespondAsync(message.Topic, message.Body);
                if (matches(message.Topic, message.Body))
                    return message.Body;
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new TimeoutException("R1/MES 모의 연동의 예상 메시지가 오지 않았습니다. " +
                (stdout?.IsCompletedSuccessfully == true ? stdout.Result : "") +
                (stderr?.IsCompletedSuccessfully == true ? stderr.Result : ""));
        }
    }

    private async Task RespondAsync(string topic, JsonElement body)
    {
        // 실제 MES처럼 line/link도 받는다: 온라인 R1 행의 r1ConnectionId를 새 HOLD_DISC에 담는다 (H-009, R1 #119).
        if (topic is "line/mes/event" or "line/mes/cmd" or "line/mes/cmd/result" or "line/link")
        {
            if (holdMesInbox)
            {
                mesInbox.Enqueue((topic, body));
                return;
            }
            await mes!.HandleAsync(topic, body.GetRawText());
            await FlushMesAsync();
        }

        if (body.Text("cmd") != "STATE?")
            return;

        var cmdId = body.Text("cmdId");
        switch (topic)
        {
            case "line/r3/cmd":
                await SendAsync("line/r3/reply", new
                {
                    cmdId, healthy = true, ready = true, zoneEmpty = cam1Pass == 0, sessionId = Cam1Session, lastPassSeq = cam1Pass,
                });
                break;
            case "line/r4/cmd":
                await SendAsync("line/r4/reply", new { type = "STATE", cmdId, healthy = true, ready = true, busy = false, atStandby = true, activeCmdId = (string?)null, gripperEmpty = true });
                await SendAsync("line/r4/event", new { type = "SLOT_STATE", slot = "A1", state = "EMPTY", palletPresent = true });
                break;
            case "line/r5/cmd":
                await SendAsync("line/r5/reply", new { cmdId, healthy = true, ready = true, penClear = true, loadPositionClear = true });
                break;
        }
    }

    private async Task FlushMesAsync()
    {
        while (output.Messages.TryDequeue(out var message))
            await PublishAsync(message.Topic, message.Body, message.Retain);
    }

    private async Task PublishAsync(string topic, string body, bool retain)
    {
        await client!.PublishAsync(new MqttApplicationMessageBuilder()
            .WithTopic(topic).WithPayload(body).WithRetainFlag(retain)
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build(), timeout.Token);
    }

    private void StartLineController(int port)
    {
        var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        info.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "r1", "LineController.dll"));
        info.ArgumentList.Add("--line");
        info.Environment["R1_MQTT_HOST"] = "127.0.0.1";
        info.Environment["R1_MQTT_PORT"] = port.ToString(CultureInfo.InvariantCulture);
        info.Environment["R1_MQTT_TLS"] = "false";
        info.Environment["R1_SIM_R2_READY"] = "true";
        info.Environment["R1_SIM_R2_START_SUCCEEDS"] = "true";
        info.Environment["R1_LOG_DIR"] = Path.Combine(directory, "r1-log");
        info.Environment["R1_MES_PENDING_DIR"] = Path.Combine(directory, "r1-mes");
        info.Environment["R1_MES_SPOOL_MIN_FREE_MIB"] = "1";
        info.Environment["R1_MES_SPOOL_MAX_EVENTS"] = "50000";
        // Keep the same loopback fixture on R1 versions with and without optional recipe fields.
        info.Environment["R1_TEST_LEGACY_RECIPE_FIXTURE"] = "1";
        info.Environment.Remove("R1_MQTT_USERNAME");
        info.Environment.Remove("R1_MQTT_PASSWORD");
        process = Process.Start(info) ?? throw new InvalidOperationException("R1 모의 프로세스를 실행하지 못했습니다.");
        stdout = process.StandardOutput.ReadToEndAsync();
        stderr = process.StandardError.ReadToEndAsync();
    }

    private static int ReserveLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (process is not null)
            {
                if (!process.HasExited)
                    process.Kill();
                await process.WaitForExitAsync();
                process.Dispose();
            }
        }
        finally
        {
            client?.Dispose();
            if (broker is not null)
            {
                await broker.StopAsync();
                broker.Dispose();
            }
            timeout.Dispose();
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class CapturedMesOutput : IMqttOut
    {
        public Queue<(string Topic, string Body, bool Retain)> Messages { get; } = new();

        public void Publish(string topic, object payload, bool retain = false, Func<bool>? isCurrent = null)
        {
            if (topic is "mes/line/cmd" or "mes/line/reply" or "mes/line/event/result")
                Messages.Enqueue((topic, payload as string ?? JsonSerializer.Serialize(payload), retain));
        }
    }
}

internal static class MessageFields
{
    public static string? Text(this JsonElement body, string name) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
}
