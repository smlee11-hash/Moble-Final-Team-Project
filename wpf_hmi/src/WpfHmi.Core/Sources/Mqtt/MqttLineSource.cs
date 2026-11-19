using System.Buffers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Protocol;
using WpfHmi.Core.Models;
using WpfHmi.Core.Options;

namespace WpfHmi.Core.Sources.Mqtt;

/// <summary>
/// 진짜 라인 데이터: MQTT 브로커(R6 제공)에 붙어 R1 라인 컨트롤러와 주고받는다 (Line:Mode=mqtt).
/// - 접속이 끊기면 1 → 2 → 4 … 최대 Line:ReconnectMaxSec 초 간격으로 다시 붙는다 (MQTTnet 5에는 자동 재연결이 없음).
/// - 붙을 때마다 다시 구독한다 → R1이 유지(retain) 발행한 상태·설비·알람으로 화면이 다시 채워진다.
/// - 명령은 line/cmd에 QoS 1, Retain 끔. 끊겨 있으면 보내지 않는다 (화면은 "응답 없음").
/// - 재접속해도 명령을 자동으로 다시 보내지 않는다 (R1 11-16 ①).
/// </summary>
public sealed class MqttLineSource : ILineSource
{
    private readonly LineOptions _o;
    private readonly ILogger _log;
    private readonly MqttClientFactory _factory = new();
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private volatile IMqttClient? _client;

    public MqttLineSource(IOptions<LineOptions> options, ILogger<MqttLineSource>? logger = null)
    {
        _o = options.Value;
        _log = logger ?? NullLogger<MqttLineSource>.Instance;
    }

    public string ClientId { get; } = $"wpf-hmi-{AppRun.Id}";
    public ConnectionState Connection { get; private set; } = ConnectionState.Disconnected;

    public event Action<ConnectionState>? ConnectionChanged;
    public event Action<LineMessage>? MessageReceived;
    public event Action<Exception>? Error;

    public Task StartAsync(CancellationToken ct = default)
    {
        if (_loop is not null) return Task.CompletedTask;
        if (string.IsNullOrWhiteSpace(_o.BrokerHost))
            throw new InvalidOperationException("브로커 주소(Line:BrokerHost)가 비어 있습니다. appsettings.json을 확인하세요.");
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _loop = Task.Run(() => LoopAsync(_cts.Token));
        return Task.CompletedTask;
    }

    private async Task LoopAsync(CancellationToken token)
    {
        var delay = 1.0;
        var failures = 0;
        while (!token.IsCancellationRequested)
        {
            using var client = _factory.CreateMqttClient();
            var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.DisconnectedAsync += _ => { lost.TrySetResult(); return Task.CompletedTask; };
            client.ApplicationMessageReceivedAsync += e =>
            {
                OnMessage(e.ApplicationMessage.Topic, e.ApplicationMessage.Payload.ToArray());
                return Task.CompletedTask;
            };

            try
            {
                SetConnection(ConnectionState.Connecting);
                await client.ConnectAsync(new MqttClientOptionsBuilder()
                    .WithClientId(ClientId)
                    .WithTcpServer(_o.BrokerHost, _o.BrokerPort)
                    .WithCleanSession()
                    .WithTimeout(TimeSpan.FromSeconds(5))
                    .Build(), token);

                var filters = _factory.CreateSubscribeOptionsBuilder();
                foreach (var topic in LineMapper.SubscribeTopics)
                    filters.WithTopicFilter(f => f.WithTopic(topic).WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce));
                var sub = await client.SubscribeAsync(filters.Build(), token);
                if (sub.Items.Any(i => (int)i.ResultCode >= 128))
                    throw new InvalidOperationException("브로커가 구독을 거부했습니다");

                _client = client;
                SetConnection(ConnectionState.Connected);
                _log.LogInformation("MQTT 연결 {Host}:{Port} (클라이언트 {Id}, 토픽 {Count}개 구독)",
                    _o.BrokerHost, _o.BrokerPort, ClientId, LineMapper.SubscribeTopics.Count);
                delay = 1;
                failures = 0;

                await lost.Task.WaitAsync(token);
                _log.LogWarning("MQTT 연결 끊김 {Host}:{Port} — 다시 연결합니다", _o.BrokerHost, _o.BrokerPort);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // 처음 실패만 경고, 이어지는 재시도 실패는 로그를 덜 남김
                if (failures++ == 0)
                    _log.LogWarning("MQTT 연결 실패 {Host}:{Port}: {Message} — {Delay} s 간격으로 다시 시도", _o.BrokerHost, _o.BrokerPort, ex.Message, delay);
                else
                    _log.LogDebug("MQTT 다시 연결 실패 ({Count}번째): {Message}", failures, ex.Message);
            }
            finally
            {
                _client = null;
            }

            SetConnection(ConnectionState.Disconnected);
            try { await Task.Delay(TimeSpan.FromSeconds(delay), token); }
            catch (OperationCanceledException) { break; }
            delay = Math.Min(delay * 2, Math.Max(1, _o.ReconnectMaxSec));
        }
        SetConnection(ConnectionState.Disconnected);
    }

    private void OnMessage(string topic, byte[] payload)
    {
        try
        {
            if (_log.IsEnabled(LogLevel.Debug))
                _log.LogDebug("받음 {Topic} {Json}", topic, LineMapper.Text(payload));
            var message = LineMapper.Map(topic, payload);
            if (message is null)
            {
                _log.LogDebug("모르는 토픽 {Topic} — 무시", topic);
                return;
            }
            MessageReceived?.Invoke(message);
        }
        catch (Exception ex)
        {
            // 깨진 JSON·모르는 값: 그 메시지만 버리고 화면은 그대로 (계획서 7-2)
            _log.LogWarning("받은 메시지를 읽지 못해 버림 {Topic}: {Message} / {Json}", topic, ex.Message, LineMapper.Text(payload));
        }
    }

    public async Task SendAsync(LineCommand command)
    {
        if (_client is not { IsConnected: true })
        {
            _log.LogWarning("MQTT에 연결되지 않아 명령을 보내지 못함 {CmdId} {Cmd}", command.CmdId, command.Cmd);
            return;
        }
        try
        {
            await PublishAsync(LineMapper.CommandTopic, LineMapper.ToPayload(command));
        }
        catch (Exception ex)
        {
            _log.LogWarning("명령 발행 실패 {CmdId} {Cmd}: {Message}", command.CmdId, command.Cmd, ex.Message);
            Error?.Invoke(ex);
        }
    }

    /// <summary>놓친 결과 조회: line/cmd/result/get에 {cmdId}, QoS 1·Retain 끔. 답은 line/cmd/result (7-5).</summary>
    public async Task RequestResultAsync(string cmdId)
    {
        if (_client is not { IsConnected: true })
        {
            _log.LogWarning("MQTT에 연결되지 않아 결과 조회를 보내지 못함 {CmdId}", cmdId);
            return;
        }
        try
        {
            await PublishAsync(LineMapper.ResultRequestTopic, LineMapper.ToResultRequestPayload(cmdId));
            _log.LogInformation("결과 조회 보냄 {CmdId}", cmdId);
        }
        catch (Exception ex)
        {
            _log.LogWarning("결과 조회 발행 실패 {CmdId}: {Message}", cmdId, ex.Message);
            Error?.Invoke(ex);
        }
    }

    /// <summary>
    /// line/state 다시 받기 (착수 결과 확인): 같은 토픽을 다시 구독하면 브로커가 유지 발행(retain)된 최신 line/state를 다시 보낸다.
    /// </summary>
    public async Task RefreshStateAsync()
    {
        if (_client is not { IsConnected: true } client)
        {
            _log.LogWarning("MQTT에 연결되지 않아 line/state를 다시 받지 못함");
            return;
        }
        try
        {
            var opts = _factory.CreateSubscribeOptionsBuilder()
                .WithTopicFilter(f => f.WithTopic(LineMapper.StateTopic).WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce))
                .Build();
            await client.SubscribeAsync(opts);
            _log.LogInformation("line/state 다시 구독 (최신 상태 확인)");
        }
        catch (Exception ex)
        {
            _log.LogWarning("line/state 다시 구독 실패: {Message}", ex.Message);
            Error?.Invoke(ex);
        }
    }

    private async Task PublishAsync(string topic, byte[] payload)
    {
        var client = _client ?? throw new InvalidOperationException("연결 끊김");
        var result = await client.PublishAsync(new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(payload)
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .WithRetainFlag(false)
            .Build());
        if (!result.IsSuccess)
            throw new InvalidOperationException($"발행 실패 ({result.ReasonCode})");
        _log.LogDebug("보냄 {Topic} {Json}", topic, LineMapper.Text(payload));
    }

    public async Task StopAsync()
    {
        if (_cts is null) return;
        var client = _client;
        if (client is { IsConnected: true })
        {
            try
            {
                using var t = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await client.DisconnectAsync(new MqttClientDisconnectOptionsBuilder().Build(), t.Token);
            }
            catch (Exception ex) { _log.LogDebug("MQTT 끊기 중 오류: {Message}", ex.Message); }
        }
        _cts.Cancel();
        if (_loop is not null)
        {
            try { await _loop; } catch (OperationCanceledException) { }
        }
        _cts.Dispose();
        _cts = null;
        _loop = null;
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    private void SetConnection(ConnectionState state)
    {
        if (Connection == state) return;
        Connection = state;
        ConnectionChanged?.Invoke(state);
    }
}
