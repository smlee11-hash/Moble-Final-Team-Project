using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using WaferMes.Data;
using WaferMes.Services;

namespace WaferMes.Tests;

/// <summary>MES 자동 시험 — 브로커 없이 (SQLite 임시 파일 + 가짜 발행 + 가짜 시계). 실행: dotnet test</summary>
public sealed class MesServiceTests : IDisposable
{
    private sealed class Capture : IMqttOut
    {
        public List<(string Topic, JsonObject P, bool Retain)> Sent { get; } = [];
        public void Publish(string topic, object payload, bool retain = false, Func<bool>? isCurrent = null) =>
            Sent.Add((topic, JsonNode.Parse(payload as string ?? Json.Ser(payload)) as JsonObject ?? [], retain));
        public List<JsonObject> Cmds(string topic) => Sent.Where(s => s.Topic == topic).Select(s => s.P).ToList();
    }

    private readonly string _file = Path.Combine(Path.GetTempPath(), $"mes_test_{Guid.NewGuid():N}.db");
    private readonly string _file2 = Path.Combine(Path.GetTempPath(), $"mes_test2_{Guid.NewGuid():N}.db");
    private DateTime _t = new(2026, 11, 12, 10, 0, 0);
    private readonly Capture _out = new();
    private readonly MesService _mes;
    private readonly Db _db;
    private readonly MesOptions _o;

    public MesServiceTests()
    {
        // AutoDispatch=true + TestMode(가짜 장치 시험): 만재 때 MES가 배차 프로그램에 DISPATCH 요청 (AGV 배차 자체 시험은 AgvDispatcherTests)
        var o = _o = new MesOptions { KpiPublishIntervalS = 0, TestMode = true, Database = new DatabaseOptions { SqliteFile = _file }, Agv = new AgvOptions { AutoDispatch = true }, Rules = new RuleOptions { SpcAutoHold = true } };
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
    public async Task Disc_detail_only_falls_back_to_latest_without_a_selector()
    {
        await NgDisc(5);
        await OkDisc(5);
        List<Disc> passes;
        using (var t = T()) passes = t.Q<Disc>("SELECT * FROM discs WHERE disc_no=5 ORDER BY id");

        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton(_mes);
        builder.Services.AddSingleton<LiveHub>();
        await using var app = builder.Build();
        app.Urls.Add("http://127.0.0.1:0");
        Api.Map(app);
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        foreach (var pass in passes)
        {
            using var response = await http.GetAsync($"/api/discs/5?pass_id={pass.Id}");
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, $"HTTP {response.StatusCode}: {body}");
            var detail = JsonNode.Parse(body);
            Assert.Equal(pass.Id, detail!["disc"]!["id"]!.GetValue<long>());
        }
        var latest = JsonNode.Parse(await http.GetStringAsync("/api/discs/5"));
        Assert.Equal(passes[^1].Id, latest!["disc"]!["id"]!.GetValue<long>());
        using var missing = await http.GetAsync("/api/discs/5?pass_id=999999");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task Line_alarm_snapshot_reconciles_only_line_alarms_and_keeps_distinct_ids()
    {
        _o.Rules.SpcAutoHold = false;
        for (var i = 1; i <= 3; i++) await NgDisc(i, "D1", "OPEN");
        Assert.Contains(_mes.ActiveAlarms(), a => a.Code == "SPC_WARN");

        const string a = """{"alarmId":"r1-1","code":"FEED_JAM","level":"ALARM","detail":"출구 IR 없음"}""";
        const string b = """{"alarmId":"r1-2","code":"FEED_JAM","level":"ALARM"}""";
        await _mes.HandleAsync("line/alarm", $"[{a},{b}]");
        await _mes.HandleAsync("line/alarm", $"[{a},{b}]");
        using (var t = T()) Assert.Equal(2, t.Scalar<long>("SELECT COUNT(*) FROM alarms WHERE source='LINE' AND cleared_at IS NULL"));
        await _mes.HandleAsync("line/alarm", """[{}]""");
        using (var t = T()) Assert.Equal(2, t.Scalar<long>("SELECT COUNT(*) FROM alarms WHERE source='LINE' AND cleared_at IS NULL"));
        Adv(5);
        await _mes.HandleAsync("line/alarm", $"[{b}]");
        using (var t = T()) Assert.Equal("r1-2", t.One<Alarm>("SELECT * FROM alarms WHERE source='LINE' AND cleared_at IS NULL")!.LineAlarmId);
        Adv(5);
        await _mes.HandleAsync("line/alarm", "[]");
        using (var t = T())
        {
            Assert.Equal(2, t.Scalar<long>("SELECT COUNT(*) FROM alarms WHERE source='LINE' AND cleared_at IS NOT NULL"));
            Assert.Equal(0, t.Scalar<long>("SELECT COUNT(*) FROM alarms WHERE code='UNKNOWN'"));
        }
        Assert.Contains(_mes.ActiveAlarms(), alarm => alarm.Code == "SPC_WARN");
    }

    [Fact]
    public async Task R1_line_run_states_measure_actual_productive_time()
    {
        await OkDisc(1);
        var started = _t;
        await _mes.HandleAsync("line/state", """{"run":"RUNNING","mode":"AUTO"}""");
        Adv(6);
        await _mes.HandleAsync("line/state", """{"run":"RUNNING","mode":"AUTO"}""");
        Adv(4);
        await _mes.HandleAsync("line/state", """{"run":"PAUSED","mode":"AUTO"}""");
        Adv(5);
        await _mes.HandleAsync("line/state", """{"run":"IDLE","mode":"AUTO"}""");
        Adv(5);

        using var t = T();
        var spans = t.Q<EquipState>("SELECT * FROM equipment_states WHERE equip='line' ORDER BY id");
        Assert.Equal(["RUNNING", "PAUSED", "IDLE"], spans.Select(s => s.State));
        Assert.Equal([started, started.AddSeconds(10), started.AddSeconds(15)], spans.Select(s => s.StartedAt));
        Assert.Equal(10.0, JsonNode.Parse(Json.Ser(_mes.Kpi()))!["oee"]!.AsObject().Dbl("run_time_s"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R1_disconnect_stops_productive_time_with_replayed_run_state(bool offlineFirst)
    {
        await OkDisc(1);
        var started = _t;
        const string running = """{"run":"RUNNING","mode":"AUTO"}""";
        const string offline = """[{"device":"R1","owner":"R1","connected":false}]""";
        const string online = """[{"device":"R1","owner":"R1","connected":true}]""";
        await _mes.HandleAsync("line/state", running);
        Adv(10);
        if (offlineFirst) await _mes.HandleAsync("line/link", offline);
        await _mes.HandleAsync("line/state", running, retained: true);
        if (!offlineFirst) await _mes.HandleAsync("line/link", offline);
        await _mes.HandleAsync("line/state", running);
        Adv(20);
        Assert.Equal(10.0, JsonNode.Parse(Json.Ser(_mes.Kpi()))!["oee"]!.AsObject().Dbl("run_time_s"));
        using (var t = T())
        {
            var spans = t.Q<EquipState>("SELECT * FROM equipment_states WHERE equip='line' ORDER BY id");
            Assert.Equal(["RUNNING", "COMM_LOST"], spans.Select(s => s.State));
            Assert.Equal(started.AddSeconds(10), spans[1].StartedAt);
        }
        await _mes.HandleAsync("line/link", online);
        await _mes.HandleAsync("line/state", running, retained: true);
        Adv(2);
        Assert.Equal(10.0, JsonNode.Parse(Json.Ser(_mes.Kpi()))!["oee"]!.AsObject().Dbl("run_time_s"));
        await _mes.HandleAsync("line/state", running);
        Adv(5);
        Assert.Equal(15.0, JsonNode.Parse(Json.Ser(_mes.Kpi()))!["oee"]!.AsObject().Dbl("run_time_s"));
    }

    [Fact]
    public async Task Mes_broker_disconnect_stops_productive_time()   // R6-13
    {
        await OkDisc(1);
        _mes.MqttConnected = true;
        await _mes.TickAsync();
        await _mes.HandleAsync("line/state", """{"run":"RUNNING","mode":"AUTO"}""");
        Adv(10);
        _mes.MqttConnected = false;                                        // MES 자신이 브로커에서 끊김
        await _mes.TickAsync();
        Adv(20);
        Assert.Equal(10.0, JsonNode.Parse(Json.Ser(_mes.Kpi()))!["oee"]!.AsObject().Dbl("run_time_s"));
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
    public void Sqlite_schema_includes_dock_request_history()
    {
        var sql = new Db(new DatabaseOptions()).SchemaSql();
        Assert.Equal(13, sql.Split("CREATE TABLE").Length - 1);
        Assert.Contains("CREATE TABLE IF NOT EXISTS agv_dock_requests", sql);
        Assert.Contains("INTEGER PRIMARY KEY AUTOINCREMENT", sql);
        Assert.DoesNotContain("ENGINE=InnoDB", sql);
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
        await _mes.HandleAsync("line/req", "STATE? req-1");   // 글자 형식 · 배차 프로그램 소식 없음 → UNKNOWN
        var r = Replies("STATE")[^1];
        Assert.Equal(("req-1", true, true, "UNKNOWN"), (r.Str("reqId"), r.Bool("mesOnline"), r.Bool("dbWritable"), r.Str("agvState")));
        // 역할 분담 v2: AGV 상태는 배차 프로그램이 agv/dispatch/state 로 알려 줌
        await _mes.HandleAsync("agv/dispatch/state", JsonSerializer.Serialize(new { online = true, agv_state = "IDLE", paused = false }));
        await _mes.HandleAsync("line/req", JsonSerializer.Serialize(new { type = "STATE?", reqId = "req-2" }));   // JSON 형식
        Assert.Equal(("req-2", "IDLE"), (Replies("STATE")[^1].Str("reqId"), Replies("STATE")[^1].Str("agvState")));
        Adv(31);   // 배차 프로그램 소식이 끊김 (StateStaleS 30 s)
        await _mes.HandleAsync("line/req", "STATE? req-2b");
        Assert.Equal("UNKNOWN", Replies("STATE")[^1].Str("agvState"));
        await _mes.HandleAsync("agv/dispatch/state", JsonSerializer.Serialize(new { online = false }));   // 배차 프로그램 꺼짐 (Last Will)
        await _mes.HandleAsync("line/req", "STATE? req-2c");
        Assert.Equal("UNKNOWN", Replies("STATE")[^1].Str("agvState"));
        _mes.O.Agv.Enabled = false;
        await _mes.HandleAsync("line/req", "STATE? req-3");
        Assert.Equal("NOT_CONFIGURED", Replies("STATE")[^1].Str("agvState"));
    }

    [Fact]
    public async Task R1_state_spare_counts_only_empty_unassigned_pallets_at_spare_docks()
    {
        async Task<JsonObject> State(string id)
        {
            await _mes.HandleAsync("line/mes/cmd", $$"""{"cmd":"STATE?","cmdId":"{{id}}"}""");
            var reply = Replies("STATE")[^1];
            Assert.Equal(id, reply.Str("cmdId"));
            return reply;
        }

        Assert.Equal(2, (await State("spare-initial")).Int("spare"));
        using (var t = _db.BeginWrite())
        {
            // 활성 작업에 배정된 코드가 SPARE로 잘못 남아 있어도 다시 배정하지 않는다.
            t.Exec("""
                INSERT INTO agv_tasks(cmd_id,cmd,dock,spare_pallet,trigger_src,status,created_at)
                VALUES('A900','SWAP','A','P3','R1','SENT',@now)
                """, new { now = _t });
            t.Commit();
        }
        Assert.Equal(1, (await State("spare-assigned")).Int("spare"));
        using (var t = _db.BeginWrite())
        {
            t.Exec("UPDATE pallets SET status='RESERVED' WHERE code='P3'");
            t.Exec("UPDATE pallets SET dock=NULL WHERE code='P4'");
            t.Commit();
        }
        Assert.Equal(0, (await State("spare-empty")).Int("spare"));
        using (var t = _db.BeginWrite())
        {
            // 반납을 확인해 예비 위치와 빈 상태를 함께 기록한다.
            t.Exec("UPDATE pallets SET dock='S2', status='SPARE' WHERE code='P4'");
            t.Commit();
        }
        Assert.Equal(1, (await State("spare-returned")).Int("spare"));
        using (var t = _db.BeginWrite())
        {
            var disc = t.Insert("INSERT INTO discs(pass_no,result,state,inspected_at) VALUES(1,'OK','IN_PALLET',@now)", new { now = _t });
            t.Exec("""
                INSERT INTO pallet_slots(pallet_id,slot_no,disc_id,placed_at)
                SELECT id,1,@disc,@now FROM pallets WHERE code='P4'
                """, new { disc, now = _t });
            t.Commit();
        }
        Assert.Equal(0, (await State("spare-occupied")).Int("spare"));
    }

    [Fact]
    public async Task R1_state_reports_unknown_instead_of_zero_when_spare_read_fails()
    {
        await _mes.FlushAsync();
        using (var t = _db.BeginWrite())
        {
            t.Exec("ALTER TABLE pallet_slots RENAME TO unavailable_slots");
            t.Commit();
        }
        await _mes.HandleAsync("line/mes/cmd", """{"cmd":"STATE?","cmdId":"spare-unavailable"}""");
        var reply = Replies("STATE")[^1];
        Assert.Equal("spare-unavailable", reply.Str("cmdId"));
        Assert.True(reply.Bool("mesOnline"));
        Assert.True(reply.ContainsKey("spare"));
        Assert.Null(reply["spare"]);
    }

    [Fact]
    public async Task R1_manual_swap_is_answered_only_by_the_dispatcher()
    {
        await _mes.HandleAsync("line/mes/cmd", """{"cmd":"SWAP_TEST","jobId":"manual-a","dock":"A"}""");
        Assert.DoesNotContain(_out.Sent, msg => msg.Topic == "mes/line/reply" || msg.Topic == "mes/reply");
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
        var release = _out.Cmds("line/cmd").Last(c => c.Str("cmd") == "RELEASE_DISC" && c.Int("discNo") == 5);
        await _mes.HandleAsync("line/cmd/ack", JsonSerializer.Serialize(new { id = release.Str("id"), result = "DONE" }));
        // 라인이 요청을 접수한 뒤 기존 이송을 끝낸 원판 → 작업자가 최종 위치 확인 후 [회수 완료]
        Assert.True((await _mes.HoldDiscAsync(5, "조민경", "다시")).Ok);
        var cmd2 = _out.Cmds("line/cmd").Last(c => c.Str("cmd") == "HOLD_DISC");
        await _mes.HandleAsync("line/cmd/ack", JsonSerializer.Serialize(new { id = cmd2.Str("id"), result = "ALREADY_FINISHED" }));
        long hid2;
        using (var t2 = T())
        {   // MES에는 아직 최종 위치(적재·수거) 기록이 없음 → 회수 대상이 아니라 '분리 불가, 위치 확인 기다림'
            var h = t2.One<Hold>("SELECT * FROM holds WHERE cmd_id=@c", new { c = cmd2.Str("id") })!;
            Assert.Equal(("FAILED", (DateTime?)null), (h.Separation, h.ReleasedAt));
            hid2 = h.Id;
        }
        Assert.False((await _mes.RecoverHoldAsync(hid2, "조민경", "위치 모름")).Ok);   // 최종 위치 확인 전에는 회수 완료를 받지 않음
        await R1Ev("robot", new { @event = "SLOT_VERIFIED", eventId = "e2", runId = "run-018", discNo = 5, palletId = "P1", slot = "A1", angleErrDeg = 1.0 });
        using (var t2 = T())
        {   // 최종 적재 위치 확인 → 회수 대상
            var h = t2.One<Hold>("SELECT * FROM holds WHERE id=@hid2", new { hid2 })!;
            Assert.Equal(("RECOVER", "P1-1"), (h.Separation, h.Location));
        }
        Assert.True((await _mes.RecoverHoldAsync(hid2, "조민경", "책상으로 가져감")).Ok);
        Assert.DoesNotContain(_out.Cmds("line/cmd"), c => c.Str("cmd") == "RELEASE_DISC" && c.Str("holdId") == cmd2.Str("id"));   // 라인 밖 원판 → 해제 명령 없음
        using var t3 = T();
        var h3 = t3.One<Hold>("SELECT * FROM holds WHERE id=@hid2", new { hid2 })!;
        Assert.Equal(("RECOVERED", "조민경"), (h3.Separation, h3.RecoveredBy));
        Assert.NotNull(h3.ReleasedAt);
        var d5 = t3.One<Disc>("SELECT * FROM discs WHERE disc_no=5 ORDER BY id DESC LIMIT 1")!;
        Assert.Equal(("REMOVED", false), (d5.State, d5.OnHold));
    }

    [Fact]
    public async Task R1_release_done_comes_with_release_cmd_id_and_in_motion_then_finished()
    {
        // R1 회신(2026-11-17): 해제 결과 DONE은 해제 요청 ID로, 이송 중이면 IN_MOTION → 끝나면 ALREADY_FINISHED
        await R1Ev("inspect", new { @event = "INSPECTED", eventId = "e1", runId = "run-018", discNo = 5, result = "OK", dies = OkDies() });
        await _mes.HoldDiscAsync(5, "조민경", "확인");
        var hold = _out.Cmds("mes/line/cmd").Last(c => c.Str("cmd") == "HOLD_DISC");
        await _mes.HandleAsync("line/mes/cmd/result", JsonSerializer.Serialize(new { cmdId = hold.Str("cmdId"), result = "HOLD_APPLIED" }));
        long hid; using (var t = T()) hid = t.One<Hold>("SELECT * FROM holds WHERE rule_name='DISC'")!.Id;
        await _mes.ReleaseHoldAsync(hid, "조민경", "확인 끝");
        var rel = _out.Cmds("mes/line/cmd").Last(c => c.Str("cmd") == "RELEASE_DISC");
        Assert.Equal((hold.Str("cmdId"), "run-018", 5), (rel.Str("holdId"), rel.Str("cycleId"), rel.Int("discNo")));
        using (var t = T())
        {
            var h = t.One<Hold>("SELECT * FROM holds WHERE id=@hid", new { hid })!;
            Assert.Equal((rel.Str("cmdId"), (string?)null, (DateTime?)null), (h.ReleaseCmdId, h.ReleaseAck, h.ReleasedAt));
            Assert.True(t.One<Disc>("SELECT * FROM discs WHERE cycle_id='run-018'")!.OnHold);
        }
        await _mes.HandleAsync("line/mes/cmd/result", JsonSerializer.Serialize(new { cmdId = rel.Str("cmdId"), result = "DONE" }));
        using (var t = T())
        {
            var h = t.One<Hold>("SELECT * FROM holds WHERE id=@hid", new { hid })!;
            Assert.Equal(("HOLD_APPLIED", "DONE"), (h.AckResult, h.ReleaseAck));
            Assert.NotNull(h.ReleasedAt);
            Assert.False(t.One<Disc>("SELECT * FROM discs WHERE cycle_id='run-018'")!.OnHold);
        }

        // 이송 중 보류는 정지·위치 확인 상태를 표시하고 기존 이송이 끝나면 회수 대상으로 전환한다.
        await _mes.HoldDiscAsync(5, "조민경", "이송 중");
        var hold2 = _out.Cmds("mes/line/cmd").Last(c => c.Str("cmd") == "HOLD_DISC");
        await _mes.HandleAsync("line/mes/cmd/result", JsonSerializer.Serialize(new { cmdId = hold2.Str("cmdId"), result = "ACK" }));
        await _mes.HandleAsync("line/mes/cmd/result", JsonSerializer.Serialize(new { cmdId = hold2.Str("cmdId"), result = "IN_MOTION" }));
        using (var t = T())
        {
            var h = t.One<Hold>("SELECT * FROM holds WHERE cmd_id=@c", new { c = hold2.Str("cmdId") })!;
            Assert.Equal(("IN_MOTION", (string?)null, (DateTime?)null), (h.AckResult, h.Separation, h.ReleasedAt));
        }
        await R1Ev("robot", new { @event = "AUX_EMPTY", eventId = "e2", runId = "run-018", discNo = 5 });   // 최종 위치: 수거함
        await _mes.HandleAsync("line/mes/cmd/result", JsonSerializer.Serialize(new { cmdId = hold2.Str("cmdId"), result = "ALREADY_FINISHED" }));
        using (var t = T())
        {
            var h = t.One<Hold>("SELECT * FROM holds WHERE cmd_id=@c", new { c = hold2.Str("cmdId") })!;
            Assert.Equal(("ALREADY_FINISHED", "RECOVER", "수거함", (DateTime?)null), (h.AckResult, h.Separation, h.Location, h.ReleasedAt));
            Assert.Equal(1, t.Scalar<long>("SELECT COUNT(*) FROM discs WHERE on_hold=1"));   // 회수 전까지 보류 표시 유지
        }
    }

    [Fact]
    public async Task Current_cycle_hold_uses_exact_identity_and_rejection_only_clears_its_provisional_hold()
    {
        await R1Ev("inspect", new { @event = "INSPECTED", eventId = "old-1", runId = "run", cycleId = "old", discNo = 5, result = "OK", dies = OkDies() });
        await R1Ev("robot", new { @event = "SLOT_VERIFIED", eventId = "old-2", runId = "run", cycleId = "old", discNo = 5, palletId = "P1", slot = "A1" });
        await R1Ev("inspect", new { @event = "INSPECTED", eventId = "active-1", runId = "run", cycleId = "active", discNo = 5, result = "OK", dies = OkDies() });
        using (var t = _db.BeginWrite())
        {
            t.Exec("UPDATE discs SET on_hold=1 WHERE cycle_id='old'");
            t.Commit();
        }

        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton(_mes);
        builder.Services.AddSingleton<LiveHub>();
        await using var app = builder.Build();
        app.Urls.Add("http://127.0.0.1:0");
        Api.Map(app);
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        async Task<JsonObject> Detail(string cycle) =>
            JsonNode.Parse(await http.GetStringAsync($"/api/discs/5?cycleId={cycle}"))!.AsObject();

        async Task<bool> RequestHold(int no, string? cycleId)
        {
            using var response = await http.PostAsJsonAsync($"/api/discs/{no}/hold", new { cycleId, by = "민경" });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject().Bool("ok") == true;
        }

        Assert.False((await Detail("old")).Bool("can_hold"));
        Assert.True((await Detail("active")).Bool("can_hold"));
        using var wrongSelector = await http.GetAsync("/api/discs/5?cycleId=run");
        Assert.Equal(HttpStatusCode.NotFound, wrongSelector.StatusCode);
        Assert.False(await RequestHold(5, null));
        Assert.False(await RequestHold(5, "old"));
        Assert.False(await RequestHold(5, "unknown"));
        Assert.False(await RequestHold(7, "active"));
        Assert.DoesNotContain(_out.Cmds("mes/line/cmd"), c => c.Str("cmd") == "HOLD_DISC");

        Assert.True(await RequestHold(5, "active"));
        var hold = Assert.Single(_out.Cmds("mes/line/cmd"), c => c.Str("cmd") == "HOLD_DISC");
        Assert.Equal(("active", 5), (hold.Str("cycleId"), hold.Int("discNo")));
        await _mes.HandleAsync("line/mes/cmd/result", JsonSerializer.Serialize(new
        {
            cmdId = hold.Str("cmdId"), result = "IN_MOTION", holdPoint = "PICKUP"
        }));
        using (var t = T())
        {
            var h = t.One<Hold>("SELECT * FROM holds")!;
            Assert.Equal("IN_MOTION:PICKUP", h.AckResult);
            Assert.Null(h.Separation);
        }
        await _mes.HandleAsync("line/mes/cmd/result", JsonSerializer.Serialize(new
        {
            cmdId = hold.Str("cmdId"), result = "ERR", reason = "CYCLE_ALREADY_FINISHED"
        }));

        var result = (await Detail("active"))["hold"]!.AsObject();
        Assert.Equal(("ERR", "CYCLE_ALREADY_FINISHED"), (result.Str("ack"), result.Str("reason")));
        Assert.Null((await Detail("old"))["hold"]);
        using var check = T();
        var rejected = check.One<Hold>("SELECT * FROM holds")!;
        Assert.Equal(("ERR", "CYCLE_ALREADY_FINISHED"), (rejected.AckResult, rejected.AckReason));
        Assert.NotNull(rejected.ReleasedAt);
        Assert.True(check.One<Disc>("SELECT * FROM discs WHERE cycle_id='old'")!.OnHold);
        Assert.False(check.One<Disc>("SELECT * FROM discs WHERE cycle_id='active'")!.OnHold);
    }

    [Fact]
    public async Task Disc_release_retains_exact_cycle_on_rejection_retry_and_unconfirmed_response()
    {
        await R1Ev("inspect", new { @event = "INSPECTED", eventId = "old-1", runId = "run", cycleId = "old", discNo = 5, result = "OK", dies = OkDies() });
        await R1Ev("robot", new { @event = "SLOT_VERIFIED", eventId = "old-2", runId = "run", cycleId = "old", discNo = 5, palletId = "P1", slot = "A1" });
        await R1Ev("inspect", new { @event = "INSPECTED", eventId = "active-1", runId = "run", cycleId = "active", discNo = 5, result = "OK", dies = OkDies() });
        using (var t = _db.BeginWrite())
        {
            t.Exec("UPDATE discs SET on_hold=1 WHERE cycle_id='old'");
            t.Commit();
        }

        async Task Reply(JsonObject command, string result, string? reason = null) =>
            await _mes.HandleAsync("line/mes/cmd/result", JsonSerializer.Serialize(new { cmdId = command.Str("cmdId"), result, reason }));

        Assert.True((await _mes.HoldDiscAsync(5, "active", "민경", null)).Ok);
        var hold = Assert.Single(_out.Cmds("mes/line/cmd"), c => c.Str("cmd") == "HOLD_DISC");
        await Reply(hold, "IN_MOTION");
        long hid;
        using (var t = T()) hid = t.One<Hold>("SELECT * FROM holds")!.Id;

        Assert.True((await _mes.ReleaseHoldAsync(hid, "민경", null)).Ok);
        var first = _out.Cmds("mes/line/cmd").Last(c => c.Str("cmd") == "RELEASE_DISC");
        Assert.Equal((hold.Str("cmdId"), "active", 5), (first.Str("holdId"), first.Str("cycleId"), first.Int("discNo")));
        Assert.False((await _mes.ReleaseHoldAsync(hid, "민경", null)).Ok);
        await Reply(first, "ERR", "NOT_PAUSED");
        using (var t = T())
        {
            var retained = t.One<Hold>("SELECT * FROM holds")!;
            Assert.Equal(("ERR", "NOT_PAUSED"), (retained.ReleaseAck, retained.ReleaseReason));
            Assert.Null(retained.ReleasedAt);
            Assert.True(t.One<Disc>("SELECT * FROM discs WHERE cycle_id='active'")!.OnHold);
        }
        await Reply(hold, "HOLD_APPLIED");

        Assert.True((await _mes.ReleaseHoldAsync(hid, "민경", "확인")).Ok);
        var second = _out.Cmds("mes/line/cmd").Last(c => c.Str("cmd") == "RELEASE_DISC");
        Assert.NotEqual(first.Str("cmdId"), second.Str("cmdId"));
        await Reply(first, "DONE");
        Adv(45);
        using (var t = T())
        {
            var retained = t.One<Hold>("SELECT * FROM holds")!;
            Assert.True(_mes.IsDiscReleaseUnconfirmed(retained));
            Assert.Null(retained.ReleasedAt);
            Assert.True(t.One<Disc>("SELECT * FROM discs WHERE cycle_id='active'")!.OnHold);
        }
        var reopenedOut = new Capture();
        var reopened = new MesService(_o, new Db(_o.Database), reopenedOut, new LiveHub(), () => _t);
        Assert.True((await reopened.ReleaseHoldAsync(hid, "다른 작업자", null)).Ok);
        var retry = Assert.Single(reopenedOut.Cmds("mes/line/cmd"), c => c.Str("cmd") == "RELEASE_DISC");
        Assert.True(JsonNode.DeepEquals(second, retry));
        await reopened.HandleAsync("line/mes/cmd/result", JsonSerializer.Serialize(new { cmdId = second.Str("cmdId"), result = "DONE" }));

        using var check = T();
        Assert.Equal("DONE", check.One<Hold>("SELECT * FROM holds")!.ReleaseAck);
        Assert.NotNull(check.One<Hold>("SELECT * FROM holds")!.ReleasedAt);
        Assert.True(check.One<Disc>("SELECT * FROM discs WHERE cycle_id='old'")!.OnHold);
        Assert.False(check.One<Disc>("SELECT * FROM discs WHERE cycle_id='active'")!.OnHold);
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
        var o = new MesOptions { KpiPublishIntervalS = 0, Database = new DatabaseOptions { SqliteFile = _file2 } };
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
    public async Task Hold_disc_carries_latest_online_r1_connection_id()   // H-009 · R1 #119
    {
        async Task<JsonObject> Hold(int no)
        {
            await _mes.HandleAsync("line/mes/event", JsonSerializer.Serialize(new { @event = "INSPECTED", eventId = $"e{no}", runId = $"run-{no}", discNo = no, result = "OK", dies = OkDies() }));
            Assert.True((await _mes.HoldDiscAsync(no, "조민경", "확인")).Ok);
            return _out.Cmds("mes/line/cmd").Last(c => c.Str("cmd") == "HOLD_DISC");
        }
        static string Link(bool connected, string? id) => JsonSerializer.Serialize(new object[]
        {
            new { device = "R1", owner = "R1", connected, r1ConnectionId = id },
            new { device = "CAM1", owner = "R3", connected = true },
        });

        // line/link를 아직 못 받음 → 기존 형식(필드 없음)으로 보냄
        Assert.False((await Hold(1)).ContainsKey("r1ConnectionId"));

        await _mes.HandleAsync("line/link", Link(true, "conn-a"));
        var first = await Hold(2);
        Assert.Equal("conn-a", first.Str("r1ConnectionId"));
        Assert.Contains(_out.Cmds("line/cmd"), c => c.Str("cmd") == "HOLD_DISC" && c.Str("r1ConnectionId") == "conn-a");   // 예전 토픽도 같은 본문

        // R1 재연결 → 그 뒤 요청은 새 ID
        await _mes.HandleAsync("line/link", Link(false, null));
        Assert.False((await Hold(3)).ContainsKey("r1ConnectionId"));   // 오프라인 중에는 이전 ID를 쓰지 않음
        await _mes.HandleAsync("line/link", Link(true, "conn-b"));
        Assert.Equal("conn-b", (await Hold(4)).Str("r1ConnectionId"));

        // ID를 주지 않는 이전 R1 실행본 → 필드 없이 보냄
        await _mes.HandleAsync("line/link", Link(true, null));
        Assert.False((await Hold(5)).ContainsKey("r1ConnectionId"));

        // 이미 보낸 요청의 결과 처리는 그대로
        await _mes.HandleAsync("line/mes/cmd/result", JsonSerializer.Serialize(new { cmdId = first.Str("cmdId"), result = "HOLD_APPLIED" }));
        using var t = T();
        Assert.Equal("HOLD_APPLIED", t.One<Hold>("SELECT * FROM holds WHERE cmd_id=@c", new { c = first.Str("cmdId") })!.AckResult);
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

    // ═════════════ R1 역할 분담 v2 연동 협의안 (2026-11-18) ═════════════
    private static JsonObject J(object o) => JsonNode.Parse(Json.Ser(o))!.AsObject();

    /// <summary>웹에서 예약 → R1이 착수 확인 뒤 LOT_ACTIVATE → 활성화된 로트 번호</summary>
    private async Task<string> ReserveAndActivate(string reqId, string cmdId)
    {
        var lotNo = J(await _mes.StartLotAsync(null, 10, "조민경", reqId)).Str("lot_no")!;
        Adv(1);
        await _mes.HandleAsync("line/mes/cmd", JsonSerializer.Serialize(new { cmd = "LOT_ACTIVATE", cmdId, lotNo }));
        return lotNo;
    }

    private async Task V2(object body) { Adv(0.5); await _mes.HandleAsync("line/mes/event", JsonSerializer.Serialize(body)); }

    [Fact]
    public async Task V2_lot_reserved_then_activated_by_line_once()
    {
        await OkDisc(1);   // 예약 전 생산 → 자동 로트
        var r1 = J(await _mes.StartLotAsync(null, 10, "조민경", "web-1"));
        var pend = r1.Str("lot_no")!;
        Assert.Equal("PENDING", r1.Str("status"));
        Assert.True(J(await _mes.StartLotAsync(null, 10, "조민경", "web-1")).Bool("again"));   // 같은 요청 재전송 → 같은 예약
        Assert.False(J(await _mes.StartLotAsync(null, 5, "조민경", "web-2")).Bool("ok"));      // 예약은 하나만
        Assert.Equal(pend, _out.Cmds("mes/lot")[^1]["next"]!["lot_no"]!.GetValue<string>());
        using (var t = T()) Assert.Equal(1, t.Scalar<long>("SELECT COUNT(*) FROM lots WHERE status='RUN'"));   // 아직 이전 로트 진행 중

        await _mes.HandleAsync("line/mes/cmd", JsonSerializer.Serialize(new { cmd = "LOT_ACTIVATE", cmdId = "r1-1", lotNo = pend }));
        var ok = On("mes/line/reply", "LOT_ACTIVATED")[^1];
        Assert.Equal(("r1-1", pend, 1), (ok.Str("cmdId"), ok.Str("lotNo"), ok.Int("recipeVersion")));
        Assert.StartsWith("AUTO-", ok.Str("prevLotNo"));
        using (var t = T())
        {
            var run = Assert.Single(t.Q<Lot>("SELECT * FROM lots WHERE status='RUN'"));
            Assert.Equal((pend, "r1-1"), (run.LotNo, run.ActivateCmdId));
            Assert.Equal(1, t.Scalar<long>("SELECT COUNT(*) FROM lots WHERE status='DONE'"));
        }
        Assert.Equal(pend, _out.Cmds("mes/lot")[^1].Str("lot_no"));
        Assert.Null(_out.Cmds("mes/lot")[^1]["next"]);

        await _mes.HandleAsync("line/mes/cmd", JsonSerializer.Serialize(new { cmd = "LOT_ACTIVATE", cmdId = "r1-1", lotNo = pend }));   // 응답을 못 받아 재전송
        Assert.True(On("mes/line/reply", "LOT_ACTIVATED")[^1].Bool("again"));
        using (var t = T()) Assert.Equal(1, t.Scalar<long>("SELECT COUNT(*) FROM lots WHERE status='DONE'"));   // 다시 바꾸지 않음
        await _mes.HandleAsync("line/mes/cmd", JsonSerializer.Serialize(new { cmd = "LOT_ACTIVATE", cmdId = "r1-2", lotNo = "L-X" }));
        Assert.Equal("NO_PENDING_LOT", On("mes/line/reply", "LOT_ERR")[^1].Str("reason"));

        // 예약 → 취소, 다른 번호로 활성화 요청 → LOT_MISMATCH
        var p2 = J(await _mes.StartLotAsync(null, 3, "조민경", "web-3")).Str("lot_no")!;
        await _mes.HandleAsync("line/mes/cmd", JsonSerializer.Serialize(new { cmd = "LOT_ACTIVATE", cmdId = "r1-3", lotNo = "L-OTHER" }));
        Assert.Equal(("LOT_MISMATCH", p2), (On("mes/line/reply", "LOT_ERR")[^1].Str("reason"), On("mes/line/reply", "LOT_ERR")[^1].Str("pendingLotNo")));
        Assert.True(J(await _mes.CancelPendingLotAsync()).Bool("ok"));
        using var t2 = T();
        Assert.Equal("CANCELED", t2.One<Lot>("SELECT * FROM lots WHERE lot_no=@p2", new { p2 })!.Status);
        Assert.Equal(pend, t2.One<Lot>("SELECT * FROM lots WHERE status='RUN'")!.LotNo);
    }

    [Fact]
    public async Task V2_drain_done_does_not_end_lot()
    {
        var lotA = await ReserveAndActivate("w-1", "r1-1");
        await Ev("line", "DRAIN_DONE");
        using var t = T();
        Assert.Equal("RUN", t.One<Lot>("SELECT * FROM lots WHERE lot_no=@lotA", new { lotA })!.Status);
    }

    [Fact]
    public async Task V2_late_result_goes_to_its_lot_and_unknown_lot_needs_check()
    {
        var lotA = await ReserveAndActivate("w-1", "r1-1");
        await V2(new { @event = "INSPECTED", eventId = "e1", runId = "run-7", cycleId = "c-1", lotNo = lotA, recipeVersion = 1, discNo = 5, result = "OK", dies = OkDies() });
        var saved = On("mes/line/event/result", "EVENT_SAVED")[^1];
        Assert.Equal(("c-1", lotA, "ASSIGNED"), (saved.Str("cycleId"), saved.Str("lotNo"), saved.Str("lotStatus")));

        var lotB = await ReserveAndActivate("w-2", "r1-2");   // 로트 바뀜 → A 종료
        // A의 늦은 결과: 적재 확인 + A로 투입됐던 다른 원판의 검사 결과
        await V2(new { @event = "SLOT_VERIFIED", eventId = "e2", runId = "run-7", cycleId = "c-1", lotNo = lotA, discNo = 5, palletId = "P1", slot = "A1", angleErrDeg = 1.0 });
        await V2(new { @event = "INSPECTED", eventId = "e3", runId = "run-7", cycleId = "c-2", lotNo = lotA, recipeVersion = 1, discNo = 6, result = "NG", dies = NgDies() });
        // 같은 처리 건 검사 결과가 다른 eventId로 다시 옴 → 원판을 새로 만들지 않음
        await V2(new { @event = "INSPECTED", eventId = "e3b", runId = "run-7", cycleId = "c-2", lotNo = lotA, recipeVersion = 1, discNo = 6, result = "NG", dies = NgDies() });
        // 모르는 로트 번호 → 저장은 하고 '귀속 확인 필요'
        await V2(new { @event = "INSPECTED", eventId = "e4", runId = "run-8", cycleId = "c-3", lotNo = "L-NOPE", recipeVersion = 1, discNo = 7, result = "OK", dies = OkDies() });
        Assert.Equal(("L-NOPE", "UNASSIGNED"), (On("mes/line/event/result", "EVENT_SAVED")[^1].Str("lotNo"), On("mes/line/event/result", "EVENT_SAVED")[^1].Str("lotStatus")));

        long d7;
        using (var t = T())
        {
            var a = t.One<Lot>("SELECT * FROM lots WHERE lot_no=@lotA", new { lotA })!;
            Assert.Equal("DONE", a.Status);
            var d5 = t.One<Disc>("SELECT * FROM discs WHERE cycle_id='c-1'")!;
            Assert.Equal((a.Id, "IN_PALLET", "run-7", 1), (d5.LotId, d5.State, d5.RunId, d5.RecipeVersion));
            Assert.Equal(a.Id, t.Scalar<long>("SELECT lot_id FROM events WHERE name='SLOT_VERIFIED'"));
            Assert.Equal(1, t.Scalar<long>("SELECT COUNT(*) FROM discs WHERE cycle_id='c-2'"));
            Assert.Equal(a.Id, t.One<Disc>("SELECT * FROM discs WHERE cycle_id='c-2'")!.LotId);
            var u = t.One<Disc>("SELECT * FROM discs WHERE cycle_id='c-3'")!;
            Assert.Equal(((long?)null, "UNKNOWN_LOT"), (u.LotId, u.LotCheck));
            d7 = u.Id;
        }
        Assert.True((await _mes.AssignLotAsync(d7, lotB, "조민경")).Ok);
        using var t2 = T();
        var b = t2.One<Lot>("SELECT * FROM lots WHERE lot_no=@lotB", new { lotB })!;
        var d = t2.One<Disc>("SELECT * FROM discs WHERE id=@d7", new { d7 })!;
        Assert.Equal((b.Id, (string?)null), (d.LotId, d.LotCheck));
    }

    [Fact]
    public async Task V2_in_motion_hold_is_separated_then_recovered()
    {
        var lotA = await ReserveAndActivate("w-1", "r1-1");
        await V2(new { @event = "INSPECTED", eventId = "e1", runId = "run-1", cycleId = "c-9", lotNo = lotA, recipeVersion = 1, discNo = 6, result = "OK", dies = OkDies() });
        Assert.True((await _mes.HoldDiscAsync(6, "조민경", "스티커 재확인")).Ok);
        var cmd = _out.Cmds("mes/line/cmd").Last(c => c.Str("cmd") == "HOLD_DISC");
        Assert.Equal("c-9", cmd.Str("cycleId"));
        await _mes.HandleAsync("line/mes/cmd/result", JsonSerializer.Serialize(new { cmdId = cmd.Str("cmdId"), result = "IN_MOTION", step = "ROBOT" }));
        long resvId; using (var t = T()) resvId = t.One<Hold>("SELECT * FROM holds WHERE cmd_id=@c", new { c = cmd.Str("cmdId") })!.Id;
        Assert.False((await _mes.RecoverHoldAsync(resvId, "조민경", null)).Ok);   // 분리 예약 중 → 아직 회수 완료 못 받음
        await V2(new { @event = "DISC_SEPARATED", eventId = "e2", runId = "run-1", cycleId = "c-9", lotNo = lotA, discNo = 6, holdId = cmd.Str("cmdId"), location = "재검 트레이" });
        long hid;
        using (var t = T())
        {
            var h = t.One<Hold>("SELECT * FROM holds WHERE cmd_id=@c", new { c = cmd.Str("cmdId") })!;
            Assert.Equal(("SEPARATED", "재검 트레이", (DateTime?)null), (h.Separation, h.Location, h.ReleasedAt));
            Assert.Equal("SEPARATED", t.One<Disc>("SELECT * FROM discs WHERE cycle_id='c-9'")!.State);
            hid = h.Id;
        }
        Assert.True((await _mes.RecoverHoldAsync(hid, "조민경", null)).Ok);
        Assert.False((await _mes.RecoverHoldAsync(hid, "조민경", null)).Ok);   // 이미 끝남
        // 늦게 온 이벤트(분리 불가·적재 확인)는 회수 완료 기록을 덮어쓰지 않음
        await V2(new { @event = "SEPARATE_FAILED", eventId = "e2b", runId = "run-1", cycleId = "c-9", lotNo = lotA, discNo = 6, holdId = cmd.Str("cmdId"), reason = "LATE" });
        await V2(new { @event = "SLOT_VERIFIED", eventId = "e2c", runId = "run-1", cycleId = "c-9", lotNo = lotA, discNo = 6, palletId = "P1", slot = "A2", angleErrDeg = 1.0 });
        await V2(new { @event = "DISC_SEPARATED", eventId = "e2d", runId = "run-1", cycleId = "c-9", lotNo = lotA, discNo = 6, holdId = cmd.Str("cmdId"), location = "다른 자리" });
        using (var t2 = T())
        {
            var h2 = t2.One<Hold>("SELECT * FROM holds WHERE id=@hid", new { hid })!;
            Assert.Equal("RECOVERED", h2.Separation);
            Assert.NotNull(h2.ReleasedAt);
            var d6 = t2.One<Disc>("SELECT * FROM discs WHERE cycle_id='c-9'")!;
            Assert.Equal(("REMOVED", false), (d6.State, d6.OnHold));
        }

        // 분리 불가 → 원래 경로로 계속 (보류는 열린 채, 끝나면 ALREADY_FINISHED로 회수 대상)
        await V2(new { @event = "INSPECTED", eventId = "e3", runId = "run-1", cycleId = "c-10", lotNo = lotA, recipeVersion = 1, discNo = 8, result = "OK", dies = OkDies() });
        await _mes.HoldDiscAsync(8, "조민경", "확인");
        var cmd2 = _out.Cmds("mes/line/cmd").Last(c => c.Str("cmd") == "HOLD_DISC");
        await V2(new { @event = "SEPARATE_FAILED", eventId = "e4", runId = "run-1", cycleId = "c-10", lotNo = lotA, discNo = 8, holdId = cmd2.Str("cmdId"), reason = "ROBOT_BUSY" });
        long hid2;
        using (var t3 = T())
        {
            var h = t3.One<Hold>("SELECT * FROM holds WHERE cmd_id=@c", new { c = cmd2.Str("cmdId") })!;
            Assert.Equal("FAILED", h.Separation);
            Assert.Equal("INSPECTED", t3.One<Disc>("SELECT * FROM discs WHERE cycle_id='c-10'")!.State);
            hid2 = h.Id;
        }
        Assert.False((await _mes.RecoverHoldAsync(hid2, "조민경", null)).Ok);   // 분리 불가 + 위치 모름 → 아직 회수 완료 못 함
        // 분리에 실패한 원판이 원래 경로로 팔레트에 적재됨 → 최종 위치 확인 → 회수 대상
        await V2(new { @event = "SLOT_VERIFIED", eventId = "e5", runId = "run-1", cycleId = "c-10", lotNo = lotA, discNo = 8, palletId = "P1", slot = "A3", angleErrDeg = 1.0 });
        using (var t3 = T())
        {
            var h = t3.One<Hold>("SELECT * FROM holds WHERE id=@hid2", new { hid2 })!;
            Assert.Equal(("RECOVER", "P1-3", (DateTime?)null), (h.Separation, h.Location, h.ReleasedAt));
        }
        Assert.True((await _mes.RecoverHoldAsync(hid2, "조민경", "팔레트에서 뺌")).Ok);
    }

    // ═════════════ R1 로트 활성화 회신안 (2026-11-18): line/mes/lot/activate → mes/line/lot/activate/result ═════════════
    private List<JsonObject> LotResults() => _out.Cmds("mes/line/lot/activate/result");

    private async Task Activate(object body) { Adv(0.5); await _mes.HandleAsync("line/mes/lot/activate", JsonSerializer.Serialize(body)); }

    [Fact]
    public async Task Lot_activate_draft_topic_checks_lot_recipe_and_cmd_id()
    {
        var pend = J(await _mes.StartLotAsync(null, 10, "조민경", "web-1")).Str("lot_no")!;
        var next = _out.Cmds("mes/lot")[^1]["next_lot"]!.AsObject();   // 대기 로트 + 고정 레시피
        Assert.Equal(pend, next.Str("lot_no"));
        var rid = next["recipe"]!["id"]!.GetValue<int>();
        var ver = next["recipe"]!["version"]!.GetValue<int>();

        await Activate(new { cmdId = "W-LOT-001", cmd = "ACTIVATE_LOT", lotNo = pend, recipeId = rid });   // 버전 빠짐
        Assert.Equal(("ERR", "MISSING_FIELD"), (LotResults()[^1].Str("status"), LotResults()[^1].Str("reason")));
        await Activate(new { cmdId = "W-LOT-002", cmd = "ACTIVATE_LOT", lotNo = pend, recipeId = rid, recipeVersion = ver + 1 });   // 장비에 다른 버전 적용됨
        Assert.Equal(("ERR", "RECIPE_VERSION_MISMATCH"), (LotResults()[^1].Str("status"), LotResults()[^1].Str("reason")));
        using (var t = T()) Assert.Equal("PENDING", t.One<Lot>("SELECT * FROM lots WHERE lot_no=@pend", new { pend })!.Status);

        await Activate(new { cmdId = "W-LOT-003", cmd = "ACTIVATE_LOT", lotNo = pend, recipeId = rid, recipeVersion = ver });
        var ok = LotResults()[^1];
        Assert.Equal(("W-LOT-003", "DONE", pend, rid, ver), (ok.Str("cmdId"), ok.Str("status"), ok.Str("lotNo"), ok.Int("recipeId"), ok.Int("recipeVersion")));
        Assert.Empty(On("mes/line/reply", "LOT_ACTIVATED"));   // 새 토픽으로 온 요청은 새 토픽으로만 답함
        Assert.Equal(pend, _out.Cmds("mes/lot")[^1].Str("lot_no"));
        Assert.Null(_out.Cmds("mes/lot")[^1]["next_lot"]);

        await Activate(new { cmdId = "W-LOT-003", cmd = "ACTIVATE_LOT", lotNo = pend, recipeId = rid, recipeVersion = ver });   // 재전송 → 같은 결과
        Assert.Equal(("DONE", true), (LotResults()[^1].Str("status"), LotResults()[^1].Bool("again")));
        await Activate(new { cmdId = "W-LOT-003", cmd = "ACTIVATE_LOT", lotNo = "L-OTHER", recipeId = rid, recipeVersion = ver });   // 같은 ID, 다른 내용 → 거절
        Assert.Equal(("ERR", "CMD_ID_CONFLICT"), (LotResults()[^1].Str("status"), LotResults()[^1].Str("reason")));
        using var t2 = T();
        Assert.Equal(1, t2.Scalar<long>("SELECT COUNT(*) FROM lots WHERE status='RUN'"));
        Assert.All(_out.Sent.Where(s => s.Topic == "mes/line/lot/activate/result"), s => Assert.False(s.Retain));
    }

    // ═════════════ R7 PR #24 검토 (2026-11-19): 시험 설정에서만 열리는 것 ═════════════
    [Fact]
    public async Task Test_only_buttons_refused_without_test_mode()
    {
        _o.TestMode = false;
        J(await _mes.StartLotAsync(null, 10, "조민경", "web-1"));
        Assert.False(J(await _mes.ActivatePendingLotAsync("web")).Bool("ok"));      // '시험: 바로 적용'
        Assert.False(J(await _mes.ManualDispatchAsync("A")).Bool("ok"));           // MES 직접 A/B 교환
        await Ev("robot", "PALLET_FULL", new { dock = "A", pallet = "P1" });       // 자동 배차도 안 함
        Assert.DoesNotContain(_out.Cmds("agv/dispatch/cmd"), c => c.Str("cmd") == "DISPATCH");
        _o.TestMode = true;
        Assert.True(J(await _mes.ActivatePendingLotAsync("web")).Bool("ok"));
    }

    // ═════════════ R1 통합 확인 협의 (2026-11-20) ═════════════
    [Fact]
    public async Task Aux_discharged_counts_each_disc_once_and_aux_empty_does_not_recount()
    {
        await R1Ev("inspect", new { @event = "INSPECTED", eventId = "e1", runId = "run-005", discNo = 5, result = "NG", dies = NgDies("D2", "OPEN") });
        await R1Ev("inspect", new { @event = "INSPECTED", eventId = "e2", runId = "run-006", discNo = 6, result = "NG", dies = NgDies("D1", "OPEN") });
        await R1Ev("marking", new { @event = "AUX_DISCHARGED", eventId = "e3", runId = "run-005", discNo = 5 });   // 5번만 수거 IR 통과
        Assert.Equal(1, _mes.BinCount);
        await R1Ev("marking", new { @event = "AUX_DISCHARGED", eventId = "e3", runId = "run-005", discNo = 5 });   // 같은 eventId 재전송
        await R1Ev("marking", new { @event = "AUX_EMPTY", eventId = "e4" });                                       // 벨트 비움 신호 (원판 지정 없음)
        await R1Ev("marking", new { @event = "AUX_EMPTY", eventId = "e5", runId = "run-005", discNo = 5 });        // 이미 수거로 센 원판
        Assert.Equal(1, _mes.BinCount);
        using (var t = T())
        {
            Assert.Equal("IN_BIN", t.One<Disc>("SELECT * FROM discs WHERE run_id='run-005'")!.State);
            Assert.NotEqual("IN_BIN", t.One<Disc>("SELECT * FROM discs WHERE run_id='run-006'")!.State);   // 6번은 아직 보조 벨트
        }
        await R1Ev("marking", new { @event = "AUX_DISCHARGED", eventId = "wrong-cycle", runId = "other-run", discNo = 6 });
        using (var t = T()) Assert.NotEqual("IN_BIN", t.One<Disc>("SELECT * FROM discs WHERE disc_no=6")!.State);
        await R1Ev("marking", new { @event = "AUX_DISCHARGED", eventId = "e6", runId = "run-006", discNo = 6 });
        Assert.Equal(2, _mes.BinCount);
    }

    [Fact]
    public async Task Mark_result_keeps_missing_outside_unknown_apart()
    {
        await R1Ev("inspect", new { @event = "INSPECTED", eventId = "e1", runId = "run-007", discNo = 7, result = "NG", dies = NgDies("D2", "OPEN") });
        await R1Ev("marking", new { @event = "MARK_RESULT", eventId = "e2", runId = "run-007", discNo = 7, die = "D1", result = "MISSING" });
        await R1Ev("marking", new { @event = "MARK_RESULT", eventId = "e3", runId = "run-007", discNo = 7, die = "D2", result = "OUTSIDE" });
        Assert.Equal(0, _mes.MarkOutStreak);
        await R1Ev("marking", new { @event = "MARK_RESULT", eventId = "e4", runId = "run-007", discNo = 7, die = "D3", result = "UNKNOWN" });
        Assert.Equal(0, _mes.MarkOutStreak);
        await R1Ev("marking", new { @event = "MARK_RESULT", eventId = "e5", runId = "run-007", discNo = 7, die = "D4", result = "WHAT" });   // 모르는 값
        using (var t = T())
        {
            var m = t.Q<Mark>("SELECT * FROM marks ORDER BY die").ToDictionary(x => x.Die);
            Assert.Equal(("MISSING", (bool?)false), (m["D1"].Result, m["D1"].Inside));
            Assert.Equal(("OUTSIDE", (bool?)false), (m["D2"].Result, m["D2"].Inside));
            Assert.Equal(("UNKNOWN", (bool?)null), (m["D3"].Result, m["D3"].Inside));       // 다이 안 비율 계산에서 빠짐
            Assert.Equal("UNKNOWN", m["D4"].Result);
        }
        await R1Ev("marking", new { @event = "MARK_RESULT", eventId = "e6", runId = "run-007", discNo = 7, die = "D2", result = "OK" });
        Assert.Equal(0, _mes.MarkOutStreak);
        Task Complete(string cycle, string eid, string outcome) =>
            _mes.HandleAsync("line/mes/event", JsonSerializer.Serialize(new { @event = "DISC_COMPLETED", eventId = eid, cycleId = cycle, outcome }));
        await Complete("cycle-7", "completed-1", "FAILED");
        await Complete("cycle-7", "reissued-1", "FAILED");
        await Complete("cycle-8", "completed-2", "UNVERIFIED");
        Assert.Equal(1, _mes.MarkOutStreak);
        await Complete("cycle-9", "completed-3", "OK");
        await Complete("cycle-7", "late-1", "FAILED");
        Assert.Equal(0, _mes.MarkOutStreak);
    }

    [Theory]
    [InlineData("FAILED", "OK", 0)]
    [InlineData("OK", "FAILED", 1)]
    public async Task Mark_streak_orders_replayed_completions_by_event_time(string older, string newer, int expected)
    {
        var oldLot = await ReserveAndActivate("w-1", "r1-1");
        await V2(new { @event = "INSPECTED", eventId = "inspect-old", cycleId = "old", lotNo = oldLot, discNo = 22,
            result = "NG", dies = NgDies() });
        var newLot = await ReserveAndActivate("w-2", "r1-2");
        await V2(new { @event = "INSPECTED", eventId = "inspect-new", cycleId = "new", lotNo = newLot, discNo = 22,
            result = "NG", dies = NgDies() });
        await V2(new { @event = "DISC_COMPLETED", eventId = "complete-new", cycleId = "new", lotNo = newLot, discNo = 22,
            outcome = newer, ts = "2026-12-08T01:01:00Z" });

        var delayed = new { @event = "DISC_COMPLETED", eventId = "complete-old", cycleId = "old", lotNo = oldLot, discNo = 22,
            outcome = older, ts = "2026-12-08T10:00:00+09:00" };
        await V2(delayed);
        await V2(delayed);

        Assert.Equal(expected, _mes.MarkOutStreak);
        Assert.Equal(expected, _mes.Kpi()["mark_out_streak"]);
        Assert.Equal(LotIdOf(oldLot), LotIdOfEvent("complete-old"));
        var saved = SavedFor("complete-old");
        Assert.Equal("old", saved.Str("cycleId"));
        Assert.True(saved.Bool("duplicate"));
        using var t = T();
        Assert.Equal(2, t.Scalar<int>("SELECT COUNT(*) FROM events WHERE name='DISC_COMPLETED'"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Mark_streak_uses_disc_completion_and_late_dies_still_contribute_to_marking_kpi(bool reverseAndDelay)
    {
        var lot = await ReserveAndActivate("w-1", "r1-1");
        await V2(new { @event = "INSPECTED", eventId = "inspect", cycleId = "cycle-1", lotNo = lot, discNo = 22,
            result = "NG", dies = NgDies("D2", "OPEN") });
        var outside = new { @event = "MARK_RESULT", eventId = "mark-d1", cycleId = "cycle-1", lotNo = lot, discNo = 22,
            die = "D1", result = "OUTSIDE" };
        var ok = new { @event = "MARK_RESULT", eventId = "mark-d2", cycleId = "cycle-1", lotNo = lot, discNo = 22,
            die = "D2", result = "OK" };
        Task Complete(string cycleId, string eventId, string outcome) =>
            V2(new { @event = "DISC_COMPLETED", eventId, cycleId, lotNo = lot, discNo = 22, outcome });

        await V2(reverseAndDelay ? ok : outside);
        if (!reverseAndDelay) await V2(ok);
        Assert.Equal(0, _mes.MarkOutStreak);

        await Complete("cycle-1", "complete", "FAILED");
        Assert.Equal(1, _mes.MarkOutStreak);
        if (reverseAndDelay) await V2(outside);
        await Complete("cycle-1", "reissued", "FAILED");
        await Complete("cycle-unknown", "unknown", "UNVERIFIED");
        await Complete("cycle-skipped", "skipped", "SKIPPED");
        await Complete("cycle-loaded", "loaded", "LOADED");
        await Complete("cycle-removed", "removed", "REMOVED");
        Assert.Equal(1, _mes.MarkOutStreak);

        var kpi = J(_mes.Kpi(LotIdOf(lot)));
        Assert.Equal(0.5, kpi["marking"]!["inside_rate"]!.GetValue<double>());
        Assert.Equal(1, kpi["spc_streak"]!["D2"]!.GetValue<int>());
        using (var t = T())
            Assert.Equal(["OUTSIDE", "OK"], t.Q<string>("SELECT result FROM marks ORDER BY die"));

        await Complete("cycle-2", "complete-next", "FAILED");
        Assert.Equal(2, _mes.MarkOutStreak);
        await Complete("cycle-3", "complete-success", "OK");
        Assert.Equal(0, _mes.MarkOutStreak);
    }

    [Fact]
    public void Test32_trial_recipe_is_ready()
    {
        using var t = T();
        var r = t.One<Recipe>("SELECT * FROM recipes WHERE name='TEST32'")!;
        Assert.Equal(32.0, r.BeltSpeedMmS);
        Assert.Equal(1, t.Scalar<long>("SELECT id FROM recipes ORDER BY id LIMIT 1"));   // 기본(첫) 레시피는 그대로 STD
        Assert.Equal("STD", t.One<Recipe>("SELECT * FROM recipes WHERE id=1")!.Name);
    }

    // ═════════════ H-014-R6-1 (2026-12-03): 재시작 복구 제거 — 끝난 원판 유지 · 원래 로트 · 검사보다 먼저 온 제거 ═════════════
    private Disc DiscOfCycle(Tx t, string cyc) => t.One<Disc>("SELECT * FROM discs WHERE cycle_id=@cyc", new { cyc })!;
    private JsonObject SavedFor(string eventId) => On("mes/line/event/result", "EVENT_SAVED").Last(r => r.Str("eventId") == eventId);

    // ═════════════ R1 #119: 작업자 [원판 뺌]이 line/event로 옴 ═════════════
    private int _lineEventId;
    private async Task LineEv(object body) { Adv(0.5); await _mes.HandleAsync("line/event", JsonSerializer.Serialize(body)); }
    private Task OperatorRemoved(string? cycleId, int? disc, string type = "DISC_REMOVED", int? id = null) =>
        LineEv(new { id = id ?? ++_lineEventId, ts = DateTime.UtcNow.ToString("o"), type, disc, detail = "작업자 원판 제거 확인", user = "시험 작업자", cycleId });

    [Fact]
    public async Task R1_line_event_operator_removal_marks_disc_removed_once_in_original_lot()
    {
        var lotA = await ReserveAndActivate("w-1", "r1-1");
        await V2(new { @event = "INSPECTED", eventId = "e1", cycleId = "c-1", lotNo = lotA, recipeVersion = 1, discNo = 5, result = "NG", dies = NgDies() });
        var lotB = await ReserveAndActivate("w-2", "r1-2");   // 지금 로트는 B
        var replies = _out.Cmds("mes/line/event/result").Count;

        await OperatorRemoved("c-1", 5, id: 41);
        // 고정부 제거처럼 R1이 line/mes/event로도 같은 제거를 보냄(본문 다름) → 한 번만, 충돌 아님
        await V2(new { @event = "DISC_REMOVED", eventId = "c-1-DISC_REMOVED", cycleId = "c-1", lotNo = lotA, discNo = 5, user = "시험 작업자" });
        await OperatorRemoved("c-1", 5, id: 41);   // 같은 경로 같은 본문 재수신 → 중복

        Assert.Equal(replies + 1, _out.Cmds("mes/line/event/result").Count);   // line/event에는 응답 없음, line/mes/event만
        Assert.True(SavedFor("c-1-DISC_REMOVED").Bool("duplicate"));
        Assert.Empty(On("mes/line/event/result", "EVENT_CONFLICT"));
        using var t = T();
        long a = t.One<Lot>("SELECT * FROM lots WHERE lot_no=@lotA", new { lotA })!.Id;
        var d = DiscOfCycle(t, "c-1");
        Assert.Equal(("REMOVED", (long?)a), (d.State, d.LotId));
        var ev = t.Q<EventRow>("SELECT * FROM events WHERE name='DISC_REMOVED'");
        Assert.Single(ev);
        Assert.Equal(("line/event", (long?)a), (ev[0].Topic, ev[0].LotId));   // 지금 로트(B)가 아니라 원래 로트
        Assert.Equal(0, t.Scalar<long>("SELECT COUNT(*) FROM alarms WHERE code='EVENT_CONFLICT'"));
    }

    [Fact]
    public async Task Same_event_id_with_different_body_is_conflict_except_two_path_removal()
    {
        var lotA = await ReserveAndActivate("w-1", "r1-1");
        await V2(new { @event = "INSPECTED", eventId = "e1", cycleId = "c-5", lotNo = lotA, recipeVersion = 1, discNo = 5, result = "NG", dies = NgDies() });
        await V2(new { @event = "INSPECTED", eventId = "e2", cycleId = "c-6", lotNo = lotA, recipeVersion = 1, discNo = 6, result = "NG", dies = NgDies() });

        // MARK_RESULT를 line/event(예전 단일 토픽 형식)로 저장 → 같은 ID·다른 본문이 line/mes/event로 옴 → main과 같이 EVENT_CONFLICT
        await LineEv(new { @event = "MARK_RESULT", eventId = "m-1", cycleId = "c-5", discNo = 5, die = "D1", result = "OK" });
        await V2(new { @event = "MARK_RESULT", eventId = "m-1", cycleId = "c-5", discNo = 5, die = "D1", result = "MISSING" });
        Assert.Contains(On("mes/line/event/result", "EVENT_CONFLICT"), r => r.Str("eventId") == "m-1");
        Assert.Single(On("mes/line/event/result", "EVENT_SAVED"), r => r.Str("eventId") == "m-1");   // 처음 저장한 한 번뿐

        // 같은 경로·같은 본문 재전송 → duplicate
        await V2(new { @event = "MARK_RESULT", eventId = "m-2", cycleId = "c-5", discNo = 5, die = "D2", result = "OK" });
        await V2(new { @event = "MARK_RESULT", eventId = "m-2", cycleId = "c-5", discNo = 5, die = "D2", result = "OK" });
        Assert.True(SavedFor("m-2").Bool("duplicate"));

        // DISC_REMOVED라도 같은 경로(line/mes/event)에서 같은 ID·다른 본문 → 충돌 (예외는 두 경로일 때만)
        await V2(new { @event = "DISC_REMOVED", eventId = "c-6-DISC_REMOVED", cycleId = "c-6", lotNo = lotA, discNo = 6, user = "A" });
        await V2(new { @event = "DISC_REMOVED", eventId = "c-6-DISC_REMOVED", cycleId = "c-6", lotNo = lotA, discNo = 6, user = "B" });
        Assert.Contains(On("mes/line/event/result", "EVENT_CONFLICT"), r => r.Str("eventId") == "c-6-DISC_REMOVED");

        // 두 경로(line/mes/event 먼저 → line/event)는 1건, 충돌 아님
        var conflicts = On("mes/line/event/result", "EVENT_CONFLICT").Count;
        await OperatorRemoved("c-6", 6);
        Assert.Equal(conflicts, On("mes/line/event/result", "EVENT_CONFLICT").Count);
        using var t = T();
        Assert.Equal(1, t.Scalar<long>("SELECT COUNT(*) FROM events WHERE name='DISC_REMOVED'"));
        Assert.Equal(2, t.Scalar<long>("SELECT COUNT(*) FROM alarms WHERE code='EVENT_CONFLICT'"));   // m-1, c-6 같은 경로 — 두 경로 제거로는 안 늘어남
        Assert.Equal("REMOVED", DiscOfCycle(t, "c-6").State);
    }

    [Fact]
    public async Task R1_line_event_removal_keeps_finished_disc_and_ignores_others()
    {
        var lotA = await ReserveAndActivate("w-1", "r1-1");
        await V2(new { @event = "INSPECTED", eventId = "e1", cycleId = "c-2", lotNo = lotA, recipeVersion = 1, discNo = 6, result = "NG", dies = NgDies() });
        await V2(new { @event = "AUX_DISCHARGED", eventId = "e2", cycleId = "c-2", lotNo = lotA, discNo = 6 });
        await V2(new { @event = "INSPECTED", eventId = "e3", cycleId = "c-3", lotNo = lotA, recipeVersion = 1, discNo = 7, result = "OK", dies = OkDies() });
        DateTime? binnedAt;
        using (var t0 = T()) binnedAt = DiscOfCycle(t0, "c-2").FinishedAt;

        await OperatorRemoved("c-2", 6);                    // 이미 수거된 원판 → 변화 없음
        await OperatorRemoved(null, 7);                     // cycleId 없음 → 무시
        await OperatorRemoved("c-3", 7, "ALARM_ACK");       // 다른 type → 무시

        Assert.Equal(1, _mes.BinCount);
        using var t = T();
        var d6 = DiscOfCycle(t, "c-2");
        Assert.Equal(("IN_BIN", binnedAt), (d6.State, d6.FinishedAt));
        Assert.Equal(MesService.ReceivedOnly, t.Scalar<string>("SELECT note FROM events WHERE name='DISC_REMOVED'"));
        Assert.Equal("INSPECTED", DiscOfCycle(t, "c-3").State);
        Assert.Equal(0, t.Scalar<long>("SELECT COUNT(*) FROM events WHERE topic='line/event' AND name<>'DISC_REMOVED'"));
        Assert.Equal(1, t.Scalar<long>("SELECT COUNT(*) FROM events WHERE topic='line/event'"));
    }

    [Fact]
    public async Task H014_late_removal_keeps_settled_pallet_and_bin_discs()
    {
        var lotA = await ReserveAndActivate("w-1", "r1-1");
        await V2(new { @event = "INSPECTED", eventId = "e1", cycleId = "c-1", lotNo = lotA, recipeVersion = 1, discNo = 5, result = "OK", dies = OkDies() });
        await V2(new { @event = "SLOT_VERIFIED", eventId = "e2", cycleId = "c-1", lotNo = lotA, discNo = 5, palletId = "P1", slot = "A1", angleErrDeg = 1.0 });
        await V2(new { @event = "INSPECTED", eventId = "e3", cycleId = "c-2", lotNo = lotA, recipeVersion = 1, discNo = 6, result = "NG", dies = NgDies() });
        await V2(new { @event = "AUX_DISCHARGED", eventId = "e4", cycleId = "c-2", lotNo = lotA, discNo = 6 });
        DateTime? placedAt, binnedAt;
        using (var t = T()) { placedAt = DiscOfCycle(t, "c-1").FinishedAt; binnedAt = DiscOfCycle(t, "c-2").FinishedAt; }
        Assert.Equal(1, _mes.BinCount);

        Adv(30);   // R1 재시작 복구에서 작업자가 [복구 확인] → 늦게 온 제거
        await V2(new { @event = "DISC_REMOVED", eventId = "c-1-RECOVERY_DISC_REMOVED", cycleId = "c-1", lotNo = lotA, discNo = 5, user = "시험 작업자" });
        await V2(new { @event = "DISC_REMOVED", eventId = "c-2-RECOVERY_DISC_REMOVED", cycleId = "c-2", lotNo = lotA, discNo = 6, user = "시험 작업자" });
        await V2(new { @event = "DISC_REMOVED", eventId = "c-1-RECOVERY_DISC_REMOVED", cycleId = "c-1", lotNo = lotA, discNo = 5, user = "시험 작업자" });   // 같은 eventId 재전송

        Assert.True(SavedFor("c-1-RECOVERY_DISC_REMOVED").Bool("duplicate"));
        Assert.False(SavedFor("c-2-RECOVERY_DISC_REMOVED").Bool("duplicate"));
        Assert.Equal(1, _mes.BinCount);
        using var t2 = T();
        var d5 = DiscOfCycle(t2, "c-1");
        Assert.Equal(("IN_PALLET", "P1", 1, placedAt), (d5.State, d5.PalletCode, d5.SlotNo, d5.FinishedAt));
        Assert.Equal(1, t2.Scalar<long>("SELECT COUNT(*) FROM pallet_slots WHERE disc_id=@Id AND emptied_at IS NULL", d5));
        var d6 = DiscOfCycle(t2, "c-2");
        Assert.Equal(("IN_BIN", binnedAt), (d6.State, d6.FinishedAt));
        // 제거 보고는 한 건씩 남고, 상태 변경 없는 수신 이력으로 그 처리 건에 연결됨
        var ev = t2.Q<EventRow>("SELECT * FROM events WHERE name='DISC_REMOVED' ORDER BY id");
        Assert.Equal(2, ev.Count);
        Assert.All(ev, e => Assert.Equal(MesService.ReceivedOnly, e.Note));
        Assert.Equal((d5.Id, d6.Id), (ev[0].DiscId!.Value, ev[1].DiscId!.Value));
    }

    [Fact]
    public async Task H014_removed_disc_ignores_late_slot_verified_and_aux_discharged()
    {
        var lotA = await ReserveAndActivate("w-1", "r1-1");
        await V2(new { @event = "INSPECTED", eventId = "e1", cycleId = "c-3", lotNo = lotA, recipeVersion = 1, discNo = 7, result = "OK", dies = OkDies() });
        await V2(new { @event = "INSPECTED", eventId = "e2", cycleId = "c-4", lotNo = lotA, recipeVersion = 1, discNo = 8, result = "NG", dies = NgDies() });
        await V2(new { @event = "DISC_REMOVED", eventId = "r3", cycleId = "c-3", lotNo = lotA, discNo = 7 });
        await V2(new { @event = "DISC_REMOVED", eventId = "r4", cycleId = "c-4", lotNo = lotA, discNo = 8 });
        DateTime? removed3, removed4;
        using (var t = T()) { removed3 = DiscOfCycle(t, "c-3").FinishedAt; removed4 = DiscOfCycle(t, "c-4").FinishedAt; }

        Adv(10);
        await V2(new { @event = "SLOT_VERIFIED", eventId = "e5", cycleId = "c-3", lotNo = lotA, discNo = 7, palletId = "P1", slot = "A2", angleErrDeg = 1.0 });
        await V2(new { @event = "AUX_DISCHARGED", eventId = "e6", cycleId = "c-4", lotNo = lotA, discNo = 8 });

        Assert.Equal(0, _mes.BinCount);   // 수거 수 안 올림
        using var t2 = T();
        var d7 = DiscOfCycle(t2, "c-3");
        Assert.Equal(("REMOVED", removed3), (d7.State, d7.FinishedAt));
        Assert.Equal(0, t2.Scalar<long>("SELECT COUNT(*) FROM pallet_slots WHERE disc_id=@Id", d7));   // 팔레트 칸 점유 안 함
        var d8 = DiscOfCycle(t2, "c-4");
        Assert.Equal(("REMOVED", removed4), (d8.State, d8.FinishedAt));
        Assert.Equal(MesService.ReceivedOnly, t2.Scalar<string>("SELECT note FROM events WHERE name='SLOT_VERIFIED'"));
        Assert.Equal(MesService.ReceivedOnly, t2.Scalar<string>("SELECT note FROM events WHERE name='AUX_DISCHARGED'"));
        Assert.Equal(d8.Id, t2.Scalar<long>("SELECT disc_id FROM events WHERE name='AUX_DISCHARGED'"));
    }

    [Fact]
    public async Task H014_removal_goes_to_original_lot_and_cycle_only()
    {
        var lotA = await ReserveAndActivate("w-1", "r1-1");
        await V2(new { @event = "INSPECTED", eventId = "e1", cycleId = "c-1", lotNo = lotA, recipeVersion = 1, discNo = 5, result = "OK", dies = OkDies() });
        await V2(new { @event = "INSPECTED", eventId = "e2", cycleId = "c-2", lotNo = lotA, recipeVersion = 1, discNo = 6, result = "OK", dies = OkDies() });
        var lotB = await ReserveAndActivate("w-2", "r1-2");   // 현재 로트 L-002 (A 종료)
        await V2(new { @event = "INSPECTED", eventId = "e3", cycleId = "c-9", lotNo = lotB, recipeVersion = 1, discNo = 5, result = "OK", dies = OkDies() });   // 같은 번호의 다른 처리 건
        await V2(new { @event = "EXIT_IR", eventId = "e4", cycleId = "c-50", lotNo = lotB, value = 1 });   // 투입만 기록된 처리 건

        await V2(new { @event = "DISC_REMOVED", eventId = "r1", cycleId = "c-1", lotNo = lotA, discNo = 5 });   // L-002 진행 중 L-001의 제거
        await V2(new { @event = "DISC_REMOVED", eventId = "r2", cycleId = "c-2", discNo = 6 });                // lotNo 없는 예전 복구 기록
        await V2(new { @event = "DISC_REMOVED", eventId = "r3", cycleId = "c-50" });                           // lotNo 없음 + 투입 기록의 로트
        await V2(new { @event = "DISC_REMOVED", eventId = "r4", cycleId = "c-77", discNo = 5 });               // lotNo 없음 + 로트를 찾을 수 없음

        Assert.Equal((lotB, "ASSIGNED"), (SavedFor("r3").Str("lotNo"), SavedFor("r3").Str("lotStatus")));
        Assert.Equal("UNASSIGNED", SavedFor("r4").Str("lotStatus"));
        using var t = T();
        long a = t.One<Lot>("SELECT * FROM lots WHERE lot_no=@lotA", new { lotA })!.Id, b = t.One<Lot>("SELECT * FROM lots WHERE lot_no=@lotB", new { lotB })!.Id;
        var c1 = DiscOfCycle(t, "c-1");
        Assert.Equal(("REMOVED", (long?)a, (string?)null), (c1.State, c1.LotId, c1.LotCheck));
        var c2 = DiscOfCycle(t, "c-2");
        Assert.Equal(("REMOVED", (long?)a), (c2.State, c2.LotId));
        Assert.Equal(("INSPECTED", (long?)b), (DiscOfCycle(t, "c-9").State, DiscOfCycle(t, "c-9").LotId));   // 같은 번호 다른 처리 건은 그대로
        Assert.Equal(a, t.Scalar<long>("SELECT lot_id FROM events WHERE name='DISC_REMOVED' AND payload LIKE '%\"r1\"%'"));
        Assert.Equal(a, t.Scalar<long>("SELECT lot_id FROM events WHERE name='DISC_REMOVED' AND payload LIKE '%\"r2\"%'"));   // 현재 로트(B)가 아님
        var c50 = DiscOfCycle(t, "c-50");
        Assert.Equal(("NONE", "REMOVED", (long?)b, (string?)null), (c50.Result, c50.State, c50.LotId, c50.LotCheck));
        var c77 = DiscOfCycle(t, "c-77");
        Assert.Equal(("NONE", (long?)null, "NO_LOT"), (c77.Result, c77.LotId, c77.LotCheck));
        Assert.Null(t.Scalar<long?>("SELECT lot_id FROM events WHERE name='DISC_REMOVED' AND payload LIKE '%\"r4\"%'"));
    }

    [Fact]
    public async Task H014_removal_before_inspection_survives_restart_and_links_late_inspection()
    {
        var lotA = await ReserveAndActivate("w-1", "r1-1");
        await V2(new { @event = "DISC_REMOVED", eventId = "C-017-RECOVERY_DISC_REMOVED", cycleId = "C-017", lotNo = lotA, discNo = 4, user = "시험 작업자", detail = "재시작 복구 중 작업자 원판 제거 확인" });
        var saved = SavedFor("C-017-RECOVERY_DISC_REMOVED");
        Assert.Equal(("C-017", lotA, "ASSIGNED", false), (saved.Str("cycleId"), saved.Str("lotNo"), saved.Str("lotStatus"), saved.Bool("duplicate")));
        DateTime? removedAt; long lotId;
        using (var t = T())
        {
            var d = DiscOfCycle(t, "C-017");
            Assert.Equal(("NONE", "REMOVED", 4), (d.Result, d.State, d.DiscNo));
            removedAt = d.FinishedAt; lotId = d.LotId!.Value;
            Assert.Contains("검사 기록 없음", Story.Of(_mes.DiscSummary(t, d)));
        }
        // 검사 결과가 아직 없음: 제거는 조회되고 OK·NG 검사 수량에는 안 들어감
        var k = JsonNode.Parse(Json.Ser(_mes.Kpi(lotId)))!.AsObject()["counts"]!.AsObject();
        Assert.Equal((0, 0, 0, 1), (k.Int("inspected"), k.Int("ok"), k.Int("ng"), k.Int("removed")));

        // MES 재시작 뒤 같은 cycleId의 검사가 도착
        Adv(5);
        var mes2 = new MesService(_o, new Db(_o.Database), _out, new LiveHub(), () => _t);
        await mes2.HandleAsync("line/mes/event", JsonSerializer.Serialize(new { @event = "INSPECTED", eventId = "C-017-INSPECTED", cycleId = "C-017", lotNo = lotA, recipeVersion = 1, discNo = 4, result = "NG", dies = NgDies() }));
        await mes2.HandleAsync("line/mes/event", JsonSerializer.Serialize(new { @event = "DISC_REMOVED", eventId = "C-017-RECOVERY_DISC_REMOVED", cycleId = "C-017", lotNo = lotA, discNo = 4, user = "시험 작업자", detail = "재시작 복구 중 작업자 원판 제거 확인" }));
        Assert.True(SavedFor("C-017-RECOVERY_DISC_REMOVED").Bool("duplicate"));
        using var t2 = T();
        Assert.Equal(1, t2.Scalar<long>("SELECT COUNT(*) FROM discs WHERE cycle_id='C-017'"));
        var d2 = DiscOfCycle(t2, "C-017");
        Assert.Equal(("NG", "REMOVED", removedAt, (long?)lotId), (d2.Result, d2.State, d2.FinishedAt, d2.LotId));
        Assert.Equal(4, t2.Scalar<long>("SELECT COUNT(*) FROM die_results WHERE disc_id=@Id", d2));
        Assert.Equal(2, t2.Scalar<long>("SELECT COUNT(*) FROM events WHERE disc_id=@Id", d2));   // 제거 이력 1건 + 검사 이력 1건
        Assert.Equal(1, t2.Scalar<long>("SELECT COUNT(*) FROM events WHERE name='DISC_REMOVED'"));
    }

    // ═════════════ H-014-R6-1 재점검 (PR #111 코멘트 ①②, 2026-12-03) ═════════════
    [Fact]
    public async Task H014_recheck_bin_disc_ignores_late_slot_verified()
    {
        var lotA = await ReserveAndActivate("w-1", "r1-1");
        await V2(new { @event = "INSPECTED", eventId = "e1", cycleId = "c-2", lotNo = lotA, recipeVersion = 1, discNo = 6, result = "NG", dies = NgDies() });
        await V2(new { @event = "AUX_DISCHARGED", eventId = "e2", cycleId = "c-2", lotNo = lotA, discNo = 6 });
        DateTime? binnedAt;
        using (var t = T()) binnedAt = DiscOfCycle(t, "c-2").FinishedAt;
        Assert.Equal(1, _mes.BinCount);

        Adv(10);   // 수거 완료 뒤 늦게 온 적재 확인
        await V2(new { @event = "SLOT_VERIFIED", eventId = "e3", cycleId = "c-2", lotNo = lotA, discNo = 6, palletId = "P1", slot = "A1", angleErrDeg = 1.0 });
        await V2(new { @event = "AUX_DISCHARGED", eventId = "e4", cycleId = "c-2", lotNo = lotA, discNo = 6 });   // 같은 종류(수거) 재수신은 기존대로 한 번만
        Assert.False(SavedFor("e3").Bool("duplicate"));
        Assert.Equal(1, _mes.BinCount);
        using var t2 = T();
        var d = DiscOfCycle(t2, "c-2");
        Assert.Equal(("IN_BIN", binnedAt, (string?)null, (int?)null), (d.State, d.FinishedAt, d.PalletCode, d.SlotNo));
        Assert.Equal(0, t2.Scalar<long>("SELECT COUNT(*) FROM pallet_slots"));
        Assert.Equal(MesService.ReceivedOnly, t2.Scalar<string>("SELECT note FROM events WHERE name='SLOT_VERIFIED'"));
        Assert.Equal(d.Id, t2.Scalar<long>("SELECT disc_id FROM events WHERE name='SLOT_VERIFIED'"));
    }

    [Fact]
    public async Task H014_recheck_pallet_disc_ignores_late_discharge_and_transport()
    {
        var lotA = await ReserveAndActivate("w-1", "r1-1");
        await V2(new { @event = "INSPECTED", eventId = "e1", cycleId = "c-1", lotNo = lotA, recipeVersion = 1, discNo = 5, result = "OK", dies = OkDies() });
        await V2(new { @event = "SLOT_VERIFIED", eventId = "e2", cycleId = "c-1", lotNo = lotA, discNo = 5, palletId = "P1", slot = "A1", angleErrDeg = 1.0 });
        DateTime? placedAt;
        using (var t = T()) placedAt = DiscOfCycle(t, "c-1").FinishedAt;

        Adv(10);   // 적재 완료 뒤 늦게 온 수거·보조 벨트 비움·이송 보고
        await V2(new { @event = "AUX_DISCHARGED", eventId = "e3", cycleId = "c-1", lotNo = lotA, discNo = 5 });
        await V2(new { @event = "AUX_EMPTY", eventId = "e4", cycleId = "c-1", lotNo = lotA, discNo = 5 });
        await V2(new { @event = "PICK_NG", eventId = "e5", cycleId = "c-1", lotNo = lotA, discNo = 5 });
        await V2(new { @event = "RELEASED", eventId = "e6", cycleId = "c-1", lotNo = lotA, discNo = 5 });
        Assert.Equal(0, _mes.BinCount);
        using (var t2 = T())
        {
            var d = DiscOfCycle(t2, "c-1");
            Assert.Equal(("IN_PALLET", "P1", (int?)1, placedAt), (d.State, d.PalletCode, d.SlotNo, d.FinishedAt));
            Assert.Equal(1, t2.Scalar<long>("SELECT COUNT(*) FROM pallet_slots WHERE disc_id=@Id AND emptied_at IS NULL", d));
            var notes = t2.Q<string?>("SELECT note FROM events WHERE name IN ('AUX_DISCHARGED','AUX_EMPTY','PICK_NG','RELEASED') ORDER BY id");
            Assert.Equal(4, notes.Count);
            Assert.All(notes, n => Assert.Equal(MesService.ReceivedOnly, n));
        }

        // 같은 종류(같은 칸 적재 확인) 재수신은 기존 동작 그대로
        await V2(new { @event = "SLOT_VERIFIED", eventId = "e7", cycleId = "c-1", lotNo = lotA, discNo = 5, palletId = "P1", slot = "A1", angleErrDeg = 1.0 });
        using var t3 = T();
        var d2 = DiscOfCycle(t3, "c-1");
        Assert.Equal(("IN_PALLET", "P1", (int?)1), (d2.State, d2.PalletCode, d2.SlotNo));
        Assert.Equal(1, t3.Scalar<long>("SELECT COUNT(*) FROM pallet_slots WHERE disc_id=@Id AND emptied_at IS NULL", d2));
        Assert.Null(t3.Scalar<string?>("SELECT note FROM events WHERE name='SLOT_VERIFIED' AND json_extract(payload,'$.eventId')='e7'"));
        Assert.Equal(0, _mes.BinCount);
    }

    [Fact]
    public async Task H014_recheck_event_keeps_disc_original_lot_on_lot_mismatch()
    {
        var lotA = await ReserveAndActivate("w-1", "r1-1");
        await V2(new { @event = "INSPECTED", eventId = "e1", cycleId = "c-1", lotNo = lotA, recipeVersion = 1, discNo = 5, result = "OK", dies = OkDies() });
        await V2(new { @event = "INSPECTED", eventId = "e2", cycleId = "c-2", lotNo = lotA, recipeVersion = 1, discNo = 6, result = "OK", dies = OkDies() });
        var lotB = await ReserveAndActivate("w-2", "r1-2");   // 현재 로트 L-002

        // L-001 처리 건에 현재 로트 L-002 번호가 잘못 붙어 옴
        await V2(new { @event = "SLOT_VERIFIED", eventId = "e3", cycleId = "c-1", lotNo = lotB, discNo = 5, palletId = "P1", slot = "A1", angleErrDeg = 1.0 });
        await V2(new { @event = "DISC_REMOVED", eventId = "r1", cycleId = "c-1", lotNo = lotB, discNo = 5 });
        await V2(new { @event = "DISC_REMOVED", eventId = "r2", cycleId = "c-2", lotNo = lotB, discNo = 6 });
        await V2(new { @event = "INSPECTED", eventId = "e9", cycleId = "c-9", lotNo = lotB, recipeVersion = 1, discNo = 7, result = "OK", dies = OkDies() });   // 새 처리 건은 lotNo 로트

        using var t = T();
        long a = t.One<Lot>("SELECT * FROM lots WHERE lot_no=@lotA", new { lotA })!.Id, b = t.One<Lot>("SELECT * FROM lots WHERE lot_no=@lotB", new { lotB })!.Id;
        long LotOfEvent(string eid) => t.Scalar<long>("SELECT lot_id FROM events WHERE json_extract(payload,'$.eventId')=@eid", new { eid });
        Assert.Equal((a, a, a), (LotOfEvent("e3"), LotOfEvent("r1"), LotOfEvent("r2")));
        Assert.Equal(b, LotOfEvent("e9"));
        Assert.Equal(((long?)a, (long?)a, (long?)b), (DiscOfCycle(t, "c-1").LotId, DiscOfCycle(t, "c-2").LotId, DiscOfCycle(t, "c-9").LotId));   // 원판 행 로트는 그대로
        var mism = t.Q<Alarm>("SELECT * FROM alarms WHERE code=@c ORDER BY id", new { c = MesService.LotMismatch });
        Assert.Equal(3, mism.Count);   // e3 · r1 · r2 각각 기록
        Assert.All(mism, m => Assert.Contains(lotA, m.Message));
        Assert.Contains("c-1", mism[0].Message);
    }

    // ── 재점검 ② 보완: 기존 처리 건이면 원래 로트 하나로 저장·처리·집계·EVENT_SAVED 응답 ──
    /// <summary>웹 /api/lots의 로트별 투입(fed)·검사(inspected) 수량</summary>
    private async Task<Dictionary<string, (int Fed, int Inspected)>> ApiLots()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton(_mes);
        builder.Services.AddSingleton<LiveHub>();
        await using var app = builder.Build();
        app.Urls.Add("http://127.0.0.1:0");
        Api.Map(app);
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var arr = JsonNode.Parse(await http.GetStringAsync("/api/lots"))!.AsArray();
        await app.StopAsync();
        return arr.Select(n => n!.AsObject()).ToDictionary(o => o.Str("lot_no")!, o => (o.Int("fed") ?? -1, o.Int("inspected") ?? -1));
    }

    private long LotIdOfEvent(string eventId)
    {
        using var t = T();
        return t.Scalar<long>("SELECT lot_id FROM events WHERE json_extract(payload,'$.eventId')=@eventId", new { eventId });
    }

    private long LotIdOf(string lotNo)
    {
        using var t = T();
        return t.Scalar<long>("SELECT id FROM lots WHERE lot_no=@lotNo", new { lotNo });
    }

    [Fact]
    public async Task H014_recheck2_late_removal_of_settled_disc_replies_original_lot()
    {
        var lotA = await ReserveAndActivate("w-1", "r1-1");
        await V2(new { @event = "EXIT_IR", eventId = "x1", cycleId = "c-1", lotNo = lotA, value = 1 });
        await V2(new { @event = "INSPECTED", eventId = "e1", cycleId = "c-1", lotNo = lotA, recipeVersion = 1, discNo = 5, result = "OK", dies = OkDies() });
        await V2(new { @event = "SLOT_VERIFIED", eventId = "e2", cycleId = "c-1", lotNo = lotA, discNo = 5, palletId = "P1", slot = "A1", angleErrDeg = 1.0 });
        var lotB = await ReserveAndActivate("w-2", "r1-2");   // 현재 로트 L-002
        var before = await ApiLots();

        // 완료(IN_PALLET)된 L-001 처리 건의 늦은 제거에 현재 로트 번호가 잘못 붙어 옴
        await V2(new { @event = "DISC_REMOVED", eventId = "r1", cycleId = "c-1", lotNo = lotB, discNo = 5 });
        var saved = SavedFor("r1");
        Assert.Equal((lotA, "ASSIGNED", false), (saved.Str("lotNo"), saved.Str("lotStatus"), saved.Bool("duplicate")));   // 원래 로트로 응답
        Assert.Equal(LotIdOf(lotA), LotIdOfEvent("r1"));
        var after = await ApiLots();
        Assert.Equal((1, 1), after[lotA]);
        Assert.Equal((0, 0), after[lotB]);
        Assert.Equal(before[lotA], after[lotA]);
        Assert.Equal(before[lotB], after[lotB]);
        using var t = T();
        var d = DiscOfCycle(t, "c-1");
        Assert.Equal(("IN_PALLET", (long?)LotIdOf(lotA), (string?)null), (d.State, d.LotId, d.LotCheck));
        Assert.Equal(1, t.Scalar<long>("SELECT COUNT(*) FROM alarms WHERE code=@c", new { c = MesService.LotMismatch }));   // 불일치는 경고 기록만
    }

    [Fact]
    public async Task H014_recheck2_removal_of_open_old_disc_keeps_original_lot_counts()
    {
        var lotA = await ReserveAndActivate("w-1", "r1-1");
        for (var i = 1; i <= 5; i++)
        {
            await V2(new { @event = "EXIT_IR", eventId = $"x{i}", cycleId = $"c-{i}", lotNo = lotA, value = 1 });
            await V2(new { @event = "INSPECTED", eventId = $"e{i}", cycleId = $"c-{i}", lotNo = lotA, recipeVersion = 1, discNo = i, result = "OK", dies = OkDies() });
        }
        var lotB = await ReserveAndActivate("w-2", "r1-2");
        var before = await ApiLots();
        Assert.Equal((5, 5), before[lotA]);

        // 아직 라인 안(INSPECTED)인 L-001 처리 건을 작업자가 제거, 보고에는 현재 로트 번호가 붙어 옴
        await V2(new { @event = "DISC_REMOVED", eventId = "r3", cycleId = "c-3", lotNo = lotB, discNo = 3 });
        var saved = SavedFor("r3");
        Assert.Equal((lotA, "ASSIGNED"), (saved.Str("lotNo"), saved.Str("lotStatus")));
        Assert.Equal(LotIdOf(lotA), LotIdOfEvent("r3"));
        var after = await ApiLots();
        Assert.Equal((5, 5), after[lotA]);   // 검사 수 5 → 4로 줄지 않음
        Assert.Equal((0, 0), after[lotB]);   // 현재 로트 수량 변화 없음
        Assert.Equal(before[lotB], after[lotB]);
        using var t = T();
        var d = DiscOfCycle(t, "c-3");
        Assert.Equal(("REMOVED", (long?)LotIdOf(lotA), (string?)null), (d.State, d.LotId, d.LotCheck));
    }

    [Fact]
    public async Task H014_recheck2_late_exit_ir_of_old_cycle_does_not_feed_current_lot()
    {
        var lotA = await ReserveAndActivate("w-1", "r1-1");
        await V2(new { @event = "EXIT_IR", eventId = "x1", cycleId = "c-1", lotNo = lotA, value = 1 });
        await V2(new { @event = "INSPECTED", eventId = "e1", cycleId = "c-1", lotNo = lotA, recipeVersion = 1, discNo = 1, result = "OK", dies = OkDies() });
        await V2(new { @event = "INSPECTED", eventId = "e2", cycleId = "c-2", lotNo = lotA, recipeVersion = 1, discNo = 2, result = "OK", dies = OkDies() });   // 투입 보고가 아직 안 옴
        var lotB = await ReserveAndActivate("w-2", "r1-2");
        Assert.Equal((1, 2), (await ApiLots())[lotA]);

        // 이미 투입을 센 처리 건의 늦은(재)투입 보고 + 현재 로트 번호 → 어느 로트도 안 오름
        await V2(new { @event = "EXIT_IR", eventId = "x1-late", cycleId = "c-1", lotNo = lotB, value = 1 });
        Assert.Equal((lotA, "ASSIGNED"), (SavedFor("x1-late").Str("lotNo"), SavedFor("x1-late").Str("lotStatus")));
        Assert.Equal(LotIdOf(lotA), LotIdOfEvent("x1-late"));
        var mid = await ApiLots();
        Assert.Equal(((1, 2), (0, 0)), (mid[lotA], mid[lotB]));

        // 투입 보고가 늦게 처음 온 기존 처리 건 → 원래 로트(L-001) 투입 수에 셈, 현재 로트는 그대로
        await V2(new { @event = "EXIT_IR", eventId = "x2", cycleId = "c-2", lotNo = lotB, value = 1 });
        Assert.Equal(lotA, SavedFor("x2").Str("lotNo"));
        Assert.Equal(LotIdOf(lotA), LotIdOfEvent("x2"));
        var after = await ApiLots();
        Assert.Equal(((2, 2), (0, 0)), (after[lotA], after[lotB]));

        // 새 처리 건은 지금 동작 그대로 (lotNo 로트에 투입)
        await V2(new { @event = "EXIT_IR", eventId = "x9", cycleId = "c-9", lotNo = lotB, value = 1 });
        Assert.Equal((lotB, "ASSIGNED"), (SavedFor("x9").Str("lotNo"), SavedFor("x9").Str("lotStatus")));
        Assert.Equal(LotIdOf(lotB), LotIdOfEvent("x9"));
        var last = await ApiLots();
        Assert.Equal(((2, 2), (1, 0)), (last[lotA], last[lotB]));
    }

    [Fact]
    public async Task H014_recheck2_exit_ir_only_cycle_keeps_original_lot_for_late_exit_ir_and_removal()
    {
        var lotA = await ReserveAndActivate("w-1", "r1-1");
        await V2(new { @event = "EXIT_IR", eventId = "x1", cycleId = "c-1", lotNo = lotA, value = 1 });   // 검사 기록 없이 투입 이력만 남음
        var lotB = await ReserveAndActivate("w-2", "r1-2");
        Assert.Equal(((1, 0), (0, 0)), ((await ApiLots())[lotA], (await ApiLots())[lotB]));

        // 늦은(재)투입 보고: 새 eventId + 현재 로트 번호 → 원래 로트로 응답, 어느 로트도 안 오름
        await V2(new { @event = "EXIT_IR", eventId = "x1-late", cycleId = "c-1", lotNo = lotB, value = 1 });
        Assert.Equal((lotA, "ASSIGNED"), (SavedFor("x1-late").Str("lotNo"), SavedFor("x1-late").Str("lotStatus")));
        Assert.Equal(LotIdOf(lotA), LotIdOfEvent("x1-late"));
        var mid = await ApiLots();
        Assert.Equal(((1, 0), (0, 0)), (mid[lotA], mid[lotB]));

        // 이어 온 제거도 원래 로트에 저장·응답
        await V2(new { @event = "DISC_REMOVED", eventId = "r1", cycleId = "c-1", lotNo = lotB, discNo = 1 });
        Assert.Equal((lotA, "ASSIGNED"), (SavedFor("r1").Str("lotNo"), SavedFor("r1").Str("lotStatus")));
        Assert.Equal(LotIdOf(lotA), LotIdOfEvent("r1"));
        var after = await ApiLots();
        Assert.Equal(((1, 0), (0, 0)), (after[lotA], after[lotB]));   // 제거 건(NONE)은 검사 수에 안 들어감
        using var t = T();
        var d = DiscOfCycle(t, "c-1");
        Assert.Equal(("REMOVED", (long?)LotIdOf(lotA), (string?)null), (d.State, d.LotId, d.LotCheck));
    }

    [Fact]
    public async Task H014_recheck2_unassigned_first_exit_ir_is_not_treated_as_duplicate()
    {
        var lotA = await ReserveAndActivate("w-1", "r1-1");
        var lotB = await ReserveAndActivate("w-2", "r1-2");
        await V2(new { @event = "EXIT_IR", eventId = "x0", cycleId = "c-0", lotNo = lotB, value = 1 });   // 현재 로트 투입 1
        Assert.Equal((1, 0), (await ApiLots())[lotB]);

        // 첫 보고는 모르는 lotNo → UNASSIGNED로 저장만 (투입 수 안 올림)
        await V2(new { @event = "EXIT_IR", eventId = "x1", cycleId = "c-1", lotNo = "L-NOPE", value = 1 });
        Assert.Equal("UNASSIGNED", SavedFor("x1").Str("lotStatus"));
        using (var t = T())
            Assert.Equal(MesService.NotCounted, t.Scalar<string>("SELECT note FROM events WHERE json_extract(payload,'$.eventId')='x1'"));
        var mid = await ApiLots();
        Assert.Equal(((0, 0), (1, 0)), (mid[lotA], mid[lotB]));

        // 다음 보고(새 eventId·올바른 lotNo)는 중복이 아님 → 투입 1 → 2
        await V2(new { @event = "EXIT_IR", eventId = "x2", cycleId = "c-1", lotNo = lotB, value = 1 });
        Assert.Equal((lotB, "ASSIGNED", false), (SavedFor("x2").Str("lotNo"), SavedFor("x2").Str("lotStatus"), SavedFor("x2").Bool("duplicate")));
        Assert.Equal(LotIdOf(lotB), LotIdOfEvent("x2"));
        var after = await ApiLots();
        Assert.Equal(((0, 0), (2, 0)), (after[lotA], after[lotB]));

        // 그 뒤 같은 처리 건의 재보고는 이미 센 건 → 2 유지
        await V2(new { @event = "EXIT_IR", eventId = "x3", cycleId = "c-1", lotNo = lotB, value = 1 });
        Assert.Equal((2, 0), (await ApiLots())[lotB]);
    }

    // ═════════════ H-015-R6-1 (2026-12-03): NG 수거함 비움 — 비움 보고 ts 기준으로 수거함 수량을 DB에서 다시 계산 ═════════════
    /// <summary>한국 시각 12월 3일 hh:mm:ss를 R1처럼 UTC 문자열로 (회신_R1: ts는 UTC 표현)</summary>
    private static string Kst(int h, int m, int s = 0) =>
        new DateTimeOffset(2026, 12, 3, h, m, s, TimeSpan.FromHours(9)).ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'+00:00'");

    private async Task NgInspected(string lotNo, string cyc, int no) =>
        await V2(new { @event = "INSPECTED", eventId = $"{cyc}-INSPECTED", cycleId = cyc, lotNo, recipeVersion = 1, discNo = no, result = "NG", dies = NgDies() });
    private async Task Discharged(string lotNo, string cyc, int no, string ts) =>
        await V2(new { @event = "AUX_DISCHARGED", eventId = $"{cyc}-AUX_DISCHARGED", cycleId = cyc, lotNo, discNo = no, ts });
    private async Task BinEmptied(string eventId, string ts) =>
        await V2(new { @event = "BIN_EMPTIED", eventId, ts, user = "현장 작업자" });

    [Fact]
    public async Task H015_bin_emptied_after_five_discharges_gives_zero_and_keeps_history()
    {
        var lotA = await ReserveAndActivate("w-1", "r1-1");
        for (var i = 1; i <= 5; i++) { await NgInspected(lotA, $"c-{i}", i); await Discharged(lotA, $"c-{i}", i, Kst(12, 50 + i)); }
        Assert.Equal(5, _mes.BinCount);

        await BinEmptied("BIN_EMPTIED-W1300-1", Kst(13, 0));
        var saved = SavedFor("BIN_EMPTIED-W1300-1");
        Assert.False(saved.Bool("duplicate"));
        Assert.Equal(0, _mes.BinCount);

        // 로트 불량 합계·수거 집계(KpiCalc)와 원판별 수거 이력은 그대로
        long lotId;
        using (var t = T()) lotId = t.One<Lot>("SELECT * FROM lots WHERE lot_no=@lotA", new { lotA })!.Id;
        var k = JsonNode.Parse(Json.Ser(_mes.Kpi(lotId)))!.AsObject()["counts"]!.AsObject();
        Assert.Equal((5, 5), (k.Int("ng"), k.Int("in_bin")));
        using var t2 = T();
        Assert.Equal(5, t2.Scalar<long>("SELECT COUNT(*) FROM discs WHERE state='IN_BIN'"));
        Assert.Equal(5, t2.Scalar<long>("SELECT COUNT(DISTINCT disc_id) FROM events WHERE name='AUX_DISCHARGED' AND disc_id IS NOT NULL"));
        Assert.Equal(1, t2.Scalar<long>("SELECT COUNT(*) FROM events WHERE name='BIN_EMPTIED'"));
    }

    [Fact]
    public async Task H015_late_bin_emptied_keeps_discs_discharged_after_button_press()
    {
        var lotA = await ReserveAndActivate("w-1", "r1-1");
        await NgInspected(lotA, "c-1", 1); await Discharged(lotA, "c-1", 1, Kst(12, 58));   // 비움 전에 들어간 원판
        await NgInspected(lotA, "c-2", 2); await Discharged(lotA, "c-2", 2, Kst(13, 1));
        await NgInspected(lotA, "c-3", 3); await Discharged(lotA, "c-3", 3, Kst(13, 2));
        Assert.Equal(3, _mes.BinCount);

        await BinEmptied("BIN_EMPTIED-W1300-1", Kst(13, 0));   // 13:00에 누른 비움 보고가 13:03에 도착
        Assert.Equal(2, _mes.BinCount);                        // 13:01·13:02 수거 2장 유지
        Assert.False(SavedFor("BIN_EMPTIED-W1300-1").Bool("duplicate"));
    }

    [Fact]
    public async Task H015_discharge_older_than_processed_bin_emptied_is_history_only()
    {
        var lotA = await ReserveAndActivate("w-1", "r1-1");
        await NgInspected(lotA, "c-1", 1);
        await BinEmptied("BIN_EMPTIED-W1300-1", Kst(13, 0));
        Assert.Equal(0, _mes.BinCount);

        await Discharged(lotA, "c-1", 1, Kst(12, 59));   // 비움 처리 뒤 12:59 수거가 늦게 도착
        Assert.Equal(0, _mes.BinCount);                  // 현재 수량 유지
        Assert.False(SavedFor("c-1-AUX_DISCHARGED").Bool("duplicate"));
        using (var t = T())
        {
            var d = DiscOfCycle(t, "c-1");
            Assert.Equal("IN_BIN", d.State);             // 원판 수거 이력은 기록
            Assert.Equal(d.Id, t.Scalar<long>("SELECT disc_id FROM events WHERE name='AUX_DISCHARGED'"));
        }

        await NgInspected(lotA, "c-2", 2);
        await Discharged(lotA, "c-2", 2, Kst(13, 5));    // 비움 뒤 수거는 셈
        Assert.Equal(1, _mes.BinCount);
    }

    [Fact]
    public async Task H015_old_bin_emptied_duplicate_and_restart_keep_latest_empty_time()
    {
        var lotA = await ReserveAndActivate("w-1", "r1-1");
        await NgInspected(lotA, "c-1", 1); await Discharged(lotA, "c-1", 1, Kst(13, 1));
        await BinEmptied("BIN_EMPTIED-W1300-1", Kst(13, 0));
        var lotB = await ReserveAndActivate("w-2", "r1-2");   // 수거함은 여러 로트에서 같이 씀
        await NgInspected(lotB, "c-2", 2); await Discharged(lotB, "c-2", 2, Kst(13, 2));
        Assert.Equal(2, _mes.BinCount);

        await BinEmptied("BIN_EMPTIED-W1200-1", Kst(12, 0));   // 과거 비움이 늦게 도착 → 가장 최근 비움 시각(13:00) 그대로
        Assert.Equal(2, _mes.BinCount);
        await BinEmptied("BIN_EMPTIED-W1300-1", Kst(13, 0));   // 같은 eventId 재전송 → 한 번만 저장
        Assert.True(SavedFor("BIN_EMPTIED-W1300-1").Bool("duplicate"));
        await Discharged(lotA, "c-1", 1, Kst(13, 1));          // 같은 수거 재전송 → 다시 세지 않음
        Assert.Equal(2, _mes.BinCount);
        using (var t = T())
        {
            Assert.Equal(2, t.Scalar<long>("SELECT COUNT(*) FROM events WHERE name='BIN_EMPTIED'"));
            Assert.Equal(2, t.Scalar<long>("SELECT COUNT(*) FROM events WHERE name='AUX_DISCHARGED'"));
        }

        // MES 재시작: 저장된 비움 시각과 수거 이력에서 같은 수량
        var mes2 = new MesService(_o, new Db(_o.Database), _out, new LiveHub(), () => _t);
        Assert.Equal(2, mes2.BinCount);
        await mes2.HandleAsync("line/mes/event", JsonSerializer.Serialize(new { @event = "BIN_EMPTIED", eventId = "BIN_EMPTIED-W1300-1", ts = Kst(13, 0), user = "현장 작업자" }));
        Assert.Equal(2, mes2.BinCount);
        await mes2.HandleAsync("line/mes/event", JsonSerializer.Serialize(new { @event = "BIN_EMPTIED", eventId = "BIN_EMPTIED-W1310-1", ts = Kst(13, 10), user = "현장 작업자" }));
        Assert.Equal(0, mes2.BinCount);
    }

    // ═════════════ 시험 전 필수 (2026-12-04): 옛 cycleId 결과 현재 원판 보호 · 늦은 검사 때 먼저 온 수거 반영 ═════════════
    // R1 정상 흐름(line_controller RecordMes): OK = EXIT_IR → INSPECTED → SLOT_VERIFIED → DISC_COMPLETED
    //                                         NG = EXIT_IR → INSPECTED → MARK_RESULT(NG 다이) → AUX_DISCHARGED → AUX_EMPTY(cycleId 없음) → DISC_COMPLETED
    private async Task OkFlow(string cyc, string lotNo, int no, string slot = "A1")
    {
        await V2(new { @event = "EXIT_IR", eventId = $"{cyc}-EXIT_IR", cycleId = cyc, lotNo, recipeVersion = 1, equip = "feeder", value = 1 });
        await V2(new { @event = "INSPECTED", eventId = $"{cyc}-INSPECTION_RESULT", cycleId = cyc, lotNo, recipeVersion = 1, discNo = no, result = "OK", dies = OkDies() });
        await V2(new { @event = "SLOT_VERIFIED", eventId = $"{cyc}-SLOT_VERIFIED", cycleId = cyc, lotNo, recipeVersion = 1, discNo = no, equip = "robot", palletId = "P1", dock = "A", slot, occupied = true, angleResult = "OK" });
        await V2(new { @event = "DISC_COMPLETED", eventId = $"{cyc}-DISC_COMPLETED", cycleId = cyc, lotNo, recipeVersion = 1, discNo = no, outcome = "LOADED" });
    }

    private async Task NgFlow(string cyc, string lotNo, int no, bool dischargeFirst = false)
    {
        var inspected = new { @event = "INSPECTED", eventId = $"{cyc}-INSPECTION_RESULT", cycleId = cyc, lotNo, recipeVersion = 1, discNo = no, result = "NG", dies = NgDies() };
        var discharged = new { @event = "AUX_DISCHARGED", eventId = $"{cyc}-AUX_DISCHARGED", cycleId = cyc, lotNo, recipeVersion = 1, discNo = no };
        await V2(new { @event = "EXIT_IR", eventId = $"{cyc}-EXIT_IR", cycleId = cyc, lotNo, recipeVersion = 1, equip = "feeder", value = 1 });
        if (dischargeFirst) await V2(discharged);
        await V2(inspected);
        if (!dischargeFirst) await V2(new { @event = "MARK_RESULT", eventId = $"{cyc}-MARK_RESULT-D2", cycleId = cyc, lotNo, recipeVersion = 1, discNo = no, markRequestId = "m-1", die = "D2", result = "OK", source = "CAM2" });   // CIRCLE 마킹 확인
        if (!dischargeFirst) await V2(discharged);
        await V2(new { @event = "AUX_EMPTY", eventId = $"{cyc}-AUX_EMPTY", lotNo, recipeVersion = 1 });   // R1: 라인 단위 비움 (cycleId·discNo 없음)
        await V2(new { @event = "DISC_COMPLETED", eventId = $"{cyc}-DISC_COMPLETED", cycleId = cyc, lotNo, recipeVersion = 1, discNo = no, outcome = "OK" });
    }

    [Fact]
    public async Task PreTest_normal1_ok_flow_loads_disc_and_counts_lot()
    {
        var lotA = await ReserveAndActivate("w-1", "r1-1");
        var lotB = await ReserveAndActivate("w-2", "r1-2");
        await OkFlow("c-1", lotB, 5);
        using (var t = T())
        {
            var d = DiscOfCycle(t, "c-1");
            Assert.Equal(("IN_PALLET", "OK", (int?)1, (long?)LotIdOf(lotB)), (d.State, d.Result, d.SlotNo, d.LotId));
        }
        var lots = await ApiLots();
        Assert.Equal(((0, 0), (1, 1)), (lots[lotA], lots[lotB]));
        Assert.Equal(0, _mes.BinCount);
    }

    [Fact]
    public async Task PreTest_normal2_ng_flow_marks_and_bins_disc()
    {
        var lotA = await ReserveAndActivate("w-1", "r1-1");
        var lotB = await ReserveAndActivate("w-2", "r1-2");
        await NgFlow("c-1", lotB, 5);
        using (var t = T())
        {
            var d = DiscOfCycle(t, "c-1");
            Assert.Equal(("IN_BIN", "NG", (long?)LotIdOf(lotB)), (d.State, d.Result, d.LotId));
            Assert.Equal("OK", t.Scalar<string>("SELECT result FROM marks WHERE disc_id=@id AND die='D2'", new { id = d.Id }));
            Assert.Equal(d.Id, t.Scalar<long>("SELECT disc_id FROM events WHERE name='AUX_DISCHARGED'"));
        }
        var lots = await ApiLots();
        Assert.Equal(((0, 0), (1, 1)), (lots[lotA], lots[lotB]));
        Assert.Equal(1, _mes.BinCount);
    }

    [Fact]
    public async Task Legacy_missing_pad_is_stored_and_counted_as_pad_missing()
    {
        var lot = await ReserveAndActivate("w-1", "r1-1");
        await V2(new { @event = "INSPECTED", eventId = "inspect-pad", cycleId = "c-pad", lotNo = lot, discNo = 5, result = "NG", dies = NgDies("D1", "MISSING_PAD") });

        using (var t = T())
            Assert.Equal("PAD_MISSING", t.Scalar<string>("SELECT defect_type FROM die_results WHERE die='D1'"));

        var kpi = JsonNode.Parse(Json.Ser(_mes.Kpi(LotIdOf(lot))))!;
        Assert.Equal("PAD_MISSING", kpi["pareto"]![0]!["type"]!.GetValue<string>());
    }

    [Fact]
    public async Task Late_mark_keeps_history_without_overwriting_newer_retained_disc()
    {
        var lot = await ReserveAndActivate("w-1", "r1-1");
        await V2(new { @event = "INSPECTED", eventId = "old-inspect", cycleId = "c-old", lotNo = lot, discNo = 5, result = "OK", dies = OkDies() });
        await V2(new { @event = "INSPECTED", eventId = "new-inspect", cycleId = "c-new", lotNo = lot, discNo = 5, result = "OK", dies = OkDies() });
        _out.Sent.Clear();

        await V2(new { @event = "MARK_RESULT", eventId = "old-mark", cycleId = "c-old", lotNo = lot, discNo = 5, die = "D2", result = "OUTSIDE" });

        Assert.DoesNotContain(_out.Sent, msg => msg.Topic == "mes/disc/5" && msg.Retain);
        using var t = T();
        Assert.Equal("OUTSIDE", t.Scalar<string>(
            "SELECT m.result FROM marks m JOIN discs d ON d.id=m.disc_id WHERE d.cycle_id='c-old' AND m.die='D2'"));
    }

    [Fact]
    public async Task PreTest_1_1_late_results_of_old_cycle_do_not_change_current_disc_with_same_number()
    {
        var lotA = await ReserveAndActivate("w-1", "r1-1");
        await V2(new { @event = "EXIT_IR", eventId = "old-EXIT_IR", cycleId = "c-old", lotNo = lotA, recipeVersion = 1, value = 1 });   // 옛 처리 건: 검사 행 없음
        var lotB = await ReserveAndActivate("w-2", "r1-2");
        await V2(new { @event = "EXIT_IR", eventId = "new-EXIT_IR", cycleId = "c-new", lotNo = lotB, recipeVersion = 1, value = 1 });
        await V2(new { @event = "INSPECTED", eventId = "new-INSPECTED", cycleId = "c-new", lotNo = lotB, recipeVersion = 1, discNo = 5, result = "OK", dies = OkDies() });
        var before = await ApiLots();

        // 같은 원판 번호 5의 옛 처리 건(A로트) 결과가 늦게 옴
        await V2(new { @event = "MARK_RESULT", eventId = "old-MARK", cycleId = "c-old", lotNo = lotA, recipeVersion = 1, discNo = 5, die = "D2", result = "OUTSIDE" });
        await V2(new { @event = "SLOT_VERIFIED", eventId = "old-SLOT", cycleId = "c-old", lotNo = lotA, recipeVersion = 1, discNo = 5, palletId = "P1", dock = "A", slot = "A1", occupied = true, angleResult = "OK" });
        await V2(new { @event = "AUX_EMPTY", eventId = "old-EMPTY", cycleId = "c-old", lotNo = lotA, recipeVersion = 1, discNo = 5 });

        using (var t = T())
        {
            var d = DiscOfCycle(t, "c-new");
            Assert.Equal(("INSPECTED", "OK", (int?)null, (string?)null, (long?)LotIdOf(lotB)), (d.State, d.Result, d.SlotNo, d.PalletCode, d.LotId));
            Assert.Equal(0, t.Scalar<long>("SELECT COUNT(*) FROM marks WHERE disc_id=@id", new { id = d.Id }));
            Assert.Equal(0, t.Scalar<long>("SELECT COUNT(*) FROM pallet_slots"));
            Assert.Null(t.One<Disc>("SELECT * FROM discs WHERE cycle_id='c-old'"));   // 옛 처리 건 원판 행도 새로 만들지 않음
            var evs = t.Q<long?>("SELECT disc_id FROM events WHERE name IN ('MARK_RESULT','SLOT_VERIFIED','AUX_EMPTY') ORDER BY id");
            Assert.Equal(3, evs.Count);            // 이벤트 이력은 남음
            Assert.All(evs, Assert.Null);          // 어느 원판에도 연결하지 않음
        }
        var after = await ApiLots();
        Assert.Equal(((1, 0), (1, 1)), (after[lotA], after[lotB]));
        Assert.Equal(before[lotA], after[lotA]);
        Assert.Equal(before[lotB], after[lotB]);
        Assert.Equal(0, _mes.BinCount);
    }

    [Fact]
    public async Task PreTest_1_2_id_mismatch_of_old_cycle_does_not_make_current_disc_unknown()
    {
        var lotA = await ReserveAndActivate("w-1", "r1-1");
        await V2(new { @event = "INSPECTED", eventId = "old-INSPECTED", cycleId = "c-old", lotNo = lotA, recipeVersion = 1, discNo = 5, result = "NG", dies = NgDies() });   // 옛 검사 행 있음
        var lotB = await ReserveAndActivate("w-2", "r1-2");
        await V2(new { @event = "INSPECTED", eventId = "new-INSPECTED", cycleId = "c-new", lotNo = lotB, recipeVersion = 1, discNo = 5, result = "OK", dies = OkDies() });
        var before = await ApiLots();

        await V2(new { @event = "ID_MISMATCH", eventId = "old-MISMATCH", cycleId = "c-old", lotNo = lotA, recipeVersion = 1, discNo = 5, assigned = 5 });
        await V2(new { @event = "ID_MISMATCH", eventId = "ghost-MISMATCH", cycleId = "c-ghost", lotNo = lotB, recipeVersion = 1, discNo = 5, assigned = 5 });   // 기록 없는 처리 건

        using (var t = T())
        {
            var cur = DiscOfCycle(t, "c-new");
            Assert.Equal(("INSPECTED", "OK", (string?)null), (cur.State, cur.Result, cur.UnknownReason));
            var old = DiscOfCycle(t, "c-old");
            Assert.Equal(("LOST", "NG"), (old.State, old.Result));   // 옛 원판도 그대로 (끝난 원판 → 수신 이력만)
            Assert.Equal(MesService.ReceivedOnly, t.Scalar<string>("SELECT note FROM events WHERE json_extract(payload,'$.eventId')='old-MISMATCH'"));
            Assert.Null(t.Scalar<long?>("SELECT disc_id FROM events WHERE json_extract(payload,'$.eventId')='ghost-MISMATCH'"));
        }
        var after = await ApiLots();
        Assert.Equal(((0, 1), (0, 1)), (after[lotA], after[lotB]));
        Assert.Equal(before[lotA], after[lotA]);
        Assert.Equal(before[lotB], after[lotB]);
        Assert.Equal(0, _mes.BinCount);
    }

    [Fact]
    public async Task PreTest_2_1_discharge_before_inspection_bins_disc_when_inspection_arrives()
    {
        var lotA = await ReserveAndActivate("w-1", "r1-1");
        var lotB = await ReserveAndActivate("w-2", "r1-2");
        await V2(new { @event = "EXIT_IR", eventId = "c-1-EXIT_IR", cycleId = "c-1", lotNo = lotB, recipeVersion = 1, value = 1 });
        await V2(new { @event = "AUX_DISCHARGED", eventId = "c-1-AUX_DISCHARGED", cycleId = "c-1", lotNo = lotB, recipeVersion = 1, discNo = 5 });
        Assert.Equal(0, _mes.BinCount);   // 처리 건이 아직 없음 → 이력만

        await V2(new { @event = "INSPECTED", eventId = "c-1-INSPECTION_RESULT", cycleId = "c-1", lotNo = lotB, recipeVersion = 1, discNo = 5, result = "NG", dies = NgDies() });
        using (var t = T())
        {
            var d = DiscOfCycle(t, "c-1");
            Assert.Equal(("IN_BIN", "NG", (long?)LotIdOf(lotB)), (d.State, d.Result, d.LotId));
            Assert.Equal(d.Id, t.Scalar<long>("SELECT disc_id FROM events WHERE name='AUX_DISCHARGED'"));
            Assert.Equal(t.Scalar<DateTime>("SELECT ts FROM events WHERE name='AUX_DISCHARGED'"), d.FinishedAt);   // 수거 시각 = 수거 이벤트 시각
        }
        var lots = await ApiLots();
        Assert.Equal(((0, 0), (1, 1)), (lots[lotA], lots[lotB]));
        Assert.Equal(1, _mes.BinCount);
    }

    [Fact]
    public async Task PreTest_2_2_late_inspection_matches_normal_order_and_resend_keeps_bin_once()
    {
        var lotA = await ReserveAndActivate("w-1", "r1-1");
        var lotB = await ReserveAndActivate("w-2", "r1-2");
        await NgFlow("c-2", lotB, 6, dischargeFirst: true);   // 배출 → 늦은 검사
        Assert.Equal(1, _mes.BinCount);

        // 같은 이벤트 재전송 (같은 eventId · 새 eventId 모두)
        await V2(new { @event = "INSPECTED", eventId = "c-2-INSPECTION_RESULT", cycleId = "c-2", lotNo = lotB, recipeVersion = 1, discNo = 6, result = "NG", dies = NgDies() });
        await V2(new { @event = "INSPECTED", eventId = "c-2-INSPECTION_RESULT-r", cycleId = "c-2", lotNo = lotB, recipeVersion = 1, discNo = 6, result = "NG", dies = NgDies() });
        await V2(new { @event = "AUX_DISCHARGED", eventId = "c-2-AUX_DISCHARGED", cycleId = "c-2", lotNo = lotB, recipeVersion = 1, discNo = 6 });
        await V2(new { @event = "AUX_DISCHARGED", eventId = "c-2-AUX_DISCHARGED-r", cycleId = "c-2", lotNo = lotB, recipeVersion = 1, discNo = 6 });
        Assert.Equal(1, _mes.BinCount);
        Assert.Equal((0, 0), (await ApiLots())[lotA]);
        Assert.Equal((1, 1), (await ApiLots())[lotB]);

        await NgFlow("c-1", lotB, 5);   // 정상 순서 (검사 → 마킹 → 배출)
        Assert.Equal(2, _mes.BinCount);
        using (var t = T())
        {
            Disc late = DiscOfCycle(t, "c-2"), normal = DiscOfCycle(t, "c-1");
            Assert.Equal((normal.State, normal.Result, normal.LotId, normal.LotCheck, normal.BinEstimated, normal.OnHold),
                         (late.State, late.Result, late.LotId, late.LotCheck, late.BinEstimated, late.OnHold));
            Assert.Equal(("IN_BIN", "NG"), (late.State, late.Result));
            DateTime FirstDischargeTs(string cyc) => t.Scalar<DateTime>("SELECT ts FROM events WHERE name='AUX_DISCHARGED' AND json_extract(payload,'$.cycleId')=@cyc ORDER BY id LIMIT 1", new { cyc });
            Assert.Equal(FirstDischargeTs("c-2"), late.FinishedAt);
            Assert.Equal(FirstDischargeTs("c-1"), normal.FinishedAt);
            Assert.Equal(2, t.Scalar<long>("SELECT COUNT(DISTINCT disc_id) FROM events WHERE name IN ('AUX_DISCHARGED','AUX_EMPTY') AND disc_id IS NOT NULL"));
        }
        var lots = await ApiLots();
        Assert.Equal(((0, 0), (2, 2)), (lots[lotA], lots[lotB]));
    }
}
