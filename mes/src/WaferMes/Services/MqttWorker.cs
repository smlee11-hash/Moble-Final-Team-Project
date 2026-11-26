using System.Text;
using System.Threading.Channels;
using MQTTnet;
using MQTTnet.Protocol;

namespace WaferMes.Services;

/// <summary>
/// MQTT 연결 + 처리 루프 (백그라운드).
///  · 받은 메시지는 큐에 넣고 → 한 루프가 순서대로 MesService.HandleAsync
///  · 0.5 s마다 TickAsync (반출 원판 정리, KPI 발행). AGV 재전송·시간 초과는 배차 프로그램(agv/dispatcher)
///  · MES가 보낼 메시지는 MqttOutbox에서 꺼내 발행
///  · 끊기면 자동 재연결, mes/status 유지 메시지 + Last Will(offline)
/// </summary>
public sealed class MqttWorker(MesService mes, MqttOutbox outbox, MesOptions o, ILogger<MqttWorker> log) : BackgroundService
{
    private readonly Channel<(string Topic, string Payload, bool Retained)> _in = Channel.CreateUnbounded<(string, string, bool)>();
    private IMqttClient? _client;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var factory = new MqttClientFactory();
        _client = factory.CreateMqttClient();
        var builder = new MqttClientOptionsBuilder()
            .WithTcpServer(o.Mqtt.Host, o.Mqtt.Port)
            .WithClientId(o.Mqtt.ClientId)
            .WithCleanSession()
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(15))
            .WithWillTopic(Topics.MesStatus)
            .WithWillPayload("""{"state":"offline"}""")
            .WithWillRetain()
            .WithWillQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce);
        if (!string.IsNullOrEmpty(o.Mqtt.Username)) builder.WithCredentials(o.Mqtt.Username, o.Mqtt.Password);
        var options = builder.Build();

        _client.ApplicationMessageReceivedAsync += e =>
        {
            var message = e.ApplicationMessage;
            _in.Writer.TryWrite((message.Topic, message.ConvertPayloadToString() ?? "", message.Retain));
            return Task.CompletedTask;
        };
        _client.DisconnectedAsync += _ =>
        {
            if (mes.MqttConnected) log.LogWarning("MQTT 끊김 — 자동 재연결 중");
            mes.MqttConnected = false;
            mes.Notify("mqtt", ("connected", false), ("text", "MQTT 브로커 끊김 — 자동 재연결 중"));
            return Task.CompletedTask;
        };

        var connector = Task.Run(() => KeepConnectedAsync(factory, options, ct), ct);
        var sender = Task.Run(() => SendLoopAsync(ct), ct);
        var nextTick = DateTime.UtcNow;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                wait.CancelAfter(200);
                try
                {
                    var (topic, payload, retained) = await _in.Reader.ReadAsync(wait.Token);
                    mes.Received++;
                    await mes.HandleAsync(topic, payload, retained);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { /* 0.2 s 동안 메시지 없음 */ }

                if (DateTime.UtcNow >= nextTick)
                {
                    nextTick = DateTime.UtcNow.AddMilliseconds(500);
                    await mes.TickAsync();
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { log.LogError(ex, "처리 실패"); }
        }

        try
        {
            if (_client.IsConnected)
            {
                await _client.PublishAsync(Msg(Topics.MesStatus, """{"state":"offline"}""", true), CancellationToken.None);
                await _client.DisconnectAsync();
            }
        }
        catch { /* 종료 중 */ }
        await Task.WhenAll(connector, sender).ContinueWith(_ => { });
    }

    private async Task KeepConnectedAsync(MqttClientFactory factory, MqttClientOptions options, CancellationToken ct)
    {
        var delay = 1;
        while (!ct.IsCancellationRequested)
        {
            if (!_client!.IsConnected)
            {
                try
                {
                    await _client.ConnectAsync(options, ct);
                    var sub = factory.CreateSubscribeOptionsBuilder();
                    foreach (var t in Topics.Subscriptions) sub.WithTopicFilter(f => f.WithTopic(t).WithAtLeastOnceQoS());
                    await _client.SubscribeAsync(sub.Build(), ct);
                    outbox.Publish(Topics.MesStatus, new { state = "online", since = Fmt.Iso(DateTime.Now) }, retain: true);
                    mes.MqttConnected = true;
                    mes.MarkAllDirty();   // 다시 붙었을 때 화면이 최신 값을 갖도록 유지 메시지 전부 다시 발행
                    mes.Notify("mqtt", ("connected", true), ("text", "MQTT 브로커 연결됨"));
                    log.LogInformation("MQTT 연결 {Host}:{Port}", o.Mqtt.Host, o.Mqtt.Port);
                    delay = 1;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    if (delay == 1) log.LogWarning("MQTT 브로커 {Host}:{Port} 연결 실패 ({Msg}) — 다시 시도", o.Mqtt.Host, o.Mqtt.Port, ex.Message);
                    delay = Math.Min(delay * 2, 10);
                }
            }
            try { await Task.Delay(TimeSpan.FromSeconds(delay), ct); } catch (OperationCanceledException) { break; }
        }
    }

    private async Task SendLoopAsync(CancellationToken ct)
    {
        await foreach (var (topic, payload, retain, isCurrent) in outbox.Queue.Reader.ReadAllAsync(ct))
        {
            while (!_client!.IsConnected && !ct.IsCancellationRequested) await Task.Delay(300, ct);
            if (isCurrent?.Invoke() == false) continue;
            try { await _client.PublishAsync(Msg(topic, payload, retain), ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested) { log.LogWarning("발행 실패 {Topic}: {Msg}", topic, ex.Message); }
        }
    }

    private static MqttApplicationMessage Msg(string topic, string payload, bool retain) =>
        new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(Encoding.UTF8.GetBytes(payload))
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .WithRetainFlag(retain)
            .Build();
}
