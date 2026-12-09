// 가짜 라인 + 가짜 AGV: 부품 없이 MES를 시험·시연하기 위한 프로그램.
// 라인 컨트롤러(R1)가 보낼 MQTT 메시지를 신호표 v0.3 순서 + R1↔R6 운전 설계(eventId·runId·저장 확인·교체 요청)대로 흉내 낸다.
//   dotnet run --project tools/WaferMes.FakeLine                       원판 20장, NG 30 %
//   dotnet run --project tools/WaferMes.FakeLine -- --discs 40 --faults --spc-demo --speed 3
//   dotnet run --project tools/WaferMes.FakeLine -- --agv-only         진짜 라인 + 가짜 AGV
// MES가 보내는 명령에도 반응: HOLD_FEED(공급 멈춤) / RELEASE_FEED / HOLD_DISC·RELEASE_DISC(원판 하나) / ALARM_ACK, agv/cmd SWAP.
// AGV 교체(SWAP_REQUEST 응답·agv/cmd)는 배차 프로그램(agv/dispatcher)이 맡으므로 MES와 배차 프로그램을 둘 다 켜고 실행.
// R1처럼: 이벤트마다 eventId → MES의 EVENT_SAVED가 3초 안에 안 오면 같은 ID로 재전송, 시작 때 STATE?, 만재 후 SWAP_REQUEST → SWAP_DONE을 받고 도크 재사용.
// 교체 요청은 line/mes/cmd → 배차 프로그램, 답은 mes/line/reply (R1 회신 2026-11-19: 기존 교체 토픽 유지). 배차 프로그램의 도크 사용 허가 요청(agv/line/dock/request)에는 바로 허가.
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MQTTnet;
using MQTTnet.Protocol;

Console.OutputEncoding = Encoding.UTF8;
var a = Args.Parse(args);
if (a.Help)
{
    Console.WriteLine("""
        가짜 라인 + 가짜 AGV
          --host 127.0.0.1 --port 1883
          --discs 20        처리할 원판 수
          (기본) 스티커 v0.2 정답표대로: 원판 15장(01·02·03·04·09·14·16·18·19·20·23·24·25·26·28)을 돌려 씀
          --random          정답표 대신 무작위 불량 (아래 --pool, --ng 사용)
          --pool 15         --random일 때 원판 개수 (번호 1~N 반복)
          --ng 0.3          --random일 때 NG 비율
          --speed 1         시간 배속 (3이면 3배 빠르게)
          --faults          오류 넣기 (공급 걸림, 검사 실패, 번호 불일치, 마킹 밖, 정비)
          --spc-demo        4·5·6번째에 05·09·13번(모두 D2 불량) → SPC 자동 보류 시연
          --manual-ack      알람을 웹에서 [확인]해야 풀림
          --agv-drop-ack    AGV가 첫 명령을 못 받은 척 (재전송 시연)
          --lose-acks       MES 저장 확인(EVENT_SAVED)을 10 % 못 받은 척 → 같은 ID 재전송 시연
          --no-agv / --agv-only
          --seed 7
        """);
    return;
}
await new FakeLine(a).RunAsync();

sealed class Args
{
    public string Host = "127.0.0.1"; public int Port = 1883; public int Discs = 20, Pool = 15; public double Ng = 0.3, Speed = 1, Gap = 0.8;
    public bool Faults, SpcDemo, Random, ManualAck, AgvDropAck, NoAgv, AgvOnly, Help, LoseAcks; public int? Seed;

    public static Args Parse(string[] v)
    {
        var a = new Args();
        for (var i = 0; i < v.Length; i++)
        {
            string Next() => v[++i];
            switch (v[i])
            {
                case "--host": a.Host = Next(); break;
                case "--port": a.Port = int.Parse(Next()); break;
                case "--discs": a.Discs = int.Parse(Next()); break;
                case "--pool": a.Pool = int.Parse(Next()); break;
                case "--ng": a.Ng = double.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--speed": a.Speed = double.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--gap": a.Gap = double.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--seed": a.Seed = int.Parse(Next()); break;
                case "--faults": a.Faults = true; break;
                case "--spc-demo": a.SpcDemo = true; break;
                case "--random": a.Random = true; break;
                case "--manual-ack": a.ManualAck = true; break;
                case "--agv-drop-ack": a.AgvDropAck = true; break;
                case "--lose-acks": a.LoseAcks = true; break;
                case "--no-agv": a.NoAgv = true; break;
                case "--agv-only": a.AgvOnly = true; break;
                case "-h" or "--help": a.Help = true; break;
            }
        }
        return a;
    }
}

sealed class FakeLine(Args a)
{
    // 다이 중심 (스티커 중심 기준 mm, 위 +y): D1 왼위, D2 오위, D3 오아래, D4 왼아래
    static readonly Dictionary<string, (double X, double Y)> DieC = new() { ["D1"] = (-5.25, 5.25), ["D2"] = (5.25, 5.25), ["D3"] = (5.25, -5.25), ["D4"] = (-5.25, -5.25) };

    // 웨이퍼 모형 스티커 v0.2 정답표: 번호 → D1 D2 D3 D4 불량 (null = 정상)
    const string? ok = null;
    static readonly Dictionary<int, string?[]> Sticker = new()
    {
        [1] = [ok, ok, ok, ok], [2] = [ok, ok, ok, ok], [3] = [ok, ok, ok, ok],
        [4] = ["OPEN", ok, ok, ok], [5] = [ok, "OPEN", ok, ok], [6] = [ok, ok, "OPEN", ok], [7] = [ok, ok, ok, "OPEN"],
        [8] = ["BRIDGE", ok, ok, ok], [9] = [ok, "BRIDGE", ok, ok], [10] = [ok, ok, "BRIDGE", ok], [11] = [ok, ok, ok, "BRIDGE"],
        [12] = ["PAD_MISSING", ok, ok, ok], [13] = [ok, "PAD_MISSING", ok, ok], [14] = [ok, ok, "PAD_MISSING", ok], [15] = [ok, ok, ok, "PAD_MISSING"],
        [16] = ["OPEN", ok, "BRIDGE", ok], [17] = [ok, "PAD_MISSING", ok, "OPEN"], [18] = ["OPEN", "BRIDGE", "PAD_MISSING", "OPEN"],
        [19] = [ok, ok, ok, ok], [20] = [ok, ok, ok, ok], [21] = [ok, "OPEN", "BRIDGE", ok], [22] = ["PAD_MISSING", ok, ok, "BRIDGE"],
        [23] = [ok, ok, ok, ok], [24] = [ok, ok, ok, ok], [25] = [ok, ok, "OPEN", ok], [26] = [ok, ok, ok, ok], [27] = [ok, ok, ok, "PAD_MISSING"], [28] = [ok, ok, ok, ok],
    };
    // 불량 대표 위치 (다이 중심 기준 mm, 위 +y) — 웹 화면 DEFECT_OFF와 같은 값
    static readonly Dictionary<string, (double X, double Y)> DefOff = new() { ["OPEN"] = (-0.7, 0), ["BRIDGE"] = (0.4, 1.3), ["PAD_MISSING"] = (-3.1, -2.5), ["OTHER"] = (0, 0) };
    // 투입 순서 (정상 9장 + 불량 6장). --spc-demo는 4·5·6번째에 D2 불량 3장(05 끊김, 09 브리지, 13 패드 누락)
    static readonly int[] Order = [1, 4, 2, 19, 9, 3, 20, 14, 23, 16, 24, 25, 26, 18, 28];
    static readonly int[] OrderSpc = [1, 2, 3, 5, 9, 13, 19, 20, 4, 23, 14, 24, 16, 26, 18, 28, 25];
    static readonly string[] Types = ["OPEN", "BRIDGE", "PAD_MISSING", "OTHER"];
    static readonly double[] TypeW = [0.38, 0.32, 0.22, 0.08];
    static readonly JsonSerializerOptions JOpt = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All) };

    readonly Random _rng = a.Seed.HasValue ? new Random(a.Seed.Value) : new Random();
    readonly IMqttClient _c = new MqttClientFactory().CreateMqttClient();
    volatile bool _hold, _alarm;
    readonly ConcurrentDictionary<string, JsonObject?> _pallets = new();   // 도크 → 팔레트 (mes/pallets 유지 메시지)
    readonly ConcurrentDictionary<string, int> _slots = new() { ["A"] = 0, ["B"] = 0 };
    string _dock = "A";
    readonly SemaphoreSlim _agvBusy = new(1, 1);
    readonly ConcurrentDictionary<string, (string JobId, string Dock, bool Received)> _agvSeen = new();
    readonly string _receiptEpoch = Guid.NewGuid().ToString("N");
    readonly Dictionary<(string JobId, string Dock), string> _dockPermits = new();
    readonly HashSet<(string JobId, string Dock, string RequestId)> _releasedDockPermits = new();
    bool _ignoreFirstAgv = a.AgvDropAck;
    // R1 흉내: 이벤트 ID · 공정 건 ID · 저장 확인 대기 목록
    int _evSeq, _runSeq, _swapSeq, _reqSeq, _resent, _saved;
    // ID는 프로그램을 다시 켜도 겹치면 안 됨 (겹치면 MES가 "같은 ID에 다른 내용" 충돌로 보고 버림) → 시작 시각을 붙임
    readonly string _boot = DateTime.Now.ToString("MMddHHmmss");
    readonly ConcurrentDictionary<int, string> _runOf = new();
    readonly ConcurrentDictionary<string, (string Topic, string Json, DateTime Sent, int Tries)> _unsaved = new();
    readonly ConcurrentDictionary<string, string> _dockBusy = new();     // 도크 → 교체 작업 ID (SWAP_DONE 전까지 사용 보류)
    volatile int _curNo = -1; volatile string _curStep = ""; volatile int _heldDisc = -1;
    TaskCompletionSource<JsonObject>? _stateWait;

    static string Ts() => DateTime.Now.ToString("yyyy-MM-dd'T'HH:mm:ss.fff");
    Task Sleep(double s) => Task.Delay(TimeSpan.FromSeconds(s / a.Speed));

    async Task Pub(string topic, object payload, bool retain = false)
    {
        var json = payload as string ?? JsonSerializer.Serialize(payload, JOpt);
        await _c.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload(json)
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).WithRetainFlag(retain).Build());
    }

    /// <summary>R1 형식 이벤트: event · eventId · runId · discNo. 보내기 전에 보관 → EVENT_SAVED 받으면 지움 (안 오면 재전송)</summary>
    async Task Ev(string equip, string name, Dictionary<string, object?>? kw = null)
    {
        var eventId = $"evt-line1-{_boot}-{Interlocked.Increment(ref _evSeq)}";
        var p = new Dictionary<string, object?> { ["event"] = name, ["eventId"] = eventId };
        if (kw != null)
            foreach (var (k, v) in kw)
            {
                if (k == "disc" && v is int no)
                {
                    p["discNo"] = no;
                    if (_runOf.TryGetValue(no, out var run)) p["runId"] = run;
                    _curNo = no; _curStep = name;
                }
                else p[k] = v;
            }
        p["equip"] = equip;
        p["ts"] = Ts();
        var topic = "line/mes/event";   // 연동규격 초안: 공정 기록 토픽 하나
        var json = JsonSerializer.Serialize(p, JOpt);
        _unsaved[eventId] = (topic, json, DateTime.Now, 1);
        await Pub(topic, json);
    }

    /// <summary>저장 확인이 3초(배속 반영) 넘게 안 온 이벤트를 같은 ID·같은 내용으로 다시 보냄</summary>
    async Task ResendLoop()
    {
        while (true)
        {
            await Task.Delay(500);
            foreach (var (id, e) in _unsaved)
            {
                if ((DateTime.Now - e.Sent).TotalSeconds < 3.0 / a.Speed) continue;
                if (e.Tries >= 5) { _unsaved.TryRemove(id, out _); Console.WriteLine($"  ✗ {id} 저장 확인 없음 (5회) → 보관만 하고 포기"); continue; }
                _unsaved[id] = (e.Topic, e.Json, DateTime.Now, e.Tries + 1);
                Interlocked.Increment(ref _resent);
                Console.WriteLine($"  ↻ {id} 저장 확인 없음 → 같은 ID로 재전송 ({e.Tries + 1}회째)");
                await Pub(e.Topic, e.Json);
            }
        }
    }

    Task Req(object body) => Pub("line/mes/cmd", body);   // 연동규격 초안: 요청 토픽

    Task State(string equip, string st) => Pub($"line/{equip}/state", new { equip, state = st, ts = Ts() }, retain: true);

    async Task RaiseAlarm(string code, string level = "ALARM", string? equip = null, int? disc = null, string? msg = null, double? autoS = null)
    {
        await Pub("line/alarm", new { code, level, state = "RAISED", equip, disc, msg, ts = Ts() });
        Console.WriteLine($"  {(level == "ALARM" ? "■" : "▲")} {code} {msg}");
        if (level == "ALARM")
        {
            _alarm = true;
            await State("line", "ALARM");
            if (equip != null) await State(equip, "ALARM");
            if (autoS.HasValue && !a.ManualAck) _ = Task.Run(async () => { await Sleep(autoS.Value); await ClearAlarm(code, equip, "가짜 작업자"); });
        }
        else await Pub("line/alarm", new { code, state = "CLEARED", equip, ts = Ts(), by = "auto" });
    }

    async Task ClearAlarm(string code, string? equip, string by)
    {
        await Pub("line/alarm", new { code, state = "CLEARED", equip, by, ts = Ts() });
        _alarm = false;
        await State("line", "RUN");
        if (equip != null) await State(equip, "RUN");
        Console.WriteLine($"  ✓ {code} 해제 ({by})");
    }

    async Task OnMessage(string topic, string body)
    {
        JsonObject p;
        try { p = JsonNode.Parse(body) as JsonObject ?? []; } catch { return; }
        if (topic == "agv/line/dock/request" && !a.AgvOnly)   // --agv-only = 진짜 라인(R1)이 허가함
        {
            var jobId = p["jobId"]?.ToString();
            var dock = p["dock"]?.ToString();
            var requestId = p["requestId"]?.ToString();
            if (jobId == null || dock == null || requestId == null) return;
            var permit = (jobId, dock);
            var request = (jobId, dock, requestId);
            if (p["type"]?.ToString() == "DOCK_ACCESS_RELEASE")
            {
                bool done;
                lock (_dockPermits)
                {
                    done = p["reason"]?.ToString() == "NOT_DISPATCHED" && (_releasedDockPermits.Contains(request)
                        || _dockPermits.GetValueOrDefault(permit) == requestId && _dockPermits.Remove(permit));
                    if (done) _releasedDockPermits.Add(request);
                }
                await Pub("line/agv/dock/reply", new { type = "DOCK_ACCESS_RELEASE_RESULT", requestId, jobId, dock,
                    status = done ? "DONE" : "ERR", reason = done ? null : "PERMIT_MISMATCH" });
            }
            else if (p["type"]?.ToString() == "DOCK_ACCESS_REQUEST")
            {
                bool granted;
                lock (_dockPermits)
                {
                    granted = !_releasedDockPermits.Contains(request);
                    if (granted) _dockPermits[permit] = requestId;
                }
                await Pub("line/agv/dock/reply", new { type = "DOCK_ACCESS_RESULT", requestId, jobId, dock, granted, ts = Ts() });
            }
            return;
        }
        if (topic is "mes/line/reply" or "mes/line/event/result" or "agv/line/reply")
        {
            var type = p["type"]?.ToString();
            if (topic == "agv/line/reply" && type?.StartsWith("SWAP_") == true) return;   // 교체 응답은 mes/line/reply 로 받음 (배차 프로그램은 agv/line/reply 에도 같은 내용을 보냄)
            switch (type)
            {
                case "EVENT_SAVED" or "EVENT_CONFLICT":
                    var eid = p["eventId"]?.ToString() ?? "";
                    if (type == "EVENT_SAVED" && a.LoseAcks && _rng.NextDouble() < 0.1 && p["duplicate"]?.GetValue<bool>() != true)
                    { Console.WriteLine($"  (시험) {eid} 저장 확인을 못 받은 척"); break; }
                    if (_unsaved.TryRemove(eid, out _) && type == "EVENT_SAVED") Interlocked.Increment(ref _saved);
                    if (type == "EVENT_CONFLICT") Console.WriteLine($"  ! {eid} 충돌: {p["reason"]}");
                    break;
                case "EVENT_FAILED": Console.WriteLine($"  ! {p["eventId"]} 저장 실패: {p["reason"]} → 보관 후 재전송"); break;
                case "STATE": _stateWait?.TrySetResult(p); break;
                case "SWAP_ACK": Console.WriteLine($"  ⇄ {p["jobId"]} 접수 — 도크 {p["dock"]} 교체 대기"); break;
                case "SWAP_PROGRESS": Console.WriteLine($"  ⇄ {p["jobId"]} {p["stage"] switch { var x when x?.ToString() == "WAITING_AGV" => "AGV 대기", var x when x?.ToString() == "WAITING_EMPTY_PALLET" => "빈 팔레트 대기", var x when x?.ToString() == "FULL_REMOVED" => "만재 반출 확인", var x when x?.ToString() == "DISPATCHED" => "AGV 출발", var x when x?.ToString() == "WAITING_DOCK_ACCESS" => "도크 허가 대기", var x => x?.ToString() }}"); break;
                case "SWAP_DONE":
                {
                    var dock = p["dock"]?.ToString() ?? "";
                    _dockBusy.TryRemove(dock, out _);
                    _slots[dock] = 0;
                    Console.WriteLine($"  ⇄ {p["jobId"]} 완료 → 도크 {dock} 준비");
                    break;
                }
                case "SWAP_ERR": Console.WriteLine($"  ✗ {p["jobId"]} 교체 실패: {p["reason"]} — 도크 {p["dock"]} 사용 보류"); break;
            }
            return;
        }
        if (topic == "mes/pallets")
        {
            if (p["docks"] is JsonArray docks)
                foreach (var d in docks.OfType<JsonObject>())
                {
                    var dock = d["dock"]!.GetValue<string>();
                    var pal = d["pallet"] as JsonObject;
                    _pallets[dock] = pal?.DeepClone().AsObject();
                    if (dock is "A" or "B" && pal?["status"]?.GetValue<string>() == "FILLING" && pal["filled"]?.GetValue<int>() == 0) _slots[dock] = 0;
                }
            return;
        }
        if (topic == "mes/line/cmd" && !a.AgvOnly)
        {
            var cmdId = p["cmdId"]?.ToString() ?? p["id"]?.ToString(); var cmd = p["cmd"]?.ToString();
            await Pub("line/mes/cmd/result", new { cmdId, result = "ACK", ts = Ts() });
            if (cmd == "HOLD_DISC")
            {   // 원판의 지금 단계를 보고 판단: 받침 도착 전 → 적용(받침에서 멈춤), 로봇이 집은 뒤 → 동작 중, 라인에 없음 → 이미 끝남
                var no = p["discNo"]?.GetValue<int>() ?? -1;
                string result, step = "";
                if (no != _curNo) result = "ALREADY_FINISHED";
                else if (_curStep is "PICK_OK" or "PICK_NG" or "GRIPPED" or "LIFTED" or "CLEAR_STATION" or "RELEASED" or "SLOT_VERIFIED"
                         or "CLEAR_AUX" or "AUX_AT_MARK" or "MARK_MEASURED" or "MARK_DOT" or "MARK_RESULT") { result = "IN_MOTION"; step = _curStep; }
                else { result = "HOLD_APPLIED"; step = _curStep; _heldDisc = no; }
                Console.WriteLine($"  ⏸ MES {no}번 원판 보류 요청 → {result} {step}");
                await Pub("line/mes/cmd/result", new { cmdId, result, step, discNo = no, ts = Ts() });
                return;
            }
            if (cmd == "RELEASE_DISC") { _heldDisc = -1; Console.WriteLine($"  ▶ {p["discNo"]}번 원판 보류 해제"); await Pub("line/mes/cmd/result", new { cmdId, result = "DONE", ts = Ts() }); return; }
            switch (cmd)
            {
                case "HOLD_FEED": _hold = true; await State("feeder", "IDLE"); Console.WriteLine($"  ⏸ MES 공급 보류: {p["reason"]}");
                    await Pub("line/mes/cmd/result", new { cmdId, result = "HOLD_APPLIED", step = "FEED", ts = Ts() }); return;
                case "RELEASE_FEED": _hold = false; await State("feeder", "RUN"); Console.WriteLine("  ▶ MES 공급 재개"); break;
                case "ALARM_ACK": await ClearAlarm(p["code"]?.ToString() ?? "", null, p["by"]?.ToString() ?? "web"); break;
            }
            await Pub("line/mes/cmd/result", new { cmdId, result = "DONE", ts = Ts() });
        }
        if (topic == "agv/cmd" && !a.NoAgv)
        {
            var agvCmd = p["cmd"]?.ToString() ?? "SWAP";
            var id = p["id"]?.ToString();
            var jobId = p["jobId"]?.ToString() ?? "";
            var dock = p["dock"]?.ToString() ?? "";
            if (agvCmd == "SWAP_RECEIPT_QUERY")
            {
                var requestId = p["requestId"]?.ToString();
                if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(requestId) || jobId == "" || dock == "") return;
                var sameEpoch = p["receiptEpoch"]?.ToString() == _receiptEpoch;
                var entry = sameEpoch ? _agvSeen.GetOrAdd(id, (jobId, dock, false)) : _agvSeen.GetValueOrDefault(id);
                var matched = entry.JobId == jobId && entry.Dock == dock;
                var fenced = matched && sameEpoch && !entry.Received;
                await Pub("agv/event", new { id, jobId, dock, requestId, name = "SWAP_RECEIPT_RESULT",
                    status = matched && entry.Received ? "RECEIVED" : fenced ? "NOT_RECEIVED" : "UNKNOWN", fenced, receiptEpoch = _receiptEpoch });
                return;
            }
            if (agvCmd != "SWAP") { Console.WriteLine($"  🚚 AGV {agvCmd} 받음 (가짜 AGV는 기록만)"); return; }   // 배차 프로그램의 PAUSE/RESUME
            if (p["receiptEpoch"] is { } epoch && epoch.ToString() != _receiptEpoch) return;
            if (_ignoreFirstAgv) { _ignoreFirstAgv = false; Console.WriteLine("  (시험) AGV가 첫 명령을 못 받은 척 → MES 재전송 확인"); return; }
            if (string.IsNullOrEmpty(id)) return;
            var first = _agvSeen.TryAdd(id, (jobId, dock, true));
            if (_agvSeen[id] == (jobId, dock, true)) _ = Task.Run(() => AgvSwap(p, first));
        }
    }

    // ── 가짜 AGV ──
    async Task AgvSwap(JsonObject p, bool first)
    {
        string S(string k) => p[k]?.ToString() ?? "";
        var cid = S("id");
        var job = S("jobId");
        await Pub("agv/event", new { id = cid, name = "ACK", jobId = job, dock = S("dock"), ts = Ts() });
        if (!first) return;   // 같은 번호 재전송 → 다시 실행하지 않고 ACK만 (신호표 2절 규칙)
        await _agvBusy.WaitAsync();                  // AGV 1대: 한 번에 한 작업
        try
        {
            await Pub("agv/state", new { state = "BUSY", pos = "출발", battery = 87, ts = Ts(), receiptEpoch = _receiptEpoch }, true);
            Console.WriteLine($"  🚚 AGV {cid} SWAP 도크 {S("dock")}: {S("pallet")} → OUT, {S("spare")}({S("spare_dock")}) → {S("dock")}");
            foreach (var (step, pos, s) in new[]
            {
                ("AT_DOCK", $"도크 {S("dock")}", 3.0), ("LIFTED", $"도크 {S("dock")}", 1.5), ("AT_OUT", "반출 자리", 3.0), ("DROPPED", "반출 자리", 1.5),
                ("AT_SPARE", $"예비 {S("spare_dock")}", 3.0), ("LIFTED", $"예비 {S("spare_dock")}", 1.5), ("AT_DOCK", $"도크 {S("dock")}", 3.0), ("DROPPED", $"도크 {S("dock")}", 1.5),
            })
            {
                await Sleep(s);
                await Pub("agv/event", new { id = cid, name = step, jobId = job, dock = S("dock"), ts = Ts() });
                await Pub("agv/state", new { state = "BUSY", id = cid, jobId = job, lastStep = step, pos, battery = 86, ts = Ts(), receiptEpoch = _receiptEpoch }, true);
            }
            await Pub("agv/event", new { id = cid, name = "DONE", jobId = job, dock = S("dock"), ts = Ts() });
            await Pub("agv/state", new { state = "IDLE", pos = "대기", battery = 85, ts = Ts(), receiptEpoch = _receiptEpoch }, true);
        }
        finally { _agvBusy.Release(); }
        await Sleep(0.8);
        if (!a.AgvOnly)
        {
            // 카메라3가 새 팔레트 확인 → 도크 예약 해제
            await Ev("robot", "PALLET_PRESENT", new() { ["dock"] = S("dock"), ["pallet"] = S("spare") });
            // 가짜 작업자: 반출된 팔레트를 비워 예비 자리에 반납 (실제로는 WPF·웹 버튼)
            _ = Task.Run(async () => { await Sleep(6); await Ev("operator", "PALLET_RETURNED", new() { ["pallet"] = S("pallet") }); });
        }
    }

    // ── 원판 한 장 ──
    List<Dictionary<string, object?>> MakeDies(int idx, int no)
    {
        if (!a.Random && Sticker.TryGetValue(no, out var ans))
            return DieC.Keys.Select((die, i) => ans[i] is { } ty
                ? new Dictionary<string, object?>
                {
                    ["die"] = die, ["status"] = "NG", ["type"] = ty,
                    ["center_mm"] = new[] { Math.Round(DieC[die].X + DefOff[ty].X + U(-0.3, 0.3), 2), Math.Round(DieC[die].Y + DefOff[ty].Y + U(-0.3, 0.3), 2) },
                    ["area_mm2"] = Math.Round(U(0.2, 0.8), 2),
                }
                : new Dictionary<string, object?> { ["die"] = die, ["status"] = "OK" }).ToList();
        var bad = new HashSet<string>();
        var spc = a.SpcDemo && idx is 4 or 5 or 6;
        if (spc) bad.Add("D2");
        else if (_rng.NextDouble() < a.Ng)
            foreach (var d in DieC.Keys.OrderBy(_ => _rng.Next()).Take(_rng.NextDouble() < 0.8 ? 1 : 2)) bad.Add(d);
        return DieC.Select(kv => bad.Contains(kv.Key)
            ? new Dictionary<string, object?>
            {
                ["die"] = kv.Key, ["status"] = "NG", ["type"] = spc ? "BRIDGE" : Pick(),
                ["center_mm"] = new[] { Math.Round(kv.Value.X + U(-2.8, 2.8), 2), Math.Round(kv.Value.Y + U(-2.8, 2.8), 2) },
                ["area_mm2"] = Math.Round(U(0.15, 1.2), 2),
            }
            : new Dictionary<string, object?> { ["die"] = kv.Key, ["status"] = "OK" }).ToList();
    }

    double U(double lo, double hi) => lo + _rng.NextDouble() * (hi - lo);
    double Gauss(double sd) => sd * Math.Sqrt(-2 * Math.Log(1 - _rng.NextDouble())) * Math.Cos(2 * Math.PI * _rng.NextDouble());
    string Pick() { var r = _rng.NextDouble(); for (var i = 0; i < Types.Length; i++) { if ((r -= TypeW[i]) < 0) return Types[i]; } return "OTHER"; }
    static Dictionary<string, object?> D(params (string K, object? V)[] kv) => kv.ToDictionary(x => x.K, x => x.V);

    async Task RunDisc(int idx, int no)
    {
        while (_hold || _alarm) await Task.Delay(200);
        _runOf[no] = $"run-{_boot}-{Interlocked.Increment(ref _runSeq):000}";   // 한 번 투입 = 공정 건 하나 (같은 번호가 다시 오면 새 ID)
        // 1 공급
        if (a.Faults && _rng.NextDouble() < 0.06)
        {
            await RaiseAlarm("FEED_JAM", equip: "feeder", msg: "밀었는데 출구 IR 없음 (1회 재시도 후)", autoS: 6);
            while (_alarm) await Task.Delay(200);
        }
        await Ev("feeder", "EXIT_IR", D(("value", 1)));
        await Sleep(1.2);
        // 2 검사
        string result;
        List<Dictionary<string, object?>> dies = [];
        if (a.Faults && _rng.NextDouble() < 0.05)
        {
            await Ev("inspect", "INSPECT_FAIL", D(("disc", no), ("reason", "기준 마크 5프레임 실패")));
            result = "UNKNOWN";
        }
        else
        {
            dies = MakeDies(idx, no);
            result = dies.Any(d => (string?)d["status"] == "NG") ? "NG" : "OK";
            await Ev("inspect", "INSPECTED", D(("disc", no), ("result", result), ("angle_deg", Math.Round(U(-30, 30), 1)), ("dies", dies)));
        }
        var ngTxt = result == "NG" ? "  [" + string.Join(", ", dies.Where(d => (string?)d["status"] == "NG").Select(d => $"{d["die"]}:{d["type"]}")) + "]" : "";
        Console.WriteLine($"#{idx:00} 원판 {no,2}  {result}{ngTxt}");
        await Sleep(1.5);
        // 3 게이트·받침
        await Ev("gate", "GATE_OPENED", D(("disc", no)));
        await Sleep(1.0);
        if (a.Faults && _rng.NextDouble() < 0.04)
        {
            await Ev("robot", "ID_MISMATCH", D(("disc", no), ("assigned", no), ("read", (no + 17) % 64)));
            await RaiseAlarm("ID_MISMATCH", "WARN", "robot", no, "받침에서 읽은 번호가 대기열과 다름 → UNKNOWN");
            result = "UNKNOWN";
        }
        await Ev("robot", "STATION_ARRIVED", D(("disc", no), ("angle_deg", Math.Round(U(-30, 30), 1))));
        await Sleep(0.6);
        if (_heldDisc == no) { Console.WriteLine($"  ⏸ {no}번 받침에서 대기 (MES 보류)"); while (_heldDisc == no) await Task.Delay(200); }
        // 4 로봇
        if (result == "OK")
        {
            bool Ready(string d) => _slots[d] < 4 && !_dockBusy.ContainsKey(d);
            if (!Ready(_dock))
            {
                var other = _dock == "A" ? "B" : "A";
                if (Ready(other)) _dock = other;
                else
                {
                    Console.WriteLine("  두 팔레트 모두 가득 → 교체 완료(SWAP_DONE) 기다림");
                    while (!Ready("A") && !Ready("B")) await Task.Delay(300);
                    _dock = Ready("A") ? "A" : "B";
                }
            }
            var pal = _pallets.TryGetValue(_dock, out var pj) ? pj?["code"]?.GetValue<string>() : null;
            var slot = _slots[_dock] + 1;
            await Ev("robot", "PICK_OK", D(("disc", no), ("dock", _dock), ("pallet", pal), ("slot", slot)));
            if (a.Faults && _rng.NextDouble() < 0.05) await RaiseAlarm("PICK_FAIL_RETRY", "WARN", "robot", no, "집기 실패 1회 → 재시도");
            foreach (var n in new[] { "GRIPPED", "LIFTED", "CLEAR_STATION" }) { await Sleep(0.6); await Ev("robot", n, D(("disc", no))); }
            await Sleep(1.6); await Ev("robot", "RELEASED", D(("disc", no)));
            await Sleep(0.5);
            _slots[_dock] = slot;
            // CAM3: 칸 점유 + 방향 오차 → "A1" 형식 칸, 허용 범위(±10°) 판정
            var angErr = Math.Round(Gauss(4.5), 1);
            await Ev("robot", "SLOT_VERIFIED", D(("disc", no), ("palletId", pal), ("slot", $"{_dock}{slot}"), ("occupied", true), ("angleDeg", angErr), ("angleErrDeg", angErr), ("angleResult", Math.Abs(angErr) <= 10 ? "OK" : "NG")));
            if (slot >= 4)
            {
                await Sleep(0.3);
                var full = _dock;
                await Ev("robot", "PALLET_FULL", D(("dock", full), ("pallet", pal)));
                Console.WriteLine($"  팔레트 {pal}@{full} 만재");
                _dock = full == "A" ? "B" : "A";
                // 로봇이 도크 작업 구역을 벗어난 뒤 교체 요청
                var swapId = $"swap-{_boot}-{Interlocked.Increment(ref _swapSeq)}";
                _dockBusy[full] = swapId;
                _ = Task.Run(async () => { await Sleep(0.8); await Req(new { cmd = "SWAP_REQUEST", jobId = swapId, dock = full, ts = Ts() }); Console.WriteLine($"  ⇄ SWAP_REQUEST {swapId} {full}"); });   // R1 → 배차 프로그램 (line/mes/cmd)
            }
        }
        else
        {
            await Ev("robot", "PICK_NG", D(("disc", no)));
            foreach (var n in new[] { "GRIPPED", "LIFTED", "CLEAR_STATION" }) { await Sleep(0.6); await Ev("robot", n, D(("disc", no))); }
            await Sleep(1.2); await Ev("robot", "RELEASED", D(("disc", no)));
            await Sleep(0.4); await Ev("robot", "CLEAR_AUX", D(("disc", no)));
            // 5 보조 벨트·마킹
            await Sleep(1.0); await Ev("marking", "AUX_AT_MARK", D(("disc", no)));
            if (result == "NG")
            {
                await Sleep(0.4); await Ev("marking", "MARK_MEASURED", D(("disc", no)));
                var ver = new List<(string, bool, double)>();
                foreach (var d in dies.Where(d => (string?)d["status"] == "NG"))
                {
                    var die = (string)d["die"]!;
                    var (cx, cy) = DieC[die];
                    double ex = Gauss(0.5), ey = Gauss(0.5);
                    if (a.Faults && _rng.NextDouble() < 0.08) ex += 4.5;   // 가끔 다이 밖
                    await Sleep(0.7);
                    await Ev("marking", "MARK_DOT", D(("disc", no), ("die", die), ("x_mm", Math.Round(cx + ex, 2)), ("y_mm", Math.Round(cy + ey, 2))));
                    ver.Add((die, Math.Abs(ex) < 4.1 && Math.Abs(ey) < 4.1, Math.Round(Math.Sqrt(ex * ex + ey * ey), 2)));
                }
                // CAM2가 다이 네모 안에 점이 있는지 다이마다 확인 → MARK_RESULT
                foreach (var (die, inside, err) in ver)
                {
                    await Sleep(0.3);
                    await Ev("marking", "MARK_RESULT", D(("disc", no), ("markRequestId", $"req-{no}"), ("die", die), ("result", inside ? "OK" : "OUTSIDE"), ("err_mm", err), ("source", "CAM2")));
                }
            }
            else await Ev("marking", "MARK_SKIPPED", D(("disc", no), ("reason", "UNKNOWN 원판")));
            // 수거함이 카메라 시야 밖이면 배출을 추정으로 보고
            await Sleep(1.2); await Ev("marking", "AUX_DISCHARGED", D(("disc", no), ("estimated", _rng.NextDouble() < 0.25)));   // 원판별 수거 (한 번만 셈)
            await Ev("marking", "AUX_EMPTY", D());                                                                              // 보조 벨트 전체 비움 (수거 수 안 올림)
        }
    }

    public async Task RunAsync()
    {
        _c.ApplicationMessageReceivedAsync += e =>
        {
            var body = e.ApplicationMessage.ConvertPayloadToString() ?? "";
            var topic = e.ApplicationMessage.Topic;
            _ = Task.Run(() => OnMessage(topic, body));
            return Task.CompletedTask;
        };
        try
        {
            await _c.ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer(a.Host, a.Port)
                .WithClientId($"fake-line-{Random.Shared.Next(10000)}").WithCleanSession().Build());
        }
        catch (Exception ex)
        {
            Console.WriteLine($"MQTT 브로커({a.Host}:{a.Port})에 연결 못 함: {ex.Message}\n→ Mosquitto가 켜져 있는지 확인하세요.");
            return;
        }
        var f = new MqttClientFactory();
        await _c.SubscribeAsync(f.CreateSubscribeOptionsBuilder()
            .WithTopicFilter(t => t.WithTopic("mes/line/cmd").WithAtLeastOnceQoS())
            .WithTopicFilter(t => t.WithTopic("agv/cmd").WithAtLeastOnceQoS())
            .WithTopicFilter(t => t.WithTopic("mes/pallets").WithAtLeastOnceQoS())
            .WithTopicFilter(t => t.WithTopic("mes/line/reply").WithAtLeastOnceQoS())
            .WithTopicFilter(t => t.WithTopic("agv/line/reply").WithAtLeastOnceQoS())
            .WithTopicFilter(t => t.WithTopic("agv/line/dock/request").WithAtLeastOnceQoS())
            .WithTopicFilter(t => t.WithTopic("mes/line/event/result").WithAtLeastOnceQoS()).Build());
        Console.WriteLine("브로커 연결됨");
        await Task.Delay(1000);
        _ = Task.Run(ResendLoop);
        if (!a.NoAgv) _ = Task.Run(async () =>   // 가짜 AGV 생존 신호 (MES가 UNKNOWN으로 보지 않게)
        {
            while (true) { await Task.Delay(5000); if (_agvBusy.CurrentCount > 0) await Pub("agv/state", new { state = "IDLE", pos = "대기", battery = 85, ts = Ts(), receiptEpoch = _receiptEpoch }, true); }
        });

        if (a.AgvOnly)
        {
            Console.WriteLine("AGV만 가짜로 대기 중 (Ctrl+C로 끝)");
            await Pub("agv/state", new { state = "IDLE", pos = "대기", battery = 90, ts = Ts(), receiptEpoch = _receiptEpoch }, true);
            await Task.Delay(Timeout.Infinite);
        }
        string[] equips = ["line", "feeder", "inspect", "gate", "robot", "marking"];
        await Pub("agv/state", new { state = "IDLE", pos = "대기", battery = 90, ts = Ts(), receiptEpoch = _receiptEpoch }, true);
        // 운전 시작 전 MES·DB·AGV 상태 확인 (STATE?)
        for (var tries = 1; ; tries++)
        {
            _stateWait = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reqId = $"req-{Interlocked.Increment(ref _reqSeq)}";
            await Req(new { cmd = "STATE?", cmdId = reqId, ts = Ts() });
            var done = await Task.WhenAny(_stateWait.Task, Task.Delay(3000));
            if (done == _stateWait.Task)
            {
                var st = _stateWait.Task.Result;
                Console.WriteLine($"STATE? {reqId} → MES {st["mesOnline"]} · DB 기록 {st["dbWritable"]} · AGV {st["agvState"]}");
                break;
            }
            Console.WriteLine($"STATE? {reqId} 응답 없음 — MES가 켜져 있는지 확인 ({tries}회째, 미저장 이력은 보관하며 운전)");
            if (tries >= 2) break;
        }
        foreach (var eq in equips) await State(eq, "RUN");
        for (var i = 1; i <= a.Discs; i++)
        {
            // --spc-demo 순서는 처음 한 바퀴만 (다시 돌면 보류가 또 걸리므로 그 뒤엔 보통 순서)
            var no = a.Random ? (i - 1) % a.Pool + 1
                : a.SpcDemo && i <= OrderSpc.Length ? OrderSpc[i - 1] : Order[(i - 1) % Order.Length];
            if (a.Faults && i == Math.Max(3, a.Discs / 2)) { await State("robot", "PM"); await Sleep(3); await State("robot", "RUN"); }
            await RunDisc(i, no);
            await Sleep(a.Gap);
        }
        await Ev("line", "DRAIN_DONE");
        foreach (var eq in equips) await State(eq, "IDLE");
        Console.WriteLine("끝 — DRAIN_DONE (로트 종료). AGV 작업이 남았으면 잠시 기다림");
        await Sleep(20);
        Console.WriteLine($"저장 확인 {_saved}건 · 재전송 {_resent}건 · 아직 확인 못 받음 {_unsaved.Count}건");
        await Task.Delay(2000);
        await _c.DisconnectAsync();
    }
}
