using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LineController;

internal sealed class R2SerialSession
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
    private static readonly TimeSpan LcdTimeout = TimeSpan.FromMilliseconds(1500);
    private readonly IR2SerialLink? _link;
    private readonly R2SerialDispatcher? _dispatcher;
    private readonly TimeSpan _timeout;
    private readonly byte[] _buffer = new byte[256];
    private readonly R2ReplyFramer _framer = new();
    private int _bufferOffset;
    private int _bufferLength;

    public R2SerialSession(IR2SerialLink link, TimeSpan timeout) => (_link, _timeout) = (link, timeout);
    public R2SerialSession(R2SerialDispatcher dispatcher, TimeSpan timeout) => (_dispatcher, _timeout) = (dispatcher, timeout);

    public bool? TransportConnected => _dispatcher?.Connected;
    public void AddStopButtonHandler(Action<R2Reply>? handler)
    {
        if (_dispatcher is { } dispatcher) dispatcher.StopButtonChanged += handler;
    }
    public void RemoveStopButtonHandler(Action<R2Reply>? handler)
    {
        if (_dispatcher is { } dispatcher) dispatcher.StopButtonChanged -= handler;
    }

    // R1을 다시 실행해도 이전 세션의 요청 ID와 충돌하지 않는다.
    public static string NewCommandId() => Guid.NewGuid().ToString("N").ToUpperInvariant();

    public R2Reply Query(string? targetCmdId, CancellationToken cancellationToken, TimeSpan? responseTimeout = null)
    {
        string queryId = NewCommandId();
        R2Reply reply = Exchange(new(queryId, "STATE?", targetCmdId), cancellationToken, responseTimeout);
        return ValidateTarget(reply, targetCmdId);
    }

    private static R2Reply ValidateTarget(R2Reply reply, string? targetCmdId)
    {
        if (targetCmdId is not null &&
            (reply.TargetCmdId != targetCmdId || reply.TargetStatus is not ("RUNNING" or "DONE" or "ERR" or "UNKNOWN")))
            throw new InvalidDataException($"R2가 기존 명령 {targetCmdId}의 상태를 식별해서 답하지 않았습니다.");

        return reply;
    }

    public R2Reply Execute(string cmdId, string command, CancellationToken cancellationToken) =>
        Exchange(new(cmdId, command), cancellationToken);

    public Task<R2Reply> ExecuteAsync(string cmdId, string command, CancellationToken cancellationToken,
        TimeSpan? responseTimeout = null, TimeSpan? ackTimeout = null) =>
        _dispatcher is { } dispatcher
            ? ExchangeDispatchedAsync(dispatcher, new(cmdId, command), cancellationToken, responseTimeout ?? _timeout, ackTimeout)
            : Task.FromResult(Exchange(new(cmdId, command), cancellationToken, responseTimeout));

    public async Task<R2Reply> QueryAsync(string targetCmdId, CancellationToken cancellationToken)
    {
        if (_dispatcher is not { } dispatcher)
            return Query(targetCmdId, cancellationToken);
        R2Reply reply = await ExchangeDispatchedAsync(dispatcher, new(NewCommandId(), "STATE?", targetCmdId),
            cancellationToken, _timeout).ConfigureAwait(false);
        return ValidateTarget(reply, targetCmdId);
    }

    public R2Reply SetMainBeltSpeed(string cmdId, int speedMmPerSecond, CancellationToken cancellationToken) =>
        Exchange(new(cmdId, "MAIN_SET_SPEED", Params: new(speedMmPerSecond)), cancellationToken);

    public Task<R2Reply> QueryInspectionDisplaySessionAsync(long? usbSession, CancellationToken token) =>
        ExchangeInspectionDisplayAsync(new(NewCommandId(), "LCD_SESSION?"), usbSession, token);

    public Task<R2Reply> SetInspectionDisplayAsync(string cmdId, string lcdSessionId, int displaySeq, string state,
        long? usbSession, CancellationToken token) =>
        ExchangeInspectionDisplayAsync(new(cmdId, "LCD_DISPLAY", DisplaySeq: displaySeq, State: state,
            LcdSessionId: lcdSessionId), usbSession, token);

    private Task<R2Reply> ExchangeInspectionDisplayAsync(R2Request request, long? usbSession, CancellationToken token) =>
        _dispatcher is { } dispatcher
            ? ExchangeDispatchedAsync(dispatcher, request, token, LcdTimeout, usbSession: usbSession)
            : Task.FromResult(Exchange(request, token, LcdTimeout));

    public Task<R2Reply> ResetSoftwareStopAsync(string cmdId, string stopToken, long? usbSession, CancellationToken token) =>
        _dispatcher is { } dispatcher
            ? ExchangeDispatchedAsync(dispatcher, new(cmdId, "SOFTWARE_STOP_RESET", StopToken: stopToken), token,
                TimeSpan.FromSeconds(3), usbSession: usbSession)
            : Task.FromException<R2Reply>(new InvalidOperationException("R2 통합 USB 연결이 필요합니다."));

    public R2Reply SoftwareStopState(CancellationToken token) =>
        Exchange(new(NewCommandId(), "SOFTWARE_STOP_STATE?"), token, TimeSpan.FromMilliseconds(500));

    public R2Reply ApplyRecipe(string lotNo, int recipeId, int recipeVersion, double beltSpeedMmPerSecond,
        CancellationToken cancellationToken, TimeSpan? responseTimeout = null) =>
        Exchange(new(NewCommandId(), "APPLY_RECIPE", LotNo: lotNo, RecipeId: recipeId, RecipeVersion: recipeVersion,
            Params: new(beltSpeedMmPerSecond)), cancellationToken,
            responseTimeout is { } remaining && remaining < _timeout ? remaining : _timeout);

    private static Task<R2Reply> ExchangeDispatchedAsync(R2SerialDispatcher dispatcher, R2Request request,
        CancellationToken cancellationToken, TimeSpan timeout, TimeSpan? ackTimeout = null, long? usbSession = null)
    {
        LogRequest(request);
        return dispatcher.ExchangeAsync(request.CmdId, request.Cmd, JsonSerializer.Serialize(request, JsonOptions),
            timeout, cancellationToken, ackTimeout, usbSession);
    }

    private R2Reply Exchange(R2Request request, CancellationToken cancellationToken, TimeSpan? responseTimeout = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TimeSpan limit = responseTimeout ?? _timeout;
        if (_dispatcher is { } dispatcher)
            return ExchangeDispatchedAsync(dispatcher, request, cancellationToken, limit).GetAwaiter().GetResult();

        var link = _link!;
        var timer = Stopwatch.StartNew();
        LogRequest(request);
        link.Write(JsonSerializer.Serialize(request, JsonOptions));

        // LF까지 모아서 한 건만 비교한다. COM의 한 번 읽기에는 문장의 일부나 여러 문장이 같이 올 수 있다.
        while (timer.Elapsed < limit)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_bufferOffset == _bufferLength)
            {
                _bufferLength = link.Read(_buffer);
                _bufferOffset = 0;
                if (_bufferLength == 0)
                    continue;
            }

            R2Reply? reply = _framer.ReadByte(_buffer[_bufferOffset++]);
            if (reply?.CmdId != request.CmdId)
                continue;

            if (reply.Status == "ACK")
                Console.WriteLine($"[R2 → R1] ACK · {reply.CmdId}");
            else if (reply.Status == "ERR")
                throw CommandError(request.Cmd, request.CmdId, reply.Reason);
            else if (IsFinalReply(request.Cmd, reply))
                return reply;
        }

        throw new TimeoutException($"R2 {request.Cmd} 최종 응답 미확인 · {request.CmdId}");
    }

    private static void LogRequest(R2Request request) =>
        Console.WriteLine($"[R1 → R2] {request.Cmd} · {request.CmdId}" +
            (request.TargetCmdId is null ? "" : $" · 조회 대상 {request.TargetCmdId}"));

    internal static R2CommandRejectedException CommandError(string command, string id, string? reason) =>
        new(command, id, reason);

    internal static bool IsFinalReply(string command, R2Reply reply) => command switch
    {
        "STATE?" => reply.Type == "STATE" && reply.ExitBlocked.HasValue && reply.PusherOutput.HasValue &&
            reply.MainPulseOutput.HasValue && reply.AuxPulseOutput.HasValue &&
            reply.ReturnState is "CONFIRMED" or "ESTIMATED" or "UNKNOWN",
        "LCD_SESSION?" => reply.Type == "LCD_SESSION",
        "SOFTWARE_STOP_STATE?" => reply.Type == "STOP_STATE" && reply.StopPressed.HasValue && reply.StopLocked.HasValue,
        _ => reply.Status == "DONE",
    };

    private sealed record R2Request(string CmdId, string Cmd, string? TargetCmdId = null,
        string? LotNo = null, int? RecipeId = null, int? RecipeVersion = null, RecipeParameters? Params = null,
        int? DisplaySeq = null, string? State = null, string? StopToken = null, string? LcdSessionId = null);
    private sealed record RecipeParameters([property: JsonPropertyName("belt_speed_mm_s")] double BeltSpeedMmPerSecond);
}

internal sealed class R2ReplyFramer
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly byte[] _line = new byte[1024];
    private int _lineLength;
    private bool _discardLine;

    public R2Reply? ReadByte(byte value)
    {
        if (value != (byte)'\n')
        {
            if (_lineLength < _line.Length)
                _line[_lineLength++] = value;
            else
                _discardLine = true;
            return null;
        }

        int length = _lineLength;
        bool discard = _discardLine;
        _lineLength = 0;
        _discardLine = false;
        if (discard || length == 0)
            return null;

        try
        {
            var json = _line.AsSpan(0, length);
            if (json[^1] == (byte)'\r')
                json = json[..^1];
            using var document = JsonDocument.Parse(json.ToArray());
            JsonElement root = document.RootElement;
            var reply = root.Deserialize<R2Reply>(JsonOptions);
            if (reply?.Type == "STATE" && (!root.TryGetProperty("activeCmdId", out _) || !root.TryGetProperty("fault", out _)))
                return null;
            if (reply?.Type == "STOP_STATE" &&
                (!root.TryGetProperty("activeCmdId", out _) || !root.TryGetProperty("clampActiveCmdId", out _)))
                return null;
            if (reply?.Type == "STATE")
                return reply with { RecipeStatusReported = root.TryGetProperty("lotNo", out _) &&
                    root.TryGetProperty("recipeId", out _) && root.TryGetProperty("recipeVersion", out _) };
            return reply;
        }
        catch (JsonException)
        {
            // 부팅 안내나 규격과 다른 줄은 명령 완료로 해석하지 않는다.
            return null;
        }
    }
}
