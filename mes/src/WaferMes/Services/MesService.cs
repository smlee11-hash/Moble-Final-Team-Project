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
///  · 팔레트·도크 맵, AGV 배차 (만재 → SWAP, ACK 재전송·시간 초과, AGV 1대 → 대기열)
///  · 설비 상태 구간 (SEMI E10 → OEE)
///  · R1(라인 컨트롤러)과의 약속 (R1↔R6 운전 설계): STATE? 응답, 이벤트 저장 확인(EVENT_SAVED), 교체 요청(SWAP_REQUEST) 진행 보고, 원판 보류(HOLD_DISC)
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
    private readonly List<(string Topic, object Body)> _after = [];   // 커밋이 끝난 뒤 보낼 응답·명령

    public bool MqttConnected { get; set; }
    public long Received { get; set; }
    public Dictionary<string, DateTime> LastSeen { get; } = [];
    public JsonObject AgvState { get; private set; } = [];
    public int BinCount { get; private set; }
    public int MarkOutStreak { get; private set; }

    private static readonly string[] Active = ["SENT", "ACKED", "RUNNING"];

    public MesService(MesOptions o, Db db, IMqttOut mqttOut, LiveHub live, Func<DateTime>? now = null)
    {
        O = o; Db = db; _out = mqttOut; _live = live; _now = now ?? (() => DateTime.Now);
        _spc = NewSpc();
        using var t = db.Begin();
        var ids = t.Q<string>("SELECT cmd_id FROM agv_tasks").Concat(t.Q<string>("SELECT cmd_id FROM holds WHERE cmd_id IS NOT NULL"));
        _cmdSeq = ids.Select(i => CmdNo().Match(i ?? "")).Where(m => m.Success).Select(m => int.Parse(m.Groups[1].Value)).DefaultIfEmpty(0).Max();
        var lastEmpty = t.Scalar<DateTime?>("SELECT MAX(ts) FROM events WHERE name='BIN_EMPTIED'");
        BinCount = (int)(t.Scalar<long?>("SELECT COUNT(*) FROM discs WHERE state='IN_BIN'" + (lastEmpty.HasValue ? " AND finished_at > @t" : ""),
            new { t = lastEmpty }) ?? 0);
    }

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
    public async Task HandleAsync(string topic, string raw)
    {
        JsonObject p;
        try
        {
            var trimmed = raw.Trim();
            p = trimmed.StartsWith('{') ? (JsonNode.Parse(trimmed) as JsonObject ?? []) : new JsonObject { ["name"] = trimmed };
        }
        catch (System.Text.Json.JsonException) { return; }

        await Locked(() =>
        {
            var parts = topic.Split('/');
            var now = TsOf(p);
            _curEventId = null;
            _rec = Rec.New;
            Normalize(p);
            if (topic is Topics.LineReq or Topics.LineMesCmd) { LastSeen["line"] = Now; OnRequest(ReqOf(p), now); return 0; }
            var eventId = EventIdOf(p);
            var mark = _after.Count;
            try
            {
                Process(topic, parts, p, now);
            }
            catch (Exception ex) when (eventId != null)
            {
                _after.RemoveRange(mark, _after.Count - mark);   // 저장 실패 → 같은 ID로 실패와 사유를 알림 (R1은 보관했다가 다시 보냄)
                Reply("EVENT_FAILED", ("eventId", eventId), ("reason", Trunc(ex.GetBaseException().Message, 150)));
                Console.Error.WriteLine($"[MES] 이벤트 {eventId} 저장 실패: {ex.GetBaseException().Message}");
                return 0;
            }
            if (eventId != null)
            {
                if (_rec == Rec.Conflict) Reply("EVENT_CONFLICT", ("eventId", eventId), ("reason", "같은 이벤트 ID에 다른 내용 — 처음 저장한 내용을 유지"));
                else Reply("EVENT_SAVED", ("eventId", eventId), ("runId", RunOf(p)), ("duplicate", _rec == Rec.Duplicate));
            }
            return 0;
        });
        await FlushAsync();
    }

    private void Process(string topic, string[] parts, JsonObject p, DateTime now)
    {
        {
            using var t = Db.BeginWrite();
            var evEquip = parts is ["line", var eq0, "event"] ? eq0 : topic is Topics.LineEventAny or Topics.LineMesEvent ? EquipOf(p) : null;
            if (evEquip is { } equip)
            {
                LastSeen[equip] = Now;
                var name = (p.Str("name") ?? "").ToUpperInvariant().Replace("E,", "");
                if (Record(t, topic, equip, name, p, now)) OnLineEvent(t, equip, name, p, now);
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
            else if (topic == Topics.AgvEvent)
            {
                LastSeen["agv"] = Now;
                var name = (p.Str("name") ?? "").ToUpperInvariant();
                if (Record(t, topic, "agv", "AGV_" + name, p, now)) OnAgvEvent(t, name, p, now);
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

    private static string EquipOf(JsonObject p) => (p.Str("equip") ?? p.Str("source") ?? "line").ToLowerInvariant();
    private static string? EventIdOf(JsonObject p) => p.Str("eventId") ?? p.Str("event_id");
    private static string? RunOf(JsonObject p) => p.Str("runId") ?? p.Str("run_id");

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
        var lot = CurrentLot(t, false);
        _curEventId = t.Insert("""
            INSERT INTO events(ts,topic,equip,name,disc_no,lot_id,payload,msg_key)
            VALUES(@now,@topic,@equip,@name,@disc,@lot,@body,@key)
            """, new { now, topic, equip, name = name.Length > 40 ? name[..40] : name, disc = p.Int("disc"), lot = lot?.Id, body, key });
        return true;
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

    private Lot NewLot(Tx t, long? recipeId, int? qty, string? op, bool auto = false)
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
        var id = t.Insert("""
            INSERT INTO lots(lot_no,recipe_id,recipe_snapshot,planned_qty,status,started_at,fed_count,operator)
            VALUES(@lotNo,@rid,@snap,@qty,'RUN',@now,0,@op)
            """, new { lotNo, rid = r?.Id, snap, qty, now, op });
        _spc = NewSpc();
        _spcLot = id;
        Dirty("lot", "kpi");
        return t.One<Lot>("SELECT * FROM lots WHERE id=@id", new { id })!;
    }

    // ───────────────────────── 원판 추적 ─────────────────────────
    private Disc? ActiveDisc(Tx t, int? no) => no == null ? null : t.One<Disc>(
        "SELECT * FROM discs WHERE disc_no=@no AND state NOT IN @fin ORDER BY id DESC LIMIT 1", new { no, fin = DiscState.Final });

    /// <summary>runId(공정 건 ID)가 오면 그것으로, 없으면 번호로 라인 안의 원판을 찾음</summary>
    private Disc? DiscOf(Tx t, JsonObject p)
    {
        if (RunOf(p) is { } run && t.One<Disc>("SELECT * FROM discs WHERE run_id=@run ORDER BY id DESC LIMIT 1", new { run }) is { } d) return d;
        return ActiveDisc(t, p.Int("disc"));
    }

    private void SaveDisc(Tx t, Disc d) => t.Exec("""
        UPDATE discs SET result=@Result, unknown_reason=@UnknownReason, state=@State, station_angle_deg=@StationAngleDeg,
          pallet_code=@PalletCode, slot_no=@SlotNo, notch_err_deg=@NotchErrDeg, finished_at=@FinishedAt, on_hold=@OnHold,
          slot_angle_ok=@SlotAngleOk, bin_estimated=@BinEstimated
        WHERE id=@Id
        """, d);

    /// <summary>원판이 바뀌면: 이벤트에 원판 연결 + WPF용 유지 메시지 + 화면 알림</summary>
    private void Touch(Tx t, Disc d, string label)
    {
        SaveDisc(t, d);
        if (_curEventId.HasValue)
            t.Exec("UPDATE events SET disc_id=@d, lot_id=COALESCE(lot_id,@l) WHERE id=@e AND disc_id IS NULL",
                new { d = d.Id, l = d.LotId, e = _curEventId });
        Dirty("kpi");
        Publish(Topics.MesDisc(d.DiscNo), DiscSummary(t, d), retain: true);
        Notify("disc", ("disc", d.DiscNo), ("id", d.Id), ("state", d.State), ("result", d.Result), ("text", label));
    }

    private void OnLineEvent(Tx t, string equip, string name, JsonObject p, DateTime now)
    {
        var no = p.Int("disc");
        // 로트는 생산 이벤트(투입·검사)가 올 때만 자동으로 만든다 (로트 끝난 뒤 팔레트 반납 등으로 빈 로트가 생기지 않게)
        var lot = CurrentLot(t, create: name is "EXIT_IR" or "INSPECTED" or "INSPECT_FAIL");
        var text = Names.EventKo.GetValueOrDefault(name, name);

        switch (name)
        {
            case "EXIT_IR":
                if ((p.Int("value") ?? 1) == 1 && lot != null)
                {
                    t.Exec("UPDATE lots SET fed_count=fed_count+1 WHERE id=@Id", lot);
                    text = "투입 (출구 IR)";
                    Dirty("kpi");
                }
                break;

            case "INSPECTED" or "INSPECT_FAIL":
            {
                var d = CreateDisc(t, lot, name, p, now);
                text = $"검사 {d.Result}";
                Touch(t, d, text);
                if (d.Result is "OK" or "NG") SpcCheck(t, lot, d, now);
                break;
            }

            case "ID_MISMATCH":
            {
                var d = ActiveDisc(t, p.Int("assigned") ?? no);
                if (d != null) { d.Result = "UNKNOWN"; d.UnknownReason = "ID_MISMATCH"; Touch(t, d, "번호 불일치 → UNKNOWN"); }
                break;
            }

            case "DISC_LOST" or "DISC_REMOVED":
            {
                var d = DiscOf(t, p);
                if (d != null)
                {
                    d.State = name == "DISC_LOST" ? DiscState.Lost : DiscState.Removed;
                    d.FinishedAt = now;
                    if (d.Result == "OK") d.SlotNo = null;   // 예약했던 칸은 풀림
                    Touch(t, d, d.State == DiscState.Lost ? "유실" : "작업자 제거");
                }
                break;
            }

            case "SLOT_VERIFIED":
            {
                var d = DiscOf(t, p);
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

            case "MARK_RESULT":   // R1: CAM2가 다이 하나의 마킹 점을 확인한 결과
            {
                var d = DiscOf(t, p);
                if (d != null)
                {
                    var die = p.Str("die") ?? "?";
                    var inside = (p.Str("result") ?? "OK").ToUpperInvariant() == "OK";
                    var err = p.Dbl("err_mm");
                    var id = t.Scalar<long?>("SELECT id FROM marks WHERE disc_id=@d AND die=@die AND skipped=0 ORDER BY id DESC LIMIT 1", new { d = d.Id, die });
                    if (id == null)
                        t.Exec("INSERT INTO marks(disc_id,die,x_mm,y_mm,inside,err_mm,skipped,marked_at,verified_at) VALUES(@d,@die,@x,@y,@inside,@err,0,@now,@now)",
                            new { d = d.Id, die, x = p.Dbl("x_mm"), y = p.Dbl("y_mm"), inside, err, now });
                    else
                        t.Exec("UPDATE marks SET inside=@inside, err_mm=COALESCE(@err,err_mm), verified_at=@now WHERE id=@id", new { inside, err, now, id });
                    MarkOutStreak = inside ? 0 : MarkOutStreak + 1;
                    text = $"마킹 확인 {die} {(inside ? "OK" : "다이 밖")}";
                    Touch(t, d, text);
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

            case "AUX_EMPTY":
            {
                // 번호 없이 오면 보조 벨트의 가장 오래된 원판
                var d = DiscOf(t, p) ?? t.One<Disc>("SELECT * FROM discs WHERE state IN ('AUX','MARKING') ORDER BY id LIMIT 1");
                if (d != null)
                {
                    d.State = DiscState.InBin; d.FinishedAt = now;
                    d.BinEstimated = p.Bool("estimated") ?? false;   // 수거함이 카메라 시야 밖이면 R1이 추정으로 보냄
                    BinCount++;
                    text = $"수거함 ({BinCount}/{O.Line.BinMax})" + (d.BinEstimated ? " · 추정" : "");
                    Touch(t, d, text);
                }
                break;
            }

            case "BIN_EMPTIED":
                BinCount = 0;
                break;

            case "PALLET_FULL":
            {
                var pal = PalletBy(t, p);
                if (pal != null)
                {
                    t.Exec("UPDATE pallets SET status='FULL', updated_at=@now WHERE id=@id", new { now, id = pal.Id });
                    Dirty("pallets");
                    text = $"팔레트 만재 {pal.Code}@{pal.Dock}";
                    if (O.Agv.AutoDispatch && pal.Dock != null) DispatchSwap(t, pal.Dock, "AUTO");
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

            case "PALLET_RETURNED":
                ReturnPallet(t, p.Str("pallet"), p.Str("dock"), now);
                break;

            case "DRAIN_DONE" or "LOT_END":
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

    private Disc CreateDisc(Tx t, Lot? lot, string name, JsonObject p, DateTime now)
    {
        var no = p.Int("disc");
        var passNo = no == null ? 1 : 1 + (int)(t.Scalar<long?>("SELECT COUNT(*) FROM discs WHERE disc_no=@no", new { no }) ?? 0);
        // 같은 번호가 아직 라인 안에 있다고 기록돼 있으면 → 앞의 것은 유실로 정리
        var old = ActiveDisc(t, no);
        if (old != null) { old.State = DiscState.Lost; old.FinishedAt = now; SaveDisc(t, old); }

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
        var disc = new Disc
        {
            LotId = lot?.Id, DiscNo = no, PassNo = passNo, Result = result, UnknownReason = reason,
            State = DiscState.Inspected, AngleDeg = p.Dbl("angle_deg"), InspectedAt = now, RunId = RunOf(p),
        };
        disc.Id = t.Insert("""
            INSERT INTO discs(lot_id,disc_no,pass_no,result,unknown_reason,state,angle_deg,inspected_at,on_hold,run_id,bin_estimated)
            VALUES(@LotId,@DiscNo,@PassNo,@Result,@UnknownReason,@State,@AngleDeg,@InspectedAt,0,@RunId,0)
            """, disc);
        foreach (var d in dies)
        {
            d.DiscId = disc.Id;
            t.Exec("INSERT INTO die_results(disc_id,die,status,defect_type,x_mm,y_mm,area_mm2) VALUES(@DiscId,@Die,@Status,@DefectType,@XMm,@YMm,@AreaMm2)", d);
        }
        return disc;
    }

    private List<string> NgDies(Tx t, long discId) =>
        t.Q<string>("SELECT die FROM die_results WHERE disc_id=@discId AND status='NG' ORDER BY die", new { discId });

    private void MarkVerified(Tx t, Disc d, JsonObject p, DateTime now)
    {
        var anyOut = false;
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
            anyOut |= !inside;
        }
        MarkOutStreak = anyOut ? MarkOutStreak + 1 : 0;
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

    /// <summary>작업자가 반출된 팔레트를 비워 예비 도크에 둠 (PALLET_RETURNED)</summary>
    private Pallet? ReturnPallet(Tx t, string? code, string? dock, DateTime now)
    {
        var pal = code != null ? t.One<Pallet>("SELECT * FROM pallets WHERE code=@code", new { code })
                               : t.One<Pallet>("SELECT * FROM pallets WHERE status='SHIPPED' ORDER BY updated_at LIMIT 1");
        if (pal == null) return null;
        if (dock == null)
        {
            var used = t.Q<string>("SELECT dock FROM pallets WHERE dock IS NOT NULL").ToHashSet();
            dock = O.Line.SpareDocks.FirstOrDefault(d => !used.Contains(d));
        }
        t.Exec("UPDATE pallet_slots SET emptied_at=@now WHERE pallet_id=@id AND emptied_at IS NULL", new { now, id = pal.Id });
        t.Exec("UPDATE pallets SET dock=@dock, status='SPARE', updated_at=@now WHERE id=@id", new { dock, now, id = pal.Id });
        if (t.Exec("UPDATE alarms SET cleared_at=@now WHERE code='AGV_NO_SPARE' AND cleared_at IS NULL", new { now }) > 0) Dirty("alarms");
        Dirty("pallets");
        PumpAgv(t);   // 예비가 없어 기다리던 배차를 다시 시도
        pal.Dock = dock;
        return pal;
    }

    // ───────────────────────── R1 요청 (line/req) ─────────────────────────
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
                Reply("STATE", ("reqId", ReqIdOf(p)), ("mesOnline", true), ("dbWritable", DbWritable()), ("agvState", AgvStateCode()));
                break;
            case "SWAP_REQUEST":
                SwapRequest(p, now);
                break;
            default:
                Reply("REQ_ERR", ("reqId", ReqIdOf(p)), ("reason", $"UNKNOWN_REQUEST {type}"));
                break;
        }
    }

    private static string? ReqIdOf(JsonObject p) => p.Str("cmdId") ?? p.Str("reqId") ?? p.Str("id");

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

    /// <summary>NOT_CONFIGURED(연동 전) · BUSY(작업 중) · UNKNOWN(상태 소식 끊김) · IDLE …</summary>
    public string AgvStateCode()
    {
        if (!O.Agv.Enabled) return "NOT_CONFIGURED";
        try
        {
            using var t = Db.Begin();
            if (t.Scalar<long?>("SELECT id FROM agv_tasks WHERE status IN @Active LIMIT 1", new { Active }) != null) return "BUSY";
        }
        catch { return "UNKNOWN"; }
        if (!LastSeen.TryGetValue("agv", out var seen) || (Now - seen).TotalSeconds > O.Agv.StateStaleS) return "UNKNOWN";
        var st = (AgvState.Str("state") ?? "").ToUpperInvariant();
        return st switch { "IDLE" or "READY" => "IDLE", "BUSY" or "RUN" or "MOVING" => "BUSY", _ => "UNKNOWN" };   // 규격: IDLE/BUSY/NOT_CONFIGURED/UNKNOWN 만
    }

    /// <summary>R1: "A 네 칸 다 참 + 로봇이 A 구역 벗어남" → SWAP_REQUEST swap-9 A. 같은 ID가 다시 오면 지금 상태를 다시 답함.</summary>
    private void SwapRequest(JsonObject p, DateTime now)
    {
        var swapId = p.Str("jobId") ?? p.Str("swapId") ?? p.Str("reqId") ?? p.Str("id");
        var dock = p.Str("dock")?.ToUpperInvariant();
        if (swapId == null) { Reply("SWAP_ERR", ("swapId", null), ("dock", dock), ("reason", "MISSING_JOB_ID")); return; }
        using var t = Db.BeginWrite();
        Record(t, Topics.LineReq, "line", "SWAP_REQUEST", p, now);
        var old = t.One<AgvTask>("SELECT * FROM agv_tasks WHERE req_id=@swapId ORDER BY id DESC LIMIT 1", new { swapId });
        if (old != null) { SwapStatus(old, again: true); t.Commit(); return; }
        if (O.Line.Kind(dock) != "LINE") { Reply("SWAP_ERR", ("swapId", swapId), ("dock", dock), ("reason", "INVALID_DOCK")); t.Commit(); return; }
        if (!O.Agv.Enabled) { Reply("SWAP_ERR", ("swapId", swapId), ("dock", dock), ("reason", "AGV_NOT_CONFIGURED")); t.Commit(); return; }
        t.Exec("UPDATE pallets SET status='FULL', updated_at=@now WHERE dock=@dock AND status='FILLING'", new { now, dock });
        DispatchSwap(t, dock!, "R1", swapId);
        t.Commit();
        Notify("event", ("equip", "line"), ("name", "SWAP_REQUEST"), ("disc", null), ("text", $"R1 교체 요청 {swapId} 도크 {dock}"));
    }

    private static string SwapIdOf(AgvTask task) => task.ReqId ?? task.CmdId;

    /// <summary>교체 작업의 지금 상태를 R1에 다시 알림 (같은 ID 재요청·조회 때)</summary>
    private void SwapStatus(AgvTask task, bool again)
    {
        var id = SwapIdOf(task);
        switch (task.Status)
        {
            case "DONE": Reply("SWAP_DONE", ("swapId", id), ("dock", task.Dock), ("fullRemoved", true), ("emptyPlaced", true)); break;
            case "ERR": Reply("SWAP_ERR", ("swapId", id), ("dock", task.Dock), ("reason", SwapErrReason(task)), ("detail", task.Error), ("lastStage", LastStage(task)), ("agvStep", task.Step)); break;
            default:
                Reply("SWAP_ACK", ("swapId", id), ("dock", task.Dock), ("again", again));
                Reply("SWAP_PROGRESS", ("swapId", id), ("dock", task.Dock), ("step", ProgressStep(task)), ("agvStep", task.Step));
                break;
        }
    }

    private static string ProgressStep(AgvTask task) => task.Status switch
    {
        "QUEUED" => "WAITING_AGV",
        "WAIT_SPARE" => "WAITING_EMPTY_PALLET",
        _ when task.FullRemovedAt != null => "FULL_REMOVED",
        _ => "DISPATCHED",
    };

    /// <summary>SWAP_ERR의 마지막으로 확인된 단계 (만재 반출까지 확인됐으면 FULL_REMOVED)</summary>
    private static string LastStage(AgvTask task) => task.FullRemovedAt != null ? "FULL_REMOVED" : task.Status == "QUEUED" ? "WAITING_AGV" : "DISPATCHED";

    private static string SwapErrReason(AgvTask task) =>
        task.Error?.StartsWith("ACK") == true ? "AGV_NO_RESPONSE"
        : task.FullRemovedAt != null ? "EMPTY_PLACEMENT_FAILED" : "FULL_REMOVAL_FAILED";

    // ───────────────────────── AGV 배차 ─────────────────────────
    /// <summary>배차 요청 → 대기열. AGV는 1대 → 한 번에 한 작업만 보내고 나머지는 QUEUED (예비 팔레트 이중 배정 방지).</summary>
    private AgvTask DispatchSwap(Tx t, string dock, string trigger, string? reqId = null)
    {
        var open = t.One<AgvTask>("SELECT * FROM agv_tasks WHERE dock=@dock AND status IN @st",
            new { dock, st = new[] { "QUEUED", "WAIT_SPARE", "SENT", "ACKED", "RUNNING" } });
        if (open != null)
        {   // 이미 이 도크 교환이 진행 중 (예: 웹 버튼으로 먼저 시작) → R1의 ID를 붙이고 지금 상태를 답함
            if (reqId != null && open.ReqId == null) { t.Exec("UPDATE agv_tasks SET req_id=@reqId WHERE id=@Id", new { reqId, open.Id }); open.ReqId = reqId; }
            SwapStatus(open, again: false);
            return open;
        }
        var full = t.One<Pallet>("SELECT * FROM pallets WHERE dock=@dock", new { dock });
        var task = new AgvTask { CmdId = NextCmdId(), Dock = dock, FullPallet = full?.Code, TriggerSrc = trigger, CreatedAt = Now, ReqId = reqId };
        task.Id = t.Insert("""
            INSERT INTO agv_tasks(cmd_id,cmd,dock,full_pallet,trigger_src,status,retries,created_at,req_id)
            VALUES(@CmdId,'SWAP',@Dock,@FullPallet,@TriggerSrc,'QUEUED',0,@CreatedAt,@ReqId)
            """, task);
        var how = trigger switch { "AUTO" => "자동", "R1" => $"R1 {reqId}", _ => "버튼" };
        Notify("agv_task", ("cmd_id", task.CmdId), ("status", task.Status), ("dock", dock),
            ("text", $"AGV 배차 요청 {task.CmdId} ({how}) 도크 {dock} {task.FullPallet}"));
        Reply("SWAP_ACK", ("swapId", SwapIdOf(task)), ("dock", dock), ("cmdId", task.CmdId), ("fullPallet", task.FullPallet));
        PumpAgv(t);
        var cur = t.One<AgvTask>("SELECT * FROM agv_tasks WHERE id=@Id", task)!;
        if (cur.Status == "QUEUED")   // AGV가 다른 도크 교환 중
            Reply("SWAP_PROGRESS", ("swapId", SwapIdOf(cur)), ("dock", dock), ("step", "WAITING_AGV"));
        return cur;
    }

    /// <summary>AGV가 비어 있으면 대기열 맨 앞 작업에 예비 팔레트를 정해 보냄</summary>
    private void PumpAgv(Tx t)
    {
        if (t.Scalar<long?>("SELECT id FROM agv_tasks WHERE status IN @Active LIMIT 1", new { Active }) != null) return;
        var task = t.One<AgvTask>("SELECT * FROM agv_tasks WHERE status IN ('QUEUED','WAIT_SPARE') ORDER BY id LIMIT 1");
        if (task == null) return;
        var spare = t.One<Pallet>("SELECT * FROM pallets WHERE status='SPARE' AND dock IN @docks ORDER BY updated_at LIMIT 1",
            new { docks = O.Line.SpareDocks.ToArray() });
        if (spare == null)
        {
            if (task.Status != "WAIT_SPARE")
            {
                t.Exec("UPDATE agv_tasks SET status='WAIT_SPARE' WHERE id=@Id", task);
                Reply("SWAP_PROGRESS", ("swapId", SwapIdOf(task)), ("dock", task.Dock), ("step", "WAITING_EMPTY_PALLET"));
                RaiseAlarm(t, "AGV_NO_SPARE", "WARN", "MES", "agv", null,
                    $"도크 {task.Dock} 교환 대기: 예비 빈 팔레트 없음 → 반출된 팔레트를 비워 반납하세요");
            }
        }
        else
        {
            task.SparePallet = spare.Code; task.SpareDock = spare.Dock;
            t.Exec("UPDATE pallets SET status='RESERVED' WHERE id=@Id", spare);   // 다른 작업이 같은 예비를 고르지 못하게
            SendAgv(t, task, Now);
            Reply("SWAP_PROGRESS", ("swapId", SwapIdOf(task)), ("dock", task.Dock), ("step", "DISPATCHED"),
                ("fullPallet", task.FullPallet), ("emptyPallet", task.SparePallet), ("emptyFrom", task.SpareDock));
            Notify("agv_task", ("cmd_id", task.CmdId), ("status", "SENT"), ("dock", task.Dock), ("event", "SENT"),
                ("full", task.FullPallet), ("spare", task.SparePallet), ("spare_dock", task.SpareDock),
                ("text", $"AGV {task.CmdId} 출발: {task.FullPallet}→OUT, {task.SparePallet}({task.SpareDock})→{task.Dock}"));
        }
        Dirty("pallets");
    }

    private void SendAgv(Tx t, AgvTask task, DateTime now)
    {
        Publish(Topics.AgvCmd, new
        {
            id = task.CmdId, cmd = task.Cmd, dock = task.Dock, pallet = task.FullPallet, @out = O.Line.OutDock,
            spare = task.SparePallet, spare_dock = task.SpareDock, ts = Fmt.IsoMs(now),
        });
        t.Exec("UPDATE agv_tasks SET status='SENT', sent_at=@now, spare_pallet=@SparePallet, spare_dock=@SpareDock, retries=@Retries WHERE id=@Id",
            new { now, task.SparePallet, task.SpareDock, task.Retries, task.Id });
    }

    private void Unreserve(Tx t, AgvTask task)
    {
        if (task.SparePallet != null)
            t.Exec("UPDATE pallets SET status='SPARE' WHERE code=@c AND status='RESERVED'", new { c = task.SparePallet });
    }

    private void OnAgvEvent(Tx t, string name, JsonObject p, DateTime now)
    {
        var task = t.One<AgvTask>("SELECT * FROM agv_tasks WHERE cmd_id=@id", new { id = p.Str("id") });
        if (task == null)
        {
            Notify("event", ("equip", "agv"), ("name", name), ("disc", null), ("text", $"AGV {name} (배차 번호 없음)"));
            return;
        }
        switch (name)
        {
            case "ACK":
                t.Exec("UPDATE agv_tasks SET status=CASE WHEN status='SENT' THEN 'ACKED' ELSE status END, acked_at=COALESCE(acked_at,@now) WHERE id=@Id",
                    new { now, task.Id });
                break;
            case "AT_DOCK" or "LIFTED" or "DROPPED" or "MOVING" or "AT_OUT" or "AT_SPARE":
                t.Exec("UPDATE agv_tasks SET status='RUNNING', step=@name WHERE id=@Id", new { name, task.Id });
                if (name == "DROPPED" && task.Step == "AT_OUT" && task.FullRemovedAt == null)
                {   // 반출 자리에 만재 팔레트를 내려놓음 = 만재 반출 확인
                    t.Exec("UPDATE agv_tasks SET full_removed_at=@now WHERE id=@Id", new { now, task.Id });
                    Reply("SWAP_PROGRESS", ("swapId", SwapIdOf(task)), ("dock", task.Dock), ("step", "FULL_REMOVED"));
                }
                if (name == "LIFTED")   // 들어 올린 팔레트는 도크에서 빠져 AGV 위로
                    foreach (var (code, at) in new[] { (task.FullPallet, task.Dock), (task.SparePallet, task.SpareDock) })
                        if (code != null && t.Exec("UPDATE pallets SET dock=NULL, status='MOVING' WHERE code=@code AND dock=@at",
                                new { code, at }) > 0) break;
                break;
            case "DEST_OCCUPIED":
                t.Exec("UPDATE agv_tasks SET step='WAIT_DEST' WHERE id=@Id", task);
                RaiseAlarm(t, "AGV_DEST_OCCUPIED", "WARN", "AGV", "agv", null, "반출 자리에 팔레트가 있음 → 비워 주세요", autoClear: true);
                Reply("SWAP_PROGRESS", ("swapId", SwapIdOf(task)), ("dock", task.Dock), ("step", "WAITING_OUT_SPACE"));
                break;
            case "NO_SPARE":
                t.Exec("UPDATE agv_tasks SET step='NO_SPARE' WHERE id=@Id", task);
                RaiseAlarm(t, "AGV_NO_SPARE", "WARN", "AGV", "agv", null, "AGV가 예비 팔레트를 못 찾음");
                Reply("SWAP_PROGRESS", ("swapId", SwapIdOf(task)), ("dock", task.Dock), ("step", "WAITING_EMPTY_PALLET"));
                break;
            case "DONE":
                AgvDone(t, task, now);
                Reply("SWAP_DONE", ("swapId", SwapIdOf(task)), ("dock", task.Dock), ("fullRemoved", true), ("emptyPlaced", true), ("newPallet", task.SparePallet));
                break;
            case "ERR":
                var err = Trunc(p.Str("reason") ?? p.Str("error") ?? "ERR", 100);
                t.Exec("UPDATE agv_tasks SET status='ERR', error=@err, done_at=@now WHERE id=@Id", new { err, now, task.Id });
                Unreserve(t, task);
                RaiseAlarm(t, "AGV_FAIL", "ALARM", "AGV", "agv", null, $"AGV 교환 실패 {task.CmdId}: {err} — 팔레트 위치를 확인한 뒤 다시 요청하세요");
                task.Error = err;
                Reply("SWAP_ERR", ("swapId", SwapIdOf(task)), ("dock", task.Dock), ("reason", SwapErrReason(task)), ("detail", err), ("lastStage", LastStage(task)), ("agvStep", task.Step));
                break;
        }
        if (name is "DONE" or "ERR") PumpAgv(t);   // 다음 대기 작업
        Dirty("pallets");
        var cur = t.One<AgvTask>("SELECT * FROM agv_tasks WHERE id=@Id", task)!;
        Notify("agv_task", ("cmd_id", cur.CmdId), ("status", cur.Status), ("step", cur.Step), ("event", name),
            ("dock", cur.Dock), ("full", cur.FullPallet), ("spare", cur.SparePallet), ("spare_dock", cur.SpareDock),
            ("text", $"AGV {cur.CmdId} {Names.AgvKo.GetValueOrDefault(name, name)}"));
    }

    private void AgvDone(Tx t, AgvTask task, DateTime now)
    {
        t.Exec("UPDATE agv_tasks SET status='DONE', step='DONE', done_at=@now WHERE id=@Id", new { now, task.Id });
        if (task.FullPallet != null && t.One<Pallet>("SELECT * FROM pallets WHERE code=@c", new { c = task.FullPallet }) is { } pal)
        {
            t.Exec("UPDATE pallets SET dock=@out, status='SHIPPED', trips=trips+1, updated_at=@now WHERE id=@id",
                new { @out = O.Line.OutDock, now, id = pal.Id });
            var ids = t.Q<long>("SELECT disc_id FROM pallet_slots WHERE pallet_id=@id AND emptied_at IS NULL", new { id = pal.Id });
            if (ids.Count > 0)
            {
                t.Exec("UPDATE discs SET state='SHIPPED' WHERE id IN @ids", new { ids });
                foreach (var d in t.Q<Disc>("SELECT * FROM discs WHERE id IN @ids", new { ids }))
                    Publish(Topics.MesDisc(d.DiscNo), DiscSummary(t, d), retain: true);
            }
        }
        if (task.SparePallet != null)
            t.Exec("UPDATE pallets SET dock=@dock, status='FILLING', updated_at=@now WHERE code=@c", new { dock = task.Dock, now, c = task.SparePallet });
        t.Exec("UPDATE alarms SET cleared_at=@now WHERE code IN ('AGV_DEST_OCCUPIED','AGV_COMM_LOST') AND cleared_at IS NULL", new { now });
        Dirty("alarms", "kpi");
    }

    // ───────────────────────── 설비 상태 ─────────────────────────
    private void OnState(Tx t, string equip, string? state, DateTime now)
    {
        state = state?.ToUpperInvariant();
        if (string.IsNullOrEmpty(state)) return;
        var cur = t.One<EquipState>("SELECT * FROM equipment_states WHERE equip=@equip AND ended_at IS NULL ORDER BY id DESC LIMIT 1", new { equip });
        if (cur?.State == state) return;
        if (cur != null) t.Exec("UPDATE equipment_states SET ended_at=@now WHERE id=@Id", new { now, cur.Id });
        t.Exec("INSERT INTO equipment_states(equip,state,e10,started_at) VALUES(@equip,@state,@e10,@now)",
            new { equip, state, e10 = Names.E10.GetValueOrDefault(state, "STANDBY"), now });
        Dirty("kpi");
        Notify("state", ("equip", equip), ("state", state), ("text", $"{equip} → {state}"));
    }

    // ───────────────────────── 알람 ─────────────────────────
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
        var where = "code=@code AND cleared_at IS NULL" + (equip != null ? " AND equip=@equip" : "");
        t.Exec($"UPDATE alarms SET acked_at=COALESCE(acked_at,@now), acked_by=COALESCE(acked_by,@by) WHERE {where}", new { now, by, code, equip });
        if (st == "CLEARED") t.Exec($"UPDATE alarms SET cleared_at=@now WHERE {where}", new { now, code, equip });
        Dirty("alarms", "kpi");
        Notify("alarm", ("code", code), ("state", st), ("text", $"알람 {st} {code}"));
    }

    private Alarm RaiseAlarm(Tx t, string code, string level, string source, string? equip, int? disc, string? message,
        DateTime? at = null, bool autoClear = false)
    {
        var when = at ?? Now;
        var same = t.One<Alarm>("SELECT * FROM alarms WHERE code=@code AND cleared_at IS NULL AND "
                                + (equip != null ? "equip=@equip" : "equip IS NULL") + " LIMIT 1", new { code, equip });
        if (same != null && !autoClear) return same;   // 같은 알람이 열려 있으면 새로 만들지 않음
        var lot = CurrentLot(t, false);
        var a = new Alarm
        {
            Code = code, Level = level, Source = source, Equip = equip, DiscNo = disc, LotId = lot?.Id,
            Message = Trunc(message ?? Names.AlarmName(code), 200), RaisedAt = when,
            ClearedAt = autoClear ? when : null,   // 경고성(기록만): 바로 해제된 것으로 저장
        };
        a.Id = t.Insert("""
            INSERT INTO alarms(code,level,source,equip,disc_no,lot_id,message,raised_at,cleared_at)
            VALUES(@Code,@Level,@Source,@Equip,@DiscNo,@LotId,@Message,@RaisedAt,@ClearedAt)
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

    public async Task<OpResult> ReleaseHoldAsync(long id, string by, string? note)
    {
        var r = await Locked(() =>
        {
            using var t = Db.BeginWrite();
            var h = t.One<Hold>("SELECT * FROM holds WHERE id=@id", new { id });
            if (h == null || h.ReleasedAt != null) return OpResult.Fail("이미 해제됐거나 없는 보류");
            var now = Now;
            t.Exec("UPDATE holds SET released_at=@now, released_by=@by, release_note=@note WHERE id=@id",
                new { now, by, note = string.IsNullOrEmpty(note) ? null : Trunc(note, 200), id });
            var cid = NextCmdId();
            if (h.RuleName == "DISC")
            {
                LaterCmd(new JsonObject { ["id"] = cid, ["cmd"] = "RELEASE_DISC", ["holdId"] = h.CmdId, ["discNo"] = h.DiscNo, ["by"] = by, ["ts"] = Fmt.IsoMs(now) });
                t.Exec("UPDATE discs SET on_hold=0 WHERE disc_no=@n AND on_hold=1", new { n = h.DiscNo });
            }
            else LaterCmd(new { id = cid, cmd = "RELEASE_FEED", hold = h.Id, by, ts = Fmt.IsoMs(now) });
            if (t.Scalar<long?>("SELECT id FROM holds WHERE released_at IS NULL LIMIT 1") == null)
                t.Exec("UPDATE alarms SET acked_at=COALESCE(acked_at,@now), acked_by=COALESCE(acked_by,@by), cleared_at=@now WHERE code='SPC_HOLD' AND cleared_at IS NULL",
                    new { now, by });
            t.Commit();
            Dirty("alarms", "kpi");
            Notify("hold", ("text", $"보류 해제 ({by}) {note}"));
            return new OpResult(true, h.RuleName == "DISC" ? $"{h.DiscNo}번 원판 보류 해제 명령 보냄" : "공급 재개 명령 보냄");
        });
        await FlushAsync();
        return r;
    }

    /// <summary>웹·WPF: 특정 원판 하나 보류 → R1에 HOLD_DISC. R1이 현재 단계를 보고 HOLD_APPLIED / IN_MOTION / ALREADY_FINISHED로 답함.</summary>
    public async Task<OpResult> HoldDiscAsync(int no, string by, string? reason)
    {
        var r = await Locked(() =>
        {
            using var t = Db.BeginWrite();
            var d = t.One<Disc>("SELECT * FROM discs WHERE disc_no=@no ORDER BY id DESC LIMIT 1", new { no });
            if (d == null) return OpResult.Fail($"{no}번 원판 기록 없음");
            if (t.Scalar<long?>("SELECT id FROM holds WHERE rule_name='DISC' AND disc_no=@no AND released_at IS NULL", new { no }) != null)
                return OpResult.Fail($"{no}번은 이미 보류 중");
            var now = Now;
            var cid = NextCmdId();
            var why = string.IsNullOrWhiteSpace(reason) ? "확인 필요" : Trunc(reason.Trim(), 150);
            LaterCmd(new JsonObject
            {
                ["id"] = cid, ["cmd"] = "HOLD_DISC", ["discNo"] = no, ["runId"] = d.RunId, ["reason"] = why, ["by"] = by, ["ts"] = Fmt.IsoMs(now),
            });
            t.Exec("""
                INSERT INTO holds(rule_name,die,lot_id,disc_ids,detail,cmd_id,triggered_at,disc_no)
                VALUES('DISC',NULL,@lot,@ids,@detail,@cid,@now,@no)
                """, new { lot = d.LotId, ids = Json.Ser(new[] { d.Id }), detail = $"{no}번 원판 보류: {why} ({by})", cid, now, no });
            d.OnHold = true; SaveDisc(t, d);
            t.Commit();
            Dirty("kpi");
            Notify("hold", ("disc", no), ("text", $"{no}번 원판 보류 요청 ({cid}) — 라인 응답 대기"));
            return new OpResult(true, $"{no}번 원판 보류 요청 보냄 ({cid})");
        });
        await FlushAsync();
        return r;
    }

    /// <summary>line/cmd/ack: 보류 명령에 대한 R1의 판단 기록</summary>
    private void OnCmdAck(Tx t, JsonObject p, DateTime now)
    {
        var res = (p.Str("result") ?? "ACK").ToUpperInvariant();
        if (res == "ACK") return;   // 받았다는 뜻일 뿐
        var h = t.One<Hold>("SELECT * FROM holds WHERE cmd_id=@id", new { id = p.Str("cmdId") ?? p.Str("id") });
        if (h == null) return;
        var step = p.Str("step") ?? p.Str("holdPoint");
        var ack = Trunc(res + (step != null ? ":" + step : ""), 30);
        t.Exec("UPDATE holds SET ack_result=@ack WHERE id=@Id", new { ack, h.Id });
        var who = h.RuleName == "DISC" ? $"{h.DiscNo}번 원판 보류" : "공급 보류";
        var ko = res switch
        {
            "HOLD_APPLIED" or "DONE" => "적용됨",
            "IN_MOTION" => $"동작 중 → 다음 보류 가능 지점에서 적용{(step != null ? $" ({step})" : "")}",
            "ALREADY_FINISHED" => "이미 배출된 원판 → 보류할 것 없음",
            _ => res,
        };
        if (res == "ALREADY_FINISHED" && h.ReleasedAt == null)
        {
            t.Exec("UPDATE holds SET released_at=@now, released_by='line', release_note='이미 배출됨' WHERE id=@Id", new { now, h.Id });
            if (h.DiscNo != null) t.Exec("UPDATE discs SET on_hold=0 WHERE disc_no=@n AND on_hold=1", new { n = h.DiscNo });
        }
        Notify("hold", ("disc", h.DiscNo), ("text", $"{who} 라인 응답: {ko}"));
    }

    // ───────────────────────── 웹·WPF 명령 ─────────────────────────
    public async Task<object> StartLotAsync(long? recipeId, int? qty, string? op)
    {
        var r = await Locked<object>(() =>
        {
            using var t = Db.BeginWrite();
            t.Exec("UPDATE lots SET status='DONE', ended_at=@now WHERE status='RUN'", new { now = Now });
            var lot = NewLot(t, recipeId, qty, op);
            t.Commit();
            return new { ok = true, lot_no = lot.LotNo, id = lot.Id };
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

    public async Task<object> ManualDispatchAsync(string dock)
    {
        var r = await Locked<object>(() =>
        {
            using var t = Db.BeginWrite();
            var task = DispatchSwap(t, dock, "MANUAL");
            t.Commit();
            return new { ok = true, cmd_id = task.CmdId, status = task.Status };
        });
        await FlushAsync();
        return r;
    }

    public async Task<object> ManualReturnAsync(string? code)
    {
        var r = await Locked<object>(() =>
        {
            using var t = Db.BeginWrite();
            var pal = ReturnPallet(t, code, null, Now);
            t.Commit();
            return new { ok = pal != null, pallet = pal?.Code, dock = pal?.Dock };
        });
        await FlushAsync();
        return r;
    }

    // ───────────────────────── 주기 작업 ─────────────────────────
    /// <summary>0.5 s마다: AGV ACK 시간 초과 → 같은 번호 재전송 1회 → 알람, 전체 시간 초과, KPI 발행</summary>
    public async Task TickAsync()
    {
        await Locked(() =>
        {
            var now = Now;
            using var t = Db.BeginWrite();
            foreach (var task in t.Q<AgvTask>("SELECT * FROM agv_tasks WHERE status='SENT'"))
            {
                if (task.SentAt is not { } sent || (now - sent).TotalSeconds <= O.Agv.AckTimeoutS) continue;
                if (task.Retries == 0)
                {
                    task.Retries = 1;
                    SendAgv(t, task, now);
                    Notify("agv_task", ("cmd_id", task.CmdId), ("status", "SENT"), ("text", $"AGV {task.CmdId} ACK 없음 → 재전송"));
                }
                else
                {
                    t.Exec("UPDATE agv_tasks SET status='ERR', error='ACK 없음 (재전송 후)', done_at=@now WHERE id=@Id", new { now, task.Id });
                    Unreserve(t, task);
                    RaiseAlarm(t, "AGV_COMM_LOST", "ALARM", "MES", "agv", null, $"AGV가 {task.CmdId} 명령에 응답 없음");
                    Reply("SWAP_ERR", ("swapId", SwapIdOf(task)), ("dock", task.Dock), ("reason", "AGV_NO_RESPONSE"), ("lastStage", LastStage(task)), ("agvStep", task.Step));
                    Dirty("pallets");
                    PumpAgv(t);
                }
            }
            foreach (var task in t.Q<AgvTask>("SELECT * FROM agv_tasks WHERE status IN ('ACKED','RUNNING') AND error IS NULL"))
            {
                if (task.SentAt is { } sent && (now - sent).TotalSeconds > O.Agv.TaskTimeoutS)
                {
                    t.Exec("UPDATE agv_tasks SET error='제한 시간 초과' WHERE id=@Id", task);
                    RaiseAlarm(t, "AGV_FAIL", "ALARM", "MES", "agv", null, $"AGV 교환 {task.CmdId}가 {O.Agv.TaskTimeoutS:0}s 안에 끝나지 않음");
                    // 차량이 이미 움직였을 수 있으므로 실패로 끝내지 않고 지연만 알림 (R1은 추가 배차 보류)
                    Reply("SWAP_PROGRESS", ("swapId", SwapIdOf(task)), ("dock", task.Dock), ("step", "DELAYED"), ("agvStep", task.Step));
                }
            }
            t.Commit();
            return 0;
        });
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
    public void MarkAllDirty() { foreach (var k in _dirty.Keys.ToList()) _dirty[k] = true; _lastKpiPub = DateTime.MinValue; }

    // ───────────────────────── 조회 (REST·발행 공용) ─────────────────────────
    public DiscDto DiscSummary(Tx t, Disc d)
    {
        var dies = t.Q<DieResult>("SELECT * FROM die_results WHERE disc_id=@Id ORDER BY die", d)
            .Select(x => new DieDto(x.Die, x.Status, x.DefectType, x.XMm, x.YMm, x.AreaMm2)).ToList();
        var marks = t.Q<Mark>("SELECT * FROM marks WHERE disc_id=@Id ORDER BY id", d)
            .Select(m => new MarkDto(m.Die, m.XMm, m.YMm, m.Inside, m.ErrMm, m.Skipped)).ToList();
        return new DiscDto(d.Id, d.DiscNo, d.PassNo, d.LotId, d.Result, d.UnknownReason, d.State, DiscState.LabelOf(d.State),
            d.AngleDeg, d.PalletCode, d.SlotNo, d.NotchErrDeg, d.OnHold, Fmt.Iso(d.InspectedAt), Fmt.Iso(d.FinishedAt), dies, marks,
            d.RunId, d.SlotAngleOk, d.BinEstimated);
    }

    public Dictionary<string, object?> Kpi(long? lotId = null)
    {
        using var t = Db.Begin();
        var k = KpiCalc.Compute(t, O, lotId, Now);
        k["bin_count"] = BinCount;
        k["bin_max"] = O.Line.BinMax;
        k["mark_out_streak"] = MarkOutStreak;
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
            Fmt.Iso(x.CreatedAt), Fmt.Iso(x.DoneAt))).ToList();
        return new PalletMapDto(docks, moving, tasks, n);
    }

    public object LotInfo()
    {
        using var t = Db.Begin();
        var lot = CurrentLot(t, false);
        return lot != null ? Fmt.Lot(lot) : new { lot_no = (string?)null };
    }

    private static string Trunc(string s, int n) => s.Length > n ? s[..n] : s;
}
