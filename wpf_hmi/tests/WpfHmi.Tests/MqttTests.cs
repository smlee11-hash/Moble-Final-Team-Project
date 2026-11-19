using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Protocol;
using MQTTnet.Server;
using WpfHmi.Core.Models;
using WpfHmi.Core.Options;
using WpfHmi.Core.Sources;
using WpfHmi.Core.Sources.Mqtt;
using WpfHmi.Core.Store;

namespace WpfHmi.Tests;

/// <summary>LineMapper: R1 JSON(공통 타입·v0.2) → 화면 모델. 예시는 R1 연동규격·회신의 형식 그대로.</summary>
public class LineMapperTests
{
    private static LineMessage? Map(string topic, string json) => LineMapper.Map(topic, Encoding.UTF8.GetBytes(json));

    [Fact]
    public void 명령은_공통_타입_JSON으로_나간다()
    {
        var cmd = new LineCommand("W20261117T090000-a1b2-1", new DateTimeOffset(2026, 11, 17, 9, 0, 0, TimeSpan.FromHours(9)), "이성민", Cmds.Run);
        using var doc = JsonDocument.Parse(LineMapper.ToPayload(cmd));
        var r = doc.RootElement;
        Assert.Equal("W20261117T090000-a1b2-1", r.GetProperty("cmdId").GetString());
        Assert.Equal("2026-11-17T09:00:00+09:00", r.GetProperty("ts").GetString());
        Assert.Equal("이성민", r.GetProperty("user").GetString());
        Assert.Equal("RUN", r.GetProperty("cmd").GetString());
        Assert.False(r.TryGetProperty("args", out _));                       // 없으면 안 보냄
    }

    [Fact]
    public void 명령_인자는_문자열_사전으로_나간다()
    {
        var cmd = new LineCommand("W1", DateTimeOffset.Now, "u", Cmds.AlarmAck, new Dictionary<string, string> { ["alarmId"] = "12" });
        using var doc = JsonDocument.Parse(LineMapper.ToPayload(cmd));
        Assert.Equal("12", doc.RootElement.GetProperty("args").GetProperty("alarmId").GetString());
    }

    [Fact]
    public void 운전_상태와_명령_응답을_읽는다()
    {
        var s = Assert.IsType<StateMessage>(Map("line/state",
            """{"run":"RUNNING","mode":"AUTO","recipe":"기본","recipeVersion":1,"lot":"LOT-01","uptimeSec":12.5}""")).State;
        Assert.Equal(RunState.Running, s.Run);
        Assert.Equal(ControlMode.Auto, s.Mode);
        Assert.Equal("LOT-01", s.Lot);
        Assert.Equal(RunState.EStop, Assert.IsType<StateMessage>(Map("line/state",
            """{"run":"ESTOP","mode":"AUTO","recipe":"기본","recipeVersion":1,"lot":"L","uptimeSec":0}""")).State.Run);

        var ack = Assert.IsType<AckMessage>(Map("line/cmd/ack", """{"cmdId":"W1","status":"ERR","reason":"R2 공급·컨베이어가 준비되지 않았습니다."}""")).Ack;
        Assert.Equal(AckStatus.Err, ack.Status);
        Assert.Equal("R2 공급·컨베이어가 준비되지 않았습니다.", ack.Reason);
    }

    [Fact]
    public void 설비_상태는_토픽_끝이_설비_키()
    {
        var e = Assert.IsType<EquipMessage>(Map("line/equip/pallets", """{"state":"WARN","sub":"▲ 방향 이상"}""")).Equip;
        Assert.Equal("pallets", e.Key);
        Assert.Equal(EquipState.Warn, e.State);
        Assert.Equal("▲ 방향 이상", e.Sub);
    }

    [Fact]
    public void 이벤트_시각은_UTC로_와도_이_PC_시각으로_바뀐다()
    {
        var ev = Assert.IsType<EventMessage>(Map("line/event",
            """{"id":7,"ts":"2026-11-17T01:00:00+00:00","type":"PLACED","disc":5,"to":"팔레트 A-1","detail":"각도 정상"}""")).Event;
        Assert.Equal("PLACED", ev.Type);
        Assert.Equal(5, ev.Disc);
        Assert.Equal("팔레트 A-1", ev.To);
        Assert.Equal(new DateTimeOffset(2026, 11, 17, 1, 0, 0, TimeSpan.Zero).ToLocalTime().DateTime, ev.Ts);
        Assert.Null(ev.Inspection);
    }

    [Fact]
    public void 검사_이벤트의_inspection은_v02_필드로_읽는다()
    {
        var ev = Assert.IsType<EventMessage>(Map("line/event",
            """{"id":3,"ts":"2026-11-17T09:00:00+09:00","type":"INSPECTED","disc":2,"inspection":{"result":"NG","dies":[{"name":"D2","state":"MISSING_PAD","xMm":5.25,"yMm":5.25}],"angleDeg":3.5,"procMs":118}}""")).Event;
        var i = ev.Inspection!;
        Assert.Equal(InspectResult.Ng, i.Result);
        Assert.Equal(2, i.Disc);
        Assert.Equal(DieState.MissingPad, i.Dies.Single().State);
        Assert.Equal(5.25, i.Dies.Single().XMm);
    }

    [Fact]
    public void 활성_알람은_배열이고_해결_문구가_없어도_된다()
    {
        var list = Assert.IsType<AlarmsMessage>(Map("line/alarm",
            """[{"alarmId":"12","code":"R1_FAULT","level":"ALARM","ts":"2026-11-17T01:00:00+00:00","title":"라인 오류","detail":"필수 장비 확인 불가"}]""")).Alarms;
        var a = Assert.Single(list);
        Assert.Equal("12", a.AlarmId);
        Assert.Equal(AlarmLevel.Alarm, a.Level);
        Assert.Equal("", a.Fix);
        Assert.Empty(Assert.IsType<AlarmsMessage>(Map("line/alarm", "[]")).Alarms);
    }

    [Fact]
    public void 원판_위치는_v02_이름으로_읽는다()
    {
        var d = Assert.IsType<DiscsMessage>(Map("line/discs", """[{"disc":3,"location":"MAIN_BELT","pos":0.4},{"disc":4,"location":"IN_FLIGHT","pos":0.5,"result":"OK"}]""")).Discs;
        Assert.Equal(DiscLocation.MainBelt, d[0].Location);
        Assert.Equal(DiscLocation.InFlight, d[1].Location);
        Assert.Equal(InspectResult.Ok, d[1].Result);
    }

    [Theory]
    [InlineData("line/state", "{깨짐")]
    [InlineData("line/state", """{"run":"FLYING","mode":"AUTO","recipe":"r","recipeVersion":1,"lot":"l","uptimeSec":0}""")]
    [InlineData("line/cmd/ack", "null")]
    public void 깨진_JSON이나_모르는_값은_예외(string topic, string json)
        => Assert.ThrowsAny<Exception>(() => Map(topic, json));

    [Fact]
    public void 모르는_토픽은_무시()
        => Assert.Null(Map("line/r4/event", "{}"));
}

/// <summary>MqttLineSource: 테스트 안에서 띄운 브로커로 접속·구독·발행·재연결을 확인 (이 PC에 Mosquitto 없음).</summary>
public class MqttLineSourceTests
{
    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static async Task<MqttServer> StartBroker(int port)
    {
        var f = new MqttServerFactory();
        var server = f.CreateMqttServer(f.CreateServerOptionsBuilder()
            .WithDefaultEndpoint().WithDefaultEndpointBoundIPAddress(IPAddress.Loopback).WithDefaultEndpointPort(port).Build());
        await server.StartAsync();
        return server;
    }

    /// <summary>R1 흉내: 브로커에 붙어 발행하고, line/cmd를 받아 둔다.</summary>
    private sealed class FakeR1 : IAsyncDisposable
    {
        private readonly IMqttClient _c = new MqttClientFactory().CreateMqttClient();
        public ConcurrentQueue<(string Topic, string Json, bool Retain, MqttQualityOfServiceLevel Qos)> Commands { get; } = new();

        public async Task ConnectAsync(int port)
        {
            _c.ApplicationMessageReceivedAsync += e =>
            {
                Commands.Enqueue((e.ApplicationMessage.Topic, Encoding.UTF8.GetString(e.ApplicationMessage.Payload.ToArray()),
                    e.ApplicationMessage.Retain, e.ApplicationMessage.QualityOfServiceLevel));
                return Task.CompletedTask;
            };
            await _c.ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", port).Build());
            await _c.SubscribeAsync(new MqttClientFactory().CreateSubscribeOptionsBuilder()
                .WithTopicFilter(t => t.WithTopic("line/cmd").WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce))
                .WithTopicFilter(t => t.WithTopic("line/cmd/result/get").WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)).Build());
        }

        public Task Publish(string topic, string json, bool retain = false) => _c.PublishAsync(new MqttApplicationMessageBuilder()
            .WithTopic(topic).WithPayload(json).WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).WithRetainFlag(retain).Build());

        public async ValueTask DisposeAsync()
        {
            if (_c.IsConnected) await _c.DisconnectAsync(new MqttClientDisconnectOptionsBuilder().Build());
            _c.Dispose();
        }
    }

    private static MqttLineSource Source(int port, double reconnectMax = 1)
        => new(Options.Create(new LineOptions { Mode = "mqtt", BrokerHost = "127.0.0.1", BrokerPort = port, ReconnectMaxSec = reconnectMax }));

    private static async Task Until(Func<bool> cond, double sec = 10)
    {
        var end = DateTime.UtcNow.AddSeconds(sec);
        while (!cond() && DateTime.UtcNow < end) await Task.Delay(50);
        Assert.True(cond(), "시간 안에 조건이 되지 않음");
    }

    private const string RunningState = """{"run":"RUNNING","mode":"AUTO","recipe":"기본","recipeVersion":1,"lot":"LOT-01","uptimeSec":3}""";

    [Fact]
    public async Task 접속하면_유지_메시지로_상태가_바로_채워진다()
    {
        var port = FreePort();
        using var broker = await StartBroker(port);
        await using var r1 = new FakeR1();
        await r1.ConnectAsync(port);
        await r1.Publish("line/state", RunningState, retain: true);         // R1은 상태를 유지 발행
        await r1.Publish("line/equip/feeder", """{"state":"IDLE","sub":"공급 대기"}""", retain: true);

        await using var src = Source(port);
        var store = new LineStore(src, new ImmediateDispatcher());
        await src.StartAsync();

        await Until(() => store.State is not null && store.Equip["feeder"].Status == "공급 대기");
        Assert.Equal(ConnectionState.Connected, store.Connection);
        Assert.Equal(RunState.Running, store.State!.Run);
    }

    [Fact]
    public async Task line_state_다시_받기는_line_state만_다시_온다()
    {
        // 착수 결과 확인 때 line/state만 다시 구독 → 다른 유지 토픽(line/alarm·line/link·line/equip)은 다시 오지 않아야 함
        var port = FreePort();
        using var broker = await StartBroker(port);
        await using var r1 = new FakeR1();
        await r1.ConnectAsync(port);
        await r1.Publish("line/state", RunningState, retain: true);
        await r1.Publish("line/alarm", "[]", retain: true);
        await r1.Publish("line/link", """[{"device":"라인 컨트롤러 (C#)","owner":"R1","address":"-","connected":true}]""", retain: true);
        await r1.Publish("line/equip/feeder", """{"state":"IDLE","sub":"공급 대기"}""", retain: true);

        await using var src = Source(port);
        var counts = new ConcurrentDictionary<string, int>();
        src.MessageReceived += m => counts.AddOrUpdate(m.GetType().Name, 1, (_, n) => n + 1);
        await src.StartAsync();
        await Until(() => counts.Count == 4);
        await Task.Delay(300);
        var before = new Dictionary<string, int>(counts);
        Assert.All(before.Values, n => Assert.Equal(1, n));                   // 처음 접속: 토픽마다 한 번

        await src.RefreshStateAsync();
        await Until(() => counts[nameof(StateMessage)] == 2);
        await Task.Delay(500);                                                // 다른 토픽이 늦게 오는지 기다림
        Assert.Equal(2, counts[nameof(StateMessage)]);
        Assert.Equal(1, counts[nameof(AlarmsMessage)]);
        Assert.Equal(1, counts[nameof(LinksMessage)]);
        Assert.Equal(1, counts[nameof(EquipMessage)]);
    }

    [Fact]
    public async Task 명령은_line_cmd에_QoS1_Retain_끔으로_가고_응답이_돌아온다()
    {
        var port = FreePort();
        using var broker = await StartBroker(port);
        await using var r1 = new FakeR1();
        await r1.ConnectAsync(port);

        await using var src = Source(port);
        var store = new LineStore(src, new ImmediateDispatcher());
        var commands = new CommandService(src, store, new ImmediateDispatcher(),
            Options.Create(new LineOptions { Operator = "테스트", AckTimeoutSec = 5, DoneTimeoutSec = new() { ["Default"] = 10 } }));
        await src.StartAsync();
        await Until(() => src.Connection == ConnectionState.Connected);

        var sent = commands.Send(Cmds.Run);
        await Until(() => !r1.Commands.IsEmpty);
        Assert.True(r1.Commands.TryDequeue(out var got));
        Assert.Equal("line/cmd", got.Topic);
        Assert.False(got.Retain);
        Assert.Equal(MqttQualityOfServiceLevel.AtLeastOnce, got.Qos);
        using (var doc = JsonDocument.Parse(got.Json))
        {
            Assert.Equal(sent.CmdId, doc.RootElement.GetProperty("cmdId").GetString());
            Assert.Equal("RUN", doc.RootElement.GetProperty("cmd").GetString());
        }

        await r1.Publish("line/cmd/ack", $$"""{"cmdId":"{{sent.CmdId}}","status":"ACK"}""");
        await r1.Publish("line/cmd/ack", $$"""{"cmdId":"{{sent.CmdId}}","status":"DONE"}""");
        await Until(() => sent.Done);
        Assert.Equal("운전 · 완료", sent.Text);
    }

    [Fact]
    public async Task 완료가_안_오면_결과를_조회하고_R1_답으로_완료가_된다()
    {
        var port = FreePort();
        using var broker = await StartBroker(port);
        await using var r1 = new FakeR1();
        await r1.ConnectAsync(port);

        await using var src = Source(port);
        var store = new LineStore(src, new ImmediateDispatcher());
        var commands = new CommandService(src, store, new ImmediateDispatcher(),
            Options.Create(new LineOptions { Operator = "테스트", AckTimeoutSec = 2, DoneTimeoutSec = new() { ["Default"] = 2.5 } }));
        await src.StartAsync();
        await Until(() => src.Connection == ConnectionState.Connected);

        var sent = commands.Send(Cmds.Run);
        await Until(() => !r1.Commands.IsEmpty);
        await r1.Publish("line/cmd/ack", $$"""{"cmdId":"{{sent.CmdId}}","status":"ACK"}""");   // DONE은 일부러 안 보냄

        await Until(() => r1.Commands.Count >= 2);                             // 시간 초과 → 결과 조회
        var all = r1.Commands.ToArray();
        Assert.Single(all, c => c.Topic == "line/cmd");                        // 명령은 다시 보내지 않음
        var get = Assert.Single(all, c => c.Topic == "line/cmd/result/get");
        Assert.False(get.Retain);
        Assert.Equal(MqttQualityOfServiceLevel.AtLeastOnce, get.Qos);
        using (var doc = JsonDocument.Parse(get.Json))
            Assert.Equal(sent.CmdId, doc.RootElement.GetProperty("cmdId").GetString());

        await r1.Publish("line/cmd/result", $$"""{"cmdId":"{{sent.CmdId}}","found":true,"status":"DONE"}""");
        await Until(() => sent.Done);
        Assert.Equal("운전 · 완료", sent.Text);
    }

    [Fact]
    public async Task 깨진_JSON이_와도_다음_메시지는_계속_받는다()
    {
        var port = FreePort();
        using var broker = await StartBroker(port);
        await using var r1 = new FakeR1();
        await r1.ConnectAsync(port);
        await using var src = Source(port);
        var store = new LineStore(src, new ImmediateDispatcher());
        await src.StartAsync();
        await Until(() => src.Connection == ConnectionState.Connected);

        await r1.Publish("line/state", "{깨짐");
        await r1.Publish("line/state", """{"run":"FLYING"}""");
        await r1.Publish("line/state", RunningState);
        await Until(() => store.State is not null);
        Assert.Equal(ConnectionState.Connected, src.Connection);
    }

    [Fact]
    public async Task 브로커가_꺼졌다_켜지면_다시_붙고_다시_구독한다()
    {
        var port = FreePort();
        var broker = await StartBroker(port);
        await using var src = Source(port, reconnectMax: 1);
        var store = new LineStore(src, new ImmediateDispatcher());
        await src.StartAsync();
        await Until(() => src.Connection == ConnectionState.Connected);

        await broker.StopAsync();
        broker.Dispose();
        await Until(() => src.Connection != ConnectionState.Connected);
        await src.SendAsync(new LineCommand("W-off", DateTimeOffset.Now, "t", Cmds.Run));   // 끊긴 동안은 보내지 않음 (예외 없음)

        using var again = await StartBroker(port);
        await Until(() => src.Connection == ConnectionState.Connected, 15);
        await using var r1 = new FakeR1();
        await r1.ConnectAsync(port);
        await r1.Publish("line/state", RunningState, retain: true);
        await Until(() => store.State is not null);                          // 다시 구독됨
    }

    [Fact]
    public async Task 브로커가_없으면_연결_안_됨으로_두고_계속_다시_시도한다()
    {
        var port = FreePort();
        await using var src = Source(port, reconnectMax: 1);
        var states = new ConcurrentQueue<ConnectionState>();
        src.ConnectionChanged += states.Enqueue;
        await src.StartAsync();
        await Until(() => states.Count(s => s == ConnectionState.Connecting) >= 2, 10);
        Assert.NotEqual(ConnectionState.Connected, src.Connection);

        using var broker = await StartBroker(port);                          // 나중에 켜지면 붙음
        await Until(() => src.Connection == ConnectionState.Connected, 10);
    }

    [Fact]
    public async Task 브로커_주소가_비면_시작하지_않는다()
    {
        var src = new MqttLineSource(Options.Create(new LineOptions { Mode = "mqtt", BrokerHost = "" }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => src.StartAsync());
    }
}
