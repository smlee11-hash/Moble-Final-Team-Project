using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LineController;

internal sealed class R2SerialSession(IR2SerialLink link, TimeSpan timeout)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
    private readonly byte[] _buffer = new byte[256];
    private readonly byte[] _line = new byte[1024];
    private int _bufferOffset;
    private int _bufferLength;
    private int _lineLength;
    private bool _discardLine;

    // R1을 다시 실행해도 이전 세션의 요청 ID와 충돌하지 않는다.
    public static string NewCommandId() => Guid.NewGuid().ToString("N").ToUpperInvariant();

    public R2Reply Query(string? targetCmdId, CancellationToken cancellationToken, TimeSpan? responseTimeout = null)
    {
        string queryId = NewCommandId();
        R2Reply reply = Exchange(new(queryId, "STATE?", targetCmdId), cancellationToken, responseTimeout);
        if (targetCmdId is not null &&
            (reply.TargetCmdId != targetCmdId || reply.TargetStatus is not ("RUNNING" or "DONE" or "ERR" or "UNKNOWN")))
            throw new InvalidDataException($"R2가 기존 명령 {targetCmdId}의 상태를 식별해서 답하지 않았습니다.");

        return reply;
    }

    public R2Reply Execute(string cmdId, string command, CancellationToken cancellationToken) =>
        Exchange(new(cmdId, command), cancellationToken);

    public R2Reply SetMainBeltSpeed(string cmdId, int speedMmPerSecond, CancellationToken cancellationToken) =>
        Exchange(new(cmdId, "MAIN_SET_SPEED", Params: new(speedMmPerSecond)), cancellationToken);

    public R2Reply ApplyRecipe(string lotNo, int recipeId, int recipeVersion, double beltSpeedMmPerSecond,
        CancellationToken cancellationToken, TimeSpan? responseTimeout = null) =>
        Exchange(new(NewCommandId(), "APPLY_RECIPE", LotNo: lotNo, RecipeId: recipeId, RecipeVersion: recipeVersion,
            Params: new(beltSpeedMmPerSecond)), cancellationToken,
            responseTimeout is { } remaining && remaining < timeout ? remaining : timeout);

    private R2Reply Exchange(R2Request request, CancellationToken cancellationToken, TimeSpan? responseTimeout = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var timer = Stopwatch.StartNew();
        Console.WriteLine($"[R1 → R2] {request.Cmd} · {request.CmdId}" +
            (request.TargetCmdId is null ? "" : $" · 조회 대상 {request.TargetCmdId}"));
        link.Write(JsonSerializer.Serialize(request, JsonOptions));

        // LF까지 모아서 한 건만 비교한다. COM의 한 번 읽기에는 문장의 일부나 여러 문장이 같이 올 수 있다.
        while (timer.Elapsed < (responseTimeout ?? timeout))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_bufferOffset == _bufferLength)
            {
                _bufferLength = link.Read(_buffer);
                _bufferOffset = 0;
                if (_bufferLength == 0)
                    continue;
            }

            R2Reply? reply = ReadByte(_buffer[_bufferOffset++]);
            if (reply?.CmdId != request.CmdId)
                continue;

            if (reply.Status == "ACK")
                Console.WriteLine($"[R2 → R1] ACK · {reply.CmdId}");
            else if (reply.Status == "ERR")
                throw new InvalidOperationException($"R2 {request.Cmd} 실패 · {reply.Reason ?? "사유 미보고"} · {request.CmdId}");
            else if (request.Cmd == "STATE?" ? IsCompleteState(reply) : reply.Status == "DONE")
                return reply;
        }

        throw new TimeoutException($"R2 {request.Cmd} 최종 응답 미확인 · {request.CmdId}");
    }

    private R2Reply? ReadByte(byte value)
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

    private static bool IsCompleteState(R2Reply reply) =>
        reply.Type == "STATE" && reply.ExitBlocked.HasValue && reply.PusherOutput.HasValue &&
        reply.MainPulseOutput.HasValue && reply.AuxPulseOutput.HasValue &&
        reply.ReturnState is "CONFIRMED" or "ESTIMATED" or "UNKNOWN";

    private sealed record R2Request(string CmdId, string Cmd, string? TargetCmdId = null,
        string? LotNo = null, int? RecipeId = null, int? RecipeVersion = null, RecipeParameters? Params = null);
    private sealed record RecipeParameters([property: JsonPropertyName("belt_speed_mm_s")] double BeltSpeedMmPerSecond);
}
