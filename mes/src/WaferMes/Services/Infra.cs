using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Unicode;
using System.Threading.Channels;

namespace WaferMes.Services;

/// <summary>JSON 설정: 속성 이름은 snake_case (WPF·웹·Python 쪽과 같은 이름), 한글은 그대로.</summary>
public static class Json
{
    public static readonly JsonSerializerOptions Opts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    public static string Ser(object? o) => JsonSerializer.Serialize(o, Opts);
    public static JsonNode? Node(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        try { return JsonNode.Parse(s); } catch (JsonException) { return s; }
    }

    // 받은 메시지에서 값 꺼내기 (없거나 형식이 다르면 null)
    public static string? Str(this JsonObject p, string k) => p[k] switch
    {
        null => null,
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonValue v => v.ToJsonString(),
        _ => p[k]!.ToJsonString(),
    };

    public static int? Int(this JsonObject p, string k)
    {
        if (p[k] is not JsonValue v) return null;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<double>(out var d)) return (int)d;
        if (v.TryGetValue<string>(out var s) && int.TryParse(s, out var j)) return j;
        return null;
    }

    public static double? Dbl(this JsonObject p, string k)
    {
        if (p[k] is not JsonValue v) return null;
        if (v.TryGetValue<double>(out var d)) return d;
        if (v.TryGetValue<string>(out var s) && double.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, out var e)) return e;
        return null;
    }

    public static bool? Bool(this JsonObject p, string k)
    {
        if (p[k] is not JsonValue v) return null;
        if (v.TryGetValue<bool>(out var b)) return b;
        if (v.TryGetValue<int>(out var i)) return i != 0;
        return null;
    }

    public static JsonArray Arr(this JsonObject p, string k) => p[k] as JsonArray ?? [];
}

/// <summary>MES → MQTT 보낼 메시지. 서비스는 여기에 넣기만 하고, MqttWorker가 꺼내 보낸다.</summary>
public interface IMqttOut
{
    void Publish(string topic, object payload, bool retain = false, Func<bool>? isCurrent = null);
}

public sealed class MqttOutbox : IMqttOut
{
    public Channel<(string Topic, string Payload, bool Retain, Func<bool>? IsCurrent)> Queue { get; } =
        Channel.CreateBounded<(string, string, bool, Func<bool>?)>(new BoundedChannelOptions(5000) { FullMode = BoundedChannelFullMode.DropOldest });

    public void Publish(string topic, object payload, bool retain = false, Func<bool>? isCurrent = null) =>
        Queue.Writer.TryWrite((topic, payload as string ?? Json.Ser(payload), retain, isCurrent));
}

/// <summary>웹 화면 실시간 갱신(SSE)용 방송. 화면 하나당 채널 하나.</summary>
public sealed class LiveHub
{
    private readonly Lock _lock = new();
    private readonly List<Channel<string>> _subs = [];

    public Channel<string> Subscribe()
    {
        var ch = Channel.CreateBounded<string>(new BoundedChannelOptions(500) { FullMode = BoundedChannelFullMode.DropOldest });
        lock (_lock) _subs.Add(ch);
        return ch;
    }

    public void Unsubscribe(Channel<string> ch) { lock (_lock) _subs.Remove(ch); }

    public void Send(object msg)
    {
        var s = Json.Ser(msg);
        lock (_lock) foreach (var ch in _subs) ch.Writer.TryWrite(s);
    }
}
