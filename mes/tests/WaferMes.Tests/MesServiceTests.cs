using System.Text.Json;
using System.Text.Json.Nodes;
using WaferMes.Data;
using WaferMes.Services;

namespace WaferMes.Tests;

/// <summary>MES 자동 시험 — 브로커·MySQL 없이 (SQLite 임시 파일 + 가짜 발행 + 가짜 시계). 실행: dotnet test</summary>
public sealed class MesServiceTests : IDisposable
{
    private sealed class Capture : IMqttOut
    {
        public List<(string Topic, JsonObject P, bool Retain)> Sent { get; } = [];
        public void Publish(string topic, object payload, bool retain = false) =>
            Sent.Add((topic, JsonNode.Parse(payload as string ?? Json.Ser(payload)) as JsonObject ?? [], retain));
        public List<JsonObject> Cmds(string topic) => Sent.Where(s => s.Topic == topic).Select(s => s.P).ToList();
    }

    private readonly string _file = Path.Combine(Path.GetTempPath(), $"mes_test_{Guid.NewGuid():N}.db");
    private readonly string _file2 = Path.Combine(Path.GetTempPath(), $"mes_test2_{Guid.NewGuid():N}.db");
    private DateTime _t = new(2026, 11, 12, 10, 0, 0);
    private readonly Capture _out = new();
    private readonly MesService _mes;
    private readonly Db _db;

    public MesServiceTests()
    {
        // 예전 시험은 "만재 → MES 자동 배차" 방식 기준. R1 방식(SWAP_REQUEST) 시험은 각 시험에서 false로 바꿈
        var o = new MesOptions { KpiPublishIntervalS = 0, Database = new DatabaseOptions { Provider = "sqlite", SqliteFile = _file }, Agv = new AgvOptions { AutoDispatch = true }, Rules = new RuleOptions { SpcAutoHold = true } };
        _db = new Db(o.Database);
        _db.Init(o, () => _t);
        _mes = new MesService(o, _db, _out, new LiveHub(), () => _t);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var f in new[] { _file, _file + "-wal", _file + "-shm" }) try { File.Delete(f); } catch { }
    }

    private void Adv(double s) => _t = _t.AddSeconds(s);

    private async Task Ev(string equip, string name, object? extra = null)
    {
        Adv(0.5);
        var p = extra == null ? new JsonObject() : JsonNode.Parse(JsonSerializer.Serialize(extra))!.AsObject();
        p["name"] = name;
        await _mes.HandleAsync($"line/{equip}/event", p.ToJsonString());
    }

    private static object[] OkDies() => new[] { "D1", "D2", "D3", "D4" }.Select(d => (object)new { die = d, status = "OK" }).ToArray();
    private static object[] NgDies(string bad = "D2", string type = "BRIDGE") => new[] { "D1", "D2", "D3", "D4" }
        .Select(d => d == bad ? (object)new { die = d, status = "NG", type, center_mm = new[] { 5.0, 5.5 } } : new { die = d, status = "OK" }).ToArray();

    private async Task OkDisc(int no, string dock = "A", int slot = 1, string pallet = "P1")
    {
        await Ev("feeder", "EXIT_IR", new { value = 1 });
        await Ev("inspect", "INSPECTED", new { disc = no, result = "OK", angle_deg = 12.0, dies = OkDies() });
        await Ev("gate", "GATE_OPENED", new { disc = no });
        await Ev("robot", "STATION_ARRIVED", new { disc = no, angle_deg = 11.5 });
        await Ev("robot", "PICK_OK", new { disc = no, dock, pallet, slot });
        foreach (var n in new[] { "GRIPPED", "LIFTED", "CLEAR_STATION", "RELEASED" }) await Ev("robot", n, new { disc = no });
        await Ev("robot", "SLOT_VERIFIED", new { disc = no, dock, pallet, slot, notch_err_deg = 2.0 });
    }

    private async Task NgDisc(int no, string bad = "D2", string type = "BRIDGE", bool inside = true)
    {
        await Ev("feeder", "EXIT_IR", new { value = 1 });
        await Ev("inspect", "INSPECTED", new { disc = no, result = "NG", dies = NgDies(bad, type) });
        await Ev("robot", "STATION_ARRIVED", new { disc = no });
        await Ev("robot", "PICK_NG", new { disc = no });
        await Ev("robot", "RELEASED", new { disc = no });
        await Ev("marking", "AUX_AT_MARK", new { disc = no });
        await Ev("marking", "MARK_DOT", new { disc = no, die = bad, x_mm = 5.2, y_mm = 5.6 });
        await Ev("marking", "MARK_VERIFIED", new { disc = no, dies = new[] { new { die = bad, inside, err_mm = inside ? 0.3 : 4.6 } } });
        await Ev("marking", "AUX_EMPTY", new { disc = no });
    }

    private Tx T() => _db.Begin();

    [Fact]
    public async Task Ok_disc_is_traced_to_pallet_slot()
    {
        await OkDisc(7);
        using var t = T();
        var d = t.One<Disc>("SELECT * FROM discs WHERE disc_no=7")!;
        Assert.Equal(("OK", "IN_PALLET", "P1", 1), (d.Result, d.State, d.PalletCode, d.SlotNo));
        Assert.Equal(1, t.One<Lot>("SELECT * FROM lots")!.FedCount);
        Assert.Contains("팔레트 P1 1번 칸", Story.Of(_mes.DiscSummary(t, d)));
        Assert.Contains(_out.Sent, s => s.Topic == "mes/disc/7" && s.Retain);   // WPF용 유지 메시지
    }

    [Fact]
    public async Task Ng_disc_is_marked_and_binned()
    {
        await NgDisc(3, inside: false);
        using var t = T();
        var d = t.One<Disc>("SELECT * FROM discs WHERE disc_no=3")!;
        Assert.Equal("IN_BIN", d.State);
        Assert.Equal("BRIDGE", t.Scalar<string>("SELECT defect_type FROM die_results WHERE disc_id=@Id AND die='D2'", d));
        var m = t.One<Mark>("SELECT * FROM marks WHERE disc_id=@Id", d)!;
        Assert.False(m.Inside);
        Assert.Equal(4.6, m.ErrMm);
        Assert.Equal(1, _mes.BinCount);
    }

    [Fact]
    public async Task Spc_three_in_a_row_holds_feed_and_release_resumes()
    {
        await NgDisc(1); await NgDisc(2);
        await OkDisc(3);                       // 정상이 끼면 연속이 끊김
        await NgDisc(4); await NgDisc(5);
        Assert.DoesNotContain(_out.Cmds("line/cmd"), c => c.Str("cmd") == "HOLD_FEED");
        await NgDisc(6);                       // 4·5·6 연속 → 보류
        var hold = Assert.Single(_out.Cmds("line/cmd"), c => c.Str("cmd") == "HOLD_FEED");
        Assert.Contains("D2", hold.Str("reason"));
        long id;
        using (var t = T())
        {
            var h = t.One<Hold>("SELECT * FROM holds")!;
            Assert.Equal("D2", h.Die);
            Assert.Equal(3, JsonNode.Parse(h.DiscIds!)!.AsArray().Count);
            Assert.Null(t.One<Alarm>("SELECT * FROM alarms WHERE code='SPC_HOLD'")!.ClearedAt);
            id = h.Id;
        }
        var r = await _mes.ReleaseHoldAsync(id, "조민경", "조명 조정");
        Assert.True(r.Ok);
        Assert.Contains(_out.Cmds("line/cmd"), c => c.Str("cmd") == "RELEASE_FEED");
        using var t2 = T();
        Assert.NotNull(t2.One<Alarm>("SELECT * FROM alarms WHERE code='SPC_HOLD'")!.ClearedAt);
    }

    [Fact]
    public async Task Unknown_does_not_break_spc_streak()
    {
        await NgDisc(1, "D3");
        await Ev("inspect", "INSPECT_FAIL", new { disc = 2 });
        await NgDisc(3, "D3"); await NgDisc(4, "D3");
        using var t = T();
        Assert.Equal(1, t.Scalar<long>("SELECT COUNT(*) FROM holds"));
    }

    [Fact]
    public async Task Duplicate_message_is_ignored()
    {
        var p = JsonSerializer.Serialize(new { name = "INSPECTED", disc = 9, result = "OK", dies = OkDies(), ts = "2026-11-12T10:00:01.000" });
        await _mes.HandleAsync("line/inspect/event", p);
        await _mes.HandleAsync("line/inspect/event", p);   // 라인 컨트롤러가 재연결 후 같은 메시지를 다시 보냄
        using var t = T();
        Assert.Equal(1, t.Scalar<long>("SELECT COUNT(*) FROM discs"));
    }

    [Fact]
    public async Task Same_number_reinserted_keeps_history()
    {
        await NgDisc(5); await OkDisc(5);
        using var t = T();
        var passes = t.Q<Disc>("SELECT * FROM discs WHERE disc_no=5 ORDER BY id");
        Assert.Equal([1, 2], passes.Select(p => p.PassNo));
        Assert.Equal(["NG", "OK"], passes.Select(p => p.Result));
    }

    [Fact]
    public async Task Agv_dispatch_retries_then_alarms()
    {
        for (var i = 1; i <= 4; i++) await OkDisc(i, slot: i);
        await Ev("robot", "PALLET_FULL", new { dock = "A", pallet = "P1" });
        var cmds = _out.Cmds("agv/cmd");
        Assert.Equal(("SWAP", "P1", "P3"), (cmds[0].Str("cmd"), cmds[0].Str("pallet"), cmds[0].Str("spare")));
        Adv(4); await _mes.TickAsync();        // ACK 없음 → 같은 번호 재전송
        cmds = _out.Cmds("agv/cmd");
        Assert.Equal(2, cmds.Count);
        Assert.Equal(cmds[0].Str("id"), cmds[1].Str("id"));
        Adv(4); await _mes.TickAsync();        // 또 없음 → 알람
        using var t = T();
        Assert.Equal("ERR", t.One<AgvTask>("SELECT * FROM agv_tasks")!.Status);
        Assert.NotNull(t.One<Alarm>("SELECT * FROM alarms WHERE code='AGV_COMM_LOST'"));
        Assert.Equal("SPARE", t.One<Pallet>("SELECT * FROM pallets WHERE code='P3'")!.Status);   // 예약 풀림
    }

    [Fact]
    public async Task Agv_swap_done_moves_pallets_and_ships_discs()
    {
        for (var i = 1; i <= 4; i++) await OkDisc(i, slot: i);
        await Ev("robot", "PALLET_FULL", new { dock = "A", pallet = "P1" });
        var id = _out.Cmds("agv/cmd")[0].Str("id");
        foreach (var n in new[] { "ACK", "AT_DOCK", "LIFTED", "DROPPED", "DONE" })
        {
            Adv(1);
            await _mes.HandleAsync("agv/event", JsonSerializer.Serialize(new { id, name = n }));
        }
        using var t = T();
        var p1 = t.One<Pallet>("SELECT * FROM pallets WHERE code='P1'")!;
        var p3 = t.One<Pallet>("SELECT * FROM pallets WHERE code='P3'")!;
        Assert.Equal(("OUT", "SHIPPED", 1), (p1.Dock, p1.Status, p1.Trips));
        Assert.Equal(("A", "FILLING"), (p3.Dock, p3.Status));
        Assert.Equal(4, t.Scalar<long>("SELECT COUNT(*) FROM discs WHERE state='SHIPPED'"));
    }

    [Fact]
    public async Task Second_full_pallet_waits_for_agv_and_gets_other_spare()
    {
        await Ev("robot", "PALLET_FULL", new { dock = "A", pallet = "P1" });
        await Ev("robot", "PALLET_FULL", new { dock = "B", pallet = "P2" });   // AGV가 A 교환 중에 B도 참
        var cmds = _out.Cmds("agv/cmd");
        Assert.Single(cmds);
        Assert.Equal("P3", cmds[0].Str("spare"));
        using (var t = T())
            Assert.Equal(["SENT", "QUEUED"], t.Q<string>("SELECT status FROM agv_tasks ORDER BY id"));
        foreach (var n in new[] { "ACK", "LIFTED", "DROPPED", "DONE" })
            await _mes.HandleAsync("agv/event", JsonSerializer.Serialize(new { id = cmds[0].Str("id"), name = n }));
        cmds = _out.Cmds("agv/cmd");
        Assert.Equal(2, cmds.Count);
        Assert.Equal(("B", "P4"), (cmds[1].Str("dock"), cmds[1].Str("spare")));   // 다른 예비
    }

    [Fact]
    public async Task No_spare_waits_then_dispatches_after_return()
    {
        using (var t = _db.BeginWrite()) { t.Exec("UPDATE pallets SET dock='OUT', status='SHIPPED' WHERE status='SPARE'"); t.Commit(); }
        await Ev("robot", "PALLET_FULL", new { dock = "A", pallet = "P1" });
        using (var t = T()) Assert.Equal("WAIT_SPARE", t.One<AgvTask>("SELECT * FROM agv_tasks")!.Status);
        Assert.Empty(_out.Cmds("agv/cmd"));
        await Ev("operator", "PALLET_RETURNED", new { pallet = "P3" });
        Assert.Equal("P3", _out.Cmds("agv/cmd")[^1].Str("spare"));
    }

    [Fact]
    public async Task Alarm_lifecycle_and_ack_request()
    {
        var raise = JsonSerializer.Serialize(new { code = "FEED_JAM", level = "ALARM", state = "RAISED", equip = "feeder" });
        await _mes.HandleAsync("line/alarm", raise);
        await _mes.HandleAsync("line/alarm", raise);   // 중복 발생
        long id;
        using (var t = T()) { Assert.Equal(1, t.Scalar<long>("SELECT COUNT(*) FROM alarms")); id = t.One<Alarm>("SELECT * FROM alarms")!.Id; }
        var r = await _mes.AckAlarmAsync(id, "조민경");   // 라인 알람 → 라인에 ALARM_ACK 요청
        Assert.True(r.Ok);
        Assert.Contains(_out.Cmds("line/cmd"), c => c.Str("cmd") == "ALARM_ACK");
        Adv(30);
        await _mes.HandleAsync("line/alarm", JsonSerializer.Serialize(new { code = "FEED_JAM", state = "CLEARED", equip = "feeder", by = "조민경" }));
        using var t2 = T();
        var a = t2.One<Alarm>("SELECT * FROM alarms WHERE id=@id", new { id })!;
        Assert.Equal("조민경", a.AckedBy);
        Assert.NotNull(a.ClearedAt);
    }

    [Fact]
    public async Task Kpi_and_oee()
    {
        await _mes.HandleAsync("line/line/state", """{"state":"RUN"}""");
        for (var i = 1; i <= 3; i++) await OkDisc(i, slot: i);
        await NgDisc(9, "D1", "OPEN");
        Adv(60);
        var k = JsonNode.Parse(Json.Ser(_mes.Kpi()))!.AsObject();
        var c = k["counts"]!.AsObject();
        Assert.Equal((4, 3), (c.Int("inspected"), c.Int("ok")));
        Assert.Equal(0.75, k.Dbl("yield"));
        Assert.Equal("OPEN", k["pareto"]![0]!["type"]!.GetValue<string>());
        Assert.Equal(1, k["dies"]!["D1"]!["ng"]!.GetValue<int>());
        var o = k["oee"]!.AsObject();
        Assert.InRange(o.Dbl("oee")!.Value, 0.0001, 1);
        Assert.Equal(0.75, o.Dbl("quality"));
        Assert.StartsWith("라인 상태", o.Str("basis"));
    }

    [Fact]
    public async Task Lot_is_not_auto_created_by_non_production_events()
    {
        await OkDisc(1);
        await Ev("line", "DRAIN_DONE");
        await Ev("operator", "PALLET_RETURNED", new { pallet = "P3" });
        using var t = T();
        Assert.Equal(1, t.Scalar<long>("SELECT COUNT(*) FROM lots"));
    }

    [Fact]
    public async Task Excel_export_has_six_sheets()
    {
        await NgDisc(7); await OkDisc(8);
        using var t = T();
        var lot = t.One<Lot>("SELECT * FROM lots")!;
        var bytes = ExcelExport.LotWorkbook(t, lot, _mes.Kpi(lot.Id));
        using var wb = new ClosedXML.Excel.XLWorkbook(new MemoryStream(bytes));
        Assert.Equal(["요약", "원판", "다이 판정", "마킹", "알람", "이벤트"], wb.Worksheets.Select(w => w.Name));
        Assert.Equal(2, wb.Worksheet("원판").LastRowUsed()!.RowNumber() - 1);
    }

    [Fact]
    public void MySql_schema_has_twelve_tables()
    {
        var sql = new Db(new DatabaseOptions { Provider = "mysql" }).SchemaSql();
        Assert.Equal(12, sql.Split("CREATE TABLE").Length - 1);
        Assert.Contains("DATETIME(3)", sql);
    }

    // ═════════════ R1 ↔ R6 운전 설계 (2026-11-13) ═════════════
    private List<JsonObject> Replies(string type) => _out.Cmds("mes/reply").Where(r => r.Str("type") == type).ToList();

    private async Task R1Ev(string equip, object body)
    {
        Adv(0.5);
        await _mes.HandleAsync($"line/{equip}/event", JsonSerializer.Serialize(body));
    }

    [Fact]
    public async Task R1_event_saved_reply_retransmit_and_conflict()
    {
        var ev = new { @event = "INSPECTED", eventId = "evt-line1-1", runId = "run-001", discNo = 5, result = "OK", dies = OkDies(), ts = "2026-11-12T10:00:01" };
        await R1Ev("inspect", ev);
        var saved = Replies("EVENT_SAVED");
        Assert.Single(saved);
        Assert.Equal("evt-line1-1", saved[0].Str("eventId"));
        using (var t = T())
        {
            Assert.Equal(1, t.Scalar<long>("SELECT COUNT(*) FROM discs"));
            Assert.Equal("run-001", t.One<Disc>("SELECT * FROM discs")!.RunId);
        }
        // 저장 확인이 늦어 R1이 같은 내용·같은 ID로 재전송 (보낸 시각만 다름) → 다시 저장 완료, 원판은 1개 그대로
        await R1Ev("inspect", ev with { ts = "2026-11-12T10:00:04" });
        Assert.Equal(2, Replies("EVENT_SAVED").Count);
        Assert.True(Replies("EVENT_SAVED")[1].Bool("duplicate"));
        // 같은 ID인데 내용이 다름 → 충돌 보고, 처음 내용 유지
        await R1Ev("inspect", ev with { result = "NG" });
        Assert.Single(Replies("EVENT_CONFLICT"));
        using var t2 = T();
        Assert.Equal(1, t2.Scalar<long>("SELECT COUNT(*) FROM discs"));
        Assert.Equal("OK", t2.One<Disc>("SELECT * FROM discs")!.Result);
        Assert.Equal(1, t2.Scalar<long>("SELECT COUNT(*) FROM alarms WHERE code='EVENT_CONFLICT'"));
    }

    [Fact]
    public async Task R1_state_request_reports_mes_db_agv()
    {
        await _mes.HandleAsync("line/req", "STATE? req-1");   // 글자 형식
        var r = Replies("STATE")[^1];
        Assert.Equal(("req-1", true, true, "UNKNOWN"), (r.Str("reqId"), r.Bool("mesOnline"), r.Bool("dbWritable"), r.Str("agvState")));
        await _mes.HandleAsync("agv/state", JsonSerializer.Serialize(new { state = "IDLE", battery = 90 }));
        await _mes.HandleAsync("line/req", JsonSerializer.Serialize(new { type = "STATE?", reqId = "req-2" }));   // JSON 형식
        Assert.Equal(("req-2", "IDLE"), (Replies("STATE")[^1].Str("reqId"), Replies("STATE")[^1].Str("agvState")));
        _mes.O.Agv.Enabled = false;
        await _mes.HandleAsync("line/req", "STATE? req-3");
        Assert.Equal("NOT_CONFIGURED", Replies("STATE")[^1].Str("agvState"));
    }

    [Fact]
    public async Task R1_swap_request_ack_progress_done_and_same_id_again()
    {
        _mes.O.Agv.AutoDispatch = false;
        await Ev("robot", "PALLET_FULL", new { dock = "A", pallet = "P1" });
        Assert.Empty(_out.Cmds("agv/cmd"));                       // R1 방식: 만재만으로는 배차 안 함
        await _mes.HandleAsync("line/req", "SWAP_REQUEST swap-9 A");   // 로봇이 A 구역을 벗어난 뒤 R1이 요청
        Assert.Equal("swap-9", Replies("SWAP_ACK")[0].Str("swapId"));
        Assert.Equal("DISPATCHED", Replies("SWAP_PROGRESS")[^1].Str("step"));
        var id = Assert.Single(_out.Cmds("agv/cmd")).Str("id");
        async Task Agv(string n) => await _mes.HandleAsync("agv/event", JsonSerializer.Serialize(new { id, name = n }));
        foreach (var n in new[] { "ACK", "AT_DOCK", "LIFTED", "AT_OUT", "DROPPED" }) await Agv(n);
        Assert.Equal("FULL_REMOVED", Replies("SWAP_PROGRESS")[^1].Str("step"));
        // 교체 중 B도 요청 → AGV 1대라 대기
        await _mes.HandleAsync("line/req", JsonSerializer.Serialize(new { type = "SWAP_REQUEST", swapId = "swap-10", dock = "B" }));
        var waitB = Replies("SWAP_PROGRESS").Last(x => x.Str("swapId") == "swap-10");
        Assert.Equal("WAITING_AGV", waitB.Str("step"));
        foreach (var n in new[] { "AT_SPARE", "LIFTED", "AT_DOCK", "DROPPED", "DONE" }) await Agv(n);
        var done = Assert.Single(Replies("SWAP_DONE"));
        Assert.Equal(("swap-9", "A"), (done.Str("swapId"), done.Str("dock")));
        Assert.Equal(2, _out.Cmds("agv/cmd").Count);                   // A가 끝나자 B 출발
        // R1이 결과를 못 받아 같은 ID로 다시 물음 → 새 배차 없이 완료를 다시 답함
        await _mes.HandleAsync("line/req", "SWAP_REQUEST swap-9 A");
        Assert.Equal(2, Replies("SWAP_DONE").Count);
        Assert.Equal(2, _out.Cmds("agv/cmd").Count);
    }

    [Fact]
    public async Task R1_swap_error_after_full_removed_is_empty_placement_failed()
    {
        _mes.O.Agv.AutoDispatch = false;
        await _mes.HandleAsync("line/req", "SWAP_REQUEST swap-1 A");
        var id = _out.Cmds("agv/cmd")[0].Str("id");
        foreach (var n in new[] { "ACK", "AT_OUT", "DROPPED", "AT_SPARE" })
            await _mes.HandleAsync("agv/event", JsonSerializer.Serialize(new { id, name = n }));
        await _mes.HandleAsync("agv/event", JsonSerializer.Serialize(new { id, name = "ERR", reason = "빈 팔레트 위치 못 맞춤" }));
        var err = Assert.Single(Replies("SWAP_ERR"));
        Assert.Equal(("swap-1", "EMPTY_PLACEMENT_FAILED"), (err.Str("swapId"), err.Str("reason")));
        await _mes.HandleAsync("line/req", "SWAP_REQUEST swap-9 S1");   // 라인 도크가 아님
        Assert.Equal("INVALID_DOCK", Replies("SWAP_ERR")[^1].Str("reason"));
    }

    [Fact]
    public async Task R1_hold_disc_and_line_answers()
    {
        await R1Ev("inspect", new { @event = "INSPECTED", eventId = "e1", runId = "run-018", discNo = 5, result = "OK", dies = OkDies() });
        Assert.True((await _mes.HoldDiscAsync(5, "조민경", "스티커 확인")).Ok);
        var cmd = _out.Cmds("line/cmd").Last(c => c.Str("cmd") == "HOLD_DISC");
        Assert.Equal((5, "run-018"), (cmd.Int("discNo"), cmd.Str("runId")));
        Assert.False((await _mes.HoldDiscAsync(5, "조민경", null)).Ok);   // 이미 보류 중
        await _mes.HandleAsync("line/cmd/ack", JsonSerializer.Serialize(new { id = cmd.Str("id"), result = "HOLD_APPLIED", step = "AT_STATION" }));
        using (var t = T()) Assert.Equal("HOLD_APPLIED:AT_STATION", t.One<Hold>("SELECT * FROM holds WHERE rule_name='DISC'")!.AckResult);
        long hid; using (var t = T()) hid = t.One<Hold>("SELECT * FROM holds WHERE rule_name='DISC'")!.Id;
        Assert.True((await _mes.ReleaseHoldAsync(hid, "조민경", "확인 끝")).Ok);
        Assert.Contains(_out.Cmds("line/cmd"), c => c.Str("cmd") == "RELEASE_DISC" && c.Int("discNo") == 5);
        // 이미 배출된 원판 → 라인이 ALREADY_FINISHED → 보류 자동 종료
        await _mes.HoldDiscAsync(5, "조민경", "다시");
        var cmd2 = _out.Cmds("line/cmd").Last(c => c.Str("cmd") == "HOLD_DISC");
        await _mes.HandleAsync("line/cmd/ack", JsonSerializer.Serialize(new { id = cmd2.Str("id"), result = "ALREADY_FINISHED" }));
        using var t2 = T();
        Assert.Equal(0, t2.Scalar<long>("SELECT COUNT(*) FROM holds WHERE released_at IS NULL"));
    }

    [Fact]
    public async Task R1_slot_a1_angle_out_of_range_mark_result_and_estimated_bin()
    {
        await R1Ev("inspect", new { @event = "INSPECTED", eventId = "e1", runId = "run-001", discNo = 1, result = "OK", dies = OkDies() });
        await R1Ev("robot", new { @event = "SLOT_VERIFIED", eventId = "e2", runId = "run-001", discNo = 1, palletId = "P1", slot = "A1", angleErrDeg = 14.0, angleOk = false });
        using (var t = T())
        {
            var d = t.One<Disc>("SELECT * FROM discs WHERE run_id='run-001'")!;
            Assert.Equal(("IN_PALLET", "P1", 1, false), (d.State, d.PalletCode, d.SlotNo, d.SlotAngleOk));   // 방향 밖이어도 적재 완료
            Assert.Equal(1, t.Scalar<long>("SELECT COUNT(*) FROM pallet_slots"));
        }
        await R1Ev("inspect", new { @event = "INSPECTED", eventId = "e3", runId = "run-002", discNo = 5, result = "NG", dies = NgDies("D2", "OPEN") });
        await R1Ev("marking", new { @event = "MARK_RESULT", eventId = "e4", runId = "run-002", discNo = 5, markRequestId = "req-5", die = "D2", result = "OK", source = "CAM2" });
        await R1Ev("marking", new { @event = "AUX_EMPTY", eventId = "e5", runId = "run-002", discNo = 5, estimated = true });
        using var t2 = T();
        var m = t2.One<Mark>("SELECT * FROM marks")!;
        Assert.Equal(("D2", true), (m.Die, m.Inside));
        var d5 = t2.One<Disc>("SELECT * FROM discs WHERE run_id='run-002'")!;
        Assert.Equal(("IN_BIN", true), (d5.State, d5.BinEstimated));
        Assert.Equal(5, Replies("EVENT_SAVED").Count);
    }

    // ═════════════ R1 ↔ R6 연동규격 초안 토픽·필드 (2026-11-14) ═════════════
    private List<JsonObject> On(string topic, string type) => _out.Cmds(topic).Where(r => r.Str("type") == type).ToList();

    [Fact]
    public void Spc_auto_hold_is_off_by_default_until_policy_decided()
        => Assert.False(new RuleOptions().SpcAutoHold);

    [Fact]
    public async Task Spc_warn_only_keeps_feeding_and_marks_nothing_on_hold()
    {
        // 기본값(SpcAutoHold=false): 경고만 남기고 공급은 계속 (R1↔R6 협의 2026-11-17)
        var o = new MesOptions { KpiPublishIntervalS = 0, Database = new DatabaseOptions { Provider = "sqlite", SqliteFile = _file2 } };
        var db = new Db(o.Database);
        db.Init(o, () => _t);
        var outs = new Capture();
        var mes = new MesService(o, db, outs, new LiveHub(), () => _t);
        try
        {
            foreach (var no in new[] { 1, 2, 3 })
            {
                foreach (var (equip, name, extra) in new (string, string, object)[] {
                    ("feeder", "EXIT_IR", new { value = 1 }),
                    ("inspect", "INSPECTED", new { disc = no, result = "NG", angle_deg = 12.0, dies = NgDies() }) })
                {
                    Adv(0.5);
                    var p = JsonNode.Parse(JsonSerializer.Serialize(extra))!.AsObject();
                    p["name"] = name;
                    await mes.HandleAsync($"line/{equip}/event", p.ToJsonString());
                }
            }
            Assert.DoesNotContain(outs.Cmds("mes/line/cmd"), c => c.Str("cmd") == "HOLD_FEED");
            Assert.Empty(outs.Cmds("line/cmd"));
            using var t = db.BeginWrite();
            var a = t.One<Alarm>("SELECT * FROM alarms WHERE code='SPC_WARN'")!;
            Assert.Equal("WARN", a.Level);
            Assert.Contains("D2", a.Message);
            Assert.Null(t.One<Hold>("SELECT * FROM holds"));
            Assert.Equal(0, t.Scalar<long>("SELECT COUNT(*) FROM discs WHERE on_hold=1"));
            Assert.Null(t.One<Alarm>("SELECT * FROM alarms WHERE code='SPC_HOLD'"));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var f in new[] { _file2, _file2 + "-wal", _file2 + "-shm" }) try { File.Delete(f); } catch { }
        }
    }

    [Fact]
    public async Task Draft_topics_event_result_state_and_unknown_agv_state()
    {
        await _mes.HandleAsync("line/mes/event", JsonSerializer.Serialize(new { @event = "INSPECTED", eventId = "evt-1", runId = "run-1", discNo = 3, result = "OK", dies = OkDies() }));
        var saved = Assert.Single(On("mes/line/event/result", "EVENT_SAVED"));
        Assert.Equal("evt-1", saved.Str("eventId"));
        Assert.Empty(On("mes/line/reply", "EVENT_SAVED"));          // 저장 응답은 전용 토픽
        Assert.Single(Replies("EVENT_SAVED"));                       // 예전 토픽에도 같이 (호환)

        await _mes.HandleAsync("agv/state", JsonSerializer.Serialize(new { state = "ERROR" }));
        await _mes.HandleAsync("line/mes/cmd", JsonSerializer.Serialize(new { cmd = "STATE?", cmdId = "c-7" }));
        var st = On("mes/line/reply", "STATE")[^1];
        Assert.Equal(("c-7", true, "UNKNOWN"), (st.Str("cmdId"), st.Bool("mesOnline"), st.Str("agvState")));   // 규격 밖 상태 → UNKNOWN
        await _mes.HandleAsync("line/mes/cmd", JsonSerializer.Serialize(new { cmd = "HELLO", cmdId = "c-8" }));
        Assert.Equal("c-8", On("mes/line/reply", "REQ_ERR")[^1].Str("cmdId"));
    }

    [Fact]
    public async Task Draft_swap_job_id_stage_done_fields_and_error_last_stage()
    {
        _mes.O.Agv.AutoDispatch = false;
        await _mes.HandleAsync("line/mes/cmd", JsonSerializer.Serialize(new { cmd = "SWAP_REQUEST", jobId = "swap-9", dock = "A" }));
        Assert.Equal(("swap-9", "A"), (On("mes/line/reply", "SWAP_ACK")[0].Str("jobId"), On("mes/line/reply", "SWAP_ACK")[0].Str("dock")));
        Assert.Equal("DISPATCHED", On("mes/line/reply", "SWAP_PROGRESS")[^1].Str("stage"));
        var id = _out.Cmds("agv/cmd")[0].Str("id");
        async Task Agv(string n) => await _mes.HandleAsync("agv/event", JsonSerializer.Serialize(new { id, name = n }));
        foreach (var n in new[] { "ACK", "AT_DOCK", "LIFTED", "AT_OUT", "DROPPED" }) await Agv(n);
        Assert.Equal("FULL_REMOVED", On("mes/line/reply", "SWAP_PROGRESS")[^1].Str("stage"));
        foreach (var n in new[] { "AT_SPARE", "LIFTED", "AT_DOCK", "DROPPED", "DONE" }) await Agv(n);
        var done = Assert.Single(On("mes/line/reply", "SWAP_DONE"));
        Assert.Equal(("swap-9", "A", true, true), (done.Str("jobId"), done.Str("dock"), done.Bool("fullRemoved"), done.Bool("emptyPlaced")));

        // 만재 반출 뒤 빈 적재함 배치 실패 → SWAP_ERR + 마지막 확인 단계 FULL_REMOVED
        await _mes.HandleAsync("line/mes/cmd", JsonSerializer.Serialize(new { cmd = "SWAP_REQUEST", jobId = "swap-10", dock = "B" }));
        var id2 = _out.Cmds("agv/cmd")[^1].Str("id");
        foreach (var n in new[] { "ACK", "AT_OUT", "DROPPED", "AT_SPARE" })
            await _mes.HandleAsync("agv/event", JsonSerializer.Serialize(new { id = id2, name = n }));
        await _mes.HandleAsync("agv/event", JsonSerializer.Serialize(new { id = id2, name = "ERR", reason = "빈 팔레트 위치 못 맞춤" }));
        var err = Assert.Single(On("mes/line/reply", "SWAP_ERR"));
        Assert.Equal(("swap-10", "EMPTY_PLACEMENT_FAILED", "FULL_REMOVED"), (err.Str("jobId"), err.Str("reason"), err.Str("lastStage")));
        await _mes.HandleAsync("line/mes/cmd", JsonSerializer.Serialize(new { cmd = "SWAP_REQUEST", dock = "A" }));
        Assert.Equal("MISSING_JOB_ID", On("mes/line/reply", "SWAP_ERR")[^1].Str("reason"));
    }

    [Fact]
    public async Task Draft_hold_disc_cmd_id_on_new_topic_and_result()
    {
        await _mes.HandleAsync("line/mes/event", JsonSerializer.Serialize(new { @event = "INSPECTED", eventId = "e1", runId = "run-018", discNo = 5, result = "OK", dies = OkDies() }));
        await _mes.HoldDiscAsync(5, "조민경", "확인");
        var cmd = _out.Cmds("mes/line/cmd").Last(c => c.Str("cmd") == "HOLD_DISC");
        Assert.Equal((5, "run-018", "확인"), (cmd.Int("discNo"), cmd.Str("runId"), cmd.Str("reason")));
        Assert.NotNull(cmd.Str("cmdId"));
        Assert.Contains(_out.Cmds("line/cmd"), c => c.Str("cmd") == "HOLD_DISC");   // 예전 토픽에도 같이
        await _mes.HandleAsync("line/mes/cmd/result", JsonSerializer.Serialize(new { cmdId = cmd.Str("cmdId"), result = "HOLD_APPLIED" }));
        using var t = T();
        Assert.Equal("HOLD_APPLIED", t.One<Hold>("SELECT * FROM holds WHERE rule_name='DISC'")!.AckResult);
    }

    [Fact]
    public async Task Draft_slot_occupied_false_and_angle_result_unknown()
    {
        async Task E(object b) { Adv(0.5); await _mes.HandleAsync("line/mes/event", JsonSerializer.Serialize(b)); }
        await E(new { @event = "INSPECTED", eventId = "e1", runId = "run-1", discNo = 1, result = "OK", dies = OkDies() });
        await E(new { @event = "SLOT_VERIFIED", eventId = "e2", runId = "run-1", discNo = 1, palletId = "P1", dock = "A", slot = 1, occupied = false, angleResult = "OK" });
        using (var t = T())
        {
            Assert.NotEqual("IN_PALLET", t.One<Disc>("SELECT * FROM discs WHERE run_id='run-1'")!.State);   // 칸이 비어 있으면 적재 완료 아님
            Assert.Equal(1, t.Scalar<long>("SELECT COUNT(*) FROM alarms WHERE code='SLOT_NOT_OCCUPIED'"));
        }
        await E(new { @event = "INSPECTED", eventId = "e3", runId = "run-2", discNo = 2, result = "OK", dies = OkDies() });
        await E(new { @event = "SLOT_VERIFIED", eventId = "e4", runId = "run-2", discNo = 2, palletId = "P1", dock = "A", slot = 2, occupied = true, angleResult = "UNKNOWN", angleDeg = (double?)null });
        using var t2 = T();
        var d = t2.One<Disc>("SELECT * FROM discs WHERE run_id='run-2'")!;
        Assert.Equal(("IN_PALLET", 2, (bool?)null), (d.State, d.SlotNo, d.SlotAngleOk));
    }

    [Fact]
    public async Task Draft_rest_discs_search_by_number_and_detail_by_run_id()
    {
        await _mes.HandleAsync("line/mes/event", JsonSerializer.Serialize(new { @event = "INSPECTED", eventId = "e1", runId = "run-a", discNo = 7, result = "OK", dies = OkDies() }));
        Adv(1);
        await _mes.HandleAsync("line/mes/event", JsonSerializer.Serialize(new { @event = "INSPECTED", eventId = "e2", runId = "run-b", discNo = 7, result = "NG", dies = NgDies("D1", "OPEN") }));
        using var t = T();
        var runs = t.Q<Disc>("SELECT * FROM discs WHERE disc_no=7 ORDER BY id").Select(x => x.RunId).ToList();
        Assert.Equal(["run-a", "run-b"], runs);   // 재투입은 공정 건이 따로 남음 → ?no=7 목록, ?runId= 상세로 구분
    }
}
