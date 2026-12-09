// AGV 배차 프로그램 — 2팀 최종 프로젝트 R6 (역할 분담 v2: MES 웹과 따로 실행)
// 실행: run_dispatcher.bat   (또는 dotnet run --project agv/dispatcher)
// 설정: dispatcher.json 의 "Mes" 구역 (MES와 같은 DB·브로커를 가리켜야 함)
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Configuration;
using MQTTnet;
using MQTTnet.Protocol;
using WaferAgv;
using WaferMes;
using WaferMes.Data;
using WaferMes.Services;

// 실행 폴더의 dispatcher.json (dotnet run = 이 폴더) → 없으면 프로그램 옆의 것
var file = File.Exists("dispatcher.json") ? Path.GetFullPath("dispatcher.json") : Path.Combine(AppContext.BaseDirectory, "dispatcher.json");
var cfg = new ConfigurationBuilder().AddJsonFile(file, optional: true).AddCommandLine(args).Build();
var opt = cfg.GetSection("Mes").Get<MesOptions>() ?? new MesOptions();
// SQLite 파일 경로가 상대 경로면 dispatcher.json 위치 기준 (어디서 실행해도 MES와 같은 파일)
if (!Path.IsPathRooted(opt.Database.SqliteFile))
    opt.Database.SqliteFile = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, opt.Database.SqliteFile));
if (opt.Mqtt.ClientId == "wafer-mes") opt.Mqtt.ClientId = "wafer-agv-dispatcher";   // MES와 같은 이름이면 브로커가 서로 끊어 버림

var db = new Db(opt.Database);
try { db.Init(opt, () => DateTime.Now); }
catch (Exception ex)
{
    Console.WriteLine($"\n  DB 연결 실패 ({db.Describe}): {ex.Message}\n  → dispatcher.json 의 Database 가 MES와 같은 DB인지 확인하세요.\n");
    return;
}

var outbox = new MqttOutbox();
var disp = new AgvDispatcher(opt, db, outbox);
var inbox = Channel.CreateUnbounded<(string Topic, string Payload, bool Retained, bool LineStopNotice)>();
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
var ct = cts.Token;

var factory = new MqttClientFactory();
var client = factory.CreateMqttClient();
var builder = new MqttClientOptionsBuilder()
    .WithTcpServer(opt.Mqtt.Host, opt.Mqtt.Port)
    .WithClientId(opt.Mqtt.ClientId)
    .WithCleanSession()
    .WithKeepAlivePeriod(TimeSpan.FromSeconds(15))
    .WithWillTopic(Topics.AgvDispatchState)
    .WithWillPayload("""{"online":false}""")   // 프로그램이 갑자기 꺼지면 브로커가 대신 알림 → MES·R1 STATE? 에 UNKNOWN
    .WithWillRetain()
    .WithWillQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce);
if (!string.IsNullOrEmpty(opt.Mqtt.Username)) builder.WithCredentials(opt.Mqtt.Username, opt.Mqtt.Password);
var options = builder.Build();

client.ApplicationMessageReceivedAsync += e =>
{
    var topic = e.ApplicationMessage.Topic;
    var payload = e.ApplicationMessage.ConvertPayloadToString() ?? "";
    var lineStopNotice = disp.QueueLineStopNotice(topic, payload);
    if (!inbox.Writer.TryWrite((topic, payload, e.ApplicationMessage.Retain, lineStopNotice)) && lineStopNotice)
        disp.FinishLineStopNotice();
    return Task.CompletedTask;
};
client.DisconnectedAsync += _ =>
{
    if (disp.MqttConnected) Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] MQTT 끊김 — 자동 재연결 중");
    disp.MqttConnected = false;
    return Task.CompletedTask;
};

Console.WriteLine($"\n  AGV 배차 프로그램 · DB: {db.Describe} · MQTT: {opt.Mqtt.Host}:{opt.Mqtt.Port} ({opt.Mqtt.ClientId})");
Console.WriteLine("  MES 웹을 다시 켜도 이 창이 켜져 있으면 AGV 작업은 계속됩니다. 끝내려면 Ctrl+C\n");
if (disp.Paused)
    Console.WriteLine("  ⚠ 끝나지 않은 AGV 작업이 남아 있어 일시정지로 시작합니다.\n    차량·팔레트 위치를 확인한 뒤 WPF에서 [재개]하기 전에는 AGV 명령을 보내지 않습니다.\n");
if (!opt.Agv.DockPermitRequired && !opt.TestMode) Console.WriteLine("  ⚠ DockPermitRequired=false 는 시험 설정(TestMode)에서만 통합니다 → R1 도크 허가를 받습니다\n");
if (opt.TestMode) Console.WriteLine("  [시험 설정] MES 웹·자동 교환(DISPATCH)을 받습니다. 실제 라인에서는 TestMode=false\n");

var connector = Task.Run(async () =>
{
    var delay = 1;
    while (!ct.IsCancellationRequested)
    {
        if (!client.IsConnected)
        {
            try
            {
                await client.ConnectAsync(options, ct);
                var sub = factory.CreateSubscribeOptionsBuilder();
                foreach (var t in Topics.DispatcherSubscriptions) sub.WithTopicFilter(f => f.WithTopic(t).WithAtLeastOnceQoS());
                await client.SubscribeAsync(sub.Build(), ct);
                await disp.OnConnectedAsync();   // 여기서 MqttConnected=true (끝나지 않은 작업이 있으면 먼저 일시정지)
                Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] MQTT 연결 {opt.Mqtt.Host}:{opt.Mqtt.Port}");
                delay = 1;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                if (delay == 1) Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] 브로커 연결 실패 ({ex.Message}) — 다시 시도");
                delay = Math.Min(delay * 2, 10);
            }
        }
        try { await Task.Delay(TimeSpan.FromSeconds(delay), ct); } catch (OperationCanceledException) { break; }
    }
}, ct);

var sender = Task.Run(async () =>
{
    try
    {
        await foreach (var (topic, payload, retain, isCurrent) in outbox.Queue.Reader.ReadAllAsync(ct))
        {
            // 다시 붙은 뒤 일시정지 판단(OnConnectedAsync)이 끝나야 보냄
            while ((!client.IsConnected || !disp.MqttConnected) && !ct.IsCancellationRequested) await Task.Delay(300, ct);
            try
            {
                var sent = await disp.PublishIfAllowedAsync(topic, payload, isCurrent, () => client.PublishAsync(Msg(topic, payload, retain), ct));
                if (topic is Topics.AgvCmd)
                    Console.WriteLine(sent ? $"[{DateTime.Now:HH:mm:ss}] → agv/cmd {payload}" : $"[{DateTime.Now:HH:mm:ss}] 무효화된 AGV 명령 건너뜀: {payload}");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) { Console.WriteLine($"발행 실패 {topic}: {ex.Message}"); }
        }
    }
    catch (OperationCanceledException) { /* 종료 */ }
}, ct);

var nextTick = DateTime.UtcNow;
while (!ct.IsCancellationRequested)
{
    try
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(200);
        try
        {
            var (topic, payload, retained, lineStopNotice) = await inbox.Reader.ReadAsync(wait.Token);
            try { await disp.HandleAsync(topic, payload, retained); }
            finally { if (lineStopNotice) disp.FinishLineStopNotice(); }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { /* 0.2 s 동안 메시지 없음 */ }

        if (DateTime.UtcNow >= nextTick)
        {
            nextTick = DateTime.UtcNow.AddMilliseconds(500);
            await disp.TickAsync();
        }
    }
    catch (OperationCanceledException) { break; }
    catch (Exception ex) { Console.WriteLine($"처리 실패: {ex.GetBaseException().Message}"); }
}

try
{
    if (client.IsConnected)
    {
        await client.PublishAsync(Msg(Topics.AgvDispatchState, """{"online":false}""", true), CancellationToken.None);
        await client.DisconnectAsync();
    }
}
catch { /* 종료 중 */ }
await Task.WhenAll(connector, sender).ContinueWith(_ => { });

static MqttApplicationMessage Msg(string topic, string payload, bool retain) =>
    new MqttApplicationMessageBuilder()
        .WithTopic(topic)
        .WithPayload(Encoding.UTF8.GetBytes(payload))
        .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
        .WithRetainFlag(retain)
        .Build();
