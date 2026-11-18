using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using WaferMes;
using WaferMes.Data;
using WaferMes.Services;

namespace WaferAgv;

/// <summary>
/// AGV 배차 프로그램 (MES 웹과 따로 실행 — R1 역할 분담 v2 연동 협의안 3절).
/// MES 웹을 다시 켜도 AGV 작업이 끊기지 않도록, 배차 판단·대기열·재전송·시간 초과를 여기서 한다.
///  · R1 교체 요청: line/mes/cmd · line/req 의 SWAP_REQUEST / SWAP_STATUS? → mes/line/reply 로 SWAP_ACK/PROGRESS/DONE/ERR (토픽·작업 ID 그대로)
///  · MES 웹·WPF 요청: agv/dispatch/cmd (DISPATCH · RETURN_PALLET · PAUSE · RESUME · STATUS?) → agv/dispatch/reply
///  · AGV: agv/cmd 로 명령, agv/event · agv/state 를 받음
///  · MES에 알림: agv/dispatch/event (작업 진행·반출·알람) · agv/dispatch/state (유지, 살아 있음 표시)
/// DB는 MES와 같은 DB를 쓴다. 배차 프로그램이 바꾸는 것: agv_tasks, 교체 중 팔레트 위치·상태, AGV 알람, AGV 이벤트 기록.
/// 원판 상태(반출됨)는 MES가 'shipped' 알림을 받고 바꾼다.
/// </summary>
public sealed partial class AgvDispatcher
{
    public MesOptions O { get; }
    public Db Db { get; }
    private readonly IMqttOut _out;
    private readonly Func<DateTime> _now;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly List<(string Topic, object Body, bool Retain)> _after = [];
    private readonly Dictionary<string, (DateTime At, string Sig, JsonObject Reply)> _seen = [];   // 같은 요청 ID 재전송 → 같은 답
    private int _seq;
    private bool _changed;                 // 이번 처리에서 DB(팔레트·알람)를 바꿈 → MES에 알림
    private string _stateSig = "";
    private DateTime _stateAt = DateTime.MinValue;
    private DateTime? _agvSeen;

    public JsonObject AgvState { get; private set; } = [];
    /// <summary>일시정지 중이면 새 작업을 AGV에 보내지 않음 (진행 중 작업은 AGV에 PAUSE 명령)</summary>
    public bool Paused { get; private set; }
    public bool MqttConnected { get; set; }
    public DateTime Now => _now();

    private static readonly string[] Active = ["SENT", "ACKED", "RUNNING"];
    [GeneratedRegex(@"^A(\d+)$")] private static partial Regex CmdNo();

    public AgvDispatcher(MesOptions o, Db db, IMqttOut mqttOut, Func<DateTime>? now = null)
    {
        O = o; Db = db; _out = mqttOut; _now = now ?? (() => DateTime.Now);
        using var t = db.Begin();
        _seq = t.Q<string>("SELECT cmd_id FROM agv_tasks").Select(i => CmdNo().Match(i ?? "")).Where(m => m.Success)
            .Select(m => int.Parse(m.Groups[1].Value)).DefaultIfEmpty(0).Max();   // 재시작 후 명령 번호가 겹치지 않게
    }

    private string NextCmdId() => $"A{++_seq}";
    private void Later(string topic, object body, bool retain = false) => _after.Add((topic, body, retain));

    private void Flush()
    {
        if (_changed && !_after.Any(a => a.Topic == Topics.AgvDispatchEvent)) Event("pallets");
        _changed = false;
        foreach (var (topic, body, retain) in _after)
            try { _out.Publish(topic, body, retain); } catch { /* 브로커가 잠깐 없어도 계속 */ }
        _after.Clear();
    }

    private async Task<T> Locked<T>(Func<T> f)
    {
        await _gate.WaitAsync();
        var mark = _after.Count;
        try { var r = f(); Flush(); return r; }
        catch { _after.RemoveRange(mark, _after.Count - mark); _changed = false; throw; }
        finally { _gate.Release(); }
    }

    // ───────────────────────── 입구 ─────────────────────────
    public async Task HandleAsync(string topic, string raw)
    {
        JsonObject p;
        try
        {
            var s = raw.Trim();
            p = s.StartsWith('{') ? (JsonNode.Parse(s) as JsonObject ?? []) : new JsonObject { ["name"] = s };
        }
        catch (System.Text.Json.JsonException) { return; }
        await Locked(() => { Process(topic, p); return 0; });
    }

    private void Process(string topic, JsonObject p)
    {
        var now = Now;
        if (topic is Topics.LineReq or Topics.LineMesCmd)
        {
            var r = ReqOf(p);
            switch ((r.Str("type") ?? "").ToUpperInvariant())
            {
                case "SWAP_REQUEST": SwapRequest(r, now); break;
                case "SWAP_STATUS?": SwapStatusReq(r); break;
                default: break;   // STATE? · LOT_ACTIVATE 등은 MES가 답함
            }
        }
        else if (topic == Topics.AgvEvent)
        {
            _agvSeen = now;
            var name = (p.Str("name") ?? p.Str("event") ?? "").ToUpperInvariant();
            using var t = Db.BeginWrite();
            if (Record(t, topic, "AGV_" + name, p, now)) OnAgvEvent(t, name, p, now);
            t.Commit();
        }
        else if (topic == Topics.AgvState)
        {
            _agvSeen = now;
            AgvState = p;
        }
        else if (topic == Topics.AgvDispatchCmd) OnCmd(p, now);
        PublishState(force: false);
    }

    /// <summary>JSON {"cmd":"SWAP_REQUEST","jobId":"swap-9","dock":"A"} 또는 글자 "SWAP_REQUEST swap-9 A"</summary>
    private static JsonObject ReqOf(JsonObject p)
    {
        if (p["type"] == null && p["cmd"] != null) p["type"] = p["cmd"]!.DeepClone();
        if (p["type"] != null) return p;
        var w = (p.Str("name") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var o = new JsonObject { ["type"] = w.ElementAtOrDefault(0) };
        if ((w.ElementAtOrDefault(0) ?? "").ToUpperInvariant() is "SWAP_REQUEST" or "SWAP_STATUS?") { o["jobId"] = w.ElementAtOrDefault(1); o["dock"] = w.ElementAtOrDefault(2); }
        else o["reqId"] = w.ElementAtOrDefault(1);
        return o;
    }

    private static string? JobIdOf(JsonObject p) => p.Str("jobId") ?? p.Str("swapId") ?? p.Str("reqId") ?? p.Str("id");

    /// <summary>AGV 이벤트 원본 기록 (MES와 같은 events 표). 같은 메시지 재전송이면 false</summary>
    private static bool Record(Tx t, string topic, string name, JsonObject p, DateTime now)
    {
        var body = p.ToJsonString(Json.Opts);
        string key;
        if (p["mid"] != null || p["ts"] != null)
        {
            key = Sha1($"{topic}|{body}");
            if (t.Scalar<long?>("SELECT id FROM events WHERE msg_key=@key", new { key }) != null) return false;
        }
        else key = Sha1($"{topic}|{name}|{Guid.NewGuid()}");
        t.Exec("""
            INSERT INTO events(ts,topic,equip,name,disc_no,lot_id,payload,msg_key)
            VALUES(@now,@topic,'agv',@name,NULL,NULL,@body,@key)
            """, new { now, topic, name = name.Length > 40 ? name[..40] : name, body, key });
        return true;
    }

    private static string Sha1(string s) => Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(s)));
    private static string Trunc(string s, int n) => s.Length > n ? s[..n] : s;

    // ───────────────────────── 응답·알림 ─────────────────────────
    /// <summary>R1에 교체 진행 보고 (MES가 하던 것과 같은 토픽·이름: jobId·cmdId·stage + 예전 이름 swapId·step)</summary>
    private void Reply(string type, params (string K, JsonNode? V)[] kv)
    {
        var o = new JsonObject { ["type"] = type };
        foreach (var (k, v) in kv) o[k] = v;
        void Mirror(string from, string to) { if (o[to] == null && o.ContainsKey(from)) o[to] = o[from]?.DeepClone(); }
        Mirror("swapId", "jobId"); Mirror("reqId", "cmdId");
        if (type == "SWAP_PROGRESS") Mirror("step", "stage");
        o["ts"] = Fmt.IsoMs(Now);
        o["from"] = "agv-dispatcher";
        Later(Topics.MesLineReply, o);
        if (O.Compat.LegacyTopics) Later(Topics.MesReply, o.DeepClone());
    }

    /// <summary>MES에 알림 (agv/dispatch/event): MES는 화면·팔레트 지도·원판 상태를 갱신</summary>
    private void Event(string type, params (string K, JsonNode? V)[] kv)
    {
        var o = new JsonObject { ["type"] = type };
        foreach (var (k, v) in kv) o[k] = v;
        o["ts"] = Fmt.IsoMs(Now);
        Later(Topics.AgvDispatchEvent, o);
    }

    private void TaskEvent(AgvTask x, string? ev, string text) => Event("task",
        ("cmd_id", x.CmdId), ("status", x.Status), ("step", x.Step), ("event", ev), ("dock", x.Dock),
        ("full", x.FullPallet), ("spare", x.SparePallet), ("spare_dock", x.SpareDock), ("text", text));

    private void RaiseAlarm(Tx t, string code, string level, string? message, bool autoClear = false)
    {
        var now = Now;
        if (!autoClear && t.Scalar<long?>("SELECT id FROM alarms WHERE code=@code AND cleared_at IS NULL AND equip='agv' LIMIT 1", new { code }) != null) return;
        var lot = t.Scalar<long?>("SELECT id FROM lots WHERE status='RUN' ORDER BY id DESC LIMIT 1");
        var msg = Trunc(message ?? Names.AlarmName(code), 200);
        t.Exec("""
            INSERT INTO alarms(code,level,source,equip,disc_no,lot_id,message,raised_at,cleared_at)
            VALUES(@code,@level,'AGV','agv',NULL,@lot,@msg,@now,@cleared)
            """, new { code, level, lot, msg, now, cleared = autoClear ? now : (DateTime?)null });
        _changed = true;
        Event("alarm", ("code", code), ("level", level), ("text", $"{(level == "ALARM" ? "■" : "▲")} {Names.AlarmName(code)} {msg}"));
    }

    // ───────────────────────── 상태 (agv/dispatch/state, 유지) ─────────────────────────
    /// <summary>R1 STATE? 용 AGV 상태: IDLE / BUSY / NOT_CONFIGURED / UNKNOWN 만</summary>
    public string AgvStateCode()
    {
        if (!O.Agv.Enabled) return "NOT_CONFIGURED";
        try
        {
            using var t = Db.Begin();
            if (t.Scalar<long?>("SELECT id FROM agv_tasks WHERE status IN @Active LIMIT 1", new { Active }) != null) return "BUSY";
        }
        catch { return "UNKNOWN"; }
        if (_agvSeen is not { } seen || (Now - seen).TotalSeconds > O.Agv.StateStaleS) return "UNKNOWN";
        var st = (AgvState.Str("state") ?? "").ToUpperInvariant();
        return st switch { "IDLE" or "READY" => "IDLE", "BUSY" or "RUN" or "MOVING" => "BUSY", _ => "UNKNOWN" };
    }

    public JsonObject StateBody()
    {
        string? active = null; long queue = 0;
        try
        {
            using var t = Db.Begin();
            active = t.Scalar<string?>("SELECT cmd_id FROM agv_tasks WHERE status IN @Active ORDER BY id LIMIT 1", new { Active });
            queue = t.Scalar<long?>("SELECT COUNT(*) FROM agv_tasks WHERE status IN ('QUEUED','WAIT_SPARE')") ?? 0;
        }
        catch { /* DB 잠깐 안 됨 */ }
        return new JsonObject
        {
            ["online"] = true, ["agv_state"] = AgvStateCode(), ["paused"] = Paused, ["active"] = active, ["queue"] = queue,
            ["agv"] = AgvState.DeepClone(), ["ts"] = Fmt.IsoMs(Now),
        };
    }

    /// <summary>바뀌었으면 바로, 아니면 5초마다 (MES가 '살아 있음'으로 봄)</summary>
    private void PublishState(bool force)
    {
        var s = StateBody();
        var sig = $"{s["agv_state"]}|{s["paused"]}|{s["active"]}|{s["queue"]}";
        if (!force && sig == _stateSig && (Now - _stateAt).TotalSeconds < 5) return;
        _stateSig = sig;
        _stateAt = Now;
        Later(Topics.AgvDispatchState, s, retain: true);
    }

    // ───────────────────────── 웹·WPF 요청 (agv/dispatch/cmd) ─────────────────────────
    private void OnCmd(JsonObject p, DateTime now)
    {
        var cid = p.Str("cmdId") ?? p.Str("id");
        var cmd = (p.Str("cmd") ?? p.Str("type") ?? "").ToUpperInvariant();
        var sig = p.ToJsonString();   // MQTT가 같은 메시지를 두 번 전달한 경우만 같은 요청으로 봄 (보낸 시각까지 같음)
        if (cid != null && _seen.TryGetValue(cid, out var old) && old.Sig == sig && (now - old.At).TotalSeconds < 120)
        {   // 같은 요청 재전송 → 다시 하지 않고 같은 답
            var again = old.Reply.DeepClone().AsObject();
            again["again"] = true;
            Later(Topics.AgvDispatchReply, again);
            return;
        }
        var by = p.Str("by") ?? "web";
        var r = new JsonObject { ["cmdId"] = cid, ["cmd"] = cmd };
        void Ok(string msg) { r["ok"] = true; r["msg"] = msg; }
        void Fail(string reason, string msg) { r["ok"] = false; r["reason"] = reason; r["msg"] = msg; }

        switch (cmd)
        {
            case "DISPATCH":
            {
                var dock = p.Str("dock")?.ToUpperInvariant();
                if (O.Line.Kind(dock) != "LINE") { Fail("INVALID_DOCK", "라인 도크(A/B)만 교환할 수 있음"); break; }
                if (!O.Agv.Enabled) { Fail("AGV_NOT_CONFIGURED", "AGV 미연동 (설정 Agv.Enabled=false)"); break; }
                using var t = Db.BeginWrite();
                var task = DispatchSwap(t, dock!, (p.Str("trigger") ?? "MANUAL").ToUpperInvariant());
                t.Commit();
                r["task"] = task.CmdId; r["status"] = task.Status;
                Ok($"도크 {dock} 교환 {task.CmdId} " + task.Status switch
                {
                    "QUEUED" => "대기 (AGV가 다른 작업 중)",
                    "WAIT_SPARE" => "대기 (예비 빈 팔레트 없음)",
                    _ => Paused ? "대기 (배차 일시정지 중)" : "AGV 출발",
                });
                break;
            }
            case "RETURN_PALLET":
            {
                using var t = Db.BeginWrite();
                var pal = ReturnPallet(t, p.Str("pallet"), p.Str("dock")?.ToUpperInvariant(), now);
                t.Commit();
                if (pal == null) Fail("NO_PALLET", "반납할 팔레트 없음 (반출된 팔레트가 없음)");
                else
                {
                    r["pallet"] = pal.Code; r["dock"] = pal.Dock;
                    Ok($"{pal.Code} 비움 → 예비 {pal.Dock ?? "(자리 없음)"}");
                    Event("pallets", ("text", $"빈 팔레트 반납 {pal.Code} → {pal.Dock}"));
                }
                break;
            }
            case "PAUSE":
                Paused = true;
                SendPauseResume("PAUSE", by);
                Ok("AGV 배차 일시정지 — 새 작업을 보내지 않음");
                Event("task", ("text", $"AGV 배차 일시정지 ({by})"));
                break;
            case "RESUME":
            {
                Paused = false;
                SendPauseResume("RESUME", by);
                using var t = Db.BeginWrite();
                PumpAgv(t);   // 기다리던 작업 다시 시도
                t.Commit();
                Ok("AGV 배차 다시 시작");
                Event("task", ("text", $"AGV 배차 다시 시작 ({by})"));
                break;
            }
            case "STATUS?" or "STATUS":
                r["state"] = StateBody();
                Ok("배차 프로그램 상태");
                break;
            default:
                Fail("UNKNOWN_CMD", $"모르는 요청 {cmd}");
                break;
        }
        r["ts"] = Fmt.IsoMs(Now);
        if (cid != null) _seen[cid] = (now, sig, r);
        Later(Topics.AgvDispatchReply, r);
    }

    /// <summary>AGV에 일시정지·재개 (agv/cmd PAUSE/RESUME — 이름 미정 / 담당 R6 AGV 확인).
    /// 번호는 배차 번호(A7)와 따로: AGV가 같은 번호를 '재전송'으로 보고 무시하는 일이 없게</summary>
    private void SendPauseResume(string cmd, string by) =>
        Later(Topics.AgvCmd, new JsonObject { ["id"] = $"AP-{Now:yyMMddHHmmssfff}", ["cmd"] = cmd, ["by"] = by, ["ts"] = Fmt.IsoMs(Now) });

    // ───────────────────────── R1 교체 요청 (SWAP_REQUEST) ─────────────────────────
    /// <summary>R1: "A 네 칸 다 참 + 로봇이 A 구역 벗어남" → SWAP_REQUEST swap-9 A. 같은 ID가 다시 오면 지금 상태를 다시 답함.</summary>
    private void SwapRequest(JsonObject p, DateTime now)
    {
        var swapId = JobIdOf(p);
        var dock = p.Str("dock")?.ToUpperInvariant();
        if (swapId == null) { Reply("SWAP_ERR", ("swapId", null), ("dock", dock), ("reason", "MISSING_JOB_ID")); return; }
        using var t = Db.BeginWrite();
        Record(t, Topics.LineMesCmd, "SWAP_REQUEST", p, now);
        var old = t.One<AgvTask>("SELECT * FROM agv_tasks WHERE req_id=@swapId ORDER BY id DESC LIMIT 1", new { swapId });
        if (old != null) { SwapStatus(old, again: true); t.Commit(); return; }
        if (O.Line.Kind(dock) != "LINE") { Reply("SWAP_ERR", ("swapId", swapId), ("dock", dock), ("reason", "INVALID_DOCK")); t.Commit(); return; }
        if (!O.Agv.Enabled) { Reply("SWAP_ERR", ("swapId", swapId), ("dock", dock), ("reason", "AGV_NOT_CONFIGURED")); t.Commit(); return; }
        if (t.Exec("UPDATE pallets SET status='FULL', updated_at=@now WHERE dock=@dock AND status='FILLING'", new { now, dock }) > 0) _changed = true;
        DispatchSwap(t, dock!, "R1", swapId);
        t.Commit();
    }

    /// <summary>SWAP_STATUS? jobId → 지금 상태를 다시 답함 (없으면 SWAP_ERR UNKNOWN_JOB)</summary>
    private void SwapStatusReq(JsonObject p)
    {
        var swapId = JobIdOf(p);
        using var t = Db.Begin();
        var task = swapId == null ? null : t.One<AgvTask>("SELECT * FROM agv_tasks WHERE req_id=@swapId ORDER BY id DESC LIMIT 1", new { swapId });
        if (task == null) Reply("SWAP_ERR", ("swapId", swapId), ("dock", p.Str("dock")), ("reason", "UNKNOWN_JOB"));
        else SwapStatus(task, again: true);
    }

    private static string SwapIdOf(AgvTask task) => task.ReqId ?? task.CmdId;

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

    private string ProgressStep(AgvTask task) => task.Status switch
    {
        "QUEUED" => Paused ? "PAUSED" : "WAITING_AGV",
        "WAIT_SPARE" => "WAITING_EMPTY_PALLET",
        _ when task.FullRemovedAt != null => "FULL_REMOVED",
        _ => "DISPATCHED",
    };

    private static string LastStage(AgvTask task) => task.FullRemovedAt != null ? "FULL_REMOVED" : task.Status == "QUEUED" ? "WAITING_AGV" : "DISPATCHED";

    private static string SwapErrReason(AgvTask task) =>
        task.Error?.StartsWith("ACK") == true ? "AGV_NO_RESPONSE"
        : task.FullRemovedAt != null ? "EMPTY_PLACEMENT_FAILED" : "FULL_REMOVAL_FAILED";

    // ───────────────────────── 배차 ─────────────────────────
    /// <summary>배차 요청 → 대기열. AGV는 1대 → 한 번에 한 작업만 보내고 나머지는 QUEUED (예비 팔레트 이중 배정 방지).</summary>
    private AgvTask DispatchSwap(Tx t, string dock, string trigger, string? reqId = null)
    {
        var open = t.One<AgvTask>("SELECT * FROM agv_tasks WHERE dock=@dock AND status IN @st",
            new { dock, st = new[] { "QUEUED", "WAIT_SPARE", "SENT", "ACKED", "RUNNING" } });
        if (open != null)
        {   // 이미 이 도크 교환이 진행 중 (예: 웹 버튼으로 먼저 시작) → R1의 ID를 붙이고 지금 상태를 답함
            if (reqId != null && open.ReqId == null) { t.Exec("UPDATE agv_tasks SET req_id=@reqId WHERE id=@Id", new { reqId, open.Id }); open.ReqId = reqId; }
            if (reqId != null) SwapStatus(open, again: false);
            return open;
        }
        var full = t.One<Pallet>("SELECT * FROM pallets WHERE dock=@dock", new { dock });
        var task = new AgvTask { CmdId = NextCmdId(), Dock = dock, FullPallet = full?.Code, TriggerSrc = trigger, CreatedAt = Now, ReqId = reqId };
        task.Id = t.Insert("""
            INSERT INTO agv_tasks(cmd_id,cmd,dock,full_pallet,trigger_src,status,retries,created_at,req_id)
            VALUES(@CmdId,'SWAP',@Dock,@FullPallet,@TriggerSrc,'QUEUED',0,@CreatedAt,@ReqId)
            """, task);
        _changed = true;
        var how = trigger switch { "AUTO" => "자동", "R1" => $"R1 {reqId}", _ => "버튼" };
        TaskEvent(task, null, $"AGV 배차 요청 {task.CmdId} ({how}) 도크 {dock} {task.FullPallet}");
        if (reqId != null) Reply("SWAP_ACK", ("swapId", reqId), ("dock", dock), ("cmdId", task.CmdId), ("fullPallet", task.FullPallet));
        PumpAgv(t);
        var cur = t.One<AgvTask>("SELECT * FROM agv_tasks WHERE id=@Id", task)!;
        if (cur.Status == "QUEUED" && reqId != null)   // AGV가 다른 도크 교환 중 (또는 일시정지)
            Reply("SWAP_PROGRESS", ("swapId", reqId), ("dock", dock), ("step", ProgressStep(cur)));
        return cur;
    }

    /// <summary>AGV가 비어 있고 일시정지가 아니면 대기열 맨 앞 작업에 예비 팔레트를 정해 보냄</summary>
    private void PumpAgv(Tx t)
    {
        if (Paused) return;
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
                if (task.ReqId != null) Reply("SWAP_PROGRESS", ("swapId", task.ReqId), ("dock", task.Dock), ("step", "WAITING_EMPTY_PALLET"));
                RaiseAlarm(t, "AGV_NO_SPARE", "WARN", $"도크 {task.Dock} 교환 대기: 예비 빈 팔레트 없음 → 반출된 팔레트를 비워 반납하세요");
            }
        }
        else
        {
            task.SparePallet = spare.Code; task.SpareDock = spare.Dock;
            t.Exec("UPDATE pallets SET status='RESERVED' WHERE id=@Id", spare);   // 다른 작업이 같은 예비를 고르지 못하게
            SendAgv(t, task, Now);
            if (task.ReqId != null)
                Reply("SWAP_PROGRESS", ("swapId", task.ReqId), ("dock", task.Dock), ("step", "DISPATCHED"),
                    ("fullPallet", task.FullPallet), ("emptyPallet", task.SparePallet), ("emptyFrom", task.SpareDock));
            task.Status = "SENT";
            TaskEvent(task, "SENT", $"AGV {task.CmdId} 출발: {task.FullPallet}→OUT, {task.SparePallet}({task.SpareDock})→{task.Dock}");
        }
        _changed = true;
    }

    private void SendAgv(Tx t, AgvTask task, DateTime now)
    {
        Later(Topics.AgvCmd, new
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
        _changed = true;
    }

    /// <summary>작업자가 반출된 팔레트를 비워 예비 도크에 둠 (PALLET_RETURNED · 웹 [반납])</summary>
    private Pallet? ReturnPallet(Tx t, string? code, string? dock, DateTime now)
    {
        var pal = code != null ? t.One<Pallet>("SELECT * FROM pallets WHERE code=@code", new { code })
                               : t.One<Pallet>("SELECT * FROM pallets WHERE status='SHIPPED' ORDER BY updated_at LIMIT 1");
        if (pal == null) return null;
        if (dock == null || O.Line.Kind(dock) != "SPARE")
        {
            var used = t.Q<string>("SELECT dock FROM pallets WHERE dock IS NOT NULL AND id<>@Id", pal).ToHashSet();
            dock = O.Line.SpareDocks.FirstOrDefault(d => !used.Contains(d));
        }
        t.Exec("UPDATE pallet_slots SET emptied_at=@now WHERE pallet_id=@id AND emptied_at IS NULL", new { now, id = pal.Id });
        t.Exec("UPDATE pallets SET dock=@dock, status='SPARE', updated_at=@now WHERE id=@id", new { dock, now, id = pal.Id });
        t.Exec("UPDATE alarms SET cleared_at=@now WHERE code='AGV_NO_SPARE' AND cleared_at IS NULL", new { now });
        _changed = true;
        PumpAgv(t);   // 예비가 없어 기다리던 배차를 다시 시도
        pal.Dock = dock;
        return pal;
    }

    private void OnAgvEvent(Tx t, string name, JsonObject p, DateTime now)
    {
        var task = t.One<AgvTask>("SELECT * FROM agv_tasks WHERE cmd_id=@id", new { id = p.Str("id") ?? p.Str("cmdId") });
        if (task == null)
        {
            Event("task", ("event", name), ("text", $"AGV {name} (배차 번호 없음)"));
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
                RaiseAlarm(t, "AGV_DEST_OCCUPIED", "WARN", "반출 자리에 팔레트가 있음 → 비워 주세요", autoClear: true);
                Reply("SWAP_PROGRESS", ("swapId", SwapIdOf(task)), ("dock", task.Dock), ("step", "WAITING_OUT_SPACE"));
                break;
            case "NO_SPARE":
                t.Exec("UPDATE agv_tasks SET step='NO_SPARE' WHERE id=@Id", task);
                RaiseAlarm(t, "AGV_NO_SPARE", "WARN", "AGV가 예비 팔레트를 못 찾음");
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
                RaiseAlarm(t, "AGV_FAIL", "ALARM", $"AGV 교환 실패 {task.CmdId}: {err} — 팔레트 위치를 확인한 뒤 다시 요청하세요");
                task.Error = err;
                Reply("SWAP_ERR", ("swapId", SwapIdOf(task)), ("dock", task.Dock), ("reason", SwapErrReason(task)), ("detail", err), ("lastStage", LastStage(task)), ("agvStep", task.Step));
                break;
        }
        if (name is "DONE" or "ERR") PumpAgv(t);   // 다음 대기 작업
        _changed = true;
        var cur = t.One<AgvTask>("SELECT * FROM agv_tasks WHERE id=@Id", task)!;
        TaskEvent(cur, name, $"AGV {cur.CmdId} {Names.AgvKo.GetValueOrDefault(name, name)}");
    }

    /// <summary>교환 완료: 만재 팔레트 → 반출(SHIPPED), 예비 → 라인 도크(FILLING). 원판 '반출됨'은 MES가 shipped 알림으로 처리</summary>
    private void AgvDone(Tx t, AgvTask task, DateTime now)
    {
        t.Exec("UPDATE agv_tasks SET status='DONE', step='DONE', done_at=@now WHERE id=@Id", new { now, task.Id });
        if (task.FullPallet != null)
        {
            t.Exec("UPDATE pallets SET dock=@out, status='SHIPPED', trips=trips+1, updated_at=@now WHERE code=@c",
                new { @out = O.Line.OutDock, now, c = task.FullPallet });
            Event("shipped", ("pallet", task.FullPallet), ("cmd_id", task.CmdId), ("text", $"팔레트 {task.FullPallet} 반출"));
        }
        if (task.SparePallet != null)
            t.Exec("UPDATE pallets SET dock=@dock, status='FILLING', updated_at=@now WHERE code=@c", new { dock = task.Dock, now, c = task.SparePallet });
        t.Exec("UPDATE alarms SET cleared_at=@now WHERE code IN ('AGV_DEST_OCCUPIED','AGV_COMM_LOST') AND cleared_at IS NULL", new { now });
        _changed = true;
    }

    // ───────────────────────── 주기 작업 ─────────────────────────
    /// <summary>0.5 s마다: ACK 없으면 같은 번호로 1회 재전송 → 또 없으면 알람·SWAP_ERR, 제한 시간 초과 지연 알림, 상태 발행</summary>
    public async Task TickAsync()
    {
        await Locked(() =>
        {
            var now = Now;
            using (var t = Db.BeginWrite())
            {
                foreach (var task in t.Q<AgvTask>("SELECT * FROM agv_tasks WHERE status='SENT'"))
                {
                    if (task.SentAt is not { } sent || (now - sent).TotalSeconds <= O.Agv.AckTimeoutS) continue;
                    if (task.Retries == 0)
                    {
                        task.Retries = 1;
                        SendAgv(t, task, now);
                        TaskEvent(task, "RESEND", $"AGV {task.CmdId} ACK 없음 → 재전송");
                    }
                    else
                    {
                        t.Exec("UPDATE agv_tasks SET status='ERR', error='ACK 없음 (재전송 후)', done_at=@now WHERE id=@Id", new { now, task.Id });
                        Unreserve(t, task);
                        RaiseAlarm(t, "AGV_COMM_LOST", "ALARM", $"AGV가 {task.CmdId} 명령에 응답 없음");
                        Reply("SWAP_ERR", ("swapId", SwapIdOf(task)), ("dock", task.Dock), ("reason", "AGV_NO_RESPONSE"), ("lastStage", LastStage(task)), ("agvStep", task.Step));
                        PumpAgv(t);
                    }
                }
                foreach (var task in t.Q<AgvTask>("SELECT * FROM agv_tasks WHERE status IN ('ACKED','RUNNING') AND error IS NULL"))
                {
                    if (task.SentAt is { } sent && (now - sent).TotalSeconds > O.Agv.TaskTimeoutS)
                    {
                        t.Exec("UPDATE agv_tasks SET error='제한 시간 초과' WHERE id=@Id", task);
                        RaiseAlarm(t, "AGV_FAIL", "ALARM", $"AGV 교환 {task.CmdId}가 {O.Agv.TaskTimeoutS:0}s 안에 끝나지 않음");
                        // 차량이 이미 움직였을 수 있으므로 실패로 끝내지 않고 지연만 알림 (R1은 추가 배차 보류)
                        Reply("SWAP_PROGRESS", ("swapId", SwapIdOf(task)), ("dock", task.Dock), ("step", "DELAYED"), ("agvStep", task.Step));
                    }
                }
                t.Commit();
            }
            foreach (var k in _seen.Where(kv => (now - kv.Value.At).TotalMinutes > 10).Select(kv => kv.Key).ToList()) _seen.Remove(k);
            PublishState(force: false);
            return 0;
        });
    }

    /// <summary>브로커에 (다시) 붙었을 때: 상태를 바로 발행 + MES가 팔레트 지도를 다시 읽게</summary>
    public async Task OnConnectedAsync() => await Locked(() => { PublishState(force: true); _changed = true; return 0; });
}
