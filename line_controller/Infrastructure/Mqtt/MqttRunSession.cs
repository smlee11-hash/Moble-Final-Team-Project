using System.Buffers;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using Moble.LineContracts;
using MQTTnet;
using MQTTnet.Exceptions;
using MQTTnet.Protocol;

namespace LineController;

internal sealed class MqttSessionInterruptedException(string message, Exception? inner = null) : IOException(message, inner);

internal sealed class MqttRunSession(RunSettings settings, RunController controller, Stopwatch processUptime, IntegratedLine? line = null)
{
    // MQTT 수신 콜백은 본문만 넘긴다. 운전 상태와 명령 ID 기록은 한 곳에서 순서대로 처리한다.
    private readonly Channel<RunEvent> _events = Channel.CreateUnbounded<RunEvent>(
        new UnboundedChannelOptions { SingleReader = true });

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var factory = new MqttClientFactory();
        var r1 = new LineLinkStatus("라인 컨트롤러 (C#)", "R1", $"MQTT {settings.Host}:{settings.Port}", true);
        LineLinkStatus[] offline = [r1 with { Connected = false }];
        var options = new MqttClientOptionsBuilder()
            .WithClientId($"r1-{Guid.NewGuid():N}")
            .WithTcpServer(settings.Host, settings.Port)
            .WithCleanSession()
            .WithTimeout(TimeSpan.FromSeconds(5))
            .WithWillTopic(LineTopics.Links)
            .WithWillPayload(JsonSerializer.Serialize(offline, LineMessageJson.Options))
            .WithWillQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .WithWillRetain(true);

        if (Environment.GetEnvironmentVariable("R1_MQTT_USERNAME") is { Length: > 0 } username)
            options.WithCredentials(username, Environment.GetEnvironmentVariable("R1_MQTT_PASSWORD") ?? "");

        if (settings.UseTls)
            options.WithTlsOptions(tls => tls.UseTls());

        using var client = factory.CreateMqttClient();
        using var disconnected = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var statePublishGate = new SemaphoreSlim(1);
        var stopWake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) {
            SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite,
        });
        void SignalSoftwareStop()
        {
            stopWake.Writer.TryWrite(true);
            _events.Writer.TryWrite(new LineTick());
        }
        LineStateInfo? publishedState = null;

        async Task PublishPriorityStopsAsync(string connectionId)
        {
            string? publishedStop = null;
            try
            {
                await foreach (bool _ in stopWake.Reader.ReadAllAsync(disconnected.Token))
                {
                    if (line?.SoftwareStopForPublish is not { } stop || stop.Id == publishedStop)
                        continue;
                    // 별도 발행 경로에서 로봇과 플로터에 정지를 보낸다. 일반 USB 응답 또는 화면 발행이 끝날 때까지 기다리지 않는다.
                    await Task.WhenAll(IntegratedLine.SoftwareStopRequests(stop, connectionId).Select(entry =>
                        PublishAsync(client, entry.Topic, entry.Body, retain: false, disconnected.Token)));
                    publishedStop = stop.Id;
                }
            }
            catch (OperationCanceledException) when (disconnected.IsCancellationRequested) { }
            catch (Exception error)
            {
                _events.Writer.TryComplete(new MqttSessionInterruptedException("우선 정지의 MQTT 전달을 확인하지 못했습니다.", error));
            }
        }

        async Task PublishLineStateAsync(LineStateInfo? newState = null)
        {
            await statePublishGate.WaitAsync(disconnected.Token);
            try
            {
                double seconds = Math.Floor(processUptime.Elapsed.TotalSeconds);
                if (newState is null && (publishedState is null || publishedState.UptimeSec == seconds))
                    return;

                // 장비 응답을 기다리는 동안에도 마지막 상태에 프로그램 경과 시간을 채워 WPF에 보낸다.
                // 시간 갱신과 상태 전환을 순서대로 발행해 이전 상태가 최신 유지 메시지를 덮지 않게 한다.
                var updated = (newState ?? publishedState!) with { UptimeSec = seconds };
                if (line?.CurrentSoftwareStop is not null)
                    updated = updated with { Run = RunState.EStop, RunHold = true,
                        RunHoldReason = updated.Run == RunState.EStop ? updated.RunHoldReason : "소프트웨어 운전 정지",
                        StartLotAllowed = false, StartLotBlockReason = "소프트웨어 운전 정지", DrainCompleted = false };
                await PublishAsync(client, LineTopics.State, updated, retain: true, disconnected.Token,
                    logToConsole: newState is not null);
                publishedState = updated;
            }
            finally
            {
                statePublishGate.Release();
            }
        }

        async Task RefreshLineStateAsync()
        {
            using var refresh = new PeriodicTimer(TimeSpan.FromSeconds(1));
            try
            {
                while (await refresh.WaitForNextTickAsync(disconnected.Token))
                    await PublishLineStateAsync();
            }
            catch (OperationCanceledException) when (disconnected.IsCancellationRequested) { }
            catch (Exception error)
            {
                // 상태 발행에 실패하면 운전 세션도 오류를 받고 기존 종료 절차를 실행한다.
                _events.Writer.TryComplete(error);
            }
        }

        client.DisconnectedAsync += _ =>
        {
            disconnected.Cancel();
            return Task.CompletedTask;
        };
        client.ApplicationMessageReceivedAsync += args =>
        {
            // 브로커에 남은 과거 명령은 건너뛴다. MES 로트는 재접속 시에도 필요한 현재 상태다.
            if (!args.ApplicationMessage.Retain ||
                (line is not null && args.ApplicationMessage.Topic == IntegratedLine.MesLotTopic))
                _events.Writer.TryWrite(new ReceivedMessage(
                    args.ApplicationMessage.Topic, args.ApplicationMessage.Payload.ToArray(), Stopwatch.GetTimestamp()));

            return Task.CompletedTask;
        };

        try
        {
            await client.ConnectAsync(options.Build(), cancellationToken);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested &&
            error is MqttCommunicationException or TimeoutException or System.Net.Sockets.SocketException)
        {
            throw new MqttSessionInterruptedException(error.Message, error);
        }
        Task timer = Task.CompletedTask;
        Task stateRefresh = Task.CompletedTask;
        Task priorityStops = Task.CompletedTask;
        try
        {
            var topics = line is null ? [LineTopics.Command, LineTopics.CommandResultRequest] : IntegratedLine.InputTopics;
            var filters = factory.CreateSubscribeOptionsBuilder();
            foreach (string topic in topics)
                filters.WithTopicFilter(filter => filter.WithTopic(topic)
                    .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce));
            var subscription = await client.SubscribeAsync(filters.Build(), disconnected.Token);

            if (subscription.Items.Any(item => (int)item.ResultCode >= 128))
                throw new InvalidOperationException("MQTT 브로커가 운전 명령 또는 결과 조회 구독을 거부했습니다.");

            // R6가 이번 연결에서 만든 재검 요청인지 확인할 수 있도록, 구독이 성공한 뒤 연결 번호를 발급한다.
            r1 = r1 with { LastSeen = DateTimeOffset.UtcNow, R1ConnectionId = line is null ? null : Guid.NewGuid().ToString("N") };
            if (line is not null)
            {
                line.OpenMqttConnection(r1.R1ConnectionId!);
                line.SoftwareStopSignaled += SignalSoftwareStop;
                priorityStops = PublishPriorityStopsAsync(r1.R1ConnectionId!);
                if (line.CurrentSoftwareStop is not null)
                    SignalSoftwareStop();
            }
            var initialState = line?.InitialStateForPublish() ?? controller.State;
            await PublishLineStateAsync(initialState);
            if (line is not null)
            {
                await PublishAsync(client, LineTopics.Discs, line.InitialDiscPositionsForPublish(), retain: true, disconnected.Token);
                await PublishAsync(client, IntegratedLine.CountersTopic, line.InitialCountersForPublish(), retain: true, disconnected.Token);
                await PublishAsync(client, LineTopics.Pallets, line.InitialPalletsForPublish(), retain: true, disconnected.Token);
                await PublishAsync(client, LineTopics.Alarms, line.ActiveAlarms, retain: true, disconnected.Token);
            }
            LineLinkStatus[] publishedLinks = line is null ? [r1] : [r1, .. line.DeviceLinks()];
            await PublishAsync(client, LineTopics.Links, publishedLinks, retain: true, disconnected.Token);
            // 이전 유지 상태를 새 연결의 현재값으로 표시하는 일을 피하고, MES에도 연결 복원 뒤의 상태를 알린다.
            if (line is not null)
                await PublishLineStateAsync(initialState);

            Console.WriteLine($"[MQTT] {settings.Host}:{settings.Port} 연결 · {LineTopics.Command} 구독 · {initialState.Run}");
            timer = line is null ? Task.CompletedTask : EnqueueTicksAsync(disconnected.Token);
            stateRefresh = RefreshLineStateAsync();

            await foreach (RunEvent item in _events.Reader.ReadAllAsync(disconnected.Token))
            {
                disconnected.Token.ThrowIfCancellationRequested();
                if (line is not null)
                {
                    var output = item is ReceivedMessage message
                        ? line.Receive(message.Topic, message.Payload, message.ReceivedAt, disconnected.Token)
                        : line.Tick(disconnected.Token);
                    foreach (var entry in output)
                    {
                        // 버튼 입력이 일반 동작을 계산하는 도중 도착해도 대기 중이던 이동 명령을 발행하지 않는다.
                        var stop = line.CurrentSoftwareStop;
                        if ((stop is not null && !entry.WhileSoftwareStopped &&
                            (entry.Topic.EndsWith("/cmd", StringComparison.Ordinal) ||
                                entry.Topic == IntegratedLine.DockAccessReplyTopic)) ||
                            (entry.StopResetId is not null && entry.StopResetId != stop?.Id))
                            continue;
                        if (entry.Body is LineStateInfo state)
                            await PublishLineStateAsync(state);
                        else
                            await PublishAsync(client, entry.Topic, entry.Body, entry.Retain, disconnected.Token);
                    }
                    LineLinkStatus[] links = [r1, .. line.DeviceLinks()];
                    if (!publishedLinks.SequenceEqual(links))
                    {
                        await PublishAsync(client, LineTopics.Links, links, retain: true, disconnected.Token);
                        publishedLinks = links;
                    }
                    if (line.HasPendingOperator)
                        _events.Writer.TryWrite(new LineTick());
                    continue;
                }
                if (item is ReceivedMessage received)
                {
                    if (received.Topic == LineTopics.CommandResultRequest)
                        await SendCommandResultAsync(client, received.Payload, disconnected.Token);
                    else if (received.Topic == LineTopics.Command)
                        await HandleCommandAsync(client, received.Payload, disconnected.Token);
                    continue;
                }

                if (item is StartFinished result)
                {
                    CommandAck reply = controller.CompleteStart(result.CmdId, result.PulseOutput);
                    await PublishAsync(client, LineTopics.CommandAck, reply, retain: false, disconnected.Token);
                    if (reply.Status == AckStatus.Done)
                        await PublishLineStateAsync(controller.State);
                }
            }
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested &&
            (error is MqttCommunicationException or TimeoutException ||
             error is OperationCanceledException && disconnected.IsCancellationRequested ||
             error is InvalidOperationException && !client.IsConnected))
        {
            throw new MqttSessionInterruptedException("MQTT 연결이 끊겼습니다.", error);
        }
        finally
        {
            if (line is not null)
                line.SoftwareStopSignaled -= SignalSoftwareStop;
            disconnected.Cancel();
            await Task.WhenAll(timer, stateRefresh, priorityStops);
            if (client.IsConnected)
            {
                using var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    // 정상 DISCONNECT를 보내면 브로커는 LWT를 발행하지 않는다. 종료 직전에 R1이 직접 알린다.
                    await PublishAsync(client, LineTopics.Links, offline, retain: true, closeTimeout.Token);
                    await client.DisconnectAsync(factory.CreateClientDisconnectOptionsBuilder().Build(), closeTimeout.Token);
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine($"[MQTT] 종료 상태 전송 미확인 · {error.Message}");
                }
            }
        }
    }

    private async Task EnqueueTicksAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        try
        {
            _events.Writer.TryWrite(new LineTick());
            while (await timer.WaitForNextTickAsync(token))
                _events.Writer.TryWrite(new LineTick());
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task SendCommandResultAsync(IMqttClient client, byte[] payload, CancellationToken cancellationToken)
    {
        var request = ReadJson<CommandResultRequest>(payload);
        if (string.IsNullOrWhiteSpace(request?.CmdId))
            return;

        // WPF가 다시 접속해도 이 경로는 기존 응답만 읽는다. 구동 명령은 R2에 보내지 않는다.
        var previous = controller.PreviousReply(request.CmdId);
        var result = new CommandResult(request.CmdId, previous is not null, previous?.Status, previous?.Reason);
        await PublishAsync(client, LineTopics.CommandResult, result, retain: false, cancellationToken);
    }

    private async Task HandleCommandAsync(IMqttClient client, byte[] payload, CancellationToken cancellationToken)
    {
        var command = ReadJson<LineCommand>(payload);
        if (command is null || string.IsNullOrWhiteSpace(command.CmdId))
        {
            Console.WriteLine("[MQTT] cmdId가 없는 요청을 건너뜁니다.");
            return;
        }

        if (command.Ts is null || string.IsNullOrWhiteSpace(command.User) || string.IsNullOrWhiteSpace(command.Cmd))
        {
            await PublishAsync(client, LineTopics.CommandAck,
                new CommandAck(command.CmdId, AckStatus.Err, "운전 요청에 ts, user, cmd가 필요합니다."),
                retain: false, cancellationToken);
            return;
        }

        if (command.Cmd != "RUN")
        {
            await PublishAsync(client, LineTopics.CommandAck,
                new CommandAck(command.CmdId, AckStatus.Err, "현재 단계에서는 RUN만 지원합니다."),
                retain: false, cancellationToken);
            return;
        }

        if (controller.PreviousReply(command.CmdId) is { } previous)
        {
            await PublishAsync(client, LineTopics.CommandAck, previous, retain: false, cancellationToken);
            return;
        }

        // 이 응답은 R1의 접수 확인이다. R2 응답을 기다리기 전에 먼저 WPF 쪽으로 알린다.
        await PublishAsync(client, LineTopics.CommandAck, new CommandAck(command.CmdId, AckStatus.Ack),
            retain: false, cancellationToken);

        if (controller.BeginStart(command.CmdId) is { } rejection)
            await PublishAsync(client, LineTopics.CommandAck, rejection, retain: false, cancellationToken);
        else
            _ = WaitForBeltStartAsync(command.CmdId, cancellationToken);
    }

    private static T? ReadJson<T>(byte[] payload) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(payload, LineMessageJson.Options);
        }
        catch (JsonException)
        {
            Console.WriteLine("[MQTT] JSON 형식이 잘못된 요청을 건너뜁니다.");
            return null;
        }
    }

    private async Task WaitForBeltStartAsync(string cmdId, CancellationToken cancellationToken)
    {
        try
        {
            bool pulseOutput = await controller.RequestBeltStartAsync(cancellationToken);
            _events.Writer.TryWrite(new StartFinished(cmdId, pulseOutput));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 콘솔 종료 또는 MQTT 연결 종료 시 모의 구동 대기를 함께 종료한다.
        }
    }

    private static async Task PublishAsync<T>(IMqttClient client, string topic, T value, bool retain,
        CancellationToken cancellationToken, bool logToConsole = true)
    {
        string payload = JsonSerializer.Serialize(value, LineMessageJson.Options);
        var result = await client.PublishAsync(new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(payload)
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .WithRetainFlag(retain)
            .Build(), cancellationToken);

        if (!result.IsSuccess)
            throw new InvalidOperationException($"MQTT 발행 실패 ({topic}): {result.ReasonCode}");

        if (!logToConsole)
            return;

        if (value is CommandAck reply)
            Console.WriteLine($"[MQTT] {topic} {reply.CmdId} {reply.Status.ToString().ToUpperInvariant()} {reply.Reason}".TrimEnd());
        else
            Console.WriteLine($"[MQTT] {topic} {payload}");
    }

    private abstract record RunEvent;
    private sealed record ReceivedMessage(string Topic, byte[] Payload, long ReceivedAt) : RunEvent;
    private sealed record StartFinished(string CmdId, bool PulseOutput) : RunEvent;
    private sealed record LineTick : RunEvent;
}
