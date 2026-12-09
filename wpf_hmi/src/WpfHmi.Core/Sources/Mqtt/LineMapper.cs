using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using WpfHmi.Core.Models;
using C = Moble.LineContracts;

namespace WpfHmi.Core.Sources.Mqtt;

/// <summary>
/// MQTT JSON ↔ 화면 모델 변환은 여기 한 곳에서만 한다 (계획서 W-7 2절).
/// - R1 공통 타입이 있는 토픽(state·cmd·cmd/ack·cmd/result·equip·event·alarm·link)은 <c>Moble.LineContracts</c> + <c>LineMessageJson.Options</c>로 읽고 쓴다.
/// - 공통 타입이 아직 없는 토픽(discs·counters·pallets)과 검사 결과(event.inspection)는 WPF 데이터목록 v0.2 필드 이름으로 읽는다.
/// - 시각은 R1이 UTC로 보냄 (R1 11-17 ③) → 화면은 이 PC 시각(한국 시각)으로 바꿔서 쓴다.
/// - 모르는 토픽은 null, 깨진 JSON·모르는 값은 예외 → 부르는 쪽이 로그만 남기고 버린다.
/// </summary>
public static class LineMapper
{
    public const string EquipPrefix = C.LineTopics.EquipmentPrefix;

    /// <summary>WPF가 구독하는 토픽 (데이터목록 v0.2 1절 + 명령 응답).</summary>
    public static IReadOnlyList<string> SubscribeTopics { get; } =
    [
        C.LineTopics.State, EquipPrefix + "+", C.LineTopics.Alarms, C.LineTopics.Event,
        "line/discs", "line/counters", "line/pallets", C.LineTopics.Links, C.LineTopics.CommandAck,
        C.LineTopics.CommandResult,
    ];

    public static string CommandTopic => C.LineTopics.Command;
    public static string StateTopic => C.LineTopics.State;
    public static string ResultRequestTopic => C.LineTopics.CommandResultRequest;

    /// <summary>공통 타입이 없는 v0.2 토픽용: camelCase 키, 열거형은 대문자 + 밑줄 (MAIN_BELT, IN_FLIGHT, OK).</summary>
    private static readonly JsonSerializerOptions V02 = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseUpper, allowIntegerValues: false) },
    };

    // ===================== 보내기 =====================

    public static byte[] ToPayload(LineCommand cmd)
    {
        var body = new C.LineCommand(cmd.CmdId, cmd.Ts, cmd.User, cmd.Cmd, cmd.Args);
        return JsonSerializer.SerializeToUtf8Bytes(body, C.LineMessageJson.Options);
    }

    /// <summary>결과 조회 요청 본문 {"cmdId": …} (line/cmd/result/get).</summary>
    public static byte[] ToResultRequestPayload(string cmdId)
        => JsonSerializer.SerializeToUtf8Bytes(new C.CommandResultRequest(cmdId), C.LineMessageJson.Options);

    // ===================== 받기 =====================

    /// <summary>받은 메시지를 화면 모델로. 모르는 토픽이면 null.</summary>
    public static LineMessage? Map(string topic, ReadOnlySpan<byte> payload)
    {
        if (topic.StartsWith(EquipPrefix, StringComparison.Ordinal))
        {
            var key = topic[EquipPrefix.Length..];
            var e = Read<C.EquipmentStatus>(payload);
            return new EquipMessage(new EquipStatus(key, Enum<EquipState>(e.State), e.Sub ?? ""));
        }
        return topic switch
        {
            C.LineTopics.State => new StateMessage(ToState(Read<C.LineStateInfo>(payload)), ToExtras(payload)),
            C.LineTopics.CommandAck => new AckMessage(ToAck(Read<C.CommandAck>(payload))),
            C.LineTopics.CommandResult => new ResultMessage(ToResult(Read<C.CommandResult>(payload))),
            C.LineTopics.Event => new EventMessage(ToEvent(payload)),
            C.LineTopics.Alarms => new AlarmsMessage(ToAlarms(payload)),
            "line/discs" => new DiscsMessage(ReadV02<List<DiscPosition>>(payload)),
            "line/counters" => new CountersMessage(ReadV02<LineCounters>(payload)),
            "line/pallets" => new PalletsMessage(ToPallets(ReadV02<PalletsV02>(payload))),
            C.LineTopics.Links => new LinksMessage(Read<C.LineLinkStatus[]>(payload).Select(ToLink).ToList()),
            _ => null,
        };
    }

    public static string Text(ReadOnlySpan<byte> payload) => Encoding.UTF8.GetString(payload);

    private static T Read<T>(ReadOnlySpan<byte> payload)
        => JsonSerializer.Deserialize<T>(payload, C.LineMessageJson.Options) ?? throw new JsonException("빈 본문");

    private static T ReadV02<T>(ReadOnlySpan<byte> payload)
        => JsonSerializer.Deserialize<T>(payload, V02) ?? throw new JsonException("빈 본문");

    /// <summary>R1 열거형 → 화면 열거형 (이름이 같음). 모르는 값이면 예외 → 그 메시지는 버림.</summary>
    private static TTo Enum<TTo>(System.Enum value) where TTo : struct, System.Enum
        => System.Enum.TryParse<TTo>(value.ToString(), out var r) ? r : throw new JsonException($"모르는 값 {value}");

    private static DateTime Local(DateTimeOffset ts) => ts.ToLocalTime().DateTime;

    private static LineStateInfo ToState(C.LineStateInfo s)
        // lot·nextLot: null·미포함·빈 문자열 = 없음 (11-19, R1은 활성 로트가 없으면 "" 를 보냄)
        => new(Enum<RunState>(s.Run), Enum<ControlMode>(s.Mode), s.Recipe ?? "-", s.RecipeVersion,
            LineStateInfo.LotOrNull(s.Lot), s.UptimeSec, LineStateInfo.LotOrNull(s.NextLot));

    private static CommandAck ToAck(C.CommandAck a) => new(a.CmdId, Enum<AckStatus>(a.Status), a.Reason, ToResultValues(a.Result));

    /// <summary>
    /// R1 #147 DONE.result (객체) → 맨 위 값만 문자열로. 문자열은 그대로, 숫자·true/false는 JSON 글자, null은 null,
    /// 객체·배열은 원문 JSON. 객체가 아니면 null (result 없음).
    /// </summary>
    public static IReadOnlyDictionary<string, string?>? ToResultValues(JsonElement? result)
    {
        if (result is not { ValueKind: JsonValueKind.Object } o) return null;
        var d = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var p in o.EnumerateObject())
            d[p.Name] = p.Value.ValueKind switch
            {
                JsonValueKind.String => p.Value.GetString(),
                JsonValueKind.Null or JsonValueKind.Undefined => null,
                _ => p.Value.GetRawText(),
            };
        return d;
    }

    /// <summary>
    /// line/pallets (v0.2 + H-020-R7-1 slotStates). slotStates가 없거나 null이면 null(기존 번호 기준).
    /// 배열 형식·값 오류는 그 도크 전체 Unknown. 정상 이송 중 UNKNOWN과 구분할 수 있도록 유효 여부도 넘긴다.
    /// </summary>
    private static PalletsInfo ToPallets(PalletsV02 p)
        => new(p.Pallets?.Select(ToPallet).ToList() ?? [], p.Spare, p.Bin, p.BinMax);

    private static PalletInfo ToPallet(PalletV02 p)
    {
        var slots = p.Slots ?? [];
        var (states, valid) = ToSlotStates(p.SlotStates, slots.Count);
        return new(p.Dock ?? "-", slots, p.State ?? "", states, valid);
    }

    private static (IReadOnlyList<SlotState>? States, bool Valid) ToSlotStates(JsonElement? raw, int length)
    {
        if (raw is not { } e || e.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return (null, true);
        (IReadOnlyList<SlotState> States, bool Valid) Invalid() => (Enumerable.Repeat(SlotState.Unknown, length).ToList(), false);
        if (e.ValueKind != JsonValueKind.Array || e.GetArrayLength() != length) return Invalid();
        var list = new List<SlotState>(length);
        foreach (var v in e.EnumerateArray())
        {
            SlotState? s = v.ValueKind == JsonValueKind.String ? v.GetString() switch
            {
                "EMPTY" => SlotState.Empty,
                "OCCUPIED" => SlotState.Occupied,
                "UNKNOWN" => SlotState.Unknown,
                _ => null,
            } : null;
            if (s is null) return Invalid();
            list.Add(s.Value);
        }
        return (list, true);
    }

    private sealed record PalletsV02(List<PalletV02>? Pallets, int? Spare, int? Bin, int? BinMax);
    private sealed record PalletV02(string? Dock, List<int?>? Slots, string? State, JsonElement? SlotStates);

    private static LinkStatus ToLink(C.LineLinkStatus l)
        => new(l.Device ?? "-", l.Owner ?? "-", l.Address ?? "-", l.Connected, l.LatencyMs, l.LastSeen is { } t ? Local(t) : null);

    private static CommandResult ToResult(C.CommandResult r)
        => new(r.CmdId ?? throw new JsonException("cmdId 없음"), r.Found,
            r.Found && r.Status is { } s ? Enum<AckStatus>(s) : null, r.Reason, ToResultValues(r.Result));

    /// <summary>
    /// line/alarm 한 건. 전용 문구가 정해진 R1 코드(AlarmCatalog.ReplacementFor, 예: AUX_MARK_ARRIVAL_TIMEOUT·R5_UNHEALTHY)는
    /// R1의 범용 제목·조치("라인 운전 보류" 등) 대신 전용 제목·조치를 씀. 내용(detail)·원판·cycleId·남은 조건은 R1 값 그대로.
    /// </summary>
    private static ActiveAlarm ToAlarm(C.ActiveAlarm a, bool acknowledged)
    {
        var own = AlarmCatalog.ReplacementFor(a.Code);
        return new(a.AlarmId, a.Code, Enum<AlarmLevel>(a.Level), Local(a.Ts), own?.Title ?? a.Title, a.Detail ?? "", a.Disc,
            own?.Fix ?? a.Fix ?? "", acknowledged, a.CycleId,
            a.ClearBlockReasons?.Where(r => !string.IsNullOrWhiteSpace(r.Reason)).Select(r => new ClearBlockReason(r.Code ?? "", r.Reason)).ToList());
    }

    /// <summary>line/alarm 배열. acknowledged는 공통 타입에 아직 없어 원본 JSON에서 같은 순서로 읽음 (R1-04).</summary>
    private static List<ActiveAlarm> ToAlarms(ReadOnlySpan<byte> payload)
    {
        var list = Read<C.ActiveAlarm[]>(payload);
        using var doc = JsonDocument.Parse(payload.ToArray());
        var raw = doc.RootElement;
        return list.Select((a, i) => ToAlarm(a,
            raw.ValueKind == JsonValueKind.Array && i < raw.GetArrayLength() && Bool(raw[i], "acknowledged") == true)).ToList();
    }

    // ===================== R1 신규 line/state 필드 (A단계) =====================
    // TODO(R1 #43 병합 뒤): contracts LineStateInfo에 필드가 생기면 여기만 공통 타입으로 바꾼다.

    /// <summary>
    /// line/state 원본 JSON → R1 신규 필드. 없는 필드·null·자료형이 다른 값은 모두 null(미확인).
    /// 필드가 있는지로 새 R1인지 판단하지 않는다 — 화면에 쓸지는 설정 Line:R1StateV2가 정함.
    /// </summary>
    public static R1StateExtras ToExtras(ReadOnlySpan<byte> payload)
    {
        using var doc = JsonDocument.Parse(payload.ToArray());
        var r = doc.RootElement;
        if (r.ValueKind != JsonValueKind.Object) return R1StateExtras.Empty;
        R1RestartRecovery? recovery = r.TryGetProperty("restartRecovery", out var rr) && rr.ValueKind == JsonValueKind.Object
            ? new R1RestartRecovery(Str(rr, "id"), Int(rr, "unfinishedCount")) : null;
        R1MesStorage? storage = r.TryGetProperty("mesStorage", out var ms) && ms.ValueKind == JsonValueKind.Object
            ? new R1MesStorage(Int(ms, "pendingCount"), Int(ms, "conflictCount"), Bool(ms, "delayed"),
                Bool(ms, "capacityWarning"), Bool(ms, "feedHold"), Str(ms, "feedHoldReason"))
            : null;
        return new R1StateExtras(Bool(r, "runHold"), Str(r, "runHoldReason"), recovery, storage, Bool(r, "drainCompleted"),
            Bool(r, "startLotAllowed"), Str(r, "startLotBlockReason"));
    }

    private static bool? Bool(JsonElement o, string name) => o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v)
        ? v.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null } : null;

    private static int? Int(JsonElement o, string name)
        => o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;

    private static string? Str(JsonElement o, string name)
        => o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
           && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString() : null;

    private static LineEvent ToEvent(ReadOnlySpan<byte> payload)
    {
        var e = Read<C.LineEvent>(payload);
        // 공통 타입에 검사 결과가 아직 없음 → v0.2 1-2절 inspection 필드가 있으면 따로 읽음 (TODO(R1): 공통 타입에 추가)
        InspectionRecord? inspection = null;
        using (var doc = JsonDocument.Parse(payload.ToArray()))
        {
            if (doc.RootElement.TryGetProperty("inspection", out var i) && i.ValueKind == JsonValueKind.Object)
            {
                var v = i.Deserialize<InspectionV02>(V02) ?? throw new JsonException("inspection");
                inspection = new InspectionRecord(e.Disc ?? 0, Local(e.Ts), v.Result,
                    v.Dies?.Select(d => new DieResult(d.Name, DieKinds.Parse(d.State), d.XMm, d.YMm)).ToList() ?? [],
                    v.AngleDeg, v.ProcMs, v.FailReason);
            }
        }
        return new LineEvent(e.Id, Local(e.Ts), e.Type, e.Disc, inspection, e.To, e.Detail,
            e.Level is { } l ? Enum<AlarmLevel>(l) : null, e.AlarmId, e.User);
    }

    private sealed record InspectionV02(InspectResult Result, List<DieV02>? Dies, double AngleDeg, int ProcMs, string? FailReason);
    // 상태는 글자로 받아 DieKinds 한 곳에서 변환 (MISSING_PAD·PAD_MISSING 둘 다 받음)
    private sealed record DieV02(string Name, string? State, double? XMm, double? YMm);
}
