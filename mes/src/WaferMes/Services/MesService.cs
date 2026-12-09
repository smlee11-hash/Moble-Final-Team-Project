using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using WaferMes.Data;

namespace WaferMes.Services;

/// <summary>
/// MES 핵심: 라인 메시지를 받아 기록하고 판단한다.
///  · 원판 추적 (투입 → 검사 → 받침 → 로봇 → 팔레트 칸 / 보조 벨트 → 마킹 → 수거함 → 반출)
///  · 알람 관리 (발생·확인·해제, 처리자)
///  · SPC (같은 다이 위치 N장 연속 불량): 기본은 경고만(SPC_WARN), SpcAutoHold=true면 공급 보류 명령 + 알람(SPC_HOLD)
///  · 팔레트·도크 맵 (칸마다 원판). AGV 배차는 별도 프로그램(agv/dispatcher)이 맡고 MES는 요청·조회만 (역할 분담 v2)
///  · 로트: MES 웹에서 다음 로트 예약 → R1 착수 확인(LOT_ACTIVATE) 뒤 활성화. 이벤트의 lotNo·recipeVersion·cycleId로 귀속
///  · 설비 상태 구간 (SEMI E10 → OEE)
///  · R1(라인 컨트롤러)과의 약속 (R1↔R6 운전 설계): STATE? 응답, 이벤트 저장 확인(EVENT_SAVED), 원판 보류(HOLD_DISC)·실물 재검(제자리 보류·회수)
/// MQTT 메시지와 웹 명령이 동시에 와도 _gate 로 한 번에 하나씩 처리 → DB 경합 없음.
/// </summary>
public sealed partial class MesService
{
    public MesOptions O { get; }
    public Db Db { get; }
    private readonly IMqttOut _out;
    private readonly LiveHub _live;
    private readonly Func<DateTime> _now;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, bool> _dirty = new() { ["kpi"] = true, ["alarms"] = true, ["pallets"] = true, ["lot"] = true };
    private DateTime _lastKpiPub = DateTime.MinValue;
    private Dictionary<string, List<long>> _spc;
    private long? _spcLot;
    private int _cmdSeq;
    private long? _curEventId;
    private Rec _rec;                                        // 방금 Record 결과 (새것 / 같은 내용 재전송 / 충돌)
    private JsonObject? _curP;                               // 지금 처리 중인 메시지 (원판 로트 귀속 확인용)
    private string? _lotNoReply, _lotStatus;                 // EVENT_SAVED에 붙일 로트 번호·귀속 결과 (ASSIGNED / UNASSIGNED)
    private Lot? _cycleLot;                                  // 이 메시지의 cycleId가 가리키는 기존 처리 건의 원래 로트 (없으면 null = 새 처리 건 규칙)
    private bool _mqttWasConnected;                          // MES 자신이 브로커에서 끊긴 순간을 잡음 (R6-13)
    private bool _reconcile = true;                          // 다음 Tick에 반출된 팔레트의 원판 상태를 맞춤 (시작·재연결 때)
    private readonly List<(string Topic, object Body)> _after = [];   // 커밋이 끝난 뒤 보낼 응답·명령

    private bool _r1Offline;
    /// <summary>line/link의 온라인 R1 행이 준 최신 연결 ID. 새 HOLD_DISC에 담는다(H-009, R1 #119). 오프라인·미수신이면 null</summary>
    private string? _r1ConnectionId;

    public bool MqttConnected { get; set; }
    public long Received { get; set; }
    public Dictionary<string, DateTime> LastSeen { get; } = [];
    public JsonObject AgvState { get; private set; } = [];
    /// <summary>배차 프로그램 상태 (agv/dispatch/state)</summary>
    public JsonObject DispatchState { get; private set; } = [];
    public int BinCount { get; private set; }
    public int MarkOutStreak
    {
        get
        {
            using var t = Db.Begin();
            return CountMarkOutStreak(t);
        }
    }

    public MesService(MesOptions o, Db db, IMqttOut mqttOut, LiveHub live, Func<DateTime>? now = null)
    {
        O = o; Db = db; _out = mqttOut; _live = live; _now = now ?? (() => DateTime.Now);
        _spc = NewSpc();
        using var t = db.Begin();
        var ids = t.Q<string>("SELECT cmd_id FROM agv_tasks").Concat(t.Q<string>("SELECT cmd_id FROM holds WHERE cmd_id IS NOT NULL"))
            .Concat(t.Q<string>("SELECT release_cmd_id FROM holds WHERE release_cmd_id IS NOT NULL"));   // 재시작 후 명령 ID가 겹치지 않게
        _cmdSeq = ids.Select(i => CmdNo().Match(i ?? "")).Where(m => m.Success).Select(m => int.Parse(m.Groups[1].Value)).DefaultIfEmpty(0).Max();
        RecountBin(t);   // 재시작: 저장된 비움 시각·수거 이력에서 다시 계산 (H-015-R6-1)
    }

    /// <summary>NG 수거함 현재 수량 (H-015-R6-1): 가장 최근 BIN_EMPTIED의 ts(작업자가 버튼 누른 시각)보다 늦은 수거 시각을 가진
    /// 처리 건을 한 번씩 셈. 전체 로트에 걸쳐 계산. 수거 시각 = 원판에 연결된 수거 이벤트(AUX_DISCHARGED · 원판 지정 AUX_EMPTY)의 ts.
    /// 수신 이력만 남긴 늦은 수거(RECEIVED_ONLY)는 빼고, 같은 처리 건은 disc_id로 한 번만.
    /// 원판 상태(IN_BIN)로 세지 않는 이유: 수거 뒤 회수·늦은 이송 보고로 상태가 바뀌어도 수거 사실은 그대로이기 때문.
    /// 비움 수신 · 수거 수신 · 생성자(재시작) 복원이 모두 이 함수를 씀</summary>
    private void RecountBin(Tx t) =>
        BinCount = (int)(t.Scalar<long?>("""
            SELECT COUNT(DISTINCT e.disc_id) FROM events e
            WHERE e.name IN ('AUX_DISCHARGED','AUX_EMPTY') AND e.disc_id IS NOT NULL
              AND COALESCE(e.note,'') <> @ro
              AND e.ts > COALESCE((SELECT MAX(b.ts) FROM events b WHERE b.name='BIN_EMPTIED'), '')
            """, new { ro = ReceivedOnly }) ?? 0);

    [GeneratedRegex(@"^M(\d+)$")] private static partial Regex CmdNo();
    public DateTime Now => _now();
    private Dictionary<string, List<long>> NewSpc() => O.Line.Dies.ToDictionary(d => d, _ => new List<long>());
    private string NextCmdId() => $"M{++_cmdSeq}";
    private void Dirty(params string[] keys) { foreach (var k in keys) _dirty[k] = true; }

    private void Publish(string topic, object payload, bool retain = false)
    {
        try { _out.Publish(topic, payload, retain); } catch { /* 브로커가 잠깐 없어도 기록은 계속 */ }
    }

    public void Notify(string type, params (string Key, object? Val)[] data)
    {
        var msg = new Dictionary<string, object?> { ["type"] = type, ["ts"] = Fmt.IsoMs(Now) };
        foreach (var (k, v) in data) msg[k] = v;
        _live.Send(msg);
    }

    private async Task<T> Locked<T>(Func<T> f)
    {
        await _gate.WaitAsync();
        var mark = _after.Count;   // 앞 처리의 아직 안 보낸 응답은 그대로 둠
        try { return f(); }
        catch { _after.RemoveRange(mark, _after.Count - mark); throw; }   // 되돌린 처리의 응답만 버림
        finally { _gate.Release(); }
    }

    /// <summary>DB 커밋 뒤에 보낼 메시지 (저장 확인이 저장보다 먼저 나가지 않게). FlushAsync에서 발행.</summary>
    private void Later(string topic, object body) => _after.Add((topic, body));
    private void Reply(string type, params (string K, JsonNode? V)[] kv)
    {
        var o = new JsonObject { ["type"] = type };
        foreach (var (k, v) in kv) o[k] = v;
        // 연동규격 초안 이름 (jobId · cmdId · stage) — 예전 이름(swapId · reqId · step)도 같이 둠
        void Mirror(string from, string to) { if (o[to] == null && o.ContainsKey(from)) o[to] = o[from]?.DeepClone(); }
        Mirror("swapId", "jobId"); Mirror("reqId", "cmdId");
        if (type == "SWAP_PROGRESS") Mirror("step", "stage");
        o["ts"] = Fmt.IsoMs(Now);
        Later(type.StartsWith("EVENT_") ? Topics.MesLineEventResult : Topics.MesLineReply, o);
        if (O.Compat.LegacyTopics) Later(Topics.MesReply, o.DeepClone());
    }

    /// <summary>MES → R1 명령: 새 토픽(mes/line/cmd) + 예전 토픽(line/cmd). 명령 ID는 cmdId와 id 둘 다</summary>
    private static JsonObject CmdBody(object body)
    {
        var o = body as JsonObject ?? System.Text.Json.JsonSerializer.SerializeToNode(body, Json.Opts) as JsonObject ?? [];
        if (o["cmdId"] == null && o["id"] != null) o["cmdId"] = o["id"]!.DeepClone();
        return o;
    }
    private void LaterCmd(object body)
    {
        var o = CmdBody(body);
        Later(Topics.MesLineCmd, o);
        if (O.Compat.LegacyTopics) Later(Topics.LineCmd, o.DeepClone());
    }
    private void PublishCmd(object body)
    {
        var o = CmdBody(body);
        Publish(Topics.MesLineCmd, o);
        if (O.Compat.LegacyTopics) Publish(Topics.LineCmd, o.DeepClone());
    }

    // ───────────────────────── 입구 ─────────────────────────
    /// <summary>MQTT 메시지 1개 처리</summary>
    public async Task HandleAsync(string topic, string raw, bool retained = false)
    {
        // 구독 시 재생되는 이전 상태로 가동 구간을 열지 않는다. R1은 현재 상태를 주기적으로 발행한다.
        if (topic == Topics.LineRunState && retained) return;
        JsonObject p;
        try
        {
            var trimmed = raw.Trim();
            if (topic == Topics.LineAlarm && trimmed.StartsWith('['))
            {
                await HandleAlarmSnapshotAsync(JsonNode.Parse(trimmed)!.AsArray());
                return;
            }
            if (topic == Topics.LineLink)
            {   // R6-13: R1 연결이 끊기면(Last Will connected:false) 가동 구간을 거기서 끊음
                if (trimmed.StartsWith('[')) await HandleLinkAsync(JsonNode.Parse(trimmed)!.AsArray());
                return;
            }
            if (topic == Topics.LineAlarm && !trimmed.StartsWith('{')) return;
            p = trimmed.StartsWith('{') ? (JsonNode.Parse(trimmed) as JsonObject ?? []) : new JsonObject { ["name"] = trimmed };
        }
        catch (System.Text.Json.JsonException) { return; }

        await Locked(() =>
        {
            var parts = topic.Split('/');
            var now = TsOf(p);
            _curEventId = null;
            _rec = Rec.New;
            _lotNoReply = _lotStatus = null;
            _cycleLot = null;
            Normalize(p);
            // R1 작업자 [원판 뺌]은 line/event로 온다 (#119). DISC_REMOVED만 받아 기존 처리로 넘기고 응답은 보내지 않음
            var quiet = topic == Topics.LineEventAny && p["name"] == null && p["type"] != null;
            if (quiet && !OperatorRemovalFromLineEvent(p)) return 0;
            if (topic is Topics.LineReq or Topics.LineMesCmd) { LastSeen["line"] = Now; OnRequest(ReqOf(p), now); return 0; }
            if (topic == Topics.LineMesLotActivate) { LastSeen["line"] = Now; ActivateLot(ReqOf(p), now, legacy: false); return 0; }
            var eventId = EventIdOf(p);
            var mark = _after.Count;
            try
            {
                _curP = p;
                Process(topic, parts, p, now);
            }
            catch (Exception ex) when (eventId != null && quiet)
            {   // R1이 이 토픽의 응답을 기다리지 않음 → 로그만
                _after.RemoveRange(mark, _after.Count - mark);
                Console.Error.WriteLine($"[MES] line/event {eventId} 저장 실패: {ex.GetBaseException().Message}");
                return 0;
            }
            catch (Exception ex) when (eventId != null)
            {
                _after.RemoveRange(mark, _after.Count - mark);   // 저장 실패 → 같은 ID로 실패와 사유를 알림 (R1은 보관했다가 다시 보냄)
                Reply("EVENT_FAILED", ("eventId", eventId), ("reason", Trunc(ex.GetBaseException().Message, 150)));
                Console.Error.WriteLine($"[MES] 이벤트 {eventId} 저장 실패: {ex.GetBaseException().Message}");
                return 0;
            }
            finally { _curP = null; _cycleLot = null; }
            if (eventId != null && !quiet)
            {
                if (_rec == Rec.Conflict) Reply("EVENT_CONFLICT", ("eventId", eventId), ("reason", "같은 이벤트 ID에 다른 내용 — 처음 저장한 내용을 유지"));
                else
                {
                    var kv = new List<(string K, JsonNode? V)> { ("eventId", eventId), ("runId", RunOf(p)), ("duplicate", _rec == Rec.Duplicate) };
                    if (CycleOf(p) is { } cyc) kv.Add(("cycleId", cyc));
                    if (_lotNoReply != null) kv.Add(("lotNo", _lotNoReply));
                    if (_lotStatus != null) kv.Add(("lotStatus", _lotStatus));   // UNASSIGNED = 저장은 됐고 MES에서 로트 귀속 확인 필요 → R1은 재전송하지 않음
                    Reply("EVENT_SAVED", kv.ToArray());
                }
            }
            return 0;
        });
        await FlushAsync();
    }

    private void Process(string topic, string[] parts, JsonObject p, DateTime now)
    {
        {
            using var t = Db.BeginWrite();
            _cycleLot = CycleLotOf(t, p);   // 이미 있는 처리 건이면 원래 로트를 한 번만 정함 → 저장·처리·집계·응답이 같이 씀 (재점검 ②)
            var evEquip = parts is ["line", var eq0, "event"] ? eq0 : topic is Topics.LineEventAny or Topics.LineMesEvent ? EquipOf(p) : null;
            if (evEquip is { } equip)
            {
                LastSeen[equip] = Now;
                var name = (p.Str("name") ?? "").ToUpperInvariant().Replace("E,", "");
                if (Record(t, topic, equip, name, p, now)) OnLineEvent(t, equip, name, p, now);
            }
            else if (topic == Topics.LineRunState && !_r1Offline)
            {
                LastSeen["line"] = Now;
                var run = p.Str("run")?.ToUpperInvariant();
                if (run is "RUNNING" or "DRAINING" or "PAUSED" or "IDLE" or "BOOTING" or "ALARM" or "ESTOP")
                    OnState(t, "line", run, now);
            }
            else if (parts is ["line", var eq, "state"])
            {
                LastSeen[eq] = Now;
                OnState(t, eq, p.Str("state") ?? p.Str("mode"), now);
            }
            else if (topic == Topics.LineAlarm)
            {
                if (Record(t, topic, p.Str("equip"), "ALARM_" + (p.Str("state") ?? "RAISED").ToUpperInvariant(), p, now)) OnAlarm(t, p, now);
            }
            else if (topic is Topics.LineCmdAck or Topics.LineMesCmdResult)
            {
                if (Record(t, topic, "line", "CMD_" + (p.Str("result") ?? "ACK").ToUpperInvariant(), p, now)) OnCmdAck(t, p, now);
            }
            else if (topic == Topics.AgvDispatchEvent)
            {
                LastSeen["dispatcher"] = Now;
                OnDispatchEvent(t, p);
            }
            else if (topic == Topics.AgvDispatchState)
            {
                LastSeen["dispatcher"] = Now;
                DispatchState = p;
                Notify("dispatcher", ("state", p.DeepClone()));
            }
            else if (topic == Topics.AgvState)
            {
                LastSeen["agv"] = Now;
                AgvState = p;
                OnState(t, "agv", p.Str("state"), now);
                Notify("agv", ("state", p));
            }
            t.Commit();
        }
    }

    /// <summary>R1 line/event {"type":"DISC_REMOVED","cycleId":...} → 기존 DISC_REMOVED 형식으로 바꿈.
    /// 이벤트 ID는 R1이 line/mes/event로 보내는 것과 같은 "&lt;cycleId&gt;-DISC_REMOVED" → 두 경로로 와도 한 번만 처리.
    /// 다른 type이거나 cycleId가 없으면 false(무시)</summary>
    private static bool OperatorRemovalFromLineEvent(JsonObject p)
    {
        if (!string.Equals(p.Str("type"), "DISC_REMOVED", StringComparison.OrdinalIgnoreCase)) return false;
        if (p.Str("cycleId") is not { Length: > 0 } cyc)
        {
            Console.Error.WriteLine($"[MES] line/event DISC_REMOVED 무시: cycleId 없음 (disc={p.Int("disc")?.ToString() ?? "-"})");
            return false;
        }
        p["name"] = "DISC_REMOVED";
        p["eventId"] = $"{cyc}-DISC_REMOVED";
        return true;
    }

    private static string EquipOf(JsonObject p) => (p.Str("equip") ?? p.Str("source") ?? "line").ToLowerInvariant();
    private static string? EventIdOf(JsonObject p) => p.Str("eventId") ?? p.Str("event_id");
    private static string? RunOf(JsonObject p) => p.Str("runId") ?? p.Str("run_id");
    private static string? LotNoOf(JsonObject p) => p.Str("lotNo") ?? p.Str("lot_no");
    /// <summary>v2 형식(lotNo·cycleId·recipeVersion이 있음)이면 runId는 '운전 회차'</summary>
    private static bool IsV2(JsonObject p) => p["lotNo"] != null || p["lot_no"] != null || p["cycleId"] != null || p["recipeVersion"] != null;
    /// <summary>원판 한 장의 처리 건 ID: v2는 cycleId, 예전 형식은 runId (그때는 runId가 '한 번 투입' 뜻)</summary>
    private static string? CycleOf(JsonObject p) => p.Str("cycleId") ?? p.Str("cycle_id") ?? (IsV2(p) ? null : RunOf(p));

    [GeneratedRegex(@"^([A-Za-z]+)(\d+)$")] private static partial Regex DockSlot();

    /// <summary>R1 문서의 이름(discNo · event · palletId · 칸 "A1" · angleErrDeg …)을 MES 이름으로 맞춤. 원래 이름도 그대로 둠.</summary>
    private static void Normalize(JsonObject p)
    {
        void Copy(string from, string to) { if (p[to] == null && p[from] != null) p[to] = p[from]!.DeepClone(); }
        Copy("discNo", "disc"); Copy("event", "name"); Copy("palletId", "pallet");
        Copy("angleDeg", "angle_deg"); Copy("angleErrDeg", "notch_err_deg"); Copy("errMm", "err_mm");
        if (p["slot"] is JsonValue v && v.TryGetValue<string>(out var sl) && DockSlot().Match(sl) is { Success: true } m)
        {   // "A1" = 도크 A의 1번 칸
            if (p["dock"] == null) p["dock"] = m.Groups[1].Value.ToUpperInvariant();
            p["slot"] = int.Parse(m.Groups[2].Value);
        }
    }

    private DateTime TsOf(JsonObject p)
    {
        var s = p.Str("ts");
        if (s != null && DateTime.TryParse(s, null, System.Globalization.DateTimeStyles.RoundtripKind, out var d))
            return d.Kind == DateTimeKind.Utc || s.EndsWith('Z') || s.Contains('+') ? d.ToLocalTime() : d;
        return Now;
    }

    private enum Rec { New, Duplicate, Conflict }

    /// <summary>원본 저장. 같은 메시지를 다시 받으면 false → 처리 안 함 (재전송 중복 방지).
    /// eventId가 있으면 그것으로 판단: 같은 ID·같은 내용 = 재전송(저장 완료 다시 답함), 같은 ID·다른 내용 = 충돌.</summary>
    private bool Record(Tx t, string topic, string? equip, string name, JsonObject p, DateTime now)
    {
        string body = p.ToJsonString(Json.Opts);
        string key;
        if (EventIdOf(p) is { } eid)
        {
            key = "e:" + Sha1(eid);
            var prev = t.Q<string?>("SELECT payload FROM events WHERE msg_key=@key", new { key });
            if (prev.Count > 0 && IsSameRemovalOtherPath(t, topic, name, eid, p, key))
            {   // 작업자 [원판 뺌]이 line/event와 line/mes/event 두 경로로 옴 → 본문이 달라도 같은 제거 한 건 (#119)
                _rec = Rec.Duplicate;
                return false;
            }
            if (prev.Count > 0)
            {
                var same = Json.Node(prev[0]) is JsonObject old && Canonical(Strip(old)) == Canonical(Strip(p));
                _rec = same ? Rec.Duplicate : Rec.Conflict;
                if (!same)
                    RaiseAlarm(t, "EVENT_CONFLICT", "WARN", "MES", equip, p.Int("disc"), $"이벤트 {eid}: 같은 ID에 다른 내용이 옴 → 처음 내용 유지", autoClear: true);
                return false;
            }
        }
        else if (p["mid"] != null || p["ts"] != null)
        {
            key = Sha1($"{topic}|{Canonical(p)}");
            if (t.Scalar<long?>("SELECT id FROM events WHERE msg_key=@key", new { key }) != null) return false;
        }
        else key = Sha1($"{topic}|{name}|{Guid.NewGuid()}");
        // 처리 건을 지정한 제거·유실 보고는 지금 로트로 짐작하지 않음 → 원판의 원래 로트가 정해지면 그때 붙임 (H-014-R6-1)
        var lotId = LotNoOf(p) is { } ln ? EventLotOf(t, equip, ln, p)
            : _cycleLot != null ? _cycleLot.Id
            : name is "DISC_REMOVED" or "DISC_LOST" && CycleOf(p) != null ? null : CurrentLot(t, false)?.Id;
        _curEventId = t.Insert("""
            INSERT INTO events(ts,topic,equip,name,disc_no,lot_id,payload,msg_key)
            VALUES(@now,@topic,@equip,@name,@disc,@lot,@body,@key)
            """, new { now, topic, equip, name = name.Length > 40 ? name[..40] : name, disc = p.Int("disc"), lot = lotId, body, key });
        return true;
    }

    /// <summary>본문이 달라도 중복으로 보는 유일한 예외: 같은 cycleId의 "&lt;cycleId&gt;-DISC_REMOVED"가
    /// line/event와 line/mes/event 서로 다른 두 경로로 온 경우. 그 밖의 같은 ID·다른 본문은 EVENT_CONFLICT</summary>
    private static bool IsSameRemovalOtherPath(Tx t, string topic, string name, string eid, JsonObject p, string key)
    {
        if (name != "DISC_REMOVED" || CycleOf(p) is not { } cyc || eid != $"{cyc}-DISC_REMOVED") return false;
        if (topic is not (Topics.LineEventAny or Topics.LineMesEvent)) return false;
        var prev = t.One<EventRow>("SELECT * FROM events WHERE msg_key=@key", new { key });
        return prev is { Name: "DISC_REMOVED" } && prev.Topic != topic
            && prev.Topic is Topics.LineEventAny or Topics.LineMesEvent
            && Json.Node(prev.Payload) is JsonObject old && CycleOf(old) == cyc;
    }

    public const string LotMismatch = "LOT_MISMATCH";

    /// <summary>cycleId로 찾은 기존 처리 건의 원래 로트 (재점검 ②).
    ///  ① 원판 기록이 있으면 그 원판의 로트
    ///  ② 원판 기록이 없어도(투입 이력만 있는 처리 건 등) 같은 cycleId를 확인되는 lotNo와 함께 먼저 보낸 기록의 로트 (LotOfCycle)
    /// 둘 다 없으면(새 처리 건 · 로트를 모르는 처리 건) null → 지금 규칙(lotNo · 진행 중 로트)</summary>
    private static Lot? CycleLotOf(Tx t, JsonObject p)
    {
        if (CycleOf(p) is not { } cyc) return null;
        var lotId = t.Scalar<long?>("SELECT lot_id FROM discs WHERE cycle_id=@cyc ORDER BY id DESC LIMIT 1", new { cyc });
        return lotId != null ? t.One<Lot>("SELECT * FROM lots WHERE id=@lotId", new { lotId }) : LotOfCycle(t, cyc);
    }

    /// <summary>투입(EXIT_IR) 중 로트 투입 수에 넣지 않은 보고 표시 (로트 귀속 미확인 · 이미 센 처리 건의 재보고). 중복 판정은 이 표시가 없는 투입만 '센 것'으로 봄</summary>
    public const string NotCounted = "NOT_COUNTED";

    /// <summary>lotNo가 있는 이벤트를 저장할 로트 (재점검 ②): 기존 처리 건이면 그 원래 로트. lotNo의 로트와 다르면
    /// 불일치는 경고 알람(LOT_MISMATCH, 바로 해제 · 기록용)과 로그로만 남기고 처리 기준으로 쓰지 않음. 원판 행의 lot_id는 그대로.
    /// 새 처리 건이면 지금처럼 lotNo의 로트</summary>
    private long? EventLotOf(Tx t, string? equip, string lotNo, JsonObject p)
    {
        var lotId = t.Scalar<long?>("SELECT id FROM lots WHERE lot_no=@lotNo", new { lotNo });
        if (_cycleLot is not { } orig || orig.Id == lotId) return lotId;
        var msg = $"이벤트 {EventIdOf(p) ?? "-"}: lotNo {lotNo} ≠ 처리 건 {CycleOf(p)}의 원래 로트 {orig.LotNo} → 원래 로트로 처리";
        RaiseAlarm(t, LotMismatch, "WARN", "MES", equip, p.Int("disc"), msg, autoClear: true);
        Console.Error.WriteLine($"[MES] {msg}");
        return orig.Id;
    }

    /// <summary>재전송 때 달라져도 되는 칸(보낸 시각·재시도 횟수)은 빼고 비교</summary>
    private static JsonObject Strip(JsonObject p)
    {
        var c = p.DeepClone().AsObject();
        foreach (var k in new[] { "ts", "sentAt", "sent_at", "retry", "retries", "resend" }) c.Remove(k);
        return c;
    }

    private static string Canonical(JsonObject p) =>
        string.Join(",", p.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Key + "=" + kv.Value?.ToJsonString()));

    private static string Sha1(string s) => Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(s)));

    // ───────────────────────── 로트 ─────────────────────────
    private Lot? CurrentLot(Tx t, bool create)
    {
        var lot = t.One<Lot>("SELECT * FROM lots WHERE status='RUN' ORDER BY id DESC LIMIT 1");
        return lot ?? (create ? NewLot(t, null, null, null, auto: true) : null);
    }

    /// <summary>다음 로트로 예약된(적용 대기) 로트 — 한 번에 하나</summary>
    private static Lot? PendingLot(Tx t) => t.One<Lot>("SELECT * FROM lots WHERE status='PENDING' ORDER BY id DESC LIMIT 1");

    /// <summary>이 메시지의 로트. lotNo가 있으면 그 로트(이미 끝난 로트도), 없으면 지금 진행 중인 로트 (예전 형식).
    /// 모르는 로트 번호면 null + '귀속 확인 필요'(UNASSIGNED).</summary>
    private Lot? ResolveLot(Tx t, JsonObject p, bool create)
    {
        if (_cycleLot is { } orig)
        {   // 이미 있는 처리 건: 수신 lotNo가 달라도 원래 로트로 처리·응답 (불일치는 EventLotOf에서 경고만) — 재점검 ②
            if (LotNoOf(p) != null) { _lotNoReply = orig.LotNo; _lotStatus ??= "ASSIGNED"; }
            return orig;
        }
        if (LotNoOf(p) is not { } ln) return CurrentLot(t, create);
        _lotNoReply = ln;
        var lot = t.One<Lot>("SELECT * FROM lots WHERE lot_no=@ln", new { ln });
        if (lot is { Status: "RUN" or "DONE" }) { _lotStatus ??= "ASSIGNED"; return lot; }
        _lotStatus = "UNASSIGNED";   // 없는 번호 · 아직 활성화 전(PENDING) · 취소된 로트
        return null;
    }

    /// <summary>이미 있는 원판에 다른 로트 번호가 오면 '귀속 확인 필요'로 표시 (처음 로트는 그대로)</summary>
    private void CheckLot(Tx t, Disc d, string lotNo)
    {
        if (_cycleLot is { } orig && d.LotId == orig.Id)
        {   // 원래 로트가 정해진 처리 건: 수신 lotNo로 '귀속 확인 필요'를 만들지 않음 → 원래 로트 검사 수 유지 (재점검 ②)
            _lotNoReply = orig.LotNo;
            _lotStatus = d.LotCheck == null ? _lotStatus ?? "ASSIGNED" : "UNASSIGNED";
            return;
        }
        _lotNoReply = lotNo;
        var lot = t.One<Lot>("SELECT * FROM lots WHERE lot_no=@lotNo", new { lotNo });
        string? bad = lot is not { Status: "RUN" or "DONE" } ? "UNKNOWN_LOT" : d.LotId != lot.Id ? "LOT_MISMATCH" : null;
        if (bad != null) d.LotCheck ??= bad;
        _lotStatus = d.LotCheck == null ? _lotStatus ?? "ASSIGNED" : "UNASSIGNED";
    }

    private Lot NewLot(Tx t, long? recipeId, int? qty, string? op, bool auto = false, bool pending = false, string? reqId = null)
    {
        var now = Now;
        var r = recipeId.HasValue ? t.One<Recipe>("SELECT * FROM recipes WHERE id=@recipeId", new { recipeId })
                                  : t.One<Recipe>("SELECT * FROM recipes ORDER BY id LIMIT 1");
        string? snap = r == null ? null : Json.Ser(new
        {
            id = r.Id, name = r.Name, version = r.Version, belt_speed_mm_s = r.BeltSpeedMmS,
            ideal_cycle_s = r.IdealCycleS, @params = Json.Node(r.Params),
        });
        var lotNo = $"{(auto ? "AUTO" : "L")}-{now:yyMMdd-HHmmss}";
        for (var i = 2; t.Scalar<long?>("SELECT id FROM lots WHERE lot_no=@lotNo", new { lotNo }) != null; i++)
            lotNo = $"{(auto ? "AUTO" : "L")}-{now:yyMMdd-HHmmss}-{i}";   // 같은 초에 예약·취소·예약을 해도 번호가 겹치지 않게
        var status = pending ? "PENDING" : "RUN";
        var id = t.Insert("""
            INSERT INTO lots(lot_no,recipe_id,recipe_snapshot,planned_qty,status,started_at,fed_count,operator,reserved_at,req_id)
            VALUES(@lotNo,@rid,@snap,@qty,@status,@now,0,@op,@reserved,@reqId)
            """, new { lotNo, rid = r?.Id, snap, qty, status, now, op, reserved = pending ? now : (DateTime?)null, reqId });
        if (!pending) { _spc = NewSpc(); _spcLot = id; }
        Dirty("lot", "kpi");
        return t.One<Lot>("SELECT * FROM lots WHERE id=@id", new { id })!;
    }

    // ───────────────────────── 원판 추적 ─────────────────────────
    private Disc? ActiveDisc(Tx t, int? no) => no == null ? null : t.One<Disc>(
        "SELECT * FROM discs WHERE disc_no=@no AND state NOT IN @fin ORDER BY id DESC LIMIT 1", new { no, fin = DiscState.Final });

    /// <summary>처리 건 ID(v2 cycleId · 예전 runId)가 오면 그것으로 (이미 끝난 원판의 늦은 결과도 찾음), 없으면 번호로 라인 안의 원판을 찾음.
    /// v2 cycleId가 왔는데 그 처리 건 기록이 아직 없으면 같은 번호의 다른(현재) 원판을 찾지 않음 → null (이벤트 이력만, 경고 로그)</summary>
    private Disc? DiscOf(Tx t, JsonObject p)
    {
        if (CycleOf(p) is { } cyc && CycleDisc(t, cyc) is { } d) return d;
        if (V2CycleOf(p) is { } v2) { WarnNoCycle(p, v2); return null; }
        return ActiveDisc(t, p.Int("disc"));
    }

    private static Disc? CycleDisc(Tx t, string cyc) => t.One<Disc>("SELECT * FROM discs WHERE cycle_id=@cyc ORDER BY id DESC LIMIT 1", new { cyc });

    /// <summary>이벤트에 직접 적힌 cycleId (예전 형식 runId는 뺌 — 예전 형식은 지금 동작 그대로 번호로 찾음)</summary>
    private static string? V2CycleOf(JsonObject p) => p.Str("cycleId") ?? p.Str("cycle_id");

    private static void WarnNoCycle(JsonObject p, string cyc) =>
        Console.Error.WriteLine($"[MES] 이벤트 {EventIdOf(p) ?? "-"} {p.Str("name")}: 처리 건 {cyc} 기록 없음 → 같은 번호({p.Int("disc")?.ToString() ?? "-"}) 원판을 바꾸지 않고 이력만 남김");

    private void SaveDisc(Tx t, Disc d) => t.Exec("""
        UPDATE discs SET result=@Result, unknown_reason=@UnknownReason, state=@State, station_angle_deg=@StationAngleDeg,
          pallet_code=@PalletCode, slot_no=@SlotNo, notch_err_deg=@NotchErrDeg, finished_at=@FinishedAt, on_hold=@OnHold,
          slot_angle_ok=@SlotAngleOk, bin_estimated=@BinEstimated, lot_id=@LotId, lot_check=@LotCheck
        WHERE id=@Id
        """, d);

    /// <summary>원판이 바뀌면: 이벤트에 원판 연결 + WPF용 유지 메시지 + 화면 알림</summary>
    private void Touch(Tx t, Disc d, string label, bool publishRetained = true)
    {
        GuardSeparation(t, d, ref label);
        if (_curP != null && LotNoOf(_curP) is { } ln) CheckLot(t, d, ln);
        SaveDisc(t, d);
        if (_curEventId.HasValue)
            t.Exec("UPDATE events SET disc_id=@d, lot_id=COALESCE(lot_id,@l) WHERE id=@e AND disc_id IS NULL",
                new { d = d.Id, l = d.LotId, e = _curEventId });
        Dirty("kpi");
        if (publishRetained) Publish(Topics.MesDisc(d.DiscNo), DiscSummary(t, d), retain: true);
        Notify("disc", ("disc", d.DiscNo), ("id", d.Id), ("state", d.State), ("result", d.Result), ("text", label));
    }

    /// <summary>이미 끝난 원판에 늦게 온 보고: 원판 기록(상태·칸·완료 시각·수거 수)은 그대로 두고
    /// 이벤트만 그 처리 건에 '수신 이력'(RECEIVED_ONLY)으로 연결 (H-014-R6-1)</summary>
    private string ReceiveOnly(Tx t, Disc d, string what)
    {
        if (_curEventId.HasValue)
            t.Exec("UPDATE events SET disc_id=@d, lot_id=COALESCE(lot_id,@l), note=@note WHERE id=@e",
                new { d = d.Id, l = d.LotId, note = ReceivedOnly, e = _curEventId });
        var text = $"{what} 수신 — 이미 {DiscState.LabelOf(d.State)}, 상태 유지";
        Notify("disc", ("disc", d.DiscNo), ("id", d.Id), ("state", d.State), ("result", d.Result), ("text", text));
        return text;
    }

    public const string ReceivedOnly = "RECEIVED_ONLY";

    /// <summary>지금 처리 중인 이벤트에 표시(note)를 남김</summary>
    private void MarkEvent(Tx t, string note)
    {
        if (_curEventId.HasValue) t.Exec("UPDATE events SET note=@note WHERE id=@e", new { note, e = _curEventId });
    }

    /// <summary>lotNo 없이 온 예전 보고: 같은 cycleId를 lotNo와 함께 보낸 기록에서 원래 로트를 찾음. 못 찾으면 null(귀속 미확인).
    /// 지금 진행 중인 로트나 같은 번호의 다른 처리 건으로 짐작하지 않음</summary>
    private static Lot? LotOfCycle(Tx t, string cyc) => t.One<Lot>("""
        SELECT l.* FROM events e
        JOIN lots l ON l.lot_no = CASE WHEN json_valid(e.payload) THEN COALESCE(json_extract(e.payload,'$.lotNo'), json_extract(e.payload,'$.lot_no')) END
        WHERE CASE WHEN json_valid(e.payload) THEN COALESCE(json_extract(e.payload,'$.cycleId'), json_extract(e.payload,'$.cycle_id')) END = @cyc
          AND l.status IN ('RUN','DONE')
        ORDER BY e.id LIMIT 1
        """, new { cyc });

    /// <summary>검사 결과보다 먼저 온 작업자 제거: 처리 건을 '검사 기록 없음 · 작업자 제거'(result NONE, state REMOVED)로 저장.
    /// 로트는 보고의 lotNo → 없으면 같은 cycleId의 기록 → 그래도 없으면 귀속 미확인(NO_LOT)</summary>
    private Disc RemovedBeforeInspection(Tx t, string cyc, JsonObject p, DateTime now)
    {
        var no = p.Int("disc");
        Lot? lot; string? check;
        if (LotNoOf(p) != null && _cycleLot is { } orig)
        {   // 투입 이력 등으로 원래 로트가 정해진 처리 건 → 수신 lotNo가 달라도 원래 로트 (응답은 ResolveLot에서 원래 로트로 정함) — 재점검 ②
            lot = orig; check = null;
        }
        else if (LotNoOf(p) is { } ln)
        {   // _lotNoReply·_lotStatus는 ResolveLot에서 이미 정함
            lot = t.One<Lot>("SELECT * FROM lots WHERE lot_no=@ln", new { ln });
            check = lot is { Status: "RUN" or "DONE" } ? null : "UNKNOWN_LOT";
            if (check != null) lot = null;
        }
        else
        {
            lot = LotOfCycle(t, cyc);
            check = lot == null ? "NO_LOT" : null;
            _lotNoReply = lot?.LotNo;
            _lotStatus = lot == null ? "UNASSIGNED" : "ASSIGNED";
        }
        var disc = new Disc
        {
            LotId = lot?.Id, DiscNo = no, PassNo = no == null ? 1 : 1 + (int)(t.Scalar<long?>("SELECT COUNT(*) FROM discs WHERE disc_no=@no", new { no }) ?? 0),
            Result = DiscResult.None, UnknownReason = "NO_INSPECTION", State = DiscState.Removed, InspectedAt = now, FinishedAt = now,
            RunId = RunOf(p), CycleId = cyc, RecipeVersion = p.Int("recipeVersion") ?? p.Int("recipe_version"), LotCheck = check,
        };
        disc.Id = t.Insert("""
            INSERT INTO discs(lot_id,disc_no,pass_no,result,unknown_reason,state,inspected_at,finished_at,on_hold,run_id,bin_estimated,cycle_id,recipe_version,lot_check)
            VALUES(@LotId,@DiscNo,@PassNo,@Result,@UnknownReason,@State,@InspectedAt,@FinishedAt,0,@RunId,0,@CycleId,@RecipeVersion,@LotCheck)
            """, disc);
        if (_curEventId.HasValue)   // 이벤트를 원래 로트·처리 건에 연결 (현재 로트로 짐작해 붙이지 않음)
            t.Exec("UPDATE events SET disc_id=@d, lot_id=COALESCE(lot_id,@l) WHERE id=@e", new { d = disc.Id, l = disc.LotId, e = _curEventId });
        Dirty("kpi");
        if (no != null && ActiveDisc(t, no) == null) Publish(Topics.MesDisc(no), DiscSummary(t, disc), retain: true);   // 같은 번호가 라인에 있으면 그 원판 표시를 덮지 않음
        Notify("disc", ("disc", no), ("id", disc.Id), ("state", disc.State), ("result", disc.Result), ("text", "검사 기록 없음 · 작업자 제거"));
        return disc;
    }

    private void OnLineEvent(Tx t, string equip, string name, JsonObject p, DateTime now)
    {
        var no = p.Int("disc");
        // v2: 이벤트에 lotNo가 있으면 그 로트에 기록 (로트가 바뀐 뒤 늦게 온 결과도 원래 로트로).
        // lotNo가 없는 예전 형식이면 진행 중 로트. 로트는 생산 이벤트(투입·검사)가 올 때만 자동으로 만든다 (안전장치)
        var lot = ResolveLot(t, p, create: name is "EXIT_IR" or "INSPECTED" or "INSPECT_FAIL");
        var text = Names.EventKo.GetValueOrDefault(name, name);

        switch (name)
        {
            case "EXIT_IR":
                if ((p.Int("value") ?? 1) != 1) break;
                if (lot == null)
                {   // 로트 귀속 미확인(UNASSIGNED) → 저장만 하고 투입 수에 넣지 않음. 나중에 같은 처리 건 투입 보고가 오면 그때 셈
                    MarkEvent(t, NotCounted);
                    text = "투입 (출구 IR) — 로트 귀속 확인 필요, 투입 수 안 올림";
                    break;
                }
                if (CycleOf(p) is { } fedCyc && t.Scalar<long>("""
                        SELECT COUNT(*) FROM events WHERE name='EXIT_IR' AND id<>@e AND COALESCE(note,'')<>@nc
                          AND CASE WHEN json_valid(payload) THEN COALESCE(json_extract(payload,'$.value'), 1) END = 1
                          AND CASE WHEN json_valid(payload) THEN COALESCE(json_extract(payload,'$.cycleId'), json_extract(payload,'$.cycle_id'), json_extract(payload,'$.runId')) END = @fedCyc
                        """, new { e = _curEventId, nc = NotCounted, fedCyc }) > 0)
                {   // 이미 투입 수에 센 처리 건의 늦은(재)투입 보고 → 어느 로트의 투입 수도 올리지 않음 (재점검 ②)
                    MarkEvent(t, NotCounted);
                    text = "투입 (출구 IR) — 이미 투입을 센 처리 건, 투입 수 유지";
                    break;
                }
                t.Exec("UPDATE lots SET fed_count=fed_count+1 WHERE id=@Id", lot);   // 기존 처리 건이면 원래 로트(_cycleLot)
                text = "투입 (출구 IR)";
                Dirty("kpi");
                break;

            case "INSPECTED" or "INSPECT_FAIL":
            {
                var d = CreateDisc(t, lot, name, p, now, out var again, out var afterRemoval);
                text = afterRemoval ? $"검사 {d.Result} (작업자 제거 뒤 도착 — 검사 이력 연결, 제거 상태 유지)"
                    : again ? $"검사 {d.Result} (같은 처리 건 다시 받음)" : $"검사 {d.Result}";
                Touch(t, d, text);
                // 이미 라인 밖으로 빠진 원판의 늦은 검사는 연속 불량(SPC) 판단에 넣지 않음
                if (!again && !afterRemoval && d.Result is "OK" or "NG") SpcCheck(t, lot, d, now);
                if (EarlyDischarge(t, d) is { } binText) text += $" · 먼저 온 수거 반영 → {binText}";
                break;
            }

            case "ID_MISMATCH":
            {
                Disc? d;
                if (V2CycleOf(p) is { } mc)
                {   // cycleId가 오면 그 처리 건만 (같은 번호의 현재 원판을 UNKNOWN으로 바꾸지 않음). 끝난 원판이면 수신 이력만
                    d = CycleDisc(t, mc);
                    if (d == null) { WarnNoCycle(p, mc); break; }
                    if (DiscState.Final.Contains(d.State)) { text = ReceiveOnly(t, d, "번호 불일치"); break; }
                }
                else d = ActiveDisc(t, p.Int("assigned") ?? no);
                if (d != null) { d.Result = "UNKNOWN"; d.UnknownReason = "ID_MISMATCH"; Touch(t, d, "번호 불일치 → UNKNOWN"); }
                break;
            }

            case "DISC_LOST" or "DISC_REMOVED":
            {   // H-014-R6-1: cycleId가 오면 그 처리 건만 찾음 (같은 번호의 다른 처리 건이나 지금 로트에 붙이지 않음)
                var removed = name == "DISC_REMOVED";
                var cyc = CycleOf(p);
                var d = cyc != null ? t.One<Disc>("SELECT * FROM discs WHERE cycle_id=@cyc ORDER BY id DESC LIMIT 1", new { cyc }) : ActiveDisc(t, no);
                if (d == null)
                {   // 검사 결과보다 먼저 온 제거 → 제거 사실과 로트를 먼저 저장 (나중에 검사가 오면 연결)
                    if (removed && cyc != null) { RemovedBeforeInspection(t, cyc, p, now); text = "작업자 제거 (검사 기록 없음)"; }
                    break;
                }
                if (DiscState.Settled(d.State) || (!removed && d.State == DiscState.Lost))
                {   // 이미 적재·수거·제거로 끝난 원판 → 상태·칸·완료 시각 유지, 수신 이력만
                    text = ReceiveOnly(t, d, removed ? "작업자 제거" : "유실");
                    break;
                }
                d.State = removed ? DiscState.Removed : DiscState.Lost;
                d.FinishedAt = now;
                if (d.Result == "OK") d.SlotNo = null;   // 예약했던 칸은 풀림
                Touch(t, d, d.State == DiscState.Lost ? "유실" : "작업자 제거");
                break;
            }

            case "SLOT_VERIFIED":
            {
                var d = DiscOf(t, p);
                if (d != null && DiscState.Settled(d.State) && d.State != DiscState.InPallet)
                {   // 수거·반출·제거·재검 분리로 끝난 뒤 늦게 온 적재 확인 → 상태·칸·완료 시각·팔레트 칸 점유를 바꾸지 않고 수신 이력만
                    // (H-014-R6-1, 재점검 ①). 이미 적재된 원판의 같은 종류 재수신(IN_PALLET)은 기존대로
                    text = ReceiveOnly(t, d, "적재 확인");
                    break;
                }
                if (d != null && p.Bool("occupied") == false)
                {   // 실제 점유 확인 실패 → 적재 완료로 기록하지 않고 경고 (처리 방식은 R1과 확정 예정)
                    RaiseAlarm(t, "SLOT_NOT_OCCUPIED", "WARN", "MES", "robot", d.DiscNo,
                        $"{d.DiscNo}번 적재 확인했지만 칸이 비어 있음 ({p.Str("dock")}{p.Int("slot")}) — 적재 완료로 기록 안 함", autoClear: true);
                    text = "적재 확인 실패: 칸 비어 있음";
                    Touch(t, d, text);
                }
                else if (d != null)
                {
                    PlaceInSlot(t, d, p, now);
                    text = $"적재 확인 {d.PalletCode}-{d.SlotNo}" + (d.SlotAngleOk == false ? $" · 방향 허용 범위 밖({d.NotchErrDeg:+0.0;-0.0}°)" : "");
                    Touch(t, d, text);
                }
                break;
            }

            case "DISC_COMPLETED":
                Dirty("kpi");
                break;

            case "MARK_RESULT":   // R1: CAM2가 다이 하나의 마킹 점을 확인한 결과
            {
                var d = DiscOf(t, p);
                if (d != null)
                {
                    var die = p.Str("die") ?? "?";
                    var result = MarkResultOf(p.Str("result"));
                    bool? inside = result switch { "OK" => true, "UNKNOWN" => null, _ => false };   // 확인 불가는 다이 안 비율 계산에서 뺌
                    var err = p.Dbl("err_mm");
                    var id = t.Scalar<long?>("SELECT id FROM marks WHERE disc_id=@d AND die=@die AND skipped=0 ORDER BY id DESC LIMIT 1", new { d = d.Id, die });
                    if (id == null)
                        t.Exec("INSERT INTO marks(disc_id,die,x_mm,y_mm,inside,result,err_mm,skipped,marked_at,verified_at) VALUES(@d,@die,@x,@y,@inside,@result,@err,0,@now,@now)",
                            new { d = d.Id, die, x = p.Dbl("x_mm"), y = p.Dbl("y_mm"), inside, result, err, now });
                    else
                        t.Exec("UPDATE marks SET inside=@inside, result=@result, err_mm=COALESCE(@err,err_mm), verified_at=@now WHERE id=@id", new { inside, result, err, now, id });
                    text = $"마킹 확인 {die} {MarkKo(result)}";
                    // Keep the old cycle's mark history without replacing the latest display for this number.
                    var newerCycle = d.DiscNo.HasValue && t.Scalar<long>(
                        "SELECT EXISTS(SELECT 1 FROM discs WHERE disc_no=@DiscNo AND id>@Id)", d) != 0;
                    Touch(t, d, text, publishRetained: !newerCycle);
                }
                break;
            }

            case "MARK_DOT":
            {
                var d = DiscOf(t, p);
                if (d != null)
                {
                    t.Exec("INSERT INTO marks(disc_id,die,x_mm,y_mm,skipped,marked_at) VALUES(@id,@die,@x,@y,0,@now)",
                        new { id = d.Id, die = p.Str("die"), x = p.Dbl("x_mm"), y = p.Dbl("y_mm"), now });
                    text = $"점 찍음 {p.Str("die")}";
                    Touch(t, d, text);
                }
                break;
            }

            case "MARK_VERIFIED":
            {
                var d = DiscOf(t, p);
                if (d != null) { MarkVerified(t, d, p, now); text = "마킹 확인"; Touch(t, d, text); }
                break;
            }

            case "AUX_DISCHARGED":
            {   // R1 통합 확인 협의 (2026-11-20): 수거 IR이 원판 한 장의 통과를 확인 → 그 처리 건(cycleId)만 수거됨, 수거 수 +1 (한 번만)
                var cycle = CycleOf(p);
                var d = cycle == null ? null : t.One<Disc>(
                    "SELECT * FROM discs WHERE cycle_id=@cycle AND disc_no=@no LIMIT 1", new { cycle, no });
                if (d == null) { text = "수거함 통과 (처리 건 모름 — 수거 수 안 올림)"; break; }
                text = Discharge(t, d, p, now);
                break;
            }

            case "AUX_EMPTY":
            {   // 보조 벨트 전체가 비었다는 라인 신호. 이미 수거로 센 원판은 다시 세지 않음.
                // 원판을 지정해서 오고 그 원판이 아직 수거 전이면(AUX_DISCHARGED를 안 쓰는 예전 흐름) 그 원판만 수거로 한 번 셈
                var d = DiscOf(t, p);
                if (d != null) { text = Discharge(t, d, p, now); break; }
                var left = t.Scalar<long?>("SELECT COUNT(*) FROM discs WHERE state IN ('AUX','MARKING')") ?? 0;
                text = left == 0 ? "보조 벨트 비움" : $"보조 벨트 비움 (MES 기록에는 아직 수거 전 원판 {left}장)";
                break;
            }

            case "BIN_EMPTIED":
            {   // H-015-R6-1: 0으로 만들지 않고 저장된 비움 시각(가장 최근 ts) 이후의 수거 건을 다시 셈.
                // 비움 보고가 늦게 와도 그 사이 수거된 원판은 남고, 과거 비움이 늦게 와도 MAX(ts)라 기준 시각은 그대로
                RecountBin(t);
                Dirty("kpi");
                text = $"수거함 비움 (남은 {BinCount}/{O.Line.BinMax})";
                break;
            }

            case "PALLET_FULL":
            {
                var pal = PalletBy(t, p);
                if (pal != null)
                {
                    t.Exec("UPDATE pallets SET status='FULL', updated_at=@now WHERE id=@id", new { now, id = pal.Id });
                    Dirty("pallets");
                    text = $"팔레트 만재 {pal.Code}@{pal.Dock}";
                    if (O.Agv.AutoDispatch && O.TestMode && pal.Dock != null)   // 예전 방식(시험 설정에서만): 만재만 보고 배차 → 배차 프로그램에 요청
                        RequestDispatch(new JsonObject { ["cmd"] = "DISPATCH", ["dock"] = pal.Dock, ["trigger"] = "AUTO", ["by"] = "mes" });
                }
                break;
            }

            case "PALLET_PRESENT":
            {
                var pal = PalletBy(t, p);
                if (pal != null)
                {
                    var dock = p.Str("dock") ?? pal.Dock;
                    var status = O.Line.Kind(dock) == "LINE" && pal.Status != "FULL" ? "FILLING" : pal.Status;
                    t.Exec("UPDATE pallets SET dock=@dock, status=@status, updated_at=@now WHERE id=@id", new { dock, status, now, id = pal.Id });
                    Dirty("pallets");
                    text = $"팔레트 확인 {pal.Code}@{dock}";
                }
                break;
            }

            case "PALLET_RETURNED":   // 빈 팔레트 반납은 배차 프로그램이 처리 (팔레트 위치·예비 관리)
                RequestDispatch(new JsonObject { ["cmd"] = "RETURN_PALLET", ["pallet"] = p.Str("pallet"), ["dock"] = p.Str("dock"), ["by"] = "line" });
                text = $"빈 팔레트 반납 요청 {p.Str("pallet")}";
                break;

            case "DRAIN_DONE":   // v2: 비우기 완료는 로트를 끝내지 않음. 로트는 R1의 착수 확인(LOT_ACTIVATE) 때 바뀜
                text = "비우기 완료";
                break;

            case ReqNames.DiscSeparated or ReqNames.SeparateFailed:
                text = OnSeparation(t, name, p, now);
                break;

            case "LOT_END":
                if (lot is { Status: "RUN" })
                {
                    t.Exec("UPDATE lots SET status='DONE', ended_at=@now WHERE id=@id", new { now, id = lot.Id });
                    Dirty("lot");
                    text = "로트 종료";
                }
                break;

            case "MODE":
                OnState(t, "line", p.Str("mode"), now);
                text = $"운전 모드 {p.Str("mode")}";
                break;

            default:
                if (Names.EventState.TryGetValue(name, out var es))
                {
                    var d = DiscOf(t, p);
                    if (d == null) break;
                    // 끝난 원판(적재·수거·반출·제거·재검 분리)의 늦은 이송 보고: 상태·칸을 바꾸는 보고(PICK_OK·RELEASED 등)는 수신 이력만 (재점검 ①)
                    if (DiscState.Settled(d.State) && (es.State != null || name == "RELEASED")) { text = ReceiveOnly(t, d, es.Text); break; }
                    if (es.State != null) d.State = es.State;
                    if (name == "STATION_ARRIVED") d.StationAngleDeg = p.Dbl("angle_deg");
                    if (name == "PICK_OK") { d.PalletCode = PalletBy(t, p)?.Code ?? p.Str("pallet"); d.SlotNo = p.Int("slot"); }
                    if (name == "RELEASED" && d.Result != "OK") d.State = DiscState.Aux;
                    if (name == "MARK_SKIPPED")
                        foreach (var die in NgDies(t, d.Id))
                            t.Exec("INSERT INTO marks(disc_id,die,skipped,marked_at) VALUES(@id,@die,1,@now)", new { id = d.Id, die, now });
                    text = es.Text;
                    Touch(t, d, text);
                }
                break;
        }
        Notify("event", ("equip", equip), ("name", name), ("disc", no), ("text", text), ("payload", p.DeepClone()));   // 3D 화면이 위치·칸 번호를 씀
    }

    private Disc CreateDisc(Tx t, Lot? lot, string name, JsonObject p, DateTime now, out bool again, out bool afterRemoval)
    {
        var no = p.Int("disc");
        var cyc = CycleOf(p);
        afterRemoval = false;
        // 같은 처리 건의 검사 결과가 다시 옴 (다른 eventId로 재전송 등) → 새로 만들지 않음
        var prev = cyc == null ? null : t.One<Disc>("SELECT * FROM discs WHERE cycle_id=@cyc ORDER BY id DESC LIMIT 1", new { cyc });
        again = prev != null;
        if (prev is { Result: DiscResult.None })
        {   // 작업자 제거가 먼저 저장된 처리 건 → 검사 이력을 연결하고 최종 상태 REMOVED·제거 시각은 그대로 (H-014-R6-1)
            again = false; afterRemoval = true;
            return LinkInspection(t, prev, lot, name, p, now);
        }
        if (again) return prev!;
        var passNo = no == null ? 1 : 1 + (int)(t.Scalar<long?>("SELECT COUNT(*) FROM discs WHERE disc_no=@no", new { no }) ?? 0);
        // 같은 번호가 아직 라인 안에 있다고 기록돼 있으면 → 앞의 것은 유실로 정리
        var old = ActiveDisc(t, no);
        if (old != null) { old.State = DiscState.Lost; old.FinishedAt = now; SaveDisc(t, old); }

        var (result, reason, dies) = Judge(name, p);
        var disc = new Disc
        {
            LotId = lot?.Id, DiscNo = no, PassNo = passNo, Result = result, UnknownReason = reason,
            State = DiscState.Inspected, AngleDeg = p.Dbl("angle_deg"), InspectedAt = now, RunId = RunOf(p),
            CycleId = cyc, RecipeVersion = p.Int("recipeVersion") ?? p.Int("recipe_version"),
            LotCheck = LotNoOf(p) != null && lot == null ? "UNKNOWN_LOT" : null,
        };
        disc.Id = t.Insert("""
            INSERT INTO discs(lot_id,disc_no,pass_no,result,unknown_reason,state,angle_deg,inspected_at,on_hold,run_id,bin_estimated,cycle_id,recipe_version,lot_check)
            VALUES(@LotId,@DiscNo,@PassNo,@Result,@UnknownReason,@State,@AngleDeg,@InspectedAt,0,@RunId,0,@CycleId,@RecipeVersion,@LotCheck)
            """, disc);
        SaveDies(t, disc.Id, dies);
        return disc;
    }

    /// <summary>제거가 먼저 저장된 처리 건(result NONE)에 늦게 온 검사 결과를 붙임. 상태·완료 시각은 바꾸지 않음.
    /// 로트를 몰랐던 건(NO_LOT)이고 검사 보고에 확인되는 lotNo가 있으면 그 로트로 귀속</summary>
    private Disc LinkInspection(Tx t, Disc d, Lot? lot, string name, JsonObject p, DateTime now)
    {
        var (result, reason, dies) = Judge(name, p);
        d.Result = result; d.UnknownReason = reason;
        d.AngleDeg ??= p.Dbl("angle_deg");
        d.InspectedAt = now;
        d.DiscNo ??= p.Int("disc");
        d.RunId ??= RunOf(p);
        d.RecipeVersion ??= p.Int("recipeVersion") ?? p.Int("recipe_version");
        if (d.LotId == null && LotNoOf(p) != null && lot != null) { d.LotId = lot.Id; d.LotCheck = null; }
        t.Exec("""
            UPDATE discs SET result=@Result, unknown_reason=@UnknownReason, angle_deg=@AngleDeg, inspected_at=@InspectedAt,
              disc_no=@DiscNo, run_id=@RunId, recipe_version=@RecipeVersion, lot_id=@LotId, lot_check=@LotCheck
            WHERE id=@Id
            """, d);
        SaveDies(t, d.Id, dies);
        return d;
    }

    private static void SaveDies(Tx t, long discId, List<DieResult> dies)
    {
        foreach (var d in dies)
        {
            d.DiscId = discId;
            t.Exec("INSERT INTO die_results(disc_id,die,status,defect_type,x_mm,y_mm,area_mm2) VALUES(@DiscId,@Die,@Status,@DefectType,@XMm,@YMm,@AreaMm2)", d);
        }
    }

    /// <summary>검사 보고 → 판정(OK·NG·UNKNOWN)과 다이별 결과</summary>
    private static (string Result, string? Reason, List<DieResult> Dies) Judge(string name, JsonObject p)
    {
        string? result, reason;
        if (name == "INSPECT_FAIL") { result = "UNKNOWN"; reason = p.Str("reason") ?? "INSPECT_FAIL"; }
        else { result = p.Str("result")?.ToUpperInvariant(); reason = null; }

        var dies = new List<DieResult>();
        foreach (var n in p.Arr("dies"))
        {
            if (n is not JsonObject item) continue;
            var st = (item.Str("status") ?? "OK").ToUpperInvariant();
            var dt = item.Str("type") ?? item.Str("defect_type");
            double? x = item.Dbl("x_mm"), y = item.Dbl("y_mm");
            if (item["center_mm"] is JsonArray cm && cm.Count >= 2)
            {
                x = cm[0]?.GetValue<double>(); y = cm[1]?.GetValue<double>();
            }
            dies.Add(new DieResult
            {
                Die = item.Str("die") ?? "?", Status = st is "NG" or "BAD" or "FAIL" ? "NG" : "OK",
                DefectType = dt == null ? null : Names.DefectAlias.GetValueOrDefault(dt, dt),
                XMm = x, YMm = y, AreaMm2 = item.Dbl("area_mm2"),
            });
        }
        if (result is not ("OK" or "NG" or "UNKNOWN"))
        {
            result = dies.Any(d => d.Status == "NG") ? "NG" : dies.Count > 0 ? "OK" : "UNKNOWN";
            reason ??= dies.Count > 0 ? null : "NO_DIES";
        }
        return (result, reason, dies);
    }

    private List<string> NgDies(Tx t, long discId) =>
        t.Q<string>("SELECT die FROM die_results WHERE disc_id=@discId AND status='NG' ORDER BY die", new { discId });

    /// <summary>원판 한 장 수거 기록: 이미 수거로 센 원판이면 수거 수를 다시 올리지 않음</summary>
    private string Discharge(Tx t, Disc d, JsonObject p, DateTime now)
    {
        if (d.State == DiscState.InBin) return $"수거함 (이미 기록됨 · {BinCount}/{O.Line.BinMax})";
        // 적재·반출·제거·재검 분리로 끝난 뒤 늦게 온 수거 → 상태·칸·완료 시각·수거 수를 바꾸지 않고 수신 이력만 (H-014-R6-1, 재점검 ①)
        if (DiscState.Settled(d.State)) return ReceiveOnly(t, d, "수거");
        d.State = DiscState.InBin; d.FinishedAt = now;
        d.BinEstimated = p.Bool("estimated") ?? false;   // 수거함이 카메라 시야 밖이면 R1이 추정으로 보냄
        Touch(t, d, "수거함" + (d.BinEstimated ? " · 추정" : ""));   // 이 수거 이벤트를 처리 건에 연결 → 수거 시각 = 이벤트 ts
        RecountBin(t);   // 가장 최근 비움보다 이른 수거(늦게 도착)는 이력만 남고 현재 수량에 안 들어감 (H-015-R6-1)
        return $"수거함 ({BinCount}/{O.Line.BinMax})" + (d.BinEstimated ? " · 추정" : "");
    }

    /// <summary>검사 결과보다 먼저 온 수거(같은 cycleId의 AUX_DISCHARGED · AUX_EMPTY, 처리 건이 없어 이력만 남은 것)를
    /// 검사로 처리 건이 생기거나 갱신될 때 반영: 정상 순서와 같이 원판 IN_BIN, 수거 이벤트를 처리 건에 연결(수거 시각 = 그 이벤트 ts), 수거함 재계산.
    /// 이미 수거·적재·제거 등으로 끝난 원판이면 아무것도 안 함 → 재전송해도 두 번 세지 않음</summary>
    private string? EarlyDischarge(Tx t, Disc d)
    {
        if (d.CycleId is not { } cyc || d.State == DiscState.InBin || DiscState.Settled(d.State)) return null;
        var eid = t.Scalar<long?>("""
            SELECT id FROM events WHERE name IN ('AUX_DISCHARGED','AUX_EMPTY') AND disc_id IS NULL AND COALESCE(note,'') <> @ro
              AND CASE WHEN json_valid(payload) THEN COALESCE(json_extract(payload,'$.cycleId'), json_extract(payload,'$.cycle_id')) END = @cyc
            ORDER BY id LIMIT 1
            """, new { ro = ReceivedOnly, cyc });
        if (eid == null) return null;
        var ev = JsonNode.Parse(t.Scalar<string>("SELECT payload FROM events WHERE id=@eid", new { eid }) ?? "{}") as JsonObject ?? new JsonObject();
        d.State = DiscState.InBin;
        d.FinishedAt = t.Scalar<DateTime>("SELECT ts FROM events WHERE id=@eid", new { eid });
        d.BinEstimated = ev.Bool("estimated") ?? false;
        t.Exec("UPDATE events SET disc_id=@d, lot_id=COALESCE(lot_id,@l) WHERE id=@eid", new { d = d.Id, l = d.LotId, eid });
        var label = "수거함" + (d.BinEstimated ? " · 추정" : "");
        Touch(t, d, label);
        RecountBin(t);
        return $"{label} ({BinCount}/{O.Line.BinMax})";
    }

    /// <summary>R1 MARK_RESULT 결과 값: OK · MISSING(점 누락) · OUTSIDE(다이 밖) · UNKNOWN(확인 불가). 모르는 값은 UNKNOWN</summary>
    private static string MarkResultOf(string? s) => (s ?? "OK").ToUpperInvariant() switch
    {
        "OK" or "INSIDE" => "OK", "MISSING" => "MISSING", "OUTSIDE" or "OUT" => "OUTSIDE", _ => "UNKNOWN",   // OUT·INSIDE: 예전 가짜 장치 값
    };
    private static string MarkKo(string result) => result switch { "OK" => "OK", "MISSING" => "점 누락", "OUTSIDE" => "다이 밖", _ => "확인 불가" };

    private void MarkVerified(Tx t, Disc d, JsonObject p, DateTime now)
    {
        foreach (var n in p.Arr("dies"))
        {
            if (n is not JsonObject item) continue;
            var die = item.Str("die") ?? "?";
            var inside = item.Bool("inside") ?? true;
            var err = item.Dbl("err_mm");
            var id = t.Scalar<long?>("SELECT id FROM marks WHERE disc_id=@d AND die=@die AND skipped=0 ORDER BY id DESC LIMIT 1", new { d = d.Id, die });
            if (id == null)
                t.Exec("INSERT INTO marks(disc_id,die,inside,err_mm,skipped,marked_at,verified_at) VALUES(@d,@die,@inside,@err,0,@now,@now)",
                    new { d = d.Id, die, inside, err, now });
            else
                t.Exec("UPDATE marks SET inside=@inside, err_mm=@err, verified_at=@now WHERE id=@id", new { inside, err, now, id });
        }
    }

    // ───────────────────────── 팔레트 ─────────────────────────
    private Pallet? PalletBy(Tx t, JsonObject p)
    {
        if (p.Str("pallet") is { } code) return t.One<Pallet>("SELECT * FROM pallets WHERE code=@code", new { code });
        if (p.Str("dock") is { } dock) return t.One<Pallet>("SELECT * FROM pallets WHERE dock=@dock", new { dock });
        return null;
    }

    private void PlaceInSlot(Tx t, Disc d, JsonObject p, DateTime now)
    {
        var pal = PalletBy(t, p) ?? (d.PalletCode != null ? t.One<Pallet>("SELECT * FROM pallets WHERE code=@c", new { c = d.PalletCode }) : null);
        var slot = p.Int("slot") ?? d.SlotNo;
        d.State = DiscState.InPallet; d.FinishedAt = now;
        d.NotchErrDeg = p.Dbl("notch_err_deg");
        if (pal != null && slot != null)
        {
            d.PalletCode = pal.Code; d.SlotNo = slot;
            // 그 칸에 남아 있던 기록이 있으면 비운 것으로 처리 (칸 하나 = 원판 하나)
            t.Exec("UPDATE pallet_slots SET emptied_at=@now WHERE pallet_id=@pid AND slot_no=@slot AND emptied_at IS NULL", new { now, pid = pal.Id, slot });
            t.Exec("INSERT INTO pallet_slots(pallet_id,slot_no,disc_id,placed_at) VALUES(@pid,@slot,@did,@now)", new { pid = pal.Id, slot, did = d.Id, now });
            var filled = t.Scalar<long>("SELECT COUNT(*) FROM pallet_slots WHERE pallet_id=@pid AND emptied_at IS NULL", new { pid = pal.Id });
            // 배차는 라인의 PALLET_FULL(도크 예약 후)을 받고 함
            var status = filled >= O.Line.PalletSlots && pal.Status == "FILLING" ? "FULL" : pal.Status;
            t.Exec("UPDATE pallets SET status=@status, updated_at=@now WHERE id=@id", new { status, now, id = pal.Id });
            Dirty("pallets");
        }
        // 방향 판정: R1(CAM3)이 보낸 판정이 우선, 없으면 MES 기준(±NotchWarnDeg)으로 계산.
        // 칸에 제대로 들어갔으면 방향이 벗어나도 적재 완료로 기록하고 운전은 계속 (기록·경고만)
        var warn = O.Rules.NotchWarnDeg;
        var ar = p.Str("angleResult")?.ToUpperInvariant();   // 연동규격 초안: OK / NG / UNKNOWN
        d.SlotAngleOk = ar == "OK" ? true : ar == "NG" ? false : ar == "UNKNOWN" ? null
            : p.Bool("angleOk") ?? p.Bool("angle_ok") ?? (d.NotchErrDeg is { } e0 ? Math.Abs(e0) <= warn : null);
        if (d.SlotAngleOk == false)
            RaiseAlarm(t, "NOTCH_ERR", "WARN", "MES", "robot", d.DiscNo,
                $"{d.DiscNo}번 {d.PalletCode}-{d.SlotNo} 방향 허용 범위 밖 {d.NotchErrDeg:+0.0;-0.0}° (적재는 완료)", autoClear: true);
    }

    // ───────────────────────── R1 요청 (line/req · line/mes/cmd) ─────────────────────────
    /// <summary>JSON {"type":"STATE?","reqId":"req-1"} 또는 글자 "STATE? req-1" · "SWAP_REQUEST swap-9 A" 둘 다 받음</summary>
    private static JsonObject ReqOf(JsonObject p)
    {
        if (p["type"] == null && p["cmd"] != null) p["type"] = p["cmd"]!.DeepClone();   // 연동규격 초안: {"cmd":"SWAP_REQUEST",...}
        if (p["type"] != null) return p;
        var w = (p.Str("name") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var o = new JsonObject { ["type"] = w.ElementAtOrDefault(0) };
        var type = (w.ElementAtOrDefault(0) ?? "").ToUpperInvariant();
        if (type == "SWAP_REQUEST") { o["jobId"] = w.ElementAtOrDefault(1); o["dock"] = w.ElementAtOrDefault(2); }
        else o["reqId"] = w.ElementAtOrDefault(1);
        return o;
    }

    private void OnRequest(JsonObject p, DateTime now)
    {
        var type = (p.Str("type") ?? "").ToUpperInvariant();
        switch (type)
        {
            case "STATE?" or "STATE":
                Reply("STATE", ("reqId", ReqIdOf(p)), ("mesOnline", true), ("dbWritable", DbWritable()),
                    ("agvState", AgvStateCode()), ("spare", JsonValue.Create(SpareAvailable())));
                break;
            case "SWAP_REQUEST" or "SWAP_TEST" or "SWAP_STATUS?":
                break;   // AGV 교체는 배차 프로그램(agv/dispatcher)이 같은 토픽을 구독해서 답함 → MES는 답하지 않음
            case ReqNames.LotActivate or ReqNames.ActivateLot:   // 예전 토픽으로 온 활성화 요청 (R1이 line/mes/lot/activate 로 옮길 때까지)
                ActivateLot(p, now, legacy: true);
                break;
            default:
                Reply("REQ_ERR", ("reqId", ReqIdOf(p)), ("reason", $"UNKNOWN_REQUEST {type}"));
                break;
        }
    }

    private static string? ReqIdOf(JsonObject p) => p.Str("cmdId") ?? p.Str("reqId") ?? p.Str("id");

    private int? SpareAvailable()
    {
        try
        {
            using var t = Db.Begin();
            return AgvSpareInventory.Count(t, O.Line);
        }
        catch (Microsoft.Data.Sqlite.SqliteException) { return null; }
    }

    /// <summary>실제로 쓰기 잠금을 잡아 보고 판단 (조회만으로는 디스크 가득·잠김을 모름)</summary>
    private bool DbWritable()
    {
        try
        {
            using var t = Db.BeginWrite();
            t.Exec("UPDATE pallets SET trips=trips WHERE id < 0");
            t.Commit();
            return true;
        }
        catch { return false; }
    }

    // ───────────────────────── 로트 활성화 (R1 착수 확인 뒤) ─────────────────────────
    /// <summary>R1: WPF 착수 → 라인 비움·R2·R3·R5 새 레시피 적용 확인 → 활성화 요청 (R1 로트 활성화 회신안 2026-11-18).
    ///  · 새 형식: line/mes/lot/activate {"cmdId","cmd":"ACTIVATE_LOT","lotNo","recipeId","recipeVersion"}
    ///    → mes/line/lot/activate/result {"cmdId","status":"DONE"|"ERR","lotNo","recipeId","recipeVersion"(,"reason")}
    ///  · 예전 형식(R1이 옮길 때까지): line/mes/cmd LOT_ACTIVATE → mes/line/reply LOT_ACTIVATED / LOT_ERR
    /// 요청의 로트·레시피 ID·버전이 대기 로트와 같아야 함. 기존 로트 종료 + 새 로트 활성화를 한 번에 저장한 뒤 DONE, 그다음 mes/lot 발행.
    /// 같은 요청 ID·같은 내용이 다시 오면 다시 활성화하지 않고 같은 결과(again:true), 같은 ID에 내용이 바뀌면 거절(CMD_ID_CONFLICT).</summary>
    private void ActivateLot(JsonObject p, DateTime now, bool legacy)
    {
        var cid = ReqIdOf(p);
        var want = LotNoOf(p);
        var wantRid = p.Int("recipeId") ?? p.Int("recipe_id");
        var wantVer = p.Int("recipeVersion") ?? p.Int("recipe_version");
        using var t = Db.BeginWrite();
        Record(t, legacy ? Topics.LineMesCmd : Topics.LineMesLotActivate, "line", legacy ? ReqNames.LotActivate : ReqNames.ActivateLot, p, now);

        void Done(Lot l, bool again, string? prevNo)
        {
            if (legacy) Reply(ReqNames.LotActivated, ("cmdId", cid), ("lotNo", l.LotNo), ("recipeVersion", RecipeVersionOf(l)), again ? ("again", (JsonNode?)true) : ("prevLotNo", (JsonNode?)prevNo));
            else Later(Topics.MesLineLotActivateResult, new JsonObject
            {
                ["cmdId"] = cid, ["status"] = "DONE", ["lotNo"] = l.LotNo, ["recipeId"] = RecipeIdOf(l), ["recipeVersion"] = RecipeVersionOf(l),
                ["again"] = again ? true : null, ["prevLotNo"] = again ? null : prevNo, ["ts"] = Fmt.IsoMs(Now),
            });
        }
        void Err(string reason, Lot? pend = null)
        {
            if (legacy) Reply(ReqNames.LotErr, ("cmdId", cid), ("lotNo", want), ("pendingLotNo", pend?.LotNo), ("reason", reason));
            else Later(Topics.MesLineLotActivateResult, new JsonObject
            {
                ["cmdId"] = cid, ["status"] = "ERR", ["lotNo"] = want, ["recipeId"] = wantRid, ["recipeVersion"] = wantVer, ["reason"] = reason,
                ["pendingLotNo"] = pend?.LotNo, ["ts"] = Fmt.IsoMs(Now),
            });
        }
        bool Same(Lot l) => (want == null || want == l.LotNo) && (wantRid == null || wantRid == RecipeIdOf(l)) && (wantVer == null || wantVer == RecipeVersionOf(l));

        if (!legacy && (cid == null || want == null || wantRid == null || wantVer == null)) Err("MISSING_FIELD");   // 새 형식은 네 값 모두 필요
        else if (!legacy && (p.Str("type") ?? ReqNames.ActivateLot).ToUpperInvariant() != ReqNames.ActivateLot) Err("UNKNOWN_CMD");
        else if (cid != null && t.One<Lot>("SELECT * FROM lots WHERE activate_cmd_id=@cid", new { cid }) is { } done)
        {
            if (Same(done)) Done(done, again: true, null);   // 같은 요청 재전송 → 다시 활성화하지 않음
            else Err("CMD_ID_CONFLICT");                    // 같은 요청 ID에 다른 내용 → 거절
        }
        else if (PendingLot(t) is not { } pend) Err("NO_PENDING_LOT");
        else if (want != null && want != pend.LotNo) Err("LOT_MISMATCH", pend);
        else if (wantRid != null && wantRid != RecipeIdOf(pend)) Err("RECIPE_MISMATCH", pend);
        else if (wantVer != null && wantVer != RecipeVersionOf(pend)) Err("RECIPE_VERSION_MISMATCH", pend);
        else
        {
            var prev = DoActivate(t, pend, cid, now);
            Done(pend, again: false, prev?.LotNo);
        }
        t.Commit();
    }

    /// <summary>진행 중 로트(있으면) 종료 + 예약 로트 활성화를 같은 트랜잭션에서</summary>
    private Lot? DoActivate(Tx t, Lot pend, string? cid, DateTime now)
    {
        var prev = CurrentLot(t, false);
        t.Exec("UPDATE lots SET status='DONE', ended_at=@now WHERE status='RUN'", new { now });
        t.Exec("UPDATE lots SET status='RUN', started_at=@now, activate_cmd_id=@cid WHERE id=@Id", new { now, cid, pend.Id });
        _spc = NewSpc();
        _spcLot = pend.Id;
        Dirty("lot", "kpi");
        Notify("lot", ("lot_no", pend.LotNo), ("text", $"로트 {pend.LotNo} 적용" + (prev != null ? $" (이전 로트 {prev.LotNo} 종료)" : "")));
        return prev;
    }

    private static int? RecipeVersionOf(Lot l) => Json.Node(l.RecipeSnapshot) is JsonObject s ? s.Int("version") : null;
    private static int? RecipeIdOf(Lot l) => Json.Node(l.RecipeSnapshot) is JsonObject s ? s.Int("id") : null;

    // ───────────────────────── AGV 배차 프로그램과 연결 ─────────────────────────
    // 배차(대기열·예비 팔레트·AGV 명령·재전송·R1 교체 응답)는 agv/dispatcher 가 따로 실행하며 맡는다.
    // MES는 배차를 요청하고(웹 버튼·자동 배차·반납), 배차 프로그램의 알림을 받아 화면·원판 상태를 갱신한다.

    /// <summary>배차 프로그램에 요청 (커밋 뒤 발행). 요청 ID는 MES 명령 번호</summary>
    private string RequestDispatch(JsonObject body)
    {
        var cid = NextCmdId();
        body["cmdId"] = cid;
        body["ts"] = Fmt.IsoMs(Now);
        Later(Topics.AgvDispatchCmd, body);
        return cid;
    }

    /// <summary>배차 프로그램이 살아 있는가 (agv/dispatch/state 가 최근에 옴 + online)</summary>
    public bool DispatcherOnline() =>
        LastSeen.TryGetValue("dispatcher", out var seen) && (Now - seen).TotalSeconds <= O.Agv.StateStaleS && DispatchState.Bool("online") != false;

    /// <summary>R1 STATE? 응답용. 규격: IDLE / BUSY / NOT_CONFIGURED / UNKNOWN 만. 배차 프로그램이 보낸 값을 씀</summary>
    public string AgvStateCode()
    {
        if (!O.Agv.Enabled) return "NOT_CONFIGURED";
        if (!DispatcherOnline()) return "UNKNOWN";   // 배차 프로그램이 꺼졌거나 소식이 끊김
        var st = (DispatchState.Str("agv_state") ?? "").ToUpperInvariant();
        return st is "IDLE" or "BUSY" or "NOT_CONFIGURED" ? st : "UNKNOWN";
    }

    /// <summary>agv/dispatch/event: 배차 프로그램이 DB를 바꿨다는 알림 → 화면 갱신, 반출된 팔레트의 원판은 '반출됨'</summary>
    private void OnDispatchEvent(Tx t, JsonObject p)
    {
        Dirty("pallets", "alarms", "kpi");
        switch ((p.Str("type") ?? "").ToLowerInvariant())
        {
            case "task":
                Notify("agv_task", ("cmd_id", p.Str("cmd_id")), ("status", p.Str("status")), ("step", p.Str("step")), ("event", p.Str("event")),
                    ("dock", p.Str("dock")), ("full", p.Str("full")), ("spare", p.Str("spare")), ("spare_dock", p.Str("spare_dock")),
                    ("text", p.Str("text")));
                break;
            case "alarm":
                Notify("alarm", ("code", p.Str("code")), ("level", p.Str("level")), ("state", "RAISED"), ("text", p.Str("text")));
                break;
            case "shipped":
                ShipDiscs(t, p.Str("pallet"));
                if (p.Str("text") is { } st) Notify("agv_task", ("text", st));
                break;
            default:
                if (p.Str("text") is { } tx) Notify("agv_task", ("text", tx));
                break;
        }
    }

    /// <summary>반출(SHIPPED)된 팔레트에 들어 있는 원판을 '반출됨'으로. code가 없으면 전부 맞춤 (MES가 꺼져 있던 동안의 반출도 정리)</summary>
    private void ShipDiscs(Tx t, string? code)
    {
        var sql = """
            SELECT d.* FROM discs d JOIN pallet_slots s ON s.disc_id = d.id JOIN pallets p ON p.id = s.pallet_id
            WHERE s.emptied_at IS NULL AND p.status = 'SHIPPED' AND d.state = 'IN_PALLET'
            """ + (code != null ? " AND p.code = @code" : "");
        foreach (var d in t.Q<Disc>(sql, new { code }))
        {
            d.State = DiscState.Shipped;
            SaveDisc(t, d);
            Publish(Topics.MesDisc(d.DiscNo), DiscSummary(t, d), retain: true);
        }
    }

    // ───────────────────────── 설비 상태 ─────────────────────────
    private void OnState(Tx t, string equip, string? state, DateTime now)
    {
        state = state?.ToUpperInvariant();
        if (string.IsNullOrEmpty(state)) return;
        var cur = t.One<EquipState>("SELECT * FROM equipment_states WHERE equip=@equip AND ended_at IS NULL ORDER BY id DESC LIMIT 1", new { equip });
        if (cur != null && (cur.State == state || now < cur.StartedAt)) return;
        if (cur != null) t.Exec("UPDATE equipment_states SET ended_at=@now WHERE id=@Id", new { now, cur.Id });
        t.Exec("INSERT INTO equipment_states(equip,state,e10,started_at) VALUES(@equip,@state,@e10,@now)",
            new { equip, state, e10 = Names.E10.GetValueOrDefault(state, "STANDBY"), now });
        Dirty("kpi");
        Notify("state", ("equip", equip), ("state", state), ("text", $"{equip} → {state}"));
    }

    // ───────────────────────── 알람 ─────────────────────────
    private async Task HandleLinkAsync(JsonArray links)
    {
        var r1 = links.OfType<JsonObject>().FirstOrDefault(x => string.Equals(x.Str("owner"), "R1", StringComparison.OrdinalIgnoreCase));
        if (r1?.Bool("connected") is not { } connected) return;
        await Locked(() =>
        {
            _r1Offline = !connected;
            // R1이 재연결하면 새 ID로 바뀐다. 끊기거나 ID를 주지 않는 R1(이전 실행본)이면 비운다.
            _r1ConnectionId = connected && r1.Str("r1ConnectionId") is { Length: > 0 } connectionId ? connectionId : null;
            if (connected) return 0;   // 복귀 뒤 새 line/state에서 구간을 시작
            using var t = Db.BeginWrite();
            LineCommLost(t, Now);
            t.Commit();
            return 0;
        });
        await FlushAsync();
    }

    /// <summary>R1 운전 상태를 더 알 수 없음 → 열린 line 구간을 닫고 COMM_LOST(가동 아님). 마지막 RUNNING으로 시간을 계속 세지 않게 (R6-13)</summary>
    private void LineCommLost(Tx t, DateTime now)
    {
        var cur = t.One<EquipState>("SELECT * FROM equipment_states WHERE equip='line' AND ended_at IS NULL ORDER BY id DESC LIMIT 1");
        if (cur == null || cur.State == "COMM_LOST") return;
        OnState(t, "line", "COMM_LOST", now);
    }

    private async Task HandleAlarmSnapshotAsync(JsonArray snapshot)
    {
        var active = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var item in snapshot)
        {
            if (item is not JsonObject alarm
                || alarm["alarmId"] is not JsonValue id || !id.TryGetValue<string>(out var alarmId) || string.IsNullOrWhiteSpace(alarmId)
                || alarm["code"] is not JsonValue code || !code.TryGetValue<string>(out var alarmCode) || string.IsNullOrWhiteSpace(alarmCode))
                return;
            active[alarmId] = alarm;
        }

        await Locked(() =>
        {
            using var t = Db.BeginWrite();
            var now = Now;
            LastSeen["line"] = now;
            foreach (var a in t.Q<Alarm>("SELECT * FROM alarms WHERE source='LINE' AND cleared_at IS NULL"))
            {
                if (a.LineAlarmId != null && active.ContainsKey(a.LineAlarmId)) continue;
                t.Exec("UPDATE alarms SET cleared_at=@now WHERE id=@Id", new { now, a.Id });
                Dirty("alarms", "kpi");
                Notify("alarm", ("code", a.Code), ("state", "CLEARED"), ("id", a.Id));
            }
            foreach (var (alarmId, p) in active)
                RaiseAlarm(t, p.Str("code")!.ToUpperInvariant(), (p.Str("level") ?? "ALARM").ToUpperInvariant(),
                    "LINE", p.Str("equip"), p.Int("disc"), p.Str("detail") ?? p.Str("title"), TsOf(p), lineAlarmId: alarmId);
            t.Commit();
            return 0;
        });
        await FlushAsync();
    }

    private void OnAlarm(Tx t, JsonObject p, DateTime now)
    {
        var code = (p.Str("code") ?? "UNKNOWN").ToUpperInvariant();
        var st = (p.Str("state") ?? "RAISED").ToUpperInvariant();
        var equip = p.Str("equip");
        if (st == "RAISED")
        {
            RaiseAlarm(t, code, (p.Str("level") ?? "ALARM").ToUpperInvariant(), "LINE", equip, p.Int("disc"), p.Str("msg") ?? p.Str("message"), now);
            return;
        }
        var by = p.Str("by") ?? "operator";
        var where = "source='LINE' AND code=@code AND cleared_at IS NULL" + (equip != null ? " AND equip=@equip" : "");
        t.Exec($"UPDATE alarms SET acked_at=COALESCE(acked_at,@now), acked_by=COALESCE(acked_by,@by) WHERE {where}", new { now, by, code, equip });
        if (st == "CLEARED") t.Exec($"UPDATE alarms SET cleared_at=@now WHERE {where}", new { now, code, equip });
        Dirty("alarms", "kpi");
        Notify("alarm", ("code", code), ("state", st), ("text", $"알람 {st} {code}"));
    }

    private Alarm RaiseAlarm(Tx t, string code, string level, string source, string? equip, int? disc, string? message,
        DateTime? at = null, bool autoClear = false, string? lineAlarmId = null)
    {
        var when = at ?? Now;
        var same = lineAlarmId != null
            ? t.One<Alarm>("SELECT * FROM alarms WHERE source='LINE' AND line_alarm_id=@lineAlarmId AND cleared_at IS NULL LIMIT 1", new { lineAlarmId })
            : t.One<Alarm>("SELECT * FROM alarms WHERE source=@source AND code=@code AND cleared_at IS NULL AND "
                + (equip != null ? "equip=@equip" : "equip IS NULL") + " LIMIT 1", new { source, code, equip });
        if (same != null && !autoClear) return same;   // 같은 알람이 열려 있으면 새로 만들지 않음
        var lot = CurrentLot(t, false);
        var a = new Alarm
        {
            Code = code, Level = level, Source = source, LineAlarmId = lineAlarmId, Equip = equip, DiscNo = disc, LotId = lot?.Id,
            Message = Trunc(message ?? Names.AlarmName(code), 200), RaisedAt = when,
            ClearedAt = autoClear ? when : null,   // 경고성(기록만): 바로 해제된 것으로 저장
        };
        a.Id = t.Insert("""
            INSERT INTO alarms(code,level,source,line_alarm_id,equip,disc_no,lot_id,message,raised_at,cleared_at)
            VALUES(@Code,@Level,@Source,@LineAlarmId,@Equip,@DiscNo,@LotId,@Message,@RaisedAt,@ClearedAt)
            """, a);
        Dirty("alarms", "kpi");
        Notify("alarm", ("code", code), ("level", level), ("state", "RAISED"), ("id", a.Id),
            ("text", $"{(level == "ALARM" ? "■" : "▲")} {Names.AlarmName(code)} {a.Message}"));
        return a;
    }

    /// <summary>웹·WPF에서 알람 확인. 라인 알람은 라인 컨트롤러에 ALARM_ACK 요청(원인이 남았으면 라인이 거부), MES 알람은 MES가 해제.</summary>
    public async Task<OpResult> AckAlarmAsync(long id, string by)
    {
        var r = await Locked(() =>
        {
            using var t = Db.BeginWrite();
            var a = t.One<Alarm>("SELECT * FROM alarms WHERE id=@id", new { id });
            if (a == null) return OpResult.Fail("없는 알람");
            if (a.Code == "SPC_HOLD") return OpResult.Fail("SPC 보류는 '보류 해제'로 풉니다");
            var now = Now;
            t.Exec("UPDATE alarms SET acked_at=COALESCE(acked_at,@now), acked_by=COALESCE(acked_by,@by) WHERE id=@id", new { now, by, id });
            string msg;
            if (a.Source == "LINE")
            {
                var cid = NextCmdId();
                PublishCmd(new { id = cid, cmd = "ALARM_ACK", code = a.Code, by, ts = Fmt.IsoMs(now) });
                msg = $"라인 컨트롤러에 확인 요청 ({cid}) — 원인이 처리되면 라인이 해제";
            }
            else
            {
                t.Exec("UPDATE alarms SET cleared_at=@now WHERE id=@id", new { now, id });
                msg = "해제됨";
            }
            t.Commit();
            Dirty("alarms", "kpi");
            return new OpResult(true, msg);
        });
        await FlushAsync();
        return r;
    }

    // ───────────────────────── SPC 자동 보류 ─────────────────────────
    private void SpcCheck(Tx t, Lot? lot, Disc disc, DateTime now)
    {
        if (_spcLot != lot?.Id) { _spc = NewSpc(); _spcLot = lot?.Id; }
        var n = O.Rules.SpcConsecutiveNg;
        if (Json.Node(lot?.RecipeSnapshot) is JsonObject snap && snap["params"] is JsonObject prm && prm.Int("spc_n") is { } rn) n = rn;
        var ng = NgDies(t, disc.Id).ToHashSet();
        foreach (var die in _spc.Keys.ToList())
        {
            if (ng.Contains(die)) _spc[die].Add(disc.Id); else _spc[die].Clear();
            if (_spc[die].Count >= n)
            {
                var ids = _spc[die].TakeLast(n).ToList();
                _spc[die].Clear();
                TriggerHold(t, lot, die, ids, n, now);
            }
        }
    }

    private void TriggerHold(Tx t, Lot? lot, string die, List<long> ids, int n, DateTime now)
    {
        if (O.Rules.SpcAutoHold && t.Scalar<long?>("SELECT id FROM holds WHERE released_at IS NULL AND die=@die LIMIT 1", new { die }) != null) return;
        var nos = t.Q<int?>("SELECT disc_no FROM discs WHERE id IN @ids ORDER BY id", new { ids });
        var types = t.Q<string?>("SELECT defect_type FROM die_results WHERE disc_id IN @ids AND die=@die ORDER BY disc_id", new { ids, die });
        var detail = $"{die} 위치 {n}장 연속 불량 (원판 {string.Join(", ", nos)} / {string.Join(", ", types.Select(x => Names.DefectKo.GetValueOrDefault(x ?? "", x ?? "-")))})";
        if (!O.Rules.SpcAutoHold)
        {
            // 경고만 (R1↔R6 협의 2026-11-17): 공급 계속, 원판 보류 표시·보류 기록 없음. 작업자가 「알람」에서 확인 → 해제
            RaiseAlarm(t, "SPC_WARN", "WARN", "MES", $"inspect/{die}", null, detail, now);
            Notify("hold", ("die", die), ("text", $"SPC 경고: {detail}"));
            return;
        }
        string? cmdId = NextCmdId();
        LaterCmd(new { id = cmdId, cmd = "HOLD_FEED", reason = detail, ts = Fmt.IsoMs(now) });
        t.Exec("UPDATE discs SET on_hold=1 WHERE id IN @ids", new { ids });
        t.Exec("""
            INSERT INTO holds(rule_name,die,lot_id,disc_ids,detail,cmd_id,triggered_at)
            VALUES(@rule,@die,@lot,@ids,@detail,@cmdId,@now)
            """, new { rule = $"SAME_DIE_NG_{n}", die, lot = lot?.Id, ids = Json.Ser(ids), detail = Trunc(detail, 200), cmdId, now });
        RaiseAlarm(t, "SPC_HOLD", "ALARM", "MES", "mes", null, detail, now);
        Notify("hold", ("die", die), ("text", $"SPC 자동 보류: {detail}"));
    }

    // ───────────────────────── 실물 재검 (역할 분담 v2 연동 협의안 4절) ─────────────────────────
    /// <summary>보류 기록에 저장된 원판 처리 건.</summary>
    public static long? HoldDiscId(Hold h) =>
        h.RuleName == "DISC" && Json.Node(h.DiscIds) is JsonArray a && a.Count == 1 &&
        a[0] is JsonValue v && v.TryGetValue<long>(out var id) ? id : null;

    private static Disc? HoldDisc(Tx t, Hold h) => HoldDiscId(h) is { } id
        ? t.One<Disc>("SELECT * FROM discs WHERE id=@id", new { id }) : null;

    /// <summary>회수할 최종 위치: 팔레트 칸("P1-3", 반출됐으면 표시) · 수거함. 아직 최종 적재·수거 기록이 없으면 null</summary>
    private static string? FinalLocation(Disc? d) => d is null ? null : d.State switch
    {
        DiscState.InPallet when d.PalletCode != null => $"{d.PalletCode}-{d.SlotNo}",
        DiscState.Shipped when d.PalletCode != null => $"{d.PalletCode}-{d.SlotNo} (반출됨)",
        DiscState.InBin => "수거함",
        _ => null,
    };

    /// <summary>원판 기록이 바뀔 때 실물 재검 상태를 지킴 (R7 PR #24 검토 2026-11-19).
    ///  · 회수 완료·분리 완료된 원판에 늦게 온 기록은 상태를 덮어쓰지 않음 (기록은 남김)
    ///  · 분리 불가였던 원판이 최종 적재·수거 위치에 닿으면 → 회수 대상으로 올림</summary>
    private void GuardSeparation(Tx t, Disc d, ref string label)
    {
        if (d.DiscNo == null) return;
        var h = FindDiscHold(t, d, withSeparation: true);
        if (h == null) return;
        switch (h.Separation)
        {
            case "RECOVERED" when d.State != DiscState.Removed:
                d.State = DiscState.Removed;
                label += " (회수 완료 뒤 늦게 온 기록 — 회수 완료 유지)";
                break;
            case "SEPARATED" when d.State != DiscState.Separated:
                d.State = DiscState.Separated;
                label += " (분리 완료 뒤 늦게 온 기록 — 분리 완료 유지)";
                break;
            case "FAILED" when h.ReleasedAt == null && FinalLocation(d) is { } loc:
                t.Exec("UPDATE holds SET separation='RECOVER', location=@loc WHERE id=@Id", new { loc, h.Id });
                label += $" → 재검 회수 대상 ({loc})";
                Dirty("alarms");
                Notify("hold", ("disc", d.DiscNo), ("text", $"{d.DiscNo}번 원판 최종 위치 확인 → 회수 대상 ({loc})"));
                break;
        }
    }

    /// <summary>R1 → DISC_SEPARATED(분리 완료) / SEPARATE_FAILED(분리 불가). 보류 건은 holdId 또는 일치하는 처리 건으로 연결.
    /// 분리 불가면 원판은 원래 경로로 끝나고, 끝난 뒤 R1의 ALREADY_FINISHED로 회수 대상이 됨.</summary>
    private string OnSeparation(Tx t, string name, JsonObject p, DateTime now)
    {
        var ok = name == ReqNames.DiscSeparated;
        var hid = p.Str("holdId") ?? p.Str("holdCmdId");
        var cycle = CycleOf(p);
        var reported = cycle == null ? null : t.One<Disc>("SELECT * FROM discs WHERE cycle_id=@cycle AND disc_no=@disc LIMIT 1", new { cycle, disc = p.Int("disc") });
        var h = hid != null ? t.One<Hold>("SELECT * FROM holds WHERE rule_name='DISC' AND cmd_id=@hid", new { hid })
            : reported == null ? null : FindDiscHold(t, reported, openOnly: true);
        var d = h == null ? null : HoldDisc(t, h);
        if (h == null || d == null || (cycle != null && reported?.Id != d.Id) ||
            (p.Int("disc") is { } no && d.DiscNo != no))
            return "재검 결과 대상 처리 건 미확인 → 기존 원판 상태 유지";
        var loc = p.Str("location") ?? (ok ? "재검 자리" : null);
        if (h.ReleasedAt != null || h.Separation is not (null or "RESERVED"))
        {   // 이미 분리 완료·회수 대상·회수 완료로 정해진 뒤 늦게 온 결과 → 기록만, 상태는 그대로
            var late = $"늦게 온 재검 {(ok ? "분리 완료" : "분리 불가")} 무시 (이미 {h.Separation ?? "해제"})";
            Notify("hold", ("disc", d.DiscNo), ("id", d.Id), ("text", late));
            return late;
        }
        t.Exec("UPDATE holds SET separation=@sep, location=COALESCE(@loc, location) WHERE id=@Id", new { sep = ok ? "SEPARATED" : "FAILED", loc, h.Id });
        var text = ok ? $"재검 분리 완료 ({loc})" : $"재검 분리 불가: {p.Str("reason") ?? "-"} → 최종 위치 확인되면 회수 대상";
        if (ok)
        {
            d.State = DiscState.Separated;
            d.FinishedAt = now;
            if (d.Result == "OK") d.SlotNo = null;   // 예약했던 칸은 풀림
        }
        Touch(t, d, text);
        Notify("hold", ("disc", d.DiscNo), ("id", d.Id), ("text", text));
        return text;
    }

    /// <summary>웹: 분리됐거나 회수 대상인 원판을 작업자가 가져감 → 회수 기록 + 보류 끝. 원판은 라인 밖이므로 R1에 해제 명령은 보내지 않음</summary>
    public async Task<OpResult> RecoverHoldAsync(long id, string by, string? note)
    {
        var r = await Locked(() =>
        {
            using var t = Db.BeginWrite();
            var h = t.One<Hold>("SELECT * FROM holds WHERE id=@id", new { id });
            if (h == null || h.ReleasedAt != null) return OpResult.Fail("이미 끝났거나 없는 보류");
            if (h.RuleName != "DISC") return OpResult.Fail("원판 보류만 회수 기록을 남길 수 있음");
            // 분리 완료 또는 최종 적재·수거 위치가 확인된 회수 대상일 때만 (R7 PR #24 검토)
            if (!(h.Separation == "SEPARATED" || (h.Separation == "RECOVER" && !string.IsNullOrEmpty(h.Location))))
                return OpResult.Fail(h.Separation switch
                {
                    "RESERVED" => "분리 예약 중 — 분리 완료나 최종 위치가 확인된 뒤 회수할 수 있음",
                    "FAILED" => "분리 불가 — 최종 적재·수거 위치가 확인되면 회수 대상이 됨",
                    _ => "분리 완료나 최종 위치가 확인된 원판만 회수 완료를 받을 수 있음",
                });
            if (HoldDisc(t, h) is not { } d) return OpResult.Fail("회수할 원판 처리 건을 확인할 수 없습니다.");
            var now = Now;
            var why = string.IsNullOrWhiteSpace(note) ? "회수 완료" : Trunc(note.Trim(), 200);
            t.Exec("""
                UPDATE holds SET separation='RECOVERED', recovered_at=@now, recovered_by=@by, released_at=@now, released_by=@by, release_note=@why
                WHERE id=@id
                """, new { now, by, why, id });
            if (t.Exec("UPDATE pallet_slots SET emptied_at=@now WHERE disc_id=@Id AND emptied_at IS NULL", new { now, d.Id }) > 0) Dirty("pallets");
            d.State = DiscState.Removed;
            d.FinishedAt ??= now;
            ClearDiscHoldIfClosed(t, d);
            Touch(t, d, $"작업자 회수 ({by}) {why}");
            t.Commit();
            Dirty("alarms", "kpi");
            Notify("hold", ("disc", h.DiscNo), ("text", $"{h.DiscNo}번 원판 회수 완료 ({by})"));
            return new OpResult(true, $"{h.DiscNo}번 원판 회수 기록");
        });
        await FlushAsync();
        return r;
    }

    // ───────────────────────── 웹·WPF 명령 ─────────────────────────
    /// <summary>웹: 다음 로트 예약 (적용 대기). 실제 적용은 R1이 착수를 확인하고 LOT_ACTIVATE를 보낼 때 (역할 분담 v2 1절).
    /// 같은 요청 ID(reqId)로 다시 오면 같은 예약을 돌려줌.</summary>
    public async Task<object> StartLotAsync(long? recipeId, int? qty, string? op, string? reqId = null)
    {
        var r = await Locked<object>(() =>
        {
            using var t = Db.BeginWrite();
            if (reqId != null && t.One<Lot>("SELECT * FROM lots WHERE req_id=@reqId", new { reqId }) is { } same)
                return new { ok = true, lot_no = same.LotNo, id = same.Id, status = same.Status, again = true };
            if (PendingLot(t) is { } pend)
                return OpResult.Fail($"이미 예약된 로트 {pend.LotNo}가 있음 — 예약을 취소한 뒤 다시 예약하세요");
            var lot = NewLot(t, recipeId, qty, op, pending: true, reqId: reqId);
            t.Commit();
            Notify("lot", ("lot_no", lot.LotNo), ("text", $"다음 로트 {lot.LotNo} 예약 — WPF에서 비우기·착수 후 라인 확인 때 적용"));
            return new { ok = true, lot_no = lot.LotNo, id = lot.Id, status = lot.Status, again = false };
        });
        await FlushAsync();
        return r;
    }

    /// <summary>웹: 예약 취소 (활성화 전이면 언제든)</summary>
    public async Task<object> CancelPendingLotAsync()
    {
        var r = await Locked<object>(() =>
        {
            using var t = Db.BeginWrite();
            var pend = PendingLot(t);
            if (pend == null) return OpResult.Fail("예약된 로트 없음");
            t.Exec("UPDATE lots SET status='CANCELED', ended_at=@now WHERE id=@Id", new { now = Now, pend.Id });
            t.Commit();
            Dirty("lot");
            Notify("lot", ("lot_no", pend.LotNo), ("text", $"로트 {pend.LotNo} 예약 취소"));
            return new { ok = true, lot_no = pend.LotNo };
        });
        await FlushAsync();
        return r;
    }

    /// <summary>웹: R1 없이 시험할 때만 — 라인 확인 없이 예약 로트를 바로 적용. 시험 설정(TestMode)이 켜져 있을 때만 (R7 PR #24 검토)</summary>
    public async Task<object> ActivatePendingLotAsync(string by)
    {
        if (!O.TestMode) return OpResult.Fail("시험 설정(TestMode)에서만 쓸 수 있음 — 실제 라인은 R1 활성화 요청으로 적용");
        var r = await Locked<object>(() =>
        {
            using var t = Db.BeginWrite();
            var pend = PendingLot(t);
            if (pend == null) return OpResult.Fail("예약된 로트 없음");
            var prev = DoActivate(t, pend, $"web:{by}", Now);
            t.Commit();
            return new { ok = true, lot_no = pend.LotNo, prev_lot_no = prev?.LotNo };
        });
        await FlushAsync();
        return r;
    }

    public async Task<object> EndLotAsync()
    {
        var r = await Locked<object>(() =>
        {
            using var t = Db.BeginWrite();
            var lot = CurrentLot(t, false);
            if (lot == null) return OpResult.Fail("진행 중 로트 없음");
            t.Exec("UPDATE lots SET status='DONE', ended_at=@now WHERE id=@Id", new { now = Now, lot.Id });
            t.Commit();
            Dirty("lot", "kpi");
            return new { ok = true, lot_no = lot.LotNo };
        });
        await FlushAsync();
        return r;
    }

    /// <summary>웹: '귀속 확인 필요' 원판을 확인한 로트에 붙임 (그 전까지 로트 집계에서 빠짐)</summary>
    public async Task<OpResult> AssignLotAsync(long discId, string lotNo, string by)
    {
        var r = await Locked(() =>
        {
            using var t = Db.BeginWrite();
            var d = t.One<Disc>("SELECT * FROM discs WHERE id=@discId", new { discId });
            var lot = t.One<Lot>("SELECT * FROM lots WHERE lot_no=@lotNo", new { lotNo });
            if (d == null) return OpResult.Fail("없는 원판 기록");
            if (lot is not { Status: "RUN" or "DONE" }) return OpResult.Fail($"로트 {lotNo} 없음 (또는 아직 활성화 전)");
            d.LotId = lot.Id;
            d.LotCheck = null;
            SaveDisc(t, d);
            t.Exec("UPDATE events SET lot_id=@l WHERE disc_id=@d", new { l = lot.Id, d = d.Id });
            t.Commit();
            Dirty("kpi");
            Notify("disc", ("disc", d.DiscNo), ("id", d.Id), ("text", $"{d.DiscNo}번 원판 로트 확인 → {lotNo} ({by})"));
            return new OpResult(true, $"{d.DiscNo}번 원판을 {lotNo}에 붙임");
        });
        await FlushAsync();
        return r;
    }

    /// <summary>웹 [교환] → 배차 프로그램에 요청 (실제 배차·응답은 배차 프로그램).
    /// MES가 A/B 도크로 직접 보내는 교환은 R1 도크 허가가 연결될 때까지 시험 설정(TestMode)에서만 (R7 PR #24 검토)</summary>
    public async Task<object> ManualDispatchAsync(string dock)
    {
        if (!O.TestMode) return OpResult.Fail("MES 직접 교환은 시험 설정(TestMode)에서만 — 실제 교체는 R1 교체 요청으로");
        var r = await Locked<object>(() =>
        {
            var cid = RequestDispatch(new JsonObject { ["cmd"] = "DISPATCH", ["dock"] = dock, ["trigger"] = "MANUAL", ["by"] = "web" });
            return new
            {
                ok = true, cmd_id = cid,
                msg = DispatcherOnline() ? $"배차 프로그램에 도크 {dock} 교환 요청 ({cid})" : $"도크 {dock} 교환 요청 ({cid}) — 배차 프로그램 응답 없음, 켜져 있는지 확인",
            };
        });
        await FlushAsync();
        return r;
    }

    /// <summary>웹 [비우고 예비로 반납] → 배차 프로그램에 요청</summary>
    public async Task<object> ManualReturnAsync(string? code)
    {
        var r = await Locked<object>(() =>
        {
            var cid = RequestDispatch(new JsonObject { ["cmd"] = "RETURN_PALLET", ["pallet"] = code, ["by"] = "web" });
            return new
            {
                ok = true, cmd_id = cid, pallet = code,
                msg = DispatcherOnline() ? $"{code ?? "반출 팔레트"} 반납 요청 ({cid})" : $"{code ?? "반출 팔레트"} 반납 요청 ({cid}) — 배차 프로그램 응답 없음, 켜져 있는지 확인",
            };
        });
        await FlushAsync();
        return r;
    }

    public async Task<OpResult> ConfirmAgvCompleteAsync(string? vehicleCmdId, string? pos, string? full, string? spare, bool confirmed)
    {
        if (!O.Agv.UseV4Docks || !confirmed || string.IsNullOrWhiteSpace(vehicleCmdId) ||
            string.IsNullOrWhiteSpace(full) || string.IsNullOrWhiteSpace(spare) || pos is not ("XA" or "XB"))
            return OpResult.Fail("차량 대기 위치와 두 팔레트의 실제 배치를 확인하세요.");
        var result = await Locked(() =>
        {
            if (!MqttConnected || !DispatcherOnline()) return OpResult.Fail("AGV 배차와 브로커 연결을 확인하세요.");
            RequestDispatch(new JsonObject
            {
                ["cmd"] = "SWAP_CONFIRM_COMPLETE", ["vehicleCmdId"] = vehicleCmdId, ["pos"] = pos, ["by"] = "web",
                ["fullPallet"] = full, ["sparePallet"] = spare, ["confirmed"] = confirmed,
            });
            return new OpResult(true, "차량 확인 요청을 보냈습니다. 배차 기록에서 완료를 확인하세요.");
        });
        await FlushAsync();
        return result;
    }

    // ───────────────────────── 주기 작업 ─────────────────────────
    /// <summary>0.5 s마다: (시작·재연결 뒤 한 번) 반출된 팔레트의 원판 상태 맞춤, KPI 발행. AGV 재전송·시간 초과는 배차 프로그램</summary>
    public async Task TickAsync()
    {
        var connected = MqttConnected;
        if (_mqttWasConnected && !connected)
        {   // MES가 브로커에서 끊김 → 가동 구간을 닫고, 복귀 뒤 새 line/state를 기다림
            await Locked(() =>
            {
                using var t = Db.BeginWrite();
                LineCommLost(t, Now);
                t.Commit();
                return 0;
            });
        }
        _mqttWasConnected = connected;
        if (_reconcile)
        {
            await Locked(() =>
            {
                using var t = Db.BeginWrite();
                ShipDiscs(t, null);
                t.Commit();
                _reconcile = false;
                return 0;
            });
        }
        await FlushAsync();
    }

    /// <summary>바뀐 것만 MQTT(유지 메시지)로 발행 → WPF·웹이 즉시 갱신</summary>
    public async Task FlushAsync()
    {
        await Locked(() =>
        {
            foreach (var (topic, body) in _after) Publish(topic, body);   // 커밋 끝난 처리의 응답·명령
            _after.Clear();
            if (_dirty["alarms"]) { _dirty["alarms"] = false; Publish(Topics.MesAlarms, ActiveAlarms(), retain: true); }
            if (_dirty["pallets"]) { _dirty["pallets"] = false; Publish(Topics.MesPallets, PalletMap(), retain: true); }
            if (_dirty["lot"]) { _dirty["lot"] = false; Publish(Topics.MesLot, LotInfo(), retain: true); }
            if (_dirty["kpi"] && (Now - _lastKpiPub).TotalSeconds >= O.KpiPublishIntervalS)
            {
                _dirty["kpi"] = false;
                _lastKpiPub = Now;
                var k = Kpi();
                Publish(Topics.MesKpi, k, retain: true);
                Notify("kpi", ("kpi", k));
            }
            return 0;
        });
    }

    /// <summary>브로커에 다시 붙었을 때 유지 메시지 전부 다시 발행</summary>
    public void MarkAllDirty() { foreach (var k in _dirty.Keys.ToList()) _dirty[k] = true; _lastKpiPub = DateTime.MinValue; _reconcile = true; }

    // ───────────────────────── 조회 (REST·발행 공용) ─────────────────────────
    public DiscDto DiscSummary(Tx t, Disc d)
    {
        var dies = t.Q<DieResult>("SELECT * FROM die_results WHERE disc_id=@Id ORDER BY die", d)
            .Select(x => new DieDto(x.Die, x.Status, x.DefectType, x.XMm, x.YMm, x.AreaMm2)).ToList();
        var marks = t.Q<Mark>("SELECT * FROM marks WHERE disc_id=@Id ORDER BY id", d)
            .Select(m => new MarkDto(m.Die, m.XMm, m.YMm, m.Inside, m.ErrMm, m.Skipped)).ToList();
        return new DiscDto(d.Id, d.DiscNo, d.PassNo, d.LotId, d.Result, d.UnknownReason, d.State, DiscState.LabelOf(d.State),
            d.AngleDeg, d.PalletCode, d.SlotNo, d.NotchErrDeg, d.OnHold, Fmt.Iso(d.InspectedAt), Fmt.Iso(d.FinishedAt), dies, marks,
            d.RunId, d.SlotAngleOk, d.BinEstimated, d.CycleId, d.RecipeVersion, d.LotCheck);
    }

    // events.ts에는 수신한 완료 시각이 저장된다. 저장 순서는 중복과 같은 시각의 동률을 처리할 때만 쓴다.
    private static int CountMarkOutStreak(Tx t) => t.Scalar<int>("""
        WITH completed AS (
            SELECT id, ts, CASE
                       WHEN json_type(payload,'$.cycleId')='text' THEN TRIM(json_extract(payload,'$.cycleId'))
                       WHEN json_type(payload,'$.cycle_id')='text' THEN TRIM(json_extract(payload,'$.cycle_id'))
                   END AS cycle,
                   UPPER(json_extract(payload,'$.outcome')) AS outcome
            FROM events
            WHERE name='DISC_COMPLETED' AND topic='line/mes/event' AND json_valid(payload)
        ), effective AS (
            SELECT MIN(id) AS id
            FROM completed WHERE cycle<>'' AND outcome IN ('FAILED','OK')
            GROUP BY cycle
        ), last_success AS (
            SELECT ts, id FROM effective JOIN completed USING (id)
            WHERE outcome='OK' ORDER BY ts DESC, id DESC LIMIT 1
        )
        SELECT COUNT(*)
        FROM effective JOIN completed USING (id)
        LEFT JOIN last_success AS ok ON 1
        WHERE outcome='FAILED' AND (ok.id IS NULL OR (completed.ts, completed.id) > (ok.ts, ok.id))
        """);

    public Dictionary<string, object?> Kpi(long? lotId = null)
    {
        using var t = Db.Begin();
        var k = KpiCalc.Compute(t, O, lotId, Now);
        k["bin_count"] = BinCount;
        k["bin_max"] = O.Line.BinMax;
        k["mark_out_streak"] = CountMarkOutStreak(t);
        k["spc_streak"] = _spc.ToDictionary(kv => kv.Key, kv => kv.Value.Count);
        return k;
    }

    public List<AlarmDto> ActiveAlarms()
    {
        using var t = Db.Begin();
        return t.Q<Alarm>("SELECT * FROM alarms WHERE cleared_at IS NULL ORDER BY raised_at DESC").Select(a => Fmt.Alarm(a, Now)).ToList();
    }

    public PalletMapDto PalletMap()
    {
        using var t = Db.Begin();
        return PalletMap(t);
    }

    public PalletMapDto PalletMap(Tx t)
    {
        var pallets = t.Q<Pallet>("SELECT * FROM pallets ORDER BY code");
        var slots = t.Q<(long PalletId, int SlotNo, long DiscId, DateTime PlacedAt, int? DiscNo, double? NotchErrDeg)>("""
            SELECT s.pallet_id, s.slot_no, s.disc_id, s.placed_at, d.disc_no, d.notch_err_deg
            FROM pallet_slots s JOIN discs d ON d.id = s.disc_id WHERE s.emptied_at IS NULL
            """);
        var n = O.Line.PalletSlots;
        PalletDto Dto(Pallet p)
        {
            var mine = slots.Where(s => s.PalletId == p.Id).ToList();
            var list = Enumerable.Range(1, n).Select(i => mine.FirstOrDefault(s => s.SlotNo == i) is var s && s.DiscId != 0
                ? new SlotDto(s.DiscNo, s.DiscId, s.NotchErrDeg, Fmt.Iso(s.PlacedAt)) : null).ToList();
            return new PalletDto(p.Code, p.Dock, p.Status, p.Trips, list, mine.Count);
        }
        var docks = O.Line.Docks.Select(kv => new DockDto(kv.Key, kv.Value,
            pallets.FirstOrDefault(p => p.Dock == kv.Key) is { } p ? Dto(p) : null)).ToList();
        var moving = pallets.Where(p => p.Dock == null).Select(Dto).ToList();
        var tasks = t.Q<AgvTask>("SELECT * FROM agv_tasks ORDER BY id DESC LIMIT 15").Select(x => new AgvTaskDto(
            x.CmdId, x.Dock, x.FullPallet, x.SparePallet, x.Status, x.Step, x.TriggerSrc, x.Retries, x.Error,
            Fmt.Iso(x.CreatedAt), Fmt.Iso(x.DoneAt), x.RecoveryReq != null && x.Status != "DONE")).ToList();
        return new PalletMapDto(docks, moving, tasks, n);
    }

    public object LotInfo()
    {
        using var t = Db.Begin();
        var lot = CurrentLot(t, false);
        var pend = PendingLot(t);
        // 진행 중 로트(없으면 lot_no:null = "로트 없음") + 대기 로트 next_lot (없으면 null) — R1 로트 활성화 회신안 (2026-11-18)
        var o = lot != null ? System.Text.Json.JsonSerializer.SerializeToNode(Fmt.Lot(lot), Json.Opts) as JsonObject ?? [] : new JsonObject { ["lot_no"] = null };
        o["next_lot"] = pend == null ? null : System.Text.Json.JsonSerializer.SerializeToNode(Fmt.Lot(pend), Json.Opts);
        o["next"] = o["next_lot"]?.DeepClone();   // 예전 이름 (R7 WPF가 next_lot 으로 옮기면 지움)
        return o;
    }

    private static string Trunc(string s, int n) => s.Length > n ? s[..n] : s;
}
