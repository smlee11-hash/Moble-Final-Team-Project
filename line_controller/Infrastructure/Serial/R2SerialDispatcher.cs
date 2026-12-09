using System.Collections.Concurrent;
using System.Diagnostics;

namespace LineController;

internal sealed class R2SerialDispatcher : IDisposable
{
    private readonly object _connectionGate = new();
    private readonly ConcurrentQueue<Request> _requests = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _worker;
    private Connection _connection = new(null, "R2 USB 연결을 확인하는 중입니다.");

    public R2SerialDispatcher(Func<IR2SerialLink> open)
    {
        _worker = Task.Run(() => Run(open, _stop.Token));
    }

    public bool? Connected => Volatile.Read(ref _connection).Connected;
    public event Action<R2Reply>? StopButtonChanged;

    public async Task<R2Reply> ExchangeAsync(string id, string command, string json, TimeSpan timeout,
        CancellationToken token, TimeSpan? ackTimeout = null, long? usbSession = null)
    {
        token.ThrowIfCancellationRequested();
        var request = new Request(id, command, json, ackTimeout.HasValue);
        long started = Stopwatch.GetTimestamp();
        lock (_connectionGate)
        {
            if (_connection.Connected is not true)
                throw new R2DisconnectedException(_connection.Issue ?? "R2 USB 연결이 끊겼습니다.");
            if (usbSession.HasValue && _connection.UsbSession != usbSession)
                throw new R2DisconnectedException("R2 USB 연결이 바뀌어 이전 표시 명령을 보내지 않았습니다.");
            _requests.Enqueue(request);
        }
        try
        {
            if (request.Accepted is { } accepted && ackTimeout is { } limit)
            {
                // 고정부는 접수와 최종 응답의 제한 시간이 다르다. 접수를 놓쳐도 실행을 반복하지 않는다.
                var first = await Task.WhenAny(accepted.Task, request.Response.Task).WaitAsync(limit, token)
                    .ConfigureAwait(false);
                if (first == request.Response.Task)
                    return await request.Response.Task.ConfigureAwait(false);
            }
            var remaining = timeout - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero && !request.Response.Task.IsCompleted)
                throw new TimeoutException();
            return await request.Response.Task.WaitAsync(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, token)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"R2 {command} 최종 응답 미확인 · {id}");
        }
        finally
        {
            // 아직 전송하지 않은 요청은 취소한다. 이미 전송된 구동 요청은 다시 보내지 않는다.
            request.Response.TrySetCanceled();
        }
    }

    private void Run(Func<IR2SerialLink> open, CancellationToken token)
    {
        long usbSession = 0;
        while (!token.IsCancellationRequested)
        {
            var waiting = new Dictionary<string, Request>(StringComparer.Ordinal);
            string issue = "R2 USB 연결이 종료되었습니다.";
            try
            {
                var link = open();
                using var linkLifetime = link as IDisposable;
                // 포트를 열 때 UNO가 재부팅할 수 있어 새 요청은 부팅 시간을 지난 뒤 받는다.
                if (token.WaitHandle.WaitOne(TimeSpan.FromSeconds(2)))
                    break;
                usbSession++;
                lock (_connectionGate)
                    Volatile.Write(ref _connection, new(true, null, usbSession));

                RunConnected(link, waiting, usbSession, token);
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException or ArgumentException
                or TimeoutException)
            {
                issue = error.Message;
            }
            finally
            {
                var disconnected = new R2DisconnectedException(issue);
                lock (_connectionGate)
                {
                    Volatile.Write(ref _connection, new(false, issue));
                    while (_requests.TryDequeue(out var request))
                        request.Response.TrySetException(disconnected);
                }
                // 다시 연결되더라도 이전 포트에 보낸 명령은 완료로 가정하거나 재전송하지 않는다.
                foreach (var request in waiting.Values)
                    request.Response.TrySetException(disconnected);
            }

            if (token.WaitHandle.WaitOne(TimeSpan.FromSeconds(2)))
                break;
        }
    }

    private void RunConnected(IR2SerialLink link, Dictionary<string, Request> waiting, long usbSession, CancellationToken token)
    {
        var buffer = new byte[256];
        var framer = new R2ReplyFramer();
        bool softwareStopLocked = false;
        while (!token.IsCancellationRequested)
        {
            foreach (var request in waiting.Values.Where(value => value.Response.Task.IsCompleted).ToArray())
                waiting.Remove(request.Id);

            // USB는 한 곳에서만 읽고 쓴다. FEED 완료 대기 중에도 STATE?와 STOP을 전송할 수 있다.
            while (!token.IsCancellationRequested && _requests.TryDequeue(out var request))
            {
                if (request.Response.Task.IsCompleted)
                    continue;
                if (softwareStopLocked && request.Command is not ("STATE?" or "SOFTWARE_STOP_STATE?" or
                    "SOFTWARE_STOP" or "SOFTWARE_STOP_RESET" or
                    "MAIN_STOP" or "AUX_STOP" or "AUX_CLAMP_STOP" or "LCD_SESSION?" or "LCD_DISPLAY"))
                {
                    request.Response.TrySetException(R2SerialSession.CommandError(request.Command, request.Id, "STOP_LOCKED"));
                    continue;
                }
                if (waiting.TryGetValue(request.Id, out var prior) && prior.Response.Task.IsCompleted)
                    waiting.Remove(request.Id);
                if (!waiting.TryAdd(request.Id, request))
                {
                    request.Response.TrySetException(new InvalidOperationException($"이미 응답을 기다리는 R2 명령입니다 · {request.Id}"));
                    continue;
                }
                link.Write(request.Json);
            }

            int length = link.Read(buffer);
            for (int i = 0; i < length; i++)
            {
                if (framer.ReadByte(buffer[i]) is not { } message)
                    continue;
                var reply = message with { UsbSession = usbSession };
                // UNO가 먼저 정지한 뒤 보내는 알림에는 기존 요청 번호가 없다.
                if (reply.Type == "STOP_BUTTON")
                {
                    softwareStopLocked |= reply.StopPressed == true || reply.StopLocked == true;
                    StopButtonChanged?.Invoke(reply);
                    continue;
                }
                if (reply.CmdId is not { } id || !waiting.TryGetValue(id, out var request))
                    continue;
                if (reply.Status == "ACK")
                {
                    request.Accepted?.TrySetResult();
                    Console.WriteLine($"[R2 → R1] ACK · {id}");
                }
                else if (reply.Status == "ERR")
                {
                    waiting.Remove(id);
                    request.Response.TrySetException(R2SerialSession.CommandError(request.Command, id, reply.Reason));
                }
                else if (R2SerialSession.IsFinalReply(request.Command, reply))
                {
                    waiting.Remove(id);
                    if (request.Command is "STATE?" or "SOFTWARE_STOP_STATE?")
                    {
                        if (reply.Stop is 1 or 2 || reply.StopPressed == true || reply.StopLocked == true)
                            softwareStopLocked = true;
                        StopButtonChanged?.Invoke(reply);
                    }
                    if (request.Command == "SOFTWARE_STOP_RESET" && reply is { StopPressed: false, StopLocked: false })
                        softwareStopLocked = false;
                    request.Response.TrySetResult(reply);
                }
            }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _worker.GetAwaiter().GetResult();
        _stop.Dispose();
    }

    private sealed record Connection(bool? Connected, string? Issue, long? UsbSession = null);

    private sealed record Request(string Id, string Command, string Json, bool TrackAck)
    {
        public TaskCompletionSource<R2Reply> Response { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? Accepted { get; } = TrackAck ? new(TaskCreationOptions.RunContinuationsAsynchronously) : null;
    }
}
