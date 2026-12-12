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
///  · R1 교체 요청: line/mes/cmd 의 SWAP_REQUEST / SWAP_TEST / SWAP_STATUS? → mes/line/reply 로 SWAP_ACK/PROGRESS/DONE/ERR
///    (R1 회신 2026-11-19: 기존 교체 토픽 유지 — Compat.SwapOnMesTopic. line/agv/cmd · line/req 도 받고 agv/line/reply 에도 같이 답함)
///  · R1 도크 사용 허가: AGV를 A/B 도크로 보내기 전 agv/line/dock/request DOCK_ACCESS_REQUEST → line/agv/dock/reply granted:true 를 받은 뒤 출발
///  · 안전: 일시정지 중·배차 프로그램 재시작 뒤·브로커 재연결 뒤에는 작업자가 [재개]할 때까지 AGV 명령(새 작업·재전송)을 보내지 않음
///  · MES 웹·WPF 요청: agv/dispatch/cmd (DISPATCH[시험 설정에서만] · RETURN_PALLET · PAUSE · RESUME · STATUS?) → agv/dispatch/reply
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
    private readonly List<(string Topic, object Body, bool Retain, Func<bool>? IsCurrent)> _after = [];
    private readonly Dictionary<string, (DateTime At, string Sig, JsonObject Reply)> _seen = [];   // 같은 요청 ID 재전송 → 같은 답
    private int _seq;
    private bool _changed;                 // 이번 처리에서 DB(팔레트·알람)를 바꿈 → MES에 알림
    private string _stateSig = "";
    private DateTime _stateAt = DateTime.MinValue;
    private DateTime? _agvSeen;
    private DateTime? _agvStateAt;         // 마지막 agv/state 받은 시각 (재개 대조: 30초 이내)
    /// <summary>작업 중 재개 대기: 작업자가 고른 차량 위치(INSIDE/OUTSIDE)로 R1에 resume 허가를 요청 중. 허가가 오면 풀림</summary>
    private (long TaskId, string Pos, long Generation)? _resume;
    private long _resumeGeneration;
    private volatile bool _mqttConnected;

    public JsonObject AgvState { get; private set; } = [];
    /// <summary>일시정지 중이면 AGV에 아무 명령도 보내지 않음 (새 작업·재전송·도크 허가 요청 모두). 풀리는 것은 작업자 [재개](RESUME)뿐</summary>
    public bool Paused { get; private set; }
    /// <summary>WPF(작업자 일시정지) · RESTART(배차 프로그램이 다시 켜졌는데 끝나지 않은 작업 있음) · RECONNECT(브로커 재연결 뒤 끝나지 않은 작업 있음)</summary>
    public string? PauseReason { get; private set; }
    public bool MqttConnected
    {
        get => _mqttConnected;
        set
        {
            _mqttConnected = value;
            if (!value) Interlocked.Increment(ref _resumeGeneration);
        }
    }
    private int _connects;
    public DateTime Now => _now();

    private const string ManualSwap = "SWAP_TEST";
    private static readonly string[] Active = ["SENT", "ACKED", "RUNNING"];
    [GeneratedRegex(@"^A(\d+)$")] private static partial Regex CmdNo();

    public AgvDispatcher(MesOptions o, Db db, IMqttOut mqttOut, Func<DateTime>? now = null)
    {
        O = o; Db = db; _out = mqttOut; _now = now ?? (() => DateTime.Now);
        using var t = db.Begin();
        _seq = t.Q<string>("SELECT cmd_id FROM agv_tasks").Select(i => CmdNo().Match(i ?? "")).Where(m => m.Success)
            .Select(m => int.Parse(m.Groups[1].Value)).DefaultIfEmpty(0).Max();   // 재시작 후 명령 번호가 겹치지 않게
        // 끝나지 않은 작업이 남아 있으면 일시정지로 시작: 작업자가 차량·팔레트를 확인하고 [재개]하기 전에는 이전 SWAP을 다시 보내지 않음
        if (t.Scalar<long?>("SELECT id FROM agv_tasks WHERE status IN @Open LIMIT 1", new { Open }) != null) { Paused = true; PauseReason = "RESTART"; }
    }

    private static readonly string[] Open = ["QUEUED", "WAIT_SPARE", "SENT", "ACKED", "RUNNING"];

    private string NextCmdId() => $"A{++_seq}";
    private void Later(string topic, object body, bool retain = false, Func<bool>? isCurrent = null) =>
        _after.Add((topic, body, retain, isCurrent));

    private void Flush()
    {
        if (_changed && !_after.Any(a => a.Topic == Topics.AgvDispatchEvent)) Event("pallets");
        _changed = false;
        foreach (var (topic, body, retain, isCurrent) in _after)
            try { _out.Publish(topic, body, retain, isCurrent); } catch { /* 브로커가 잠깐 없어도 계속 */ }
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
    /// <param name="retained">브로커가 보관했다가 (재)구독 때 다시 보내 준 메시지</param>
    public async Task HandleAsync(string topic, string raw, bool retained = false)
    {
        JsonObject p;
        try
        {
            var s = raw.Trim();
            p = s.StartsWith('{') ? (JsonNode.Parse(s) as JsonObject ?? []) : new JsonObject { ["name"] = s };
        }
        catch (System.Text.Json.JsonException) { return; }
        await Locked(() => { Process(topic, p, retained); return 0; });
    }

    private void Process(string topic, JsonObject p, bool retained = false)
    {
        var now = Now;
        if (topic is Topics.LineAgvCmd or Topics.LineReq or Topics.LineMesCmd)
        {
            var r = ReqOf(p);
            switch ((r.Str("type") ?? "").ToUpperInvariant())
            {
                case "SWAP_REQUEST": SwapRequest(r, now, manual: false, canReoffer: topic == Topics.LineMesCmd && !retained); break;
                case ManualSwap when topic == Topics.LineMesCmd && !retained: SwapRequest(r, now, manual: true); break;
                case "SWAP_STATUS?": SwapStatusReq(r); break;
                default: break;   // STATE? · LOT_ACTIVATE 등은 MES가 답함
            }
        }
        else if (topic == Topics.AgvEvent)
        {
            _agvSeen = now;
            var name = (p.Str("name") ?? p.Str("event") ?? "").ToUpperInvariant();
            using var t = Db.BeginWrite();
            if (name == ReqNames.AgvReceiptResult)
            {
                if (!retained) HandleVehicleReceipt(t, p, now);
            }
            else if (name == ManualDone)
            {
                if (!retained) FinishVehicleRecovery(t, p, now);
            }
            else if (Record(t, topic, "AGV_" + name, p, now)) OnAgvEvent(t, name, p, now);
            t.Commit();
        }
        else if (topic == Topics.AgvState)
        {
            AgvState = p;
            if (!retained)
            {   // R6-12: 브로커가 다시 보내 준 옛 상태(유지 메시지)는 '방금 받은 최신 상태'로 치지 않음 → 차량이 새로 보내야 재개 대조
                _agvSeen = now;
                _agvStateAt = now;
            }
            else _agvStateAt = null;
        }
        else if (topic == Topics.LineRunState) OnLineRunState(p, retained);
        else if (topic == Topics.AgvDispatchCmd && !retained) OnCmd(p, now);
        else if (topic == Topics.LineAgvDockReply && !retained) OnDockReply(p, now);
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
    /// <summary>R1에 교체 진행 보고: agv/line/reply (jobId·cmdId·stage + 예전 이름 swapId·step). R1이 옮길 때까지 mes/line/reply 에도</summary>
    private void Reply(string type, params (string K, JsonNode? V)[] kv)
    {
        var o = new JsonObject { ["type"] = type };
        foreach (var (k, v) in kv) o[k] = v;
        void Mirror(string from, string to) { if (o[to] == null && o.ContainsKey(from)) o[to] = o[from]?.DeepClone(); }
        Mirror("swapId", "jobId"); Mirror("reqId", "cmdId");
        if (type == "SWAP_PROGRESS") Mirror("step", "stage");
        o["ts"] = Fmt.IsoMs(Now);
        o["from"] = "agv-dispatcher";
        Later(Topics.AgvLineReply, o);
        if (O.Compat.SwapOnMesTopic) Later(Topics.MesLineReply, o.DeepClone());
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
            ["online"] = true, ["agv_state"] = AgvStateCode(), ["paused"] = Paused, ["pause_reason"] = PauseReason, ["resume_wait"] = _resume != null, ["active"] = active, ["queue"] = queue,
            ["agv"] = AgvState.DeepClone(), ["ts"] = Fmt.IsoMs(Now),
        };
    }

    /// <summary>바뀌었으면 바로, 아니면 5초마다 (MES가 '살아 있음'으로 봄)</summary>
    private void PublishState(bool force)
    {
        var s = StateBody();
        var sig = $"{s["agv_state"]}|{s["paused"]}|{s["pause_reason"]}|{s["resume_wait"]}|{s["active"]}|{s["queue"]}";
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
                // R7 PR #24 검토 (2026-11-19): MES가 A/B 도크로 직접 보내는 교환(웹 버튼·자동)은 가짜 장치 시험에서만. 실제 교체는 R1 SWAP_REQUEST로
                if (!O.TestMode) { Fail("TEST_ONLY", "MES 직접 교환은 시험 설정(TestMode)에서만 — 실제 교체는 R1 교체 요청으로"); break; }
                if (LineStopActive) { Fail("LINE_STOPPED", "라인 운전 정지 중에는 새 교체를 요청할 수 없음"); break; }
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
                var code = p.Str("pallet");
                if (code != null && t.Scalar<bool>("SELECT EXISTS(SELECT 1 FROM agv_tasks WHERE status IN @Open AND (full_pallet=@code OR spare_pallet=@code))", new { code, Open }))
                {
                    Fail("PALLET_IN_SWAP", "교환 작업에 사용 중인 팔레트는 반납할 수 없습니다.");
                    break;
                }
                var pal = ReturnPallet(t, code, p.Str("dock")?.ToUpperInvariant(), now);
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
            {
                using var t = Db.BeginWrite();
                Pause(t, "WPF");
                t.Commit();
                SendPauseResume("PAUSE", by);
                Ok("AGV 배차 일시정지 — 새 작업·재전송을 보내지 않음");
                Event("task", ("text", $"AGV 배차 일시정지 ({by})"));
                break;
            }
            case "RESUME":
            {
                if (!MqttConnected)
                {
                    Fail("MQTT_DISCONNECTED", "브로커에 다시 연결된 뒤 재개를 요청하세요");
                    break;
                }
                using (var t0 = Db.BeginWrite())
                {   // R1 회신 (2026-11-19·20): 차량이 작업 중(ACK 뒤)이면 위치·마지막 단계를 확인하고 R1 새 허가를 받은 뒤에만 재개
                    if (t0.One<AgvTask>("SELECT * FROM agv_tasks WHERE status='SENT' AND line_hold='CHECK' ORDER BY id LIMIT 1") is { } check)
                    {
                        StartVehicleReceiptCheck(check, now);
                        t0.Commit();
                        Ok($"차량 명령 {check.CmdId} 수신 확인 중 — 확인 전에는 도크 예약 유지");
                        break;
                    }
                    var busy = !Paused ? null : t0.One<AgvTask>("SELECT * FROM agv_tasks WHERE status IN ('ACKED','RUNNING') ORDER BY id LIMIT 1");
                    if (busy != null)
                    {
                        if (O.Agv.UseV4Docks && busy.ReceiptEpoch != null)
                        {
                            Fail("VEHICLE_RECOVERY_REQUIRED", "v4에서 위치를 확인하고 MES 팔레트 화면에서 수동 교체 완료를 확인하세요.");
                            break;
                        }
                        var res = ResumeInFlight(t0, busy, p.Str("dockPosition")?.ToUpperInvariant(), now);
                        t0.Commit();
                        if (res.Ok) Ok(res.Msg); else Fail(res.Reason!, res.Msg);
                        Event("task", ("text", $"AGV 재개 요청 ({by}): {res.Msg}"));
                        break;
                    }
                }
                var why = PauseReason;
                Paused = false;
                PauseReason = null;
                if ((why == "WPF" || O.Agv.UseV4Docks) && MqttConnected) SendPauseResume("RESUME", by);
                using var t = Db.BeginWrite();
                ClearPermits(t);   // 재개 뒤 도크에 들어갈 때는 새 허가
                // 보내 놓고 ACK를 못 받은 작업은 지금부터 다시 ACK를 기다림 (재전송은 그 뒤 1회)
                t.Exec("UPDATE agv_tasks SET sent_at=@now WHERE status='SENT'", new { now });
                t.Exec("UPDATE alarms SET cleared_at=@now WHERE code='AGV_NEED_CHECK' AND cleared_at IS NULL", new { now });
                PumpAgv(t);   // 기다리던 작업 다시 시도
                t.Commit();
                Ok("AGV 배차 다시 시작");
                Event("task", ("text", $"AGV 배차 다시 시작 ({by})"));
                break;
            }
            case ConfirmComplete:
                var recovery = ConfirmVehicleRecovery(p, now);
                if (recovery.Ok) Ok(recovery.Msg!); else Fail("RECOVERY_UNCONFIRMED", recovery.Msg!);
                break;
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
    private void SendPauseResume(string cmd, string by)
    {
        var body = new JsonObject { ["id"] = $"AP-{Now:yyMMddHHmmssfff}", ["cmd"] = cmd, ["by"] = by, ["ts"] = Fmt.IsoMs(Now) };
        if (cmd == "RESUME") QueueResume(body, Volatile.Read(ref _resumeGeneration));
        else Later(Topics.AgvCmd, body);
    }

    private void QueueResume(JsonObject body, long generation, Func<bool>? confirmVehicle = null) =>
        Later(Topics.AgvCmd, body, isCurrent: () => MqttConnected && !Paused
            && generation == Volatile.Read(ref _resumeGeneration) && (confirmVehicle?.Invoke() ?? true));

    /// <summary>작업 중 재개 (R6 회신 2026-11-19 2절). 작업자가 고른 위치 + 차량 agv/state(jobId·30초 이내·lastStep)가 배차 기록과 맞으면
    /// 같은 jobId·dock, 새 requestId로 DOCK_ACCESS_REQUEST(resume:true, dockPosition). 허가가 오면 agv/cmd RESUME. 그 전까지 일시정지 유지</summary>
    private (bool Ok, string? Reason, string Msg) ResumeInFlight(Tx t, AgvTask task, string? pos, DateTime now)
    {
        var job = JobOf(task);
        if (pos is not ("INSIDE" or "OUTSIDE"))
        {
            _resume = null;
            Reply("SWAP_PROGRESS", ("swapId", job), ("dock", task.Dock), ("step", "PAUSED"), ("dockPosition", "UNKNOWN"));
            return (false, "NEED_DOCK_POSITION", "차량 위치(도크 안/밖)를 골라야 재개할 수 있음");
        }
        if (ResumeStateProblem(task, now) is { } problem)
        {
            CancelResume(task, pos, problem);
            return (false, "DOCK_STATE_UNCONFIRMED", $"재개 보류: {problem}");
        }
        _resume = (task.Id, pos, Volatile.Read(ref _resumeGeneration));
        RequestDock(t, task, resume: pos);
        return (true, null, $"위치 {(pos == "INSIDE" ? "도크 안" : "도크 밖")} 확인 → R1 재개 허가 요청 ({task.PermitReq})");
    }

    private string? ResumeStateProblem(AgvTask task, DateTime now)
    {
        if (_agvStateAt is not { } at || (now - at).TotalSeconds > O.Agv.ResumeStateMaxAgeS)
            return $"차량 상태를 {O.Agv.ResumeStateMaxAgeS:0}s 안에 못 받음";
        if (AgvState.Str("jobId") != JobOf(task)) return "현재 차량 작업이 배차 기록과 다름";
        if (AgvState.Str("dock") is { } dock && !dock.Equals(task.Dock, StringComparison.OrdinalIgnoreCase))
            return "현재 차량 도크가 배차 기록과 다름";
        var step = task.Step ?? "ACK";
        return AgvState.Str("lastStep")?.ToUpperInvariant() == step ? null : $"차량 마지막 단계가 배차 기록 {step}과 다름";
    }

    private void CancelResume(AgvTask task, string pos, string problem)
    {
        _resume = null;
        Reply("SWAP_PROGRESS", ("swapId", JobOf(task)), ("dock", task.Dock), ("step", "PAUSED"),
            ("dockPosition", pos), ("reason", "DOCK_STATE_UNCONFIRMED"));
        TaskEvent(task, "RESUME_UNCONFIRMED", $"재개 보류: {problem}");
    }

    /// <summary>R1 재개 허가 받음 → 일시정지 풀고 차량에 agv/cmd RESUME (같은 배차 번호·jobId·dock). 차량은 lastStep 다음 단계부터</summary>
    private void ResumeGranted(Tx t, AgvTask task, DateTime now, string pos, long generation)
    {
        _resume = null;
        Paused = false;
        PauseReason = null;
        QueueResume(new JsonObject { ["id"] = task.CmdId, ["cmd"] = "RESUME", ["jobId"] = JobOf(task), ["dock"] = task.Dock, ["ts"] = Fmt.IsoMs(now) },
            generation, () => ConfirmQueuedResume(task.Id, pos));
        ClearPermits(t);
        t.Exec("UPDATE alarms SET cleared_at=@now WHERE code IN ('AGV_NEED_CHECK','AGV_DOCK_WAIT') AND cleared_at IS NULL", new { now });
        Event("task", ("text", $"AGV 재개 허가 → {task.CmdId} 이어서 진행"));
        PumpAgv(t);
    }

    // ───────────────────────── R1 교체 요청 ─────────────────────────
    private void SwapRequest(JsonObject p, DateTime now, bool manual, bool canReoffer = false)
    {
        var swapId = JobIdOf(p);
        var dock = p.Str("dock")?.ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(swapId)) { Reply("SWAP_ERR", ("swapId", null), ("dock", dock), ("reason", "MISSING_JOB_ID")); return; }
        using var t = Db.BeginWrite();
        Record(t, Topics.LineMesCmd, manual ? ManualSwap : "SWAP_REQUEST", p, now);
        var old = t.One<AgvTask>("SELECT * FROM agv_tasks WHERE req_id=@swapId ORDER BY id DESC LIMIT 1", new { swapId });
        void Reject(string reason)
        {
            if (manual)
            {
                // 이미 거절했다고 응답한 작업이 상태 변화 뒤 재전송만으로 출발하지 않도록 저장한다.
                t.Exec("""
                    INSERT INTO agv_tasks(cmd_id,cmd,dock,trigger_src,status,error,created_at,done_at,req_id)
                    VALUES(@cmdId,'SWAP',@dock,@trigger,'ERR',@reason,@now,@now,@swapId)
                    """, new { cmdId = NextCmdId(), dock = dock ?? "", trigger = ManualSwap, reason, now, swapId });
                _changed = true;
            }
            Reply("SWAP_ERR", ("swapId", swapId), ("dock", dock), ("reason", reason));
        }
        if (old != null)
        {
            if ((manual || dock != null) && (dock ?? "") != old.Dock)
                Reply("SWAP_ERR", ("swapId", swapId), ("dock", dock), ("reason", "JOB_ID_DOCK_MISMATCH"), ("jobDock", old.Dock));
            else if ((old.TriggerSrc == ManualSwap) != manual)
                Reply("SWAP_ERR", ("swapId", swapId), ("dock", dock), ("reason", "JOB_ID_TYPE_MISMATCH"));
            else if (!manual && canReoffer && !LineStopActive && old.LineHold is ("HELD" or "REOFFERED"))
            {
                t.Exec("UPDATE agv_tasks SET line_hold='REOFFERED' WHERE id=@Id", old);
                if (old.ReleaseReq == null || old.Permit == "RELEASED")
                {
                    RequeueHeldSwap(t, old);
                    PumpAgv(t);
                }
                SwapStatus(t.One<AgvTask>("SELECT * FROM agv_tasks WHERE id=@Id", old)!, again: true);
            }
            else SwapStatus(old, again: true);
        }
        else if (LineStopActive)
        {
            if (manual) Reject("LINE_STOPPED");
        }
        else if (O.Line.Kind(dock) != "LINE")
            Reject("INVALID_DOCK");
        else if (!O.Agv.Enabled)
            Reject("AGV_NOT_CONFIGURED");
        else
        {
            var open = OpenSwap(t, dock!);
            if (open != null && (manual || open.TriggerSrc == ManualSwap))
                Reject("DOCK_SWAP_IN_PROGRESS");
            else if (manual && !t.Scalar<bool>("SELECT EXISTS(SELECT 1 FROM pallets WHERE dock=@dock AND status IN ('FILLING','FULL'))", new { dock }))
                Reject("NO_PALLET_AT_DOCK");
            else
            {
                // 수동 교환은 원판 수와 적재 상태를 그대로 두고, 실제 반출이 끝나면 기존 재고 흐름으로 이동한다.
                if (!manual && t.Exec("UPDATE pallets SET status='FULL', updated_at=@now WHERE dock=@dock AND status='FILLING'", new { now, dock }) > 0)
                    _changed = true;
                DispatchSwap(t, dock!, manual ? ManualSwap : "R1", swapId);
            }
        }
        t.Commit();
    }

    /// <summary>SWAP_STATUS?로 기존 작업만 조회한다.</summary>
    private void SwapStatusReq(JsonObject p)
    {
        var swapId = JobIdOf(p);
        var dock = p.Str("dock")?.ToUpperInvariant();
        using var t = Db.Begin();
        var task = swapId == null ? null : t.One<AgvTask>("SELECT * FROM agv_tasks WHERE req_id=@swapId ORDER BY id DESC LIMIT 1", new { swapId });
        if (task == null)
            Reply("SWAP_ERR", ("swapId", swapId), ("dock", dock), ("reason", "UNKNOWN_JOB"));
        else if (dock != null && task.Dock != dock)
            Reply("SWAP_ERR", ("swapId", swapId), ("dock", dock), ("reason", "JOB_ID_DOCK_MISMATCH"), ("jobDock", task.Dock));
        else SwapStatus(task, again: true);
    }

    private static string SwapIdOf(AgvTask task) => task.ReqId ?? task.CmdId;

    private void SwapStatus(AgvTask task, bool again)
    {
        var id = SwapIdOf(task);
        switch (task.Status)
        {
            case "DONE": Reply("SWAP_DONE", ("swapId", id), ("dock", task.Dock), ("fullRemoved", true), ("emptyPlaced", true), ("newPallet", task.SparePallet)); break;
            case "ERR": Reply("SWAP_ERR", ("swapId", id), ("dock", task.Dock), ("reason", SwapErrReason(task)), ("detail", task.Error), ("lastStage", LastStage(task)), ("agvStep", task.Step)); break;
            default:
                Reply("SWAP_ACK", ("swapId", id), ("dock", task.Dock), ("again", again));
                Reply("SWAP_PROGRESS", ("swapId", id), ("dock", task.Dock), ("step", ProgressStep(task)), ("agvStep", task.Step));
                break;
        }
    }

    private string ProgressStep(AgvTask task) => task.Status switch
    {
        "QUEUED" or "SENT" when task.LineHold != null => "PAUSED",
        "QUEUED" or "SENT" or "ACKED" or "RUNNING" when Paused => "PAUSED",
        "RUNNING" when task.ExitLate => "DELAYED",
        "QUEUED" when task.Permit is "REQUESTED" or "DENIED" => "WAITING_DOCK_ACCESS",
        "QUEUED" => "WAITING_AGV",
        "WAIT_SPARE" => "WAITING_EMPTY_PALLET",
        _ when task.FullRemovedAt != null => "FULL_REMOVED",
        _ => "DISPATCHED",
    };

    private static string LastStage(AgvTask task) => task.FullRemovedAt != null ? "FULL_REMOVED" : task.Status == "QUEUED" ? "WAITING_AGV" : "DISPATCHED";

    private static string SwapErrReason(AgvTask task) =>
        task.TriggerSrc == ManualSwap && task.SentAt == null && task.Error is { } rejected ? rejected
        : task.Error?.StartsWith("ACK") == true ? "AGV_NO_RESPONSE"
        : task.FullRemovedAt != null ? "EMPTY_PLACEMENT_FAILED" : "FULL_REMOVAL_FAILED";

    // ───────────────────────── 배차 ─────────────────────────
    private static AgvTask? OpenSwap(Tx t, string dock) =>
        t.One<AgvTask>("SELECT * FROM agv_tasks WHERE dock=@dock AND status IN @Open", new { dock, Open });

    /// <summary>배차 요청 → 대기열. AGV는 1대 → 한 번에 한 작업만 보내고 나머지는 QUEUED (예비 팔레트 이중 배정 방지).</summary>
    private AgvTask DispatchSwap(Tx t, string dock, string trigger, string? reqId = null)
    {
        var open = OpenSwap(t, dock);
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
        var how = trigger switch { "AUTO" => "자동", "R1" => $"R1 {reqId}", ManualSwap => $"R1 수동 {reqId}", _ => "버튼" };
        TaskEvent(task, null, $"AGV 배차 요청 {task.CmdId} ({how}) 도크 {dock} {task.FullPallet}");
        if (reqId != null) Reply("SWAP_ACK", ("swapId", reqId), ("dock", dock), ("cmdId", task.CmdId), ("fullPallet", task.FullPallet));
        PumpAgv(t);
        var cur = t.One<AgvTask>("SELECT * FROM agv_tasks WHERE id=@Id", task)!;
        if (cur.Status == "QUEUED" && reqId != null && cur.Permit == null)   // AGV가 다른 도크 교환 중 (또는 일시정지). 도크 허가 대기는 RequestDock이 이미 알림
            Reply("SWAP_PROGRESS", ("swapId", reqId), ("dock", dock), ("step", ProgressStep(cur)));
        return cur;
    }

    /// <summary>AGV가 비어 있고 일시정지가 아니면 대기열 맨 앞 작업에 예비 팔레트를 정해 보냄</summary>
    private void PumpAgv(Tx t)
    {
        if (Paused || LineStopActive) return;
        if (t.Scalar<long?>("SELECT id FROM agv_tasks WHERE status IN @Active LIMIT 1", new { Active }) != null) return;
        var task = t.One<AgvTask>("SELECT * FROM agv_tasks WHERE status IN ('QUEUED','WAIT_SPARE') AND line_hold IS NULL ORDER BY id LIMIT 1");
        if (task == null) return;
        if (O.Agv.UseV4Docks && (AgvState.Str("state") != "IDLE" || VehicleEpoch(Now) == null)) return;
        var outDock = OutDockFor(task.Dock);
        if (O.Agv.UseV4Docks && (O.Line.Kind(outDock) != "OUT" || t.Scalar<bool>("SELECT EXISTS(SELECT 1 FROM pallets WHERE dock=@outDock)", new { outDock })))
        {
            if (task.Step != "WAIT_OUT")
            {
                t.Exec("UPDATE agv_tasks SET step='WAIT_OUT' WHERE id=@Id", task);
                if (task.ReqId != null) Reply("SWAP_PROGRESS", ("swapId", task.ReqId), ("dock", task.Dock), ("step", "WAITING_OUT_SPACE"));
                TaskEvent(task, "WAIT_OUT", $"반출 도크 {outDock} 설정 또는 빈 자리 확인 필요");
                _changed = true;
            }
            return;
        }
        var spare = AgvSpareInventory.Next(t, O.Line, O.Agv.UseV4Docks ? (task.Dock == "A" ? "S1" : "S2") : null);
        if (spare == null)
        {
            if (task.Status != "WAIT_SPARE")
            {
                t.Exec("UPDATE agv_tasks SET status='WAIT_SPARE' WHERE id=@Id", task);
                if (task.ReqId != null) Reply("SWAP_PROGRESS", ("swapId", task.ReqId), ("dock", task.Dock), ("step", "WAITING_EMPTY_PALLET"));
                RaiseAlarm(t, "AGV_NO_SPARE", "WARN", $"도크 {task.Dock} 교환 대기: 예비 빈 팔레트 없음 → 반출된 팔레트를 비워 반납하세요");
            }
        }
        else if ((DockPermitOn || task.TriggerSrc == ManualSwap) && task.Permit != "GRANTED")
        {   // 예비 팔레트는 있음 → 도크에 들어가기 전에 R1 허가부터 (허가 동안 R1은 그 구역 로봇 작업을 보류하므로, 예비가 없을 때는 묻지 않음)
            RequestDock(t, task);
            return;
        }
        else
        {
            task.SparePallet = spare.Code; task.SpareDock = spare.Dock;
            t.Exec("UPDATE pallets SET status='RESERVED' WHERE id=@Id", spare);   // 다른 작업이 같은 예비를 고르지 못하게
            SendAgv(t, task, Now, first: true);
            if (task.ReqId != null)
                Reply("SWAP_PROGRESS", ("swapId", task.ReqId), ("dock", task.Dock), ("step", "DISPATCHED"),
                    ("fullPallet", task.FullPallet), ("emptyPallet", task.SparePallet), ("emptyFrom", task.SpareDock));
            task.Status = "SENT";
            TaskEvent(task, "SENT", $"AGV {task.CmdId} 출발: {task.FullPallet}→{outDock}, {task.SparePallet}({task.SpareDock})→{task.Dock}");
        }
        _changed = true;
    }

    private string OutDockFor(string dock) => O.Agv.UseV4Docks ? (dock == "A" ? "OUT1" : "OUT2") : O.Line.OutDock;

    private string? VehicleEpoch(DateTime now) =>
        _agvStateAt is { } at && (now - at).TotalSeconds <= O.Agv.ResumeStateMaxAgeS
        && AgvState.Str("receiptEpoch") is { Length: 32 } epoch && Guid.TryParseExact(epoch, "N", out _) ? epoch : null;

    private void SendAgv(Tx t, AgvTask task, DateTime now, bool first = false)
    {
        var generation = _lineStopGeneration;
        var receiptEpoch = first ? VehicleEpoch(now) : task.ReceiptEpoch;
        var command = new JsonObject   // JsonObject: 칸 이름을 그대로 (익명 객체는 jobId가 job_id로 바뀜)
        {
            ["id"] = task.CmdId, ["cmd"] = task.Cmd, ["jobId"] = JobOf(task), ["dock"] = task.Dock, ["pallet"] = task.FullPallet, ["out"] = OutDockFor(task.Dock),
            ["spare"] = task.SparePallet, ["spare_dock"] = task.SpareDock, ["ts"] = Fmt.IsoMs(now),
        };
        if (receiptEpoch != null) command["receiptEpoch"] = receiptEpoch;
        Later(Topics.AgvCmd, command, isCurrent: () => generation == _lineStopGeneration);
        t.Exec("""
            UPDATE agv_tasks SET status='SENT', sent_at=@now, spare_pallet=@SparePallet,
                spare_dock=@SpareDock, retries=@Retries, receipt_epoch=@receiptEpoch, step=CASE WHEN @first=1 THEN NULL ELSE step END,
                dispatch_pending=CASE WHEN @first=1 THEN 1 ELSE dispatch_pending END WHERE id=@Id
            """, new { now, first, receiptEpoch, task.SparePallet, task.SpareDock, task.Retries, task.Id });
    }

    // ───────────────────────── 일시정지 · R1 도크 사용 허가 ─────────────────────────
    private void Pause(Tx t, string why)
    {
        Interlocked.Increment(ref _resumeGeneration);
        _resume = null;
        Paused = true;
        PauseReason = why;
        ClearPermits(t);
        // 작업 중인 차량이 있으면 R1에 PAUSED (위치는 작업자 확인 전이라 UNKNOWN) → R1은 예약 유지
        foreach (var x in t.Q<AgvTask>("SELECT * FROM agv_tasks WHERE status IN ('SENT','ACKED','RUNNING')"))
            Reply("SWAP_PROGRESS", ("swapId", JobOf(x)), ("dock", x.Dock), ("step", "PAUSED"), ("dockPosition", "UNKNOWN"));
    }

    /// <summary>아직 출발 안 한 작업의 도크 허가를 버림 → 다시 들어갈 때 새 허가 (R1 도크 허가 협의안: 새로 진입할 때는 새 허가)</summary>
    private void ClearPermits(Tx t)
    {
        if (t.Exec("UPDATE agv_tasks SET permit=NULL WHERE status IN ('QUEUED','WAIT_SPARE') AND line_hold IS NULL AND permit IS NOT NULL") > 0) _changed = true;
    }

    /// <summary>R1에 보내는 교체 작업 ID: R1이 준 jobId, 없으면(시험용 MES 직접 교환) 배차 번호</summary>
    private static string JobOf(AgvTask task) => task.ReqId ?? task.CmdId;

    /// <summary>agv/line/dock/request DOCK_ACCESS_REQUEST. 응답이 없거나 거절되면 DockRetryS(5초, R1 회신) 뒤 같은 jobId·새 요청 ID(dock-swap-009-2)로 다시.
    /// 허가는 교체 작업 하나에 한 번: 만재 반출 뒤 빈 팔레트를 놓으러 다시 들어갈 때도 같은 허가를 씀 (R1 회신 2026-11-19)</summary>
    private void RequestDock(Tx t, AgvTask task, string? resume = null)
    {
        if (LineStopActive && resume == null) return;
        var now = Now;
        if (resume == null && task.Permit is "REQUESTED" or "DENIED" && task.PermitAt is { } at && (now - at).TotalSeconds < O.Agv.DockRetryS) return;
        var job = JobOf(task);
        var last = task.PermitReq;
        var n = (last != null && int.TryParse(last[(last.LastIndexOf('-') + 1)..], out var k) ? k : 0) + 1;
        var rid = $"dock-{job}-{n}";
        var first = task.Permit == null && resume == null;
        t.Exec("UPDATE agv_tasks SET permit='REQUESTED', permit_req=@rid, permit_at=@now WHERE id=@Id", new { rid, now, task.Id });
        task.Permit = "REQUESTED"; task.PermitReq = rid; task.PermitAt = now;
        var req = new JsonObject { ["type"] = ReqNames.DockAccessRequest, ["requestId"] = rid, ["jobId"] = job, ["dock"] = task.Dock };
        if (resume != null) { req["resume"] = true; req["dockPosition"] = resume; }   // 작업 중 재개 (R1 회신안)
        req["ts"] = Fmt.IsoMs(now);
        var generation = _lineStopGeneration;
        Later(Topics.AgvLineDockRequest, req, isCurrent: resume == null
            ? () => !LineStopActive && generation == _lineStopGeneration && RecordDockRequestPublishStart(task.Id, rid) : null);
        if (first)
        {
            if (task.ReqId != null) Reply("SWAP_PROGRESS", ("swapId", task.ReqId), ("dock", task.Dock), ("step", "WAITING_DOCK_ACCESS"));
            TaskEvent(task, "DOCK_REQUEST", $"도크 {task.Dock} 사용 허가 요청 ({rid})");
        }
        _changed = true;
    }

    /// <summary>line/agv/dock/reply DOCK_ACCESS_RESULT. 마지막으로 보낸 요청 ID·작업·도크가 모두 맞을 때만 반영 (지난 응답은 무시)</summary>
    private void OnDockReply(JsonObject p, DateTime now)
    {
        if (p.Str("type") == ReqNames.DockAccessReleaseResult)
        {
            OnDockReleaseReply(p);
            return;
        }
        if (p.Str("type") is { } type && type != ReqNames.DockAccessResult) return;
        var rid = p.Str("requestId");
        var granted = p.Bool("granted") == true;
        using var t = Db.BeginWrite();
        Record(t, Topics.LineAgvDockReply, granted ? "DOCK_GRANTED" : "DOCK_DENIED", p, now);
        var task = rid == null ? null : t.One<AgvTask>("SELECT * FROM agv_tasks WHERE permit_req=@rid ORDER BY id DESC LIMIT 1", new { rid });
        var dock = p.Str("dock")?.ToUpperInvariant();
        var job = p.Str("jobId");
        if (HandleHeldDockReply(t, task, dock, job, rid, granted))
        {
            t.Commit();
            return;
        }
        if (task != null && task.Status is "ACKED" or "RUNNING"
            && _resume is { } rw && rw.TaskId == task.Id && task.Permit == "REQUESTED"
            && MqttConnected && rw.Generation == Volatile.Read(ref _resumeGeneration)
            && MatchesDockReply(task, dock, job))
        {   // 작업 중 재개 허가 응답
            if (ResumeStateProblem(task, now) is { } problem)
                CancelResume(task, rw.Pos, problem);
            else if (granted)
            {
                t.Exec("UPDATE agv_tasks SET permit='GRANTED', permit_at=@now WHERE id=@Id", new { now, task.Id });
                TaskEvent(task, "DOCK_GRANTED", $"도크 {task.Dock} 재개 허가 ({rid})");
                ResumeGranted(t, task, now, rw.Pos, rw.Generation);
            }
            else
            {
                var why = Trunc(p.Str("reason") ?? "REASON_UNKNOWN", 60);
                t.Exec("UPDATE agv_tasks SET permit='DENIED', permit_at=@now WHERE id=@Id", new { now, task.Id });
                Reply("SWAP_PROGRESS", ("swapId", JobOf(task)), ("dock", task.Dock), ("step", "PAUSED"), ("dockPosition", rw.Pos), ("reason", why));
                TaskEvent(task, "DOCK_DENIED", $"도크 {task.Dock} 재개 허가 거절 ({why}) → {O.Agv.DockRetryS:0}s 뒤 다시 요청");
            }
            _changed = true;
            t.Commit();
            return;
        }
        if (task == null || task.Status is not ("QUEUED" or "WAIT_SPARE") || task.Permit != "REQUESTED"
            || !MatchesDockReply(task, dock, job) || Paused || LineStopActive)
        {   // 지난 요청·끝난 작업·다른 도크의 응답, 또는 일시정지 중 (재개 뒤 새로 요청) → 진입하지 않음
            Event("task", ("event", "DOCK_IGNORED"), ("text", $"도크 허가 응답 {rid} 무시 (현재 요청과 다름{(Paused ? " · 일시정지 중" : "")})"));
            t.Commit();
            return;
        }
        if (granted)
        {
            RememberDockRequest(t, task.Id, rid!, granted: true);
            t.Exec("UPDATE agv_tasks SET permit='GRANTED', permit_at=@now WHERE id=@Id", new { now, task.Id });
            t.Exec("UPDATE alarms SET cleared_at=@now WHERE code='AGV_DOCK_WAIT' AND cleared_at IS NULL", new { now });
            TaskEvent(task, "DOCK_GRANTED", $"도크 {task.Dock} 사용 허가 ({rid})");
            PumpAgv(t);   // 허가 받음 → 출발
        }
        else
        {
            var why = Trunc(p.Str("reason") ?? "REASON_UNKNOWN", 60);
            t.Exec("UPDATE agv_tasks SET permit='DENIED', permit_at=@now WHERE id=@Id", new { now, task.Id });
            if (task.ReqId != null) Reply("SWAP_PROGRESS", ("swapId", task.ReqId), ("dock", task.Dock), ("step", "WAITING_DOCK_ACCESS"), ("reason", why));
            RaiseAlarm(t, "AGV_DOCK_WAIT", "WARN", $"도크 {task.Dock} 사용 허가 거절: {why} → {O.Agv.DockRetryS:0}s 뒤 다시 요청");
            TaskEvent(task, "DOCK_DENIED", $"도크 {task.Dock} 사용 허가 거절 ({why})");
        }
        _changed = true;
        t.Commit();
    }

    private static bool MatchesDockReply(AgvTask task, string? dock, string? job) =>
        task.TriggerSrc == ManualSwap ? dock == task.Dock && job == JobOf(task)
            : (dock == null || dock == task.Dock) && (job == null || job == JobOf(task));

    private void HandleSwapFailure(Tx t, AgvTask task)
    {
        if (task.TriggerSrc == ManualSwap && task.SparePallet != null)
            Pause(t, "SWAP_TEST_FAILED"); // 차량 위치와 예비 팔레트 실제 상태가 확인될 때까지 예약을 보존한다.
        else Unreserve(t, task);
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
        var vJob = p.Str("jobId"); var vDock = p.Str("dock")?.ToUpperInvariant();
        if ((vJob != null && vJob != JobOf(task)) || (vDock != null && vDock != task.Dock) || task.Status is "DONE" or "ERR")
        {   // 다른 교체 건의 보고 · 이미 끝난 작업의 늦은 보고 → 반영하지 않음 (R6 회신 2026-11-19 1절)
            if (task.Status is not ("DONE" or "ERR"))
                RaiseAlarm(t, "AGV_FAIL", "WARN", $"AGV 보고 {task.CmdId} {name}의 jobId·dock({vJob}/{vDock})이 배차 기록({JobOf(task)}/{task.Dock})과 다름 → 무시", autoClear: true);
            Event("task", ("event", name), ("text", $"AGV {task.CmdId} {name} 무시 (작업 불일치 또는 끝난 작업)"));
            return;
        }
        if (task.TriggerSrc == ManualSwap && (vJob != JobOf(task) || task.SentAt == null || task.Permit != "GRANTED" ||
            name == "DONE" && (task.FullRemovedAt == null || task.EmptyPlacedAt == null)))
        {
            Event("task", ("event", name), ("text", $"AGV 수동 교환 {task.CmdId} {name} 무시 (작업 번호·도크 허가·배차 또는 팔레트 교환 단계 미확인)"));
            return;
        }
        if (task.LineHold is "HELD" or "REOFFERED" or "CANCELLED") return;
        if (name == "SWAP_POSITION_UNCONFIRMED")
        {
            if (vJob != JobOf(task) || vDock != task.Dock || !Active.Contains(task.Status)) return;
            t.Exec("""
                UPDATE agv_tasks SET status=CASE WHEN status='SENT' THEN 'ACKED' ELSE status END,
                    line_hold=NULL, error='차량 위치 미확인' WHERE id=@Id
                """, task);
            if (O.Agv.UseV4Docks && task.ReceiptEpoch != null && !Paused) Pause(t, "VEHICLE_CHECK");
            RaiseAlarm(t, "AGV_NEED_CHECK", "WARN", $"{task.CmdId} 차량 위치 미확인 — 도크 및 팔레트 예약 유지");
            Reply("SWAP_PROGRESS", ("swapId", SwapIdOf(task)), ("dock", task.Dock), ("step", "DELAYED"), ("reason", "AGV_POSITION_UNCONFIRMED"));
            _changed = true;
            return;
        }
        if (task.LineHold == "CHECK" && name is ("ACK" or "AT_DOCK" or "LIFTED" or "DROPPED" or "MOVING" or "AT_OUT" or "AT_SPARE" or "DONE"))
            t.Exec("UPDATE agv_tasks SET line_hold=NULL WHERE id=@Id", task);
        else if (task.LineHold == "CHECK") return; // 불확실한 작업은 차량의 수신 근거 없이 실패 처리하거나 예약을 풀지 않는다.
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
                    // 지도에도 바로 반영: AGV 위 → 반출 자리. 반출됨(SHIPPED)·원판 '반출됨'은 교체 완료(AgvDone)에서만
                    if (task.FullPallet != null && t.Exec("""
                            UPDATE pallets SET dock=@out, status=CASE WHEN status='MOVING' THEN 'FULL' ELSE status END, updated_at=@now
                            WHERE code=@FullPallet AND dock IS NULL
                            """, new { @out = OutDockFor(task.Dock), now, task.FullPallet }) > 0)
                        _changed = true;
                    Reply("SWAP_PROGRESS", ("swapId", SwapIdOf(task)), ("dock", task.Dock), ("step", "FULL_REMOVED"));
                }
                if (name == "DROPPED" && task.Step == "AT_DOCK" && task.FullRemovedAt != null && task.EmptyPlacedAt == null)   // 빈 팔레트를 라인 도크에 내려놓음 → 이탈선까지 ExitTimeoutS
                    t.Exec("UPDATE agv_tasks SET empty_placed_at=@now WHERE id=@Id", new { now, task.Id });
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
                HandleSwapFailure(t, task);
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

    /// <summary>교환 완료: 기존 팔레트 → 반출(SHIPPED), 예비 → 라인 도크(FILLING). 실제 원판은 MES가 shipped 알림으로 처리</summary>
    private void AgvDone(Tx t, AgvTask task, DateTime now)
    {
        t.Exec("UPDATE agv_tasks SET status='DONE', step='DONE', done_at=@now WHERE id=@Id", new { now, task.Id });
        if (task.FullPallet != null)
        {
            t.Exec("UPDATE pallets SET dock=@out, status='SHIPPED', trips=trips+1, updated_at=@now WHERE code=@c",
                new { @out = OutDockFor(task.Dock), now, c = task.FullPallet });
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
                // 일시정지 중이거나 브로커에 안 붙어 있으면 재전송·시간 초과 판정을 하지 않음 (재개·재연결 확인 전에 이전 SWAP이 다시 나가지 않게)
                var live = !Paused && MqttConnected;
                RetryDockReleases(t, now);
                RetryVehicleReceiptCheck(t, now);
                RetryVehicleRecovery(t, now);
                if (live && !LineStopActive && (O.Agv.UseV4Docks
                    || t.Q<AgvTask>("SELECT * FROM agv_tasks WHERE status IN ('QUEUED','WAIT_SPARE') AND line_hold IS NULL AND permit IN ('REQUESTED','DENIED')")
                        .Any(x => x.PermitAt is not { } at || (now - at).TotalSeconds >= O.Agv.DockRetryS)))
                    PumpAgv(t);   // 도크 허가 응답 없음 / 거절 → 다시 요청
                foreach (var task in live && !LineStopActive ? t.Q<AgvTask>("SELECT * FROM agv_tasks WHERE status='SENT' AND line_hold IS NULL") : Enumerable.Empty<AgvTask>())
                {
                    if (task.SentAt is not { } sent || (now - sent).TotalSeconds <= O.Agv.AckTimeoutS) continue;
                    if (task.Retries == 0)
                    {
                        task.Retries = 1;
                        SendAgv(t, task, now);
                        TaskEvent(task, "RESEND", $"AGV {task.CmdId} ACK 없음 → 재전송");
                    }
                    else if (task.ReceiptEpoch != null)
                    {
                        t.Exec("UPDATE agv_tasks SET line_hold='CHECK' WHERE id=@Id", task);
                        RaiseAlarm(t, "AGV_NEED_CHECK", "WARN", $"{task.CmdId} 차량 수신 확인 필요 — 도크 및 팔레트 예약 유지");
                        Reply("SWAP_PROGRESS", ("swapId", JobOf(task)), ("dock", task.Dock), ("step", "DELAYED"), ("reason", "AGV_ACK_UNCONFIRMED"));
                        _changed = true;
                    }
                    else
                    {
                        t.Exec("UPDATE agv_tasks SET status='ERR', error='ACK 없음 (재전송 후)', done_at=@now WHERE id=@Id", new { now, task.Id });
                        HandleSwapFailure(t, task);
                        RaiseAlarm(t, "AGV_COMM_LOST", "ALARM", $"AGV가 {task.CmdId} 명령에 응답 없음");
                        Reply("SWAP_ERR", ("swapId", SwapIdOf(task)), ("dock", task.Dock), ("reason", "AGV_NO_RESPONSE"), ("lastStage", LastStage(task)), ("agvStep", task.Step));
                        PumpAgv(t);
                    }
                }
                if (_resume is { } rw && MqttConnected)
                {   // 재개 허가 응답 없음 / 거절 → 5초 뒤 같은 jobId·새 requestId (일시정지 중에도)
                    var rt = t.One<AgvTask>("SELECT * FROM agv_tasks WHERE id=@TaskId", new { rw.TaskId });
                    if (rt == null || rt.Status is not ("ACKED" or "RUNNING") || rw.Generation != Volatile.Read(ref _resumeGeneration)) _resume = null;
                    else if (ResumeStateProblem(rt, now) is { } problem) CancelResume(rt, rw.Pos, problem);
                    else if (rt.PermitAt is not { } pa || (now - pa).TotalSeconds >= O.Agv.DockRetryS) RequestDock(t, rt, resume: rw.Pos);
                }
                foreach (var task in live ? t.Q<AgvTask>("SELECT * FROM agv_tasks WHERE status='RUNNING' AND empty_placed_at IS NOT NULL AND exit_late=0") : Enumerable.Empty<AgvTask>())
                {   // 빈 팔레트는 놓았는데 이탈선(DONE)에 아직 못 감 → R1은 예약 유지 (SWAP_DONE·SWAP_ERR로 끝내지 않음)
                    if ((now - task.EmptyPlacedAt!.Value).TotalSeconds <= O.Agv.ExitTimeoutS) continue;
                    t.Exec("UPDATE agv_tasks SET exit_late=1 WHERE id=@Id", task);
                    RaiseAlarm(t, "AGV_FAIL", "WARN", $"AGV {task.CmdId} 빈 팔레트 배치 뒤 {O.Agv.ExitTimeoutS:0}s 안에 이탈선 도착(DONE) 없음 — 도크 앞 확인");
                    Reply("SWAP_PROGRESS", ("swapId", SwapIdOf(task)), ("dock", task.Dock), ("step", "DELAYED"), ("reason", "AGV_EXIT_TIMEOUT"), ("agvStep", task.Step));
                }
                foreach (var task in live ? t.Q<AgvTask>("SELECT * FROM agv_tasks WHERE status IN ('ACKED','RUNNING') AND error IS NULL") : Enumerable.Empty<AgvTask>())
                {
                    if (task.SentAt is { } sent && (now - sent).TotalSeconds > O.Agv.TaskTimeoutS)
                    {
                        t.Exec("UPDATE agv_tasks SET error='제한 시간 초과' WHERE id=@Id", task);
                        RaiseAlarm(t, "AGV_FAIL", "ALARM", $"AGV 교환 {task.CmdId}가 {O.Agv.TaskTimeoutS:0}s 안에 끝나지 않음");
                        // 차량이 이미 움직였을 수 있으므로 실패로 끝내지 않고 지연만 알림 (R1은 추가 배차 보류)
                        Reply("SWAP_PROGRESS", ("swapId", SwapIdOf(task)), ("dock", task.Dock), ("step", "DELAYED"), ("reason", "AGV_TASK_TIMEOUT"), ("agvStep", task.Step));
                    }
                }
                t.Commit();
            }
            foreach (var k in _seen.Where(kv => (now - kv.Value.At).TotalMinutes > 10).Select(kv => kv.Key).ToList()) _seen.Remove(k);
            PublishState(force: false);
            return 0;
        });
    }

    /// <summary>R1 도크 허가를 받을지. 허가 생략(DockPermitRequired=false)은 시험 설정(TestMode)에서만 통함 (R7 PR #24 검토)</summary>
    public bool DockPermitOn => O.Agv.DockPermitRequired || !O.TestMode;

    /// <summary>일시정지 중에는 도크 이동을 시작하거나 재개하는 차량 명령을 차단한다.</summary>
    public bool AllowOut(string topic, string payload)
    {
        if (topic != Topics.AgvCmd || (!Paused && !LineStopActive)) return true;
        try
        {
            var cmd = JsonNode.Parse(payload)?["cmd"]?.GetValue<string>() ?? "SWAP";
            return cmd != "SWAP" && (cmd != "RESUME" || !Paused);
        }
        catch { return false; }
    }

    private bool ConfirmQueuedResume(long id, string pos)
    {
        using var t = Db.BeginWrite();
        var task = t.One<AgvTask>("SELECT * FROM agv_tasks WHERE id=@id", new { id });
        if (task == null || task.Status is not ("ACKED" or "RUNNING")) return false;
        if (ResumeStateProblem(task, Now) is not { } problem) return true;
        Pause(t, "WPF");
        CancelResume(task, pos, problem);
        t.Commit();
        PublishState(force: true);
        Flush();
        return false;
    }

    /// <summary>대기열 꺼내기 이후에도 PAUSE 처리와 발행 시작의 순서를 한 곳에서 결정한다.</summary>
    public async Task<bool> PublishIfAllowedAsync(string topic, string payload, Func<bool>? isCurrent, Func<Task> publish)
    {
        Task pending;
        await _gate.WaitAsync();
        try
        {
            lock (_lineStopIngress)
            {
                if (!MqttConnected || !AllowOut(topic, payload) || isCurrent?.Invoke() == false) return false;
                if (topic == Topics.AgvCmd && !RecordSwapPublishStart(payload)) return false;
                pending = publish();
            }
        }
        finally { _gate.Release(); }
        await pending;
        return true;
    }

    /// <summary>브로커에 (다시) 붙었을 때: 상태를 바로 발행 + MES가 팔레트 지도를 다시 읽게.
    /// 처음 연결인데 재시작으로 일시정지돼 있거나, 다시 연결됐는데 끝나지 않은 작업이 있으면 → 일시정지 + '작업 확인 필요' 알람</summary>
    public async Task OnConnectedAsync() => await Locked(() =>
    {
        try { return Reconnected(); }
        finally { MqttConnected = true; }   // 일시정지 판단이 끝난 뒤에야 발행 대기열이 움직임 (Program)
    });

    private int Reconnected()
    {
        _connects++;
        if (_connects > 1)
        {
            _resume = null;
            _agvStateAt = null;
        }
        using var t = Db.BeginWrite();
        var open = t.Scalar<long?>("SELECT COUNT(*) FROM agv_tasks WHERE status IN @Open", new { Open }) ?? 0;
        string? why = null;
        if (_connects == 1 && PauseReason == "RESTART") why = "배차 프로그램이 다시 켜짐";
        else if (_connects > 1 && open > 0 && PauseReason != "WPF") { Pause(t, "RECONNECT"); why = "브로커에 다시 연결됨"; }
        if (why != null)
        {
            RaiseAlarm(t, "AGV_NEED_CHECK", "ALARM", $"{why} — 끝나지 않은 AGV 작업 {open}건. 차량·팔레트 위치를 확인한 뒤 WPF에서 [재개]하세요");
            Event("task", ("text", $"AGV 배차 일시정지: {why} (작업 확인 필요)"));
        }
        t.Commit();
        PublishState(force: true);
        _changed = true;
        return 0;
    }
}
