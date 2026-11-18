using System.Text.Json;
using System.Text.Json.Nodes;
using WaferAgv;
using WaferMes.Data;
using WaferMes.Services;

namespace WaferMes.Tests;

/// <summary>AGV 배차 프로그램 시험 (역할 분담 v2: MES 웹과 따로 실행, 같은 DB).
/// 가짜 브로커(Bus)가 MES·배차 프로그램이 구독하는 토픽만 골라 서로 전달한다. 실행: dotnet test</summary>
public sealed class AgvDispatcherTests : IAsyncLifetime
{
    private sealed class Bus : IMqttOut
    {
        public List<(string Topic, JsonObject P, bool Retain)> Sent { get; } = [];
        public Queue<(string Topic, string Raw)> Pending { get; } = new();
        public List<(string Topic, string Raw)> Raw { get; } = [];   // 배열 메시지(알람 목록)도 그대로
        public void Publish(string topic, object payload, bool retain = false)
        {
            var raw = payload as string ?? Json.Ser(payload);
            Sent.Add((topic, JsonNode.Parse(raw) as JsonObject ?? [], retain));
            Raw.Add((topic, raw));
            Pending.Enqueue((topic, raw));
        }
        public List<JsonObject> On(string topic, string? type = null) =>
            Sent.Where(s => s.Topic == topic && (type == null || s.P.Str("type") == type)).Select(s => s.P).ToList();
    }

    private readonly string _file = Path.Combine(Path.GetTempPath(), $"agv_test_{Guid.NewGuid():N}.db");
    private DateTime _t = new(2026, 11, 18, 10, 0, 0);
    private readonly Bus _bus = new();
    private readonly MesOptions _o;
    private readonly Db _db;
    private MesService _mes;
    private readonly AgvDispatcher _disp;
    private bool _mesDown;   // MES 웹이 꺼져 있는 동안 (메시지를 못 받음)

    public AgvDispatcherTests()
    {
        _o = new MesOptions { KpiPublishIntervalS = 0, Database = new DatabaseOptions { Provider = "sqlite", SqliteFile = _file }, Agv = new AgvOptions { AutoDispatch = false } };
        _db = new Db(_o.Database);
        _db.Init(_o, () => _t);
        _mes = new MesService(_o, _db, _bus, new LiveHub(), () => _t);
        _disp = new AgvDispatcher(_o, _db, _bus, () => _t);
    }

    public async Task InitializeAsync() { await _disp.OnConnectedAsync(); await Pump(); }

    public Task DisposeAsync()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var f in new[] { _file, _file + "-wal", _file + "-shm" }) try { File.Delete(f); } catch { }
        return Task.CompletedTask;
    }

    private static bool Match(string filter, string topic)
    {
        var f = filter.Split('/'); var t = topic.Split('/');
        if (f.Length != t.Length) return false;
        for (var i = 0; i < f.Length; i++) if (f[i] != "+" && f[i] != t[i]) return false;
        return true;
    }

    /// <summary>쌓인 메시지를 구독한 쪽에 전달 (전달 중 새로 생긴 메시지도 끝까지)</summary>
    private async Task Pump()
    {
        for (var guard = 0; _bus.Pending.Count > 0 && guard < 10000; guard++)
        {
            var (topic, raw) = _bus.Pending.Dequeue();
            if (!_mesDown && Topics.Subscriptions.Any(f => Match(f, topic))) await _mes.HandleAsync(topic, raw);
            if (Topics.DispatcherSubscriptions.Any(f => Match(f, topic))) await _disp.HandleAsync(topic, raw);
        }
    }

    private async Task Send(string topic, object body)
    {
        _t = _t.AddSeconds(0.5);
        _bus.Pending.Enqueue((topic, body as string ?? JsonSerializer.Serialize(body)));
        await Pump();
    }

    private async Task Ev(string equip, string name, object? extra = null)
    {
        var p = extra == null ? new JsonObject() : JsonNode.Parse(JsonSerializer.Serialize(extra))!.AsObject();
        p["name"] = name;
        await Send($"line/{equip}/event", p.ToJsonString());
    }

    private async Task Agv(string? id, string name, object? extra = null)
    {
        var p = extra == null ? new JsonObject() : JsonNode.Parse(JsonSerializer.Serialize(extra))!.AsObject();
        p["id"] = id; p["name"] = name;
        await Send("agv/event", p.ToJsonString());
    }

    private async Task Tick(double s)
    {
        _t = _t.AddSeconds(s);
        await _disp.TickAsync();
        await Pump();
    }

    private static object[] OkDies() => new[] { "D1", "D2", "D3", "D4" }.Select(d => (object)new { die = d, status = "OK" }).ToArray();

    private async Task OkDisc(int no, int slot)
    {
        await Ev("feeder", "EXIT_IR", new { value = 1 });
        await Ev("inspect", "INSPECTED", new { disc = no, result = "OK", angle_deg = 12.0, dies = OkDies() });
        await Ev("gate", "GATE_OPENED", new { disc = no });
        await Ev("robot", "STATION_ARRIVED", new { disc = no, angle_deg = 11.5 });
        await Ev("robot", "PICK_OK", new { disc = no, dock = "A", pallet = "P1", slot });
        foreach (var n in new[] { "GRIPPED", "LIFTED", "CLEAR_STATION", "RELEASED" }) await Ev("robot", n, new { disc = no });
        await Ev("robot", "SLOT_VERIFIED", new { disc = no, dock = "A", pallet = "P1", slot, notch_err_deg = 2.0 });
    }

    private List<JsonObject> AgvCmds() => _bus.On("agv/cmd").Where(c => c.Str("cmd") == "SWAP").ToList();
    private List<JsonObject> R1(string type) => _bus.On("mes/line/reply", type);
    private Tx T() => _db.Begin();

    // ───────────── 만재 → MES가 배차 요청 → 배차 프로그램 (예전 자동 배차 방식) ─────────────
    [Fact]
    public async Task Auto_dispatch_retries_then_alarms()
    {
        _o.Agv.AutoDispatch = true;
        for (var i = 1; i <= 4; i++) await OkDisc(i, i);
        await Ev("robot", "PALLET_FULL", new { dock = "A", pallet = "P1" });
        var req = Assert.Single(_bus.On("agv/dispatch/cmd"));
        Assert.Equal(("DISPATCH", "A", "AUTO"), (req.Str("cmd"), req.Str("dock"), req.Str("trigger")));
        var cmds = AgvCmds();
        Assert.Equal(("SWAP", "P1", "P3"), (cmds[0].Str("cmd"), cmds[0].Str("pallet"), cmds[0].Str("spare")));
        Assert.StartsWith("A", cmds[0].Str("id"));
        await Tick(4);                          // ACK 없음 → 같은 번호 재전송
        cmds = AgvCmds();
        Assert.Equal(2, cmds.Count);
        Assert.Equal(cmds[0].Str("id"), cmds[1].Str("id"));
        await Tick(4);                          // 또 없음 → 알람
        using var t = T();
        Assert.Equal("ERR", t.One<AgvTask>("SELECT * FROM agv_tasks")!.Status);
        Assert.NotNull(t.One<Alarm>("SELECT * FROM alarms WHERE code='AGV_COMM_LOST'"));
        Assert.Equal("SPARE", t.One<Pallet>("SELECT * FROM pallets WHERE code='P3'")!.Status);   // 예약 풀림
        Assert.Contains(_bus.Raw, m => m.Topic == "mes/alarms/active" && m.Raw.Contains("AGV_COMM_LOST"));   // MES가 알람 목록 다시 발행
    }

    [Fact]
    public async Task Swap_done_moves_pallets_and_mes_ships_discs()
    {
        _o.Agv.AutoDispatch = true;
        for (var i = 1; i <= 4; i++) await OkDisc(i, i);
        await Ev("robot", "PALLET_FULL", new { dock = "A", pallet = "P1" });
        var id = AgvCmds()[0].Str("id");
        foreach (var n in new[] { "ACK", "AT_DOCK", "LIFTED", "DROPPED", "DONE" }) await Agv(id, n);
        using var t = T();
        var p1 = t.One<Pallet>("SELECT * FROM pallets WHERE code='P1'")!;
        var p3 = t.One<Pallet>("SELECT * FROM pallets WHERE code='P3'")!;
        Assert.Equal(("OUT", "SHIPPED", 1), (p1.Dock, p1.Status, p1.Trips));
        Assert.Equal(("A", "FILLING"), (p3.Dock, p3.Status));
        Assert.Equal(4, t.Scalar<long>("SELECT COUNT(*) FROM discs WHERE state='SHIPPED'"));   // MES가 'shipped' 알림으로 처리
        Assert.Equal("SHIPPED", _bus.On("mes/disc/1")[^1].Str("state"));
    }

    [Fact]
    public async Task Second_full_pallet_waits_for_agv_and_gets_other_spare()
    {
        _o.Agv.AutoDispatch = true;
        await Ev("robot", "PALLET_FULL", new { dock = "A", pallet = "P1" });
        await Ev("robot", "PALLET_FULL", new { dock = "B", pallet = "P2" });   // AGV가 A 교환 중에 B도 참
        var cmds = AgvCmds();
        Assert.Single(cmds);
        Assert.Equal("P3", cmds[0].Str("spare"));
        using (var t = T())
            Assert.Equal(["SENT", "QUEUED"], t.Q<string>("SELECT status FROM agv_tasks ORDER BY id"));
        foreach (var n in new[] { "ACK", "LIFTED", "DROPPED", "DONE" }) await Agv(cmds[0].Str("id"), n);
        cmds = AgvCmds();
        Assert.Equal(2, cmds.Count);
        Assert.Equal(("B", "P4"), (cmds[1].Str("dock"), cmds[1].Str("spare")));   // 다른 예비
    }

    [Fact]
    public async Task No_spare_waits_then_dispatches_after_return()
    {
        _o.Agv.AutoDispatch = true;
        using (var t = _db.BeginWrite()) { t.Exec("UPDATE pallets SET dock='OUT', status='SHIPPED' WHERE status='SPARE'"); t.Commit(); }
        await Ev("robot", "PALLET_FULL", new { dock = "A", pallet = "P1" });
        using (var t = T())
        {
            Assert.Equal("WAIT_SPARE", t.One<AgvTask>("SELECT * FROM agv_tasks")!.Status);
            Assert.NotNull(t.One<Alarm>("SELECT * FROM alarms WHERE code='AGV_NO_SPARE' AND cleared_at IS NULL"));
        }
        Assert.Empty(AgvCmds());
        await Ev("operator", "PALLET_RETURNED", new { pallet = "P3" });   // MES → 배차 프로그램 RETURN_PALLET
        Assert.Equal("RETURN_PALLET", _bus.On("agv/dispatch/cmd")[^1].Str("cmd"));
        Assert.Equal("P3", AgvCmds()[^1].Str("spare"));
        using var t2 = T();
        Assert.Null(t2.One<Alarm>("SELECT * FROM alarms WHERE code='AGV_NO_SPARE' AND cleared_at IS NULL"));
    }

    // ───────────── R1 교체 요청 (토픽·작업 ID 그대로, 답은 배차 프로그램이) ─────────────
    [Fact]
    public async Task R1_swap_request_ack_progress_done_and_same_id_again()
    {
        await Ev("robot", "PALLET_FULL", new { dock = "A", pallet = "P1" });
        Assert.Empty(AgvCmds());                                         // R1 방식: 만재만으로는 배차 안 함
        await Send("line/req", "SWAP_REQUEST swap-9 A");                 // 로봇이 A 구역을 벗어난 뒤 R1이 요청
        Assert.Equal("swap-9", Assert.Single(R1("SWAP_ACK")).Str("swapId"));   // 답은 한 번만 (MES는 답하지 않음)
        Assert.Equal("DISPATCHED", R1("SWAP_PROGRESS")[^1].Str("step"));
        var id = Assert.Single(AgvCmds()).Str("id");
        foreach (var n in new[] { "ACK", "AT_DOCK", "LIFTED", "AT_OUT", "DROPPED" }) await Agv(id, n);
        Assert.Equal("FULL_REMOVED", R1("SWAP_PROGRESS")[^1].Str("step"));
        // 교체 중 B도 요청 → AGV 1대라 대기
        await Send("line/req", new { type = "SWAP_REQUEST", swapId = "swap-10", dock = "B" });
        Assert.Equal("WAITING_AGV", R1("SWAP_PROGRESS").Last(x => x.Str("swapId") == "swap-10").Str("step"));
        foreach (var n in new[] { "AT_SPARE", "LIFTED", "AT_DOCK", "DROPPED", "DONE" }) await Agv(id, n);
        var done = Assert.Single(R1("SWAP_DONE"));
        Assert.Equal(("swap-9", "A"), (done.Str("swapId"), done.Str("dock")));
        Assert.Equal(2, AgvCmds().Count);                                // A가 끝나자 B 출발
        // R1이 결과를 못 받아 같은 ID로 다시 물음 → 새 배차 없이 완료를 다시 답함
        await Send("line/req", "SWAP_REQUEST swap-9 A");
        Assert.Equal(2, R1("SWAP_DONE").Count);
        Assert.Equal(2, AgvCmds().Count);
        Assert.Empty(R1("REQ_ERR"));                                     // MES는 SWAP 요청에 오류로 답하지 않음
    }

    [Fact]
    public async Task R1_swap_error_after_full_removed_is_empty_placement_failed()
    {
        await Send("line/req", "SWAP_REQUEST swap-1 A");
        var id = AgvCmds()[0].Str("id");
        foreach (var n in new[] { "ACK", "AT_OUT", "DROPPED", "AT_SPARE" }) await Agv(id, n);
        await Agv(id, "ERR", new { reason = "빈 팔레트 위치 못 맞춤" });
        var err = Assert.Single(R1("SWAP_ERR"));
        Assert.Equal(("swap-1", "EMPTY_PLACEMENT_FAILED"), (err.Str("swapId"), err.Str("reason")));
        await Send("line/req", "SWAP_REQUEST swap-9 S1");               // 라인 도크가 아님
        Assert.Equal("INVALID_DOCK", R1("SWAP_ERR")[^1].Str("reason"));
    }

    [Fact]
    public async Task Draft_swap_job_id_stage_done_fields_and_error_last_stage()
    {
        await Send("line/mes/cmd", new { cmd = "SWAP_REQUEST", jobId = "swap-9", dock = "A" });
        Assert.Equal(("swap-9", "A"), (R1("SWAP_ACK")[0].Str("jobId"), R1("SWAP_ACK")[0].Str("dock")));
        Assert.Equal("DISPATCHED", R1("SWAP_PROGRESS")[^1].Str("stage"));
        var id = AgvCmds()[0].Str("id");
        foreach (var n in new[] { "ACK", "AT_DOCK", "LIFTED", "AT_OUT", "DROPPED" }) await Agv(id, n);
        Assert.Equal("FULL_REMOVED", R1("SWAP_PROGRESS")[^1].Str("stage"));
        foreach (var n in new[] { "AT_SPARE", "LIFTED", "AT_DOCK", "DROPPED", "DONE" }) await Agv(id, n);
        var done = Assert.Single(R1("SWAP_DONE"));
        Assert.Equal(("swap-9", "A", true, true), (done.Str("jobId"), done.Str("dock"), done.Bool("fullRemoved"), done.Bool("emptyPlaced")));

        await Send("line/mes/cmd", new { cmd = "SWAP_REQUEST", jobId = "swap-10", dock = "B" });
        var id2 = AgvCmds()[^1].Str("id");
        foreach (var n in new[] { "ACK", "AT_OUT", "DROPPED", "AT_SPARE" }) await Agv(id2, n);
        await Agv(id2, "ERR", new { reason = "빈 팔레트 위치 못 맞춤" });
        var err = Assert.Single(R1("SWAP_ERR"));
        Assert.Equal(("swap-10", "EMPTY_PLACEMENT_FAILED", "FULL_REMOVED"), (err.Str("jobId"), err.Str("reason"), err.Str("lastStage")));
        await Send("line/mes/cmd", new { cmd = "SWAP_REQUEST", dock = "A" });
        Assert.Equal("MISSING_JOB_ID", R1("SWAP_ERR")[^1].Str("reason"));
        await Send("line/mes/cmd", new { cmd = "SWAP_STATUS?", jobId = "swap-9" });   // 상태 조회
        Assert.Equal(2, R1("SWAP_DONE").Count);
    }

    // ───────────── 역할 분담 v2: MES 웹을 다시 켜도 AGV 작업은 계속 ─────────────
    [Fact]
    public async Task Mes_restart_does_not_stop_agv_job()
    {
        for (var i = 1; i <= 4; i++) await OkDisc(i, i);
        await Send("line/mes/cmd", new { cmd = "SWAP_REQUEST", jobId = "swap-1", dock = "A" });
        var id = AgvCmds()[0].Str("id");
        foreach (var n in new[] { "ACK", "AT_DOCK", "LIFTED" }) await Agv(id, n);

        _mesDown = true;                                            // MES 웹 종료 — 배차 프로그램·AGV는 계속
        foreach (var n in new[] { "AT_OUT", "DROPPED", "AT_SPARE", "LIFTED", "AT_DOCK", "DROPPED", "DONE" }) await Agv(id, n);
        Assert.Equal("swap-1", Assert.Single(R1("SWAP_DONE")).Str("jobId"));   // R1은 MES 없이도 완료를 받음
        using (var t = T()) Assert.Equal(0, t.Scalar<long>("SELECT COUNT(*) FROM discs WHERE state='SHIPPED'"));

        _mes = new MesService(_o, _db, _bus, new LiveHub(), () => _t);   // MES 웹 다시 켬
        _mesDown = false;
        await _mes.TickAsync();                                     // 꺼져 있던 동안 반출된 팔레트의 원판 정리
        await Pump();
        using (var t = T()) Assert.Equal(4, t.Scalar<long>("SELECT COUNT(*) FROM discs WHERE state='SHIPPED'"));

        await Send("agv/state", new { state = "IDLE" });           // 배차 프로그램 상태 바뀜 → 바로 발행 → MES가 받음
        await Send("line/mes/cmd", new { cmd = "STATE?", cmdId = "c-1" });
        Assert.Equal("IDLE", R1("STATE")[^1].Str("agvState"));
    }

    [Fact]
    public async Task Pause_holds_new_jobs_and_resume_sends_them()
    {
        await Send("agv/dispatch/cmd", new { cmdId = "w-1", cmd = "PAUSE", by = "wpf", ts = "2026-11-18T10:00:00" });
        var ok = _bus.On("agv/dispatch/reply")[^1];
        Assert.Equal(("w-1", true), (ok.Str("cmdId"), ok.Bool("ok")));
        Assert.Single(_bus.On("agv/cmd").Where(c => c.Str("cmd") == "PAUSE"));
        Assert.True(_bus.On("agv/dispatch/state")[^1].Bool("paused"));
        Assert.True(_mes.DispatchState.Bool("paused"));

        await Send("agv/dispatch/cmd", new { cmdId = "w-1", cmd = "PAUSE", by = "wpf", ts = "2026-11-18T10:00:00" });   // 같은 메시지 두 번 전달
        Assert.True(_bus.On("agv/dispatch/reply")[^1].Bool("again"));
        Assert.Single(_bus.On("agv/cmd").Where(c => c.Str("cmd") == "PAUSE"));

        await Send("line/mes/cmd", new { cmd = "SWAP_REQUEST", jobId = "swap-1", dock = "A" });
        Assert.Equal("PAUSED", R1("SWAP_PROGRESS")[^1].Str("stage"));
        Assert.Empty(AgvCmds());

        await Send("agv/dispatch/cmd", new { cmdId = "w-2", cmd = "RESUME", by = "wpf" });
        Assert.Single(AgvCmds());
        Assert.Equal("DISPATCHED", R1("SWAP_PROGRESS")[^1].Str("stage"));
        Assert.False(_bus.On("agv/dispatch/state")[^1].Bool("paused"));
    }

    [Fact]
    public async Task Web_buttons_go_through_dispatcher()
    {
        var r = JsonNode.Parse(Json.Ser(await _mes.ManualDispatchAsync("A")))!.AsObject();
        Assert.StartsWith("M", r.Str("cmd_id"));
        Assert.DoesNotContain("응답 없음", r.Str("msg"));          // 배차 프로그램이 켜져 있음
        await Pump();
        var rep = _bus.On("agv/dispatch/reply")[^1];
        Assert.Equal((r.Str("cmd_id"), true), (rep.Str("cmdId"), rep.Bool("ok")));
        Assert.Single(AgvCmds());

        await Send("agv/dispatch/cmd", new { cmdId = "w-9", cmd = "DISPATCH", dock = "S1" });
        Assert.Equal("INVALID_DOCK", _bus.On("agv/dispatch/reply")[^1].Str("reason"));
        await Send("agv/dispatch/cmd", new { cmdId = "w-10", cmd = "RETURN_PALLET" });   // 반출된 팔레트 없음
        Assert.False(_bus.On("agv/dispatch/reply")[^1].Bool("ok"));
    }
}
