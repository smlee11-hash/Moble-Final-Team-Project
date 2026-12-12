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
        public List<(string Topic, string Raw, Func<bool> IsCurrent)> Guarded { get; } = [];
        public void Publish(string topic, object payload, bool retain = false, Func<bool>? isCurrent = null)
        {
            var raw = payload as string ?? Json.Ser(payload);
            Sent.Add((topic, JsonNode.Parse(raw) as JsonObject ?? [], retain));
            Raw.Add((topic, raw));
            if (isCurrent != null) Guarded.Add((topic, raw, isCurrent));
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
    private AgvDispatcher _disp;
    private bool _mesDown;   // MES 웹이 꺼져 있는 동안 (메시지를 못 받음)
    private bool _autoGrant = true;   // 가짜 R1: 도크 사용 허가 요청에 바로 허가

    public AgvDispatcherTests()
    {
        _o = new MesOptions { KpiPublishIntervalS = 0, Database = new DatabaseOptions { SqliteFile = _file }, Agv = new AgvOptions { AutoDispatch = false } };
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
            if (topic == "agv/line/dock/request" && _autoGrant)
            {
                var q = JsonNode.Parse(raw)!.AsObject();
                if (q.Str("type") == ReqNames.DockAccessRequest)
                    _bus.Pending.Enqueue(("line/agv/dock/reply", JsonSerializer.Serialize(new { type = "DOCK_ACCESS_RESULT", requestId = q.Str("requestId"), jobId = q.Str("jobId"), dock = q.Str("dock"), granted = true })));
            }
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
    private List<(string Topic, string Raw, Func<bool> IsCurrent)> GuardedResumes() => _bus.Guarded
        .Where(m => m.Topic == Topics.AgvCmd && (JsonNode.Parse(m.Raw) as JsonObject)?.Str("cmd") == "RESUME").ToList();
    private List<JsonObject> R1(string type) => _bus.On("agv/line/reply", type);   // R1 도크 허가 협의안: 배차 → R1 교체 응답
    private List<JsonObject> DockReqs() => _bus.On("agv/line/dock/request");
    private Tx T() => _db.Begin();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Line_stop_blocks_late_permit_and_queued_vehicle_publish(bool grantBeforeStop)
    {
        _autoGrant = false;
        await Send(Topics.LineMesCmd, new { cmd = "SWAP_REQUEST", jobId = "stop-A", dock = "A" });
        var id = Assert.Single(DockReqs()).Str("requestId");
        var grant = new { type = ReqNames.DockAccessResult, requestId = id, jobId = "stop-A", dock = "A", granted = true };
        if (grantBeforeStop) await Send(Topics.LineAgvDockReply, grant);
        var stop = """{"run":"ESTOP"}""";
        Assert.True(_disp.QueueLineStopNotice(Topics.LineRunState, stop));
        if (grantBeforeStop)
        {
            var queued = Assert.Single(_bus.Guarded, m => m.Topic == Topics.AgvCmd);
            Assert.False(await _disp.PublishIfAllowedAsync(queued.Topic, queued.Raw, queued.IsCurrent,
                () => throw new InvalidOperationException("정지 뒤 차량에 발행함")));
        }
        await Send(Topics.LineRunState, stop);
        _disp.FinishLineStopNotice();
        if (!grantBeforeStop)
        {
            await Send(Topics.LineAgvDockReply, grant);
            Assert.Empty(AgvCmds());
        }
        Assert.All(_bus.On(Topics.AgvLineDockRequest, ReqNames.DockAccessRelease), release =>
        {
            Assert.Equal(id, release.Str("requestId"));
            Assert.Equal("NOT_DISPATCHED", release.Str("reason"));
        });
        Assert.NotEmpty(_bus.On(Topics.AgvLineDockRequest, ReqNames.DockAccessRelease));
        Assert.DoesNotContain(_bus.On(Topics.AgvCmd), command => command.Str("cmd") == "PAUSE");
        using var t = T();
        var task = t.One<AgvTask>("SELECT * FROM agv_tasks WHERE req_id='stop-A'")!;
        Assert.Equal("HELD", task.LineHold);
        Assert.Null(task.SparePallet);
    }

    [Fact]
    public async Task Line_stop_retries_release_and_waits_for_same_job_reoffer()
    {
        _autoGrant = false;
        var request = new { cmd = "SWAP_REQUEST", jobId = "stop-A", dock = "A" };
        await Send(Topics.LineMesCmd, request);
        var id = Assert.Single(DockReqs()).Str("requestId");
        await Send(Topics.LineAgvDockReply, new { type = ReqNames.DockAccessResult, requestId = id, jobId = "stop-A", dock = "A", granted = true });
        await Send(Topics.LineRunState, new { run = "ESTOP" });
        await Tick(10);
        var releases = _bus.On(Topics.AgvLineDockRequest, ReqNames.DockAccessRelease);
        Assert.Equal(2, releases.Count);
        Assert.Equal(releases[0].ToJsonString(), releases[1].ToJsonString());

        var done = new { type = ReqNames.DockAccessReleaseResult, requestId = id, jobId = "stop-A", dock = "A", status = "DONE" };
        await Send(Topics.LineRunState, new { run = "IDLE" });
        await Send(Topics.LineMesCmd, request);
        await Send(Topics.LineRunState, new { run = "RUNNING" });
        Assert.Single(_bus.On(Topics.AgvLineDockRequest, ReqNames.DockAccessRequest));
        await Send(Topics.LineMesCmd, request);
        await Send(Topics.LineAgvDockReply, done with { dock = "B" });
        await Send(Topics.LineAgvDockReply, new { type = ReqNames.DockAccessReleaseResult, requestId = id,
            jobId = "stop-A", dock = "A", status = "ERR", reason = "PERMIT_MISMATCH" });
        Assert.Single(_bus.On(Topics.AgvLineDockRequest, ReqNames.DockAccessRequest));
        await Send(Topics.LineAgvDockReply, done);
        await Send(Topics.LineAgvDockReply, done);
        await Send(Topics.LineMesCmd, request);

        var permits = _bus.On(Topics.AgvLineDockRequest, ReqNames.DockAccessRequest);
        Assert.Equal(2, permits.Count);
        Assert.NotEqual(id, permits[1].Str("requestId"));
        Assert.Equal("stop-A", permits[1].Str("jobId"));
        Assert.Null(permits[1]["resume"]);
        using var t = T();
        Assert.Equal(1, t.Scalar<int>("SELECT COUNT(*) FROM agv_tasks WHERE req_id='stop-A'"));
    }

    [Fact]
    public async Task Line_stop_keeps_permit_if_vehicle_publish_started_without_ack()
    {
        await Send(Topics.LineMesCmd, new { cmd = "SWAP_REQUEST", jobId = "stop-A", dock = "A" });
        var queued = Assert.Single(_bus.Guarded, m => m.Topic == Topics.AgvCmd);
        await Assert.ThrowsAsync<IOException>(() => _disp.PublishIfAllowedAsync(queued.Topic, queued.Raw, queued.IsCurrent,
            () => Task.FromException(new IOException("브로커 응답 유실"))));

        await Send(Topics.LineRunState, new { run = "ESTOP" });
        await Send(Topics.LineRunState, new { run = "RUNNING" });
        await Tick(60);
        Assert.Empty(_bus.On(Topics.AgvLineDockRequest, ReqNames.DockAccessRelease));
        var command = Assert.Single(AgvCmds());
        using (var t = T())
        {
            var task = t.One<AgvTask>("SELECT * FROM agv_tasks WHERE req_id='stop-A'")!;
            Assert.Equal("CHECK", task.LineHold);
            Assert.Equal("GRANTED", task.Permit);
            Assert.Equal("RESERVED", t.Scalar<string>("SELECT status FROM pallets WHERE code=@SparePallet", task));
        }
        await Agv(command.Str("id"), "ACK");
        await Agv(command.Str("id"), "DONE");
        Assert.Single(R1("SWAP_DONE"));
    }

    [Fact]
    public async Task Line_stop_ends_undispatched_manual_swap_and_requires_a_new_operator_request()
    {
        _autoGrant = false;
        var request = new { cmd = "SWAP_TEST", jobId = "manual-stop", dock = "A" };
        await Send(Topics.LineMesCmd, request);
        var id = Assert.Single(DockReqs()).Str("requestId");
        await Send(Topics.LineAgvDockReply, new { type = ReqNames.DockAccessResult, requestId = id, jobId = "manual-stop", dock = "A", granted = true });
        await Send(Topics.LineRunState, new { run = "ESTOP" });
        await Send(Topics.LineMesCmd, request with { jobId = "manual-during-stop" });
        Assert.Contains(R1("SWAP_ERR"), x => x.Str("swapId") == "manual-during-stop" && x.Str("reason") == "LINE_STOPPED");
        Assert.Single(_bus.On(Topics.AgvLineDockRequest, ReqNames.DockAccessRelease));
        await Send(Topics.LineAgvDockReply, new { type = ReqNames.DockAccessReleaseResult, requestId = id, jobId = "manual-stop", dock = "A", status = "DONE" });
        await Send(Topics.LineRunState, new { run = "RUNNING" });
        await Send(Topics.LineMesCmd, request);
        Assert.Single(_bus.On(Topics.AgvLineDockRequest, ReqNames.DockAccessRequest));
        Assert.Contains(R1("SWAP_ERR"), x => x.Str("swapId") == "manual-stop" && x.Str("reason") == "LINE_STOPPED");
        await Send(Topics.LineMesCmd, request with { jobId = "manual-after-run" });
        Assert.Equal(2, _bus.On(Topics.AgvLineDockRequest, ReqNames.DockAccessRequest).Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Line_stop_finds_the_older_grant_using_only_actual_publish_attempts(bool secondWasSent)
    {
        _autoGrant = false;
        var job = new { cmd = "SWAP_REQUEST", jobId = "lost-permit", dock = "A" };
        await Send(Topics.LineMesCmd, job);
        var first = Assert.Single(_bus.Guarded, x => x.Topic == Topics.AgvLineDockRequest);
        Assert.True(await _disp.PublishIfAllowedAsync(first.Topic, first.Raw, first.IsCurrent, () => Task.CompletedTask));
        var firstId = Assert.Single(DockReqs()).Str("requestId");

        await Tick(10);
        var second = _bus.Guarded.Last(x => x.Topic == Topics.AgvLineDockRequest);
        var secondId = DockReqs()[^1].Str("requestId");
        Assert.NotEqual(firstId, secondId);
        if (secondWasSent)
            Assert.True(await _disp.PublishIfAllowedAsync(second.Topic, second.Raw, second.IsCurrent, () => Task.CompletedTask));

        await Send(Topics.LineRunState, new { run = "ESTOP" });
        Assert.False(await _disp.PublishIfAllowedAsync(second.Topic, second.Raw, second.IsCurrent,
            () => throw new InvalidOperationException("정지 뒤 차량 허가 요청 발행")));
        var releases = _bus.On(Topics.AgvLineDockRequest, ReqNames.DockAccessRelease);
        Assert.Equal(secondWasSent ? secondId : firstId, Assert.Single(releases).Str("requestId"));
        await Send(Topics.LineAgvDockReply, new { type = ReqNames.DockAccessReleaseResult, requestId = secondId,
            jobId = job.jobId, dock = job.dock, status = "ERR", reason = "PERMIT_MISMATCH" });
        releases = _bus.On(Topics.AgvLineDockRequest, ReqNames.DockAccessRelease);
        Assert.Equal(secondWasSent ? 2 : 1, releases.Count);
        Assert.Equal(firstId, releases[^1].Str("requestId"));
        Assert.Empty(AgvCmds());

        await Send(Topics.LineAgvDockReply, new { type = ReqNames.DockAccessReleaseResult, requestId = firstId,
            jobId = job.jobId, dock = job.dock, status = "DONE" });
        await Send(Topics.LineRunState, new { run = "IDLE" });
        await Send(Topics.LineMesCmd, job);
        await Send(Topics.LineRunState, new { run = "RUNNING" });
        Assert.Equal(2, _bus.On(Topics.AgvLineDockRequest, ReqNames.DockAccessRequest).Count);
        await Send(Topics.LineMesCmd, job); // 모의 R1: [운전] 및 CAM3 만재 확인을 마친 뒤 재통지
        var requests = _bus.On(Topics.AgvLineDockRequest, ReqNames.DockAccessRequest);
        Assert.Equal(3, requests.Count);
        Assert.Equal("dock-lost-permit-3", requests[^1].Str("requestId"));
        Assert.Equal(job.jobId, requests[^1].Str("jobId"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Line_stop_resolves_uncertain_vehicle_publish_by_command_receipt(bool received)
    {
        const string jobId = "lost-publish";
        var receiptEpoch = Guid.NewGuid().ToString("N");
        await Send(Topics.AgvState, new { state = "IDLE", receiptEpoch });
        await Send(Topics.LineMesCmd, new { cmd = "SWAP_REQUEST", jobId, dock = "A" });
        var queued = Assert.Single(_bus.Guarded, m => m.Topic == Topics.AgvCmd);
        var oldCmdId = Assert.Single(AgvCmds()).Str("id");
        var oldPermitId = Assert.Single(DockReqs()).Str("requestId");
        await Assert.ThrowsAsync<IOException>(() => _disp.PublishIfAllowedAsync(queued.Topic, queued.Raw, queued.IsCurrent,
            () => Task.FromException(new IOException("차량 명령 송신 확인 실패"))));
        await Send(Topics.LineRunState, new { run = "ESTOP" });
        _autoGrant = false;
        await Send(Topics.AgvDispatchCmd, new { cmd = "RESUME", cmdId = "operator-resume" });

        var query = Assert.Single(_bus.On(Topics.AgvCmd), p => p.Str("cmd") == ReqNames.AgvReceiptQuery);
        Assert.Equal(oldCmdId, query.Str("id"));
        Assert.Equal(jobId, query.Str("jobId"));
        Assert.Equal(receiptEpoch, query.Str("receiptEpoch"));
        var receipt = new { name = ReqNames.AgvReceiptResult, id = oldCmdId, jobId, dock = "A", requestId = query.Str("requestId"), status = "NOT_RECEIVED", fenced = true, receiptEpoch };
        await _disp.HandleAsync(Topics.AgvEvent, JsonSerializer.Serialize(receipt), retained: true);
        await Send(Topics.AgvEvent, receipt with { requestId = "old-query" });
        await Send(Topics.AgvEvent, receipt with { fenced = false });
        await Send(Topics.AgvEvent, receipt with { receiptEpoch = Guid.NewGuid().ToString("N") });
        Assert.Empty(_bus.On(Topics.AgvLineDockRequest, ReqNames.DockAccessRelease));
        await Send(Topics.AgvEvent, receipt with { status = received ? "RECEIVED" : "NOT_RECEIVED", fenced = !received });
        if (received)
        {
            Assert.Empty(_bus.On(Topics.AgvLineDockRequest, ReqNames.DockAccessRelease));
            using var t = T();
            var existing = t.One<AgvTask>("SELECT * FROM agv_tasks WHERE req_id=@jobId", new { jobId })!;
            Assert.Equal("ACKED", existing.Status);
            Assert.Equal("GRANTED", existing.Permit);
            Assert.Equal("RESERVED", t.Scalar<string>("SELECT status FROM pallets WHERE code=@SparePallet", existing));
            return;
        }

        var release = Assert.Single(_bus.On(Topics.AgvLineDockRequest, ReqNames.DockAccessRelease));
        Assert.Equal(oldPermitId, release.Str("requestId"));
        Assert.Equal("NOT_DISPATCHED", release.Str("reason"));
        await Send(Topics.LineAgvDockReply, new { type = ReqNames.DockAccessReleaseResult, requestId = oldPermitId, jobId, dock = "A", status = "DONE" });
        await Send(Topics.LineRunState, new { run = "RUNNING" });
        Assert.Single(_bus.On(Topics.AgvLineDockRequest, ReqNames.DockAccessRequest));
        await Send(Topics.LineMesCmd, new { cmd = "SWAP_REQUEST", jobId, dock = "A" }); // 모의 R1의 만재 재확인
        var newPermit = _bus.On(Topics.AgvLineDockRequest, ReqNames.DockAccessRequest)[^1];
        Assert.NotEqual(oldPermitId, newPermit.Str("requestId"));
        Assert.Equal(jobId, newPermit.Str("jobId"));
        await Send(Topics.LineAgvDockReply, new { type = ReqNames.DockAccessResult, requestId = newPermit.Str("requestId"), jobId, dock = "A", granted = true });
        Assert.Equal(2, AgvCmds().Count);
        Assert.NotEqual(oldCmdId, AgvCmds()[^1].Str("id"));
        Assert.Equal(jobId, AgvCmds()[^1].Str("jobId"));
    }

    // ───────────── 만재 → MES가 배차 요청 → 배차 프로그램 (예전 자동 배차 방식) ─────────────
    [Fact]
    public async Task V4_uses_same_side_docks_and_waits_for_free_out_and_fresh_vehicle()
    {
        _o.Agv.UseV4Docks = true;
        _o.Line.Docks["OUT2"] = "OUT";
        var receiptEpoch = Guid.NewGuid().ToString("N");
        using (var t = _db.BeginWrite())
        {
            t.Exec("INSERT INTO pallets(code,dock,status,updated_at) VALUES('P5','OUT2','SHIPPED',@now)", new { now = _t });
            t.Commit();
        }
        await Send(Topics.LineMesCmd, new { cmd = "SWAP_REQUEST", jobId = "v4-B", dock = "B" });
        Assert.Empty(DockReqs());
        await Send(Topics.AgvState, new { state = "IDLE", receiptEpoch });
        await Tick(0.5);
        Assert.Empty(DockReqs());
        Assert.Empty(AgvCmds());
        using (var t = _db.BeginWrite())
        {
            t.Exec("UPDATE pallets SET dock=NULL WHERE code='P5'");
            t.Commit();
        }
        await Tick(0.5);
        Assert.Single(DockReqs());
        var cmd = Assert.Single(AgvCmds());
        Assert.Equal(("P4", "S2", "OUT2", receiptEpoch),
            (cmd.Str("spare"), cmd.Str("spare_dock"), cmd.Str("out"), cmd.Str("receiptEpoch")));
        await Agv(cmd.Str("id"), "DONE");
        using var tx = T();
        Assert.Equal("OUT2", tx.Scalar<string>("SELECT dock FROM pallets WHERE code='P2'"));
    }

    [Fact]
    public async Task Vehicle_with_receipt_journal_keeps_permit_when_both_acks_are_lost()
    {
        var receiptEpoch = Guid.NewGuid().ToString("N");
        await Send(Topics.AgvState, new { state = "IDLE", receiptEpoch });
        await Send(Topics.LineMesCmd, new { cmd = "SWAP_REQUEST", jobId = "v4-ack", dock = "A" });
        await Tick(4);
        await Tick(4);
        Assert.Equal(2, AgvCmds().Count);
        Assert.Empty(_bus.On(Topics.AgvLineDockRequest, ReqNames.DockAccessRelease));
        using var t = T();
        var task = t.One<AgvTask>("SELECT * FROM agv_tasks")!;
        Assert.Equal(("SENT", "CHECK", "GRANTED"), (task.Status, task.LineHold, task.Permit));
        Assert.Equal("RESERVED", t.Scalar<string>("SELECT status FROM pallets WHERE code=@SparePallet", task));
    }

    [Fact]
    public async Task V4_wpf_pause_holds_dock_until_verified_manual_completion_of_same_swap()
    {
        _o.Agv.UseV4Docks = true;
        _o.Line.Docks["OUT1"] = "OUT";
        var receiptEpoch = Guid.NewGuid().ToString("N");
        const string jobId = "interrupted-A";
        const string dock = "A";
        await Send(Topics.AgvState, new { state = "IDLE", receiptEpoch });
        await Send(Topics.LineMesCmd, new { cmd = "SWAP_REQUEST", jobId, dock });
        var id = Assert.Single(AgvCmds()).Str("id");
        await Agv(id, "ACK");
        await Agv(id, "AT_DOCK");
        await Agv(id, "LIFTED");
        await Send(Topics.AgvDispatchCmd, new { cmd = "PAUSE", cmdId = "pause-while-lifted" });
        Assert.Contains(_bus.On(Topics.AgvCmd), m => m.Str("cmd") == "PAUSE");
        await Agv(id, "SWAP_POSITION_UNCONFIRMED", new { jobId, dock });
        var parked = new { state = "ERROR", pos = "XB", id, jobId, dock, lastStep = "LIFTED",
            receiptEpoch, interrupted = true, recoveryReady = true };
        await Send(Topics.AgvState, parked with { pos = "", recoveryReady = false });
        await Send(Topics.AgvDispatchCmd, new { cmd = "RESUME", dockPosition = "OUTSIDE", cmdId = "ordinary-resume" });
        Assert.Equal("VEHICLE_RECOVERY_REQUIRED", DispReply().Str("reason"));
        var request = new { cmd = "SWAP_CONFIRM_COMPLETE", pos = "XB", vehicleCmdId = id,
            fullPallet = "P1", sparePallet = "P3", confirmed = true };
        await Send(Topics.AgvDispatchCmd, request);
        Assert.False(DispReply().Bool("ok"));
        await Send(Topics.AgvState, parked);
        await Send(Topics.AgvDispatchCmd, request with { fullPallet = "P2" });
        Assert.False(DispReply().Bool("ok"));
        await Send(Topics.AgvDispatchCmd, request with { confirmed = false });
        Assert.False(DispReply().Bool("ok"));
        _mes.MqttConnected = true;
        Assert.True((await _mes.ConfirmAgvCompleteAsync(id, "XB", "P1", "P3", confirmed: true)).Ok);
        await Pump();
        var command = Assert.Single(_bus.On(Topics.AgvCmd), p => p.Str("cmd") == "SWAP_CONFIRM_COMPLETE");
        Assert.True(command.Bool("confirm"));
        Assert.Empty(R1("SWAP_DONE"));
        Assert.Empty(_bus.On(Topics.AgvLineDockRequest, ReqNames.DockAccessRelease));
        using (var t = T())
        {
            var task = t.One<AgvTask>("SELECT * FROM agv_tasks")!;
            Assert.Equal("GRANTED", task.Permit);
            Assert.Equal("RESERVED", t.Scalar<string>("SELECT status FROM pallets WHERE code='P3'"));
            Assert.Equal("MOVING", t.Scalar<string>("SELECT status FROM pallets WHERE code='P1'"));
        }

        _disp = new AgvDispatcher(_o, _db, _bus, () => _t);
        await _disp.OnConnectedAsync();
        await Tick(6);
        var query = _bus.On(Topics.AgvCmd)[^1];
        Assert.Equal(command.Str("requestId"), query.Str("requestId"));
        Assert.False(query.Bool("confirm"));
        var result = new { name = "SWAP_MANUAL_DONE", id, jobId, dock, receiptEpoch,
            requestId = query.Str("requestId"), pos = "XB" };
        await _disp.HandleAsync(Topics.AgvEvent, JsonSerializer.Serialize(result), retained: true);
        await Send(Topics.AgvEvent, result with { requestId = Guid.NewGuid().ToString("N") });
        Assert.Empty(R1("SWAP_DONE"));
        await Send(Topics.AgvEvent, result);
        var done = Assert.Single(R1("SWAP_DONE"));
        Assert.Equal((jobId, dock, "P3"), (done.Str("jobId"), done.Str("dock"), done.Str("newPallet")));
        Assert.True(done.Bool("fullRemoved"));
        Assert.True(done.Bool("emptyPlaced"));
        Assert.True(_disp.Paused);
        Assert.Empty(GuardedResumes());
        await Send(Topics.AgvEvent, result);
        await Send(Topics.AgvDispatchCmd, new { cmd = "RESUME", cmdId = "resume-after-close" });
        Assert.False(_disp.Paused);
        Assert.Null(JsonNode.Parse(Assert.Single(GuardedResumes()).Raw)!.AsObject().Str("jobId"));
        using var tx = T();
        Assert.Equal("DONE", tx.Scalar<string>("SELECT status FROM agv_tasks"));
        Assert.Equal("A", tx.Scalar<string>("SELECT dock FROM pallets WHERE code='P3'"));
        Assert.Equal("OUT1", tx.Scalar<string>("SELECT dock FROM pallets WHERE code='P1'"));
        Assert.Equal(1, tx.Scalar<int>("SELECT trips FROM pallets WHERE code='P1'"));
    }

    [Fact]
    public async Task Auto_dispatch_retries_then_alarms()
    {
        _o.Agv.AutoDispatch = true; _o.TestMode = true;   // MES 직접 배차는 가짜 장치 시험에서만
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
        _o.Agv.AutoDispatch = true; _o.TestMode = true;   // MES 직접 배차는 가짜 장치 시험에서만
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

    // v4: 만재 팔레트를 반출 자리에 내려놓으면 지도에 바로 반출 도크(만재)로. 반출됨·원판 '반출됨'은 교체 완료 때만
    private async Task<string> V4SwapUntilFullDropped(string dock, string outDock)
    {
        _o.Agv.UseV4Docks = true;
        _o.Line.Docks[outDock] = "OUT";
        await Send(Topics.AgvState, new { state = "IDLE", receiptEpoch = Guid.NewGuid().ToString("N") });
        await Send(Topics.LineMesCmd, new { cmd = "SWAP_REQUEST", jobId = $"drop-{dock}", dock });
        var id = Assert.Single(AgvCmds()).Str("id")!;
        foreach (var n in new[] { "ACK", "AT_DOCK", "LIFTED", "AT_OUT", "DROPPED" }) await Agv(id, n);
        return id;
    }

    [Theory]
    [InlineData("A", "OUT1", "P1")]
    [InlineData("B", "OUT2", "P2")]
    public async Task V4_full_pallet_is_on_out_dock_as_soon_as_dropped(string dock, string outDock, string full)
    {
        var id = await V4SwapUntilFullDropped(dock, outDock);
        await Agv(id, "DROPPED");                                   // 같은 알림이 다시 와도 한 번만
        using (var t = T())
        {
            var p = t.One<Pallet>("SELECT * FROM pallets WHERE code=@full", new { full })!;
            Assert.Equal((outDock, "FULL", 0), (p.Dock, p.Status, p.Trips));
        }
        var map = _mes.PalletMap();
        Assert.Equal(full, map.Docks.Single(d => d.Dock == outDock).Pallet?.Code);
        Assert.DoesNotContain(map.Moving, p => p.Code == full);
        Assert.Single(R1("SWAP_PROGRESS"), r => r.Str("step") == "FULL_REMOVED");
        Assert.Empty(R1("SWAP_DONE"));
    }

    [Fact]
    public async Task V4_error_after_drop_keeps_full_pallet_on_out_dock_without_shipping()
    {
        for (var i = 1; i <= 4; i++) await OkDisc(i, i);
        var id = await V4SwapUntilFullDropped("A", "OUT1");
        await Agv(id, "ERR", new { reason = "LINE_LOST" });
        using var t = T();
        Assert.Equal("ERR", t.Scalar<string>("SELECT status FROM agv_tasks"));
        var p1 = t.One<Pallet>("SELECT * FROM pallets WHERE code='P1'")!;
        Assert.Equal(("OUT1", "FULL", 0), (p1.Dock, p1.Status, p1.Trips));
        Assert.Equal(0, t.Scalar<long>("SELECT COUNT(*) FROM discs WHERE state='SHIPPED'"));
    }

    [Fact]
    public async Task V4_done_after_drop_ships_pallet_and_discs()
    {
        for (var i = 1; i <= 4; i++) await OkDisc(i, i);
        var id = await V4SwapUntilFullDropped("A", "OUT1");
        foreach (var n in new[] { "AT_SPARE", "LIFTED", "AT_DOCK", "DROPPED", "DONE" }) await Agv(id, n);
        using var t = T();
        var p1 = t.One<Pallet>("SELECT * FROM pallets WHERE code='P1'")!;
        Assert.Equal(("OUT1", "SHIPPED", 1), (p1.Dock, p1.Status, p1.Trips));
        Assert.Equal(("A", "FILLING"), (t.One<Pallet>("SELECT * FROM pallets WHERE code='P3'")!.Dock, t.One<Pallet>("SELECT * FROM pallets WHERE code='P3'")!.Status));
        Assert.Equal(4, t.Scalar<long>("SELECT COUNT(*) FROM discs WHERE state='SHIPPED'"));
    }

    [Fact]
    public async Task Second_full_pallet_waits_for_agv_and_gets_other_spare()
    {
        _o.Agv.AutoDispatch = true; _o.TestMode = true;   // MES 직접 배차는 가짜 장치 시험에서만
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
        _o.Agv.AutoDispatch = true; _o.TestMode = true;   // MES 직접 배차는 가짜 장치 시험에서만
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
        Assert.Empty(_bus.On("mes/line/reply", "REQ_ERR"));             // MES는 SWAP 요청에 오류로 답하지 않음
        Assert.Equal(2, _bus.On("mes/line/reply", "SWAP_DONE").Count);  // R1이 옮길 때까지 예전 토픽에도 같은 답 (Compat.SwapOnMesTopic)
    }

    [Fact]
    public async Task Manual_swap_keeps_actual_load_and_requires_matching_permit_and_exit_before_done()
    {
        _o.TestMode = true;
        _o.Agv.DockPermitRequired = false;
        _autoGrant = false;
        await OkDisc(1, 1);
        await OkDisc(2, 2);
        var test = new { cmd = "SWAP_TEST", jobId = "manual-1", dock = "A" };
        await _disp.HandleAsync("line/mes/cmd", JsonSerializer.Serialize(test), retained: true);
        Assert.Empty(R1("SWAP_ACK"));
        await Send("line/mes/cmd", test);
        var ack = Assert.Single(_bus.On("mes/line/reply", "SWAP_ACK"));
        Assert.Equal(("manual-1", "manual-1", "A"), (ack.Str("swapId"), ack.Str("jobId"), ack.Str("dock")));
        var permit = Assert.Single(DockReqs());
        using (var t = T())
        {
            Assert.Equal("FILLING", t.Scalar<string>("SELECT status FROM pallets WHERE code='P1'"));
            Assert.Equal("SWAP_TEST", t.Scalar<string>("SELECT trigger_src FROM agv_tasks"));
        }

        var id = ack.Str("cmdId");
        var identity = new { jobId = "manual-1", dock = "A" };
        await Agv(id, "DONE", identity); // 허가 전 보고로는 작업을 완료할 수 없다.
        await Send("line/agv/dock/reply", new { type = "DOCK_ACCESS_RESULT", requestId = permit.Str("requestId"), granted = true });
        Assert.Empty(AgvCmds());
        Assert.Empty(R1("SWAP_DONE"));

        await Send("line/mes/cmd", test);
        Assert.True(R1("SWAP_ACK")[^1].Bool("again"));
        await Send("line/mes/cmd", new { cmd = "SWAP_REQUEST", jobId = "manual-1", dock = "A" });
        Assert.Equal("JOB_ID_TYPE_MISMATCH", R1("SWAP_ERR")[^1].Str("reason"));
        await Send("line/mes/cmd", new { cmd = "SWAP_REQUEST", jobId = "auto-2", dock = "A" });
        Assert.Equal("DOCK_SWAP_IN_PROGRESS", R1("SWAP_ERR")[^1].Str("reason"));
        using (var t = T())
        {
            Assert.Equal("FILLING", t.Scalar<string>("SELECT status FROM pallets WHERE code='P1'"));
            Assert.Equal(1, t.Scalar<long>("SELECT COUNT(*) FROM agv_tasks"));
        }

        await Send("line/agv/dock/reply", new { type = "DOCK_ACCESS_RESULT", requestId = permit.Str("requestId"), jobId = "manual-1", dock = "A", granted = true });
        Assert.Equal(id, Assert.Single(AgvCmds()).Str("id"));
        await Agv(id, "ACK");
        await Agv(id, "ACK", new { jobId = "another-job", dock = "A" });
        using (var t = T()) Assert.Equal("SENT", t.Scalar<string>("SELECT status FROM agv_tasks"));
        await Agv(id, "DONE", identity);
        Assert.Empty(R1("SWAP_DONE"));
        foreach (var stage in new[] { "ACK", "AT_DOCK", "LIFTED", "AT_OUT" })
            await Agv(id, stage, identity);
        var drop = new { identity.jobId, identity.dock, ts = "2026-11-18T10:01:00" };
        await Agv(id, "DROPPED", drop);
        await Agv(id, "DROPPED", drop);
        Assert.Single(R1("SWAP_PROGRESS"), result => result.Str("step") == "FULL_REMOVED");
        foreach (var stage in new[] { "AT_SPARE", "LIFTED", "AT_DOCK", "DROPPED" })
            await Agv(id, stage, identity);
        Assert.Empty(R1("SWAP_DONE")); // 빈 팔레트를 놓은 것과 최종 이탈은 다르다.
        await Agv(id, "DONE");
        Assert.Empty(R1("SWAP_DONE"));
        await Agv(id, "DONE", new { jobId = "manual-1", dock = "B" });
        Assert.Empty(R1("SWAP_DONE"));
        await Agv(id, "DONE", new { jobId = "manual-1", dock = "A" });
        var done = Assert.Single(_bus.On("mes/line/reply", "SWAP_DONE"));
        Assert.Equal(("manual-1", "A", true, true), (done.Str("jobId"), done.Str("dock"), done.Bool("fullRemoved"), done.Bool("emptyPlaced")));
        using (var t = T())
        {
            Assert.Equal(2, t.Scalar<long>("SELECT COUNT(*) FROM discs WHERE state='SHIPPED'"));
            Assert.Equal(2, t.Scalar<long>("SELECT COUNT(*) FROM pallet_slots WHERE pallet_id=(SELECT id FROM pallets WHERE code='P1') AND emptied_at IS NULL"));
            Assert.Equal(0, t.Scalar<long>("SELECT COUNT(*) FROM pallet_slots WHERE pallet_id=(SELECT id FROM pallets WHERE code=@newPallet) AND emptied_at IS NULL",
                new { newPallet = done.Str("newPallet") }));
            Assert.Equal("FILLING", t.Scalar<string>("SELECT status FROM pallets WHERE code=@newPallet", new { newPallet = done.Str("newPallet") }));
        }
        await Send("line/mes/cmd", new { cmd = "SWAP_STATUS?", jobId = "manual-1", dock = "B" });
        Assert.Equal("JOB_ID_DOCK_MISMATCH", R1("SWAP_ERR")[^1].Str("reason"));
        await Send("line/mes/cmd", test);
        Assert.Equal(2, R1("SWAP_DONE").Count);
        Assert.Single(AgvCmds());
    }

    [Fact]
    public async Task Failed_manual_swap_keeps_uncertain_spare_reserved_and_replays_failure()
    {
        var test = new { cmd = "SWAP_TEST", jobId = "manual-2", dock = "A" };
        await Send("line/mes/cmd", test);
        var cmd = Assert.Single(AgvCmds());
        var spare = cmd.Str("spare");
        await Send("agv/dispatch/cmd", new { cmd = "RETURN_PALLET", cmdId = "return-active", pallet = spare });
        Assert.Equal("PALLET_IN_SWAP", _bus.On("agv/dispatch/reply")[^1].Str("reason"));
        await Agv(cmd.Str("id"), "ERR", new { jobId = "manual-2", dock = "A", reason = "위치 확인 필요" });
        Assert.True(_disp.Paused);
        using (var t = T())
        {
            Assert.Equal("RESERVED", t.Scalar<string>("SELECT status FROM pallets WHERE code=@spare", new { spare }));
            Assert.Equal("FILLING", t.Scalar<string>("SELECT status FROM pallets WHERE code='P1'"));
        }
        await Send("line/mes/cmd", test);
        Assert.Equal(2, R1("SWAP_ERR").Count);
        await Send("agv/dispatch/cmd", new { cmd = "RETURN_PALLET", cmdId = "return-confirmed", pallet = spare });
        Assert.True(_bus.On("agv/dispatch/reply")[^1].Bool("ok"));
        using (var t = T()) Assert.Equal("SPARE", t.Scalar<string>("SELECT status FROM pallets WHERE code=@spare", new { spare }));
        Assert.Single(AgvCmds());
    }

    [Fact]
    public async Task Rejected_manual_swap_does_not_start_when_retried_after_inventory_changes_and_restart()
    {
        using (var t = _db.BeginWrite()) { t.Exec("UPDATE pallets SET dock=NULL WHERE code='P1'"); t.Commit(); }
        var rejected = new { cmd = "SWAP_TEST", jobId = "manual-old", dock = "A" };
        await Send("line/mes/cmd", rejected);
        Assert.Equal("NO_PALLET_AT_DOCK", Assert.Single(R1("SWAP_ERR")).Str("reason"));

        using (var t = _db.BeginWrite()) { t.Exec("UPDATE pallets SET dock='A' WHERE code='P1'"); t.Commit(); }
        _disp = new AgvDispatcher(_o, _db, _bus, () => _t);
        await _disp.OnConnectedAsync();
        await Pump();
        await Send("line/mes/cmd", rejected);
        Assert.Equal("NO_PALLET_AT_DOCK", R1("SWAP_ERR")[^1].Str("reason"));
        Assert.Empty(AgvCmds());

        await Send("line/mes/cmd", new { cmd = "SWAP_TEST", jobId = "manual-new", dock = "A" });
        Assert.Equal("manual-new", Assert.Single(AgvCmds()).Str("jobId"));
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
        Assert.Equal("IDLE", _bus.On("mes/line/reply", "STATE")[^1].Str("agvState"));   // STATE? 는 MES가 답함
    }

    [Fact]
    public async Task Pause_holds_new_jobs_and_resume_sends_them()
    {
        await Send("agv/dispatch/cmd", new { cmdId = "w-1", cmd = "PAUSE", by = "wpf", ts = "2026-11-18T10:00:00" });
        var ok = _bus.On("agv/dispatch/reply")[^1];
        Assert.Equal(("w-1", true), (ok.Str("cmdId"), ok.Bool("ok")));
        Assert.Single(_bus.On("agv/cmd"), c => c.Str("cmd") == "PAUSE");
        Assert.True(_bus.On("agv/dispatch/state")[^1].Bool("paused"));
        Assert.True(_mes.DispatchState.Bool("paused"));

        await Send("agv/dispatch/cmd", new { cmdId = "w-1", cmd = "PAUSE", by = "wpf", ts = "2026-11-18T10:00:00" });   // 같은 메시지 두 번 전달
        Assert.True(_bus.On("agv/dispatch/reply")[^1].Bool("again"));
        Assert.Single(_bus.On("agv/cmd"), c => c.Str("cmd") == "PAUSE");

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
        _o.TestMode = true;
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

    // ───────────── R7 PR #24 검토 (2026-11-19): MES 직접 A/B 교환은 시험 설정에서만 ─────────────
    [Fact]
    public async Task Mes_direct_dispatch_refused_without_test_mode()
    {
        _o.Agv.AutoDispatch = true;                                   // TestMode=false (기본)
        Assert.False(JsonNode.Parse(Json.Ser(await _mes.ManualDispatchAsync("A")))!.AsObject().Bool("ok"));
        await Ev("robot", "PALLET_FULL", new { dock = "A", pallet = "P1" });
        Assert.Empty(_bus.On("agv/dispatch/cmd"));                    // 자동 배차 요청도 안 감
        await Send("agv/dispatch/cmd", new { cmdId = "w-1", cmd = "DISPATCH", dock = "A" });   // 배차 프로그램도 직접 요청을 거절
        Assert.Equal("TEST_ONLY", _bus.On("agv/dispatch/reply")[^1].Str("reason"));
        Assert.Empty(AgvCmds());
        await Send("line/agv/cmd", new { cmd = "SWAP_REQUEST", jobId = "swap-1", dock = "A" });   // R1 교체 요청은 됨
        Assert.Single(AgvCmds());
    }

    // ───────────── R1 도크 허가 협의안 (2026-11-19) ─────────────
    [Fact]
    public async Task Swap_waits_for_r1_dock_permit_and_ignores_stale_replies()
    {
        _autoGrant = false;
        await Send("line/agv/cmd", new { cmd = "SWAP_REQUEST", jobId = "swap-009", dock = "A" });
        Assert.Equal(("swap-009", "A"), (R1("SWAP_ACK")[0].Str("jobId"), R1("SWAP_ACK")[0].Str("dock")));
        var q = Assert.Single(DockReqs());
        Assert.Equal(("DOCK_ACCESS_REQUEST", "dock-swap-009-1", "swap-009", "A"), (q.Str("type"), q.Str("requestId"), q.Str("jobId"), q.Str("dock")));
        Assert.Equal("WAITING_DOCK_ACCESS", R1("SWAP_PROGRESS")[^1].Str("stage"));
        Assert.Empty(AgvCmds());                                      // 허가 전에는 출발 안 함

        await Send("line/agv/dock/reply", new { type = "DOCK_ACCESS_RESULT", requestId = "dock-swap-009-1", jobId = "swap-009", dock = "A", granted = false, reason = "ROBOT_IN_DOCK_ZONE" });
        Assert.Equal(("WAITING_DOCK_ACCESS", "ROBOT_IN_DOCK_ZONE"), (R1("SWAP_PROGRESS")[^1].Str("stage"), R1("SWAP_PROGRESS")[^1].Str("reason")));
        using (var t = T()) Assert.NotNull(t.One<Alarm>("SELECT * FROM alarms WHERE code='AGV_DOCK_WAIT' AND cleared_at IS NULL"));
        Assert.Equal(5.0, new AgvOptions().DockRetryS);               // R1 회신: 재요청 5초
        await Tick(3);
        Assert.Single(DockReqs());                                    // 거절 뒤 바로 다시 묻지 않음
        await Tick(3);
        Assert.Equal("dock-swap-009-2", DockReqs()[^1].Str("requestId"));   // DockRetryS(5초) 뒤 같은 jobId·새 요청 ID
        Assert.Equal("swap-009", DockReqs()[^1].Str("jobId"));

        await Send("line/agv/dock/reply", new { type = "DOCK_ACCESS_RESULT", requestId = "dock-swap-009-1", jobId = "swap-009", dock = "A", granted = true });   // 지난 요청의 늦은 허가
        await Send("line/agv/dock/reply", new { type = "DOCK_ACCESS_RESULT", requestId = "dock-swap-009-2", jobId = "swap-009", dock = "B", granted = true });   // 다른 도크
        Assert.Empty(AgvCmds());
        await Send("line/agv/dock/reply", new { type = "DOCK_ACCESS_RESULT", requestId = "dock-swap-009-2", jobId = "swap-009", dock = "A", granted = true });
        Assert.Single(AgvCmds());
        Assert.Equal("DISPATCHED", R1("SWAP_PROGRESS")[^1].Str("stage"));
        using (var t = T()) Assert.Null(t.One<Alarm>("SELECT * FROM alarms WHERE code='AGV_DOCK_WAIT' AND cleared_at IS NULL"));

        await Send("line/agv/cmd", new { cmd = "SWAP_REQUEST", jobId = "swap-009", dock = "B" });   // 같은 작업 ID에 다른 도크 → 거절
        Assert.Equal(("swap-009", "JOB_ID_DOCK_MISMATCH"), (R1("SWAP_ERR")[^1].Str("jobId"), R1("SWAP_ERR")[^1].Str("reason")));
        Assert.Single(AgvCmds());
    }

    // ───────────── R7 PR #24 검토: 일시정지·재시작·재연결 뒤 이전 SWAP이 저절로 나가지 않음 ─────────────
    [Fact]
    public async Task Pause_stops_resend_until_resume()
    {
        await Send("line/agv/cmd", new { cmd = "SWAP_REQUEST", jobId = "swap-1", dock = "A" });
        Assert.Single(AgvCmds());                                     // ACK 아직 없음
        await Send("agv/dispatch/cmd", new { cmdId = "w-1", cmd = "PAUSE", by = "wpf" });
        await Tick(4); await Tick(4); await Tick(200);
        Assert.Single(AgvCmds());                                     // 일시정지 중: 재전송·실패 처리 없음
        using (var t = T()) Assert.Equal("SENT", t.One<AgvTask>("SELECT * FROM agv_tasks")!.Status);
        await Send("agv/dispatch/cmd", new { cmdId = "w-2", cmd = "RESUME", by = "wpf" });
        await Tick(2);
        Assert.Single(AgvCmds());                                     // 재개 뒤 다시 ACK를 기다림
        await Tick(2);
        Assert.Equal(2, AgvCmds().Count);                             // 그다음 같은 번호로 1회 재전송
        Assert.Equal(AgvCmds()[0].Str("id"), AgvCmds()[1].Str("id"));
    }

    [Fact]
    public async Task Restart_with_open_job_starts_paused_until_operator_resumes()
    {
        await Send("line/agv/cmd", new { cmd = "SWAP_REQUEST", jobId = "swap-1", dock = "A" });
        var id = Assert.Single(AgvCmds()).Str("id");
        await Agv(id, "ACK");

        _disp = new AgvDispatcher(_o, _db, _bus, () => _t);           // 배차 프로그램을 껐다 켬 (작업은 RUNNING 중이었음)
        Assert.True(_disp.Paused);
        Assert.Equal("RESTART", _disp.PauseReason);
        await _disp.OnConnectedAsync(); await Pump();
        using (var t = T()) Assert.NotNull(t.One<Alarm>("SELECT * FROM alarms WHERE code='AGV_NEED_CHECK' AND cleared_at IS NULL"));
        Assert.Equal("RESTART", _bus.On("agv/dispatch/state")[^1].Str("pause_reason"));

        await Send("line/agv/cmd", new { cmd = "SWAP_REQUEST", jobId = "swap-2", dock = "B" });   // 새 요청도 확인 전에는 대기
        await Tick(10); await Tick(200);
        Assert.Single(AgvCmds());
        Assert.DoesNotContain(DockReqs(), q => q.Str("jobId") == "swap-2");
        Assert.DoesNotContain(_bus.On("agv/cmd"), c => c.Str("cmd") == "RESUME");   // AGV에 멋대로 재개 명령도 안 보냄

        foreach (var n in new[] { "AT_DOCK", "LIFTED", "AT_OUT", "DROPPED", "AT_SPARE", "LIFTED", "AT_DOCK", "DROPPED", "DONE" }) await Agv(id, n);
        Assert.Single(AgvCmds());                                     // 앞 작업이 끝나도 재개 전에는 다음 작업 안 보냄
        await Send("agv/dispatch/cmd", new { cmdId = "w-1", cmd = "RESUME", by = "wpf" });   // 작업자가 확인하고 재개
        Assert.Equal(2, AgvCmds().Count);
        Assert.Equal("B", AgvCmds()[^1].Str("dock"));
        using (var t = T()) Assert.Null(t.One<Alarm>("SELECT * FROM alarms WHERE code='AGV_NEED_CHECK' AND cleared_at IS NULL"));
    }

    [Fact]
    public async Task Broker_reconnect_with_open_job_pauses()
    {
        await Send("line/agv/cmd", new { cmd = "SWAP_REQUEST", jobId = "swap-1", dock = "A" });
        _disp.MqttConnected = false;                                  // 브로커 끊김
        await Tick(4); await Tick(4);
        Assert.Single(AgvCmds());                                     // 끊긴 동안 재전송이 쌓이지 않음
        var queued = _bus.Raw.Last(m => m.Topic == "agv/cmd").Raw;   // 끊기기 직전 발행 대기열에 남아 있던 SWAP이라고 보면
        await _disp.OnConnectedAsync(); await Pump();                 // 다시 연결
        Assert.Equal(("RECONNECT", true), (_disp.PauseReason, _disp.Paused));
        Assert.True(_disp.MqttConnected);
        Assert.False(_disp.AllowOut("agv/cmd", queued));              // 대기열에 남은 SWAP은 재개 전에는 안 나감
        Assert.True(_disp.AllowOut("agv/cmd", """{"id":"AP-1","cmd":"PAUSE"}"""));   // AGV 정지 명령은 나감
        Assert.True(_disp.AllowOut("agv/dispatch/state", "{}"));
        await Tick(4); await Tick(4);
        Assert.Single(AgvCmds());
        await Send("agv/dispatch/cmd", new { cmdId = "w-1", cmd = "RESUME", by = "wpf" });   // 작업자 확인 뒤 재개
        Assert.True(_disp.AllowOut("agv/cmd", queued));
        await Tick(4);
        Assert.Equal(2, AgvCmds().Count);                             // 재개 뒤에 같은 번호로 다시 보냄
    }

    [Fact]
    public async Task Dock_permit_is_on_by_default_and_off_only_in_test_mode()
    {
        Assert.True(new AgvOptions().DockPermitRequired);             // 기본값 켬
        _o.Agv.DockPermitRequired = false;                            // 시험 설정 없이 끄면 → 무시하고 허가 받음
        _autoGrant = false;
        await Send("line/agv/cmd", new { cmd = "SWAP_REQUEST", jobId = "swap-1", dock = "A" });
        Assert.Single(DockReqs());
        Assert.Empty(AgvCmds());
        await Send("line/agv/dock/reply", new { type = "DOCK_ACCESS_RESULT", requestId = "dock-swap-1-1", jobId = "swap-1", dock = "A", granted = true });
        foreach (var n in new[] { "ACK", "DONE" }) await Agv(Assert.Single(AgvCmds()).Str("id"), n);
        _o.TestMode = true;                                           // 가짜 장치 시험에서만 허가 생략
        await Send("line/agv/cmd", new { cmd = "SWAP_REQUEST", jobId = "swap-2", dock = "B" });
        Assert.Equal(2, AgvCmds().Count);
        Assert.Single(DockReqs());                                    // B는 허가 요청 없이 출발
    }

    // ───────────── R1 통합 확인 협의 (2026-11-20): 작업 중 재개 허가 · 최종 이탈 지연 ─────────────
    private JsonObject Last(string type) => R1(type)[^1];
    private JsonObject DispReply() => _bus.On("agv/dispatch/reply")[^1];

    [Fact]
    public async Task Resume_in_flight_needs_position_vehicle_check_and_new_permit()
    {
        await Send("line/agv/cmd", new { cmd = "SWAP_REQUEST", jobId = "swap-009", dock = "A" });
        var cmd = Assert.Single(AgvCmds());
        var id = cmd.Str("id");
        Assert.Equal(("swap-009", "A"), (cmd.Str("jobId"), cmd.Str("dock")));     // agv/cmd에 jobId
        await Agv(id, "ACK"); await Agv(id, "AT_DOCK");
        _autoGrant = false;

        await Send("agv/dispatch/cmd", new { cmdId = "w-1", cmd = "PAUSE", by = "wpf" });
        Assert.Equal(("PAUSED", "UNKNOWN", "swap-009"), (Last("SWAP_PROGRESS").Str("stage"), Last("SWAP_PROGRESS").Str("dockPosition"), Last("SWAP_PROGRESS").Str("jobId")));

        await Send("agv/dispatch/cmd", new { cmdId = "w-2", cmd = "RESUME", by = "wpf" });   // 위치를 안 고름
        Assert.Equal((false, "NEED_DOCK_POSITION"), (DispReply().Bool("ok"), DispReply().Str("reason")));
        Assert.True(_disp.Paused);

        await Send("agv/state", new { state = "PAUSED", id, jobId = "swap-009", lastStep = "LIFTED" });   // 차량 단계 ≠ 기록(AT_DOCK)
        await Send("agv/dispatch/cmd", new { cmdId = "w-3", cmd = "RESUME", by = "wpf", dockPosition = "INSIDE" });
        Assert.Equal("DOCK_STATE_UNCONFIRMED", DispReply().Str("reason"));
        Assert.Equal(("PAUSED", "INSIDE", "DOCK_STATE_UNCONFIRMED"), (Last("SWAP_PROGRESS").Str("stage"), Last("SWAP_PROGRESS").Str("dockPosition"), Last("SWAP_PROGRESS").Str("reason")));

        await Send("agv/state", new { state = "PAUSED", id, jobId = "swap-009", lastStep = "AT_DOCK" });
        await Tick(31);                                                // 차량 상태가 30초 넘게 지남
        await Send("agv/dispatch/cmd", new { cmdId = "w-4", cmd = "RESUME", by = "wpf", dockPosition = "INSIDE" });
        Assert.Equal("DOCK_STATE_UNCONFIRMED", DispReply().Str("reason"));
        Assert.Single(DockReqs());                                     // 재개 허가 요청 보류

        await Send("agv/state", new { state = "PAUSED", id, jobId = "swap-009", lastStep = "AT_DOCK" });
        await Send("agv/dispatch/cmd", new { cmdId = "w-5", cmd = "RESUME", by = "wpf", dockPosition = "INSIDE" });
        Assert.True(DispReply().Bool("ok"));
        var q = DockReqs()[^1];
        Assert.Equal(("dock-swap-009-2", "swap-009", "A", true, "INSIDE"), (q.Str("requestId"), q.Str("jobId"), q.Str("dock"), q.Bool("resume"), q.Str("dockPosition")));
        Assert.True(_disp.Paused);                                     // 허가 전에는 계속 일시정지
        Assert.DoesNotContain(_bus.On("agv/cmd"), c => c.Str("cmd") == "RESUME");

        await Send("line/agv/dock/reply", new { type = "DOCK_ACCESS_RESULT", requestId = "dock-swap-009-2", jobId = "swap-009", dock = "A", granted = false, reason = "ROBOT_IN_DOCK_ZONE" });
        Assert.Equal(("PAUSED", "ROBOT_IN_DOCK_ZONE"), (Last("SWAP_PROGRESS").Str("stage"), Last("SWAP_PROGRESS").Str("reason")));
        await Tick(6);                                                 // 5초 뒤 같은 jobId·새 requestId (일시정지 중에도)
        q = DockReqs()[^1];
        Assert.Equal(("dock-swap-009-3", true, "INSIDE"), (q.Str("requestId"), q.Bool("resume"), q.Str("dockPosition")));

        await Send("line/agv/dock/reply", new { type = "DOCK_ACCESS_RESULT", requestId = "dock-swap-009-2", jobId = "swap-009", dock = "A", granted = true });   // 지난 요청
        Assert.True(_disp.Paused);
        await Send("line/agv/dock/reply", new { type = "DOCK_ACCESS_RESULT", requestId = "dock-swap-009-3", jobId = "swap-009", dock = "A", granted = true });
        Assert.False(_disp.Paused);
        var r = Assert.Single(_bus.On("agv/cmd"), c => c.Str("cmd") == "RESUME");
        Assert.Equal((id, "swap-009", "A"), (r.Str("id"), r.Str("jobId"), r.Str("dock")));
        Assert.Single(AgvCmds());                                      // SWAP을 다시 보내지 않음
    }

    [Fact]
    public async Task Queued_resume_is_invalidated_by_pause_and_disconnect()
    {
        const string jobId = "swap-queue";
        const string dock = "A";
        await Send("line/agv/cmd", new { cmd = "SWAP_REQUEST", jobId, dock });
        var id = Assert.Single(AgvCmds()).Str("id");
        await Agv(id, "ACK");
        await Agv(id, "AT_DOCK");
        var published = 0;

        async Task<bool> Publish((string Topic, string Raw, Func<bool> IsCurrent) message) =>
            await _disp.PublishIfAllowedAsync(message.Topic, message.Raw, message.IsCurrent, () =>
            {
                published++;
                return Task.CompletedTask;
            });

        async Task Resume(string cmdId)
        {
            await Send("agv/state", new { state = "PAUSED", id, jobId, dock, lastStep = "AT_DOCK" });
            await Send("agv/dispatch/cmd", new { cmdId, cmd = "RESUME", dockPosition = "INSIDE" });
            Assert.False(_disp.Paused);
        }

        await Send("agv/dispatch/cmd", new { cmdId = "pause-1", cmd = "PAUSE" });
        await Resume("resume-1");
        var first = Assert.Single(GuardedResumes());
        await Send("agv/dispatch/cmd", new { cmdId = "pause-2", cmd = "PAUSE" });
        Assert.False(await Publish(first));

        await Resume("resume-2");
        Assert.False(await Publish(first));
        var second = GuardedResumes()[^1];
        _disp.MqttConnected = false;
        await _disp.OnConnectedAsync();
        await Send("agv/dispatch/cmd", new { cmdId = "resume-stale", cmd = "RESUME", dockPosition = "INSIDE" });
        Assert.True(_disp.Paused);
        Assert.False(await Publish(second));

        await Resume("resume-3");
        Assert.False(await Publish(second));
        var third = GuardedResumes()[^1];
        await Tick(31);
        Assert.False(await Publish(third));
        Assert.True(_disp.Paused);
        await Pump();
        Assert.Equal("DOCK_STATE_UNCONFIRMED", Last("SWAP_PROGRESS").Str("reason"));

        await Resume("resume-4");
        Assert.True(await Publish(GuardedResumes()[^1]));
        Assert.Equal(1, published);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stale_vehicle_state_blocks_retry_or_grant(bool retryFirst)
    {
        const string jobId = "swap-stale";
        const string dock = "A";
        await Send("line/agv/cmd", new { cmd = "SWAP_REQUEST", jobId, dock });
        var id = Assert.Single(AgvCmds()).Str("id");
        await Agv(id, "ACK");
        await Agv(id, "AT_DOCK");
        _autoGrant = false;
        await Send("agv/dispatch/cmd", new { cmdId = "pause", cmd = "PAUSE" });
        await Send("agv/state", new { state = "PAUSED", id, jobId, dock, lastStep = "AT_DOCK" });
        await Send("agv/dispatch/cmd", new { cmdId = "resume", cmd = "RESUME", dockPosition = "INSIDE" });
        var requestId = DockReqs()[^1].Str("requestId");
        var requestCount = DockReqs().Count;
        if (retryFirst)
        {
            await Tick(31);
            Assert.Equal(requestCount, DockReqs().Count);
        }
        else _t = _t.AddSeconds(31);
        await Send("line/agv/dock/reply", new { type = "DOCK_ACCESS_RESULT", requestId, jobId, dock, granted = true });
        Assert.True(_disp.Paused);
        Assert.Empty(GuardedResumes());
        Assert.Equal("DOCK_STATE_UNCONFIRMED", Last("SWAP_PROGRESS").Str("reason"));
    }

    [Fact]
    public async Task Retained_vehicle_state_after_reconnect_is_not_fresh()   // R6-12
    {
        const string jobId = "swap-ret";
        const string dock = "A";
        await Send("line/agv/cmd", new { cmd = "SWAP_REQUEST", jobId, dock });
        var id = Assert.Single(AgvCmds()).Str("id");
        await Agv(id, "ACK");
        await Agv(id, "AT_DOCK");
        _autoGrant = false;
        await Send("agv/dispatch/cmd", new { cmdId = "pause", cmd = "PAUSE" });
        var state = JsonSerializer.Serialize(new { state = "PAUSED", id, jobId, dock, lastStep = "AT_DOCK" });
        await Send("agv/state", state);                                   // 1분 전 차량 보고
        await Tick(60);

        _disp.MqttConnected = false;                                       // 배차 재접속 → 브로커가 보관하던 그 상태를 다시 보냄
        await _disp.OnConnectedAsync();
        await _disp.HandleAsync("agv/state", state, retained: true);
        await Pump();
        var before = DockReqs().Count;
        await Send("agv/dispatch/cmd", new { cmdId = "resume-old", cmd = "RESUME", dockPosition = "INSIDE" });
        Assert.Equal("DOCK_STATE_UNCONFIRMED", DispReply().Str("reason"));
        Assert.Equal(before, DockReqs().Count);                           // 재개 허가 요청 안 함
        Assert.True(_disp.Paused);
        Assert.Empty(GuardedResumes());                                    // RESUME 0건

        await Send("agv/state", state);                                   // 차량이 새로 보고
        await Send("agv/dispatch/cmd", new { cmdId = "resume-new", cmd = "RESUME", dockPosition = "INSIDE" });
        Assert.True(DispReply().Bool("ok"));
        Assert.Equal(before + 1, DockReqs().Count);
    }

    [Fact]
    public async Task Exit_delay_after_empty_placed_is_reported_once()
    {
        Assert.Equal(20.0, new AgvOptions().ExitTimeoutS);
        await Send("line/agv/cmd", new { cmd = "SWAP_REQUEST", jobId = "swap-1", dock = "A" });
        var id = Assert.Single(AgvCmds()).Str("id");
        foreach (var n in new[] { "ACK", "AT_DOCK", "LIFTED", "AT_OUT", "DROPPED", "AT_SPARE", "LIFTED" }) await Agv(id, n);
        await Tick(30);
        Assert.DoesNotContain(R1("SWAP_PROGRESS"), x => x.Str("stage") == "DELAYED");   // 빈 팔레트를 놓기 전에는 이탈 시간 안 셈
        await Agv(id, "AT_DOCK"); await Agv(id, "DROPPED");            // 빈 팔레트 배치
        await Tick(10);
        Assert.DoesNotContain(R1("SWAP_PROGRESS"), x => x.Str("stage") == "DELAYED");
        await Tick(15); await Tick(15);
        var d = Assert.Single(R1("SWAP_PROGRESS"), x => x.Str("stage") == "DELAYED");
        Assert.Equal(("AGV_EXIT_TIMEOUT", "swap-1"), (d.Str("reason"), d.Str("jobId")));
        Assert.Empty(R1("SWAP_DONE"));                                 // 예약 유지 (끝내지 않음)
        await Send("line/agv/cmd", new { cmd = "SWAP_STATUS?", jobId = "swap-1" });
        Assert.Equal("DELAYED", Last("SWAP_PROGRESS").Str("stage"));
        await Agv(id, "DONE");                                         // 이탈선 도착
        Assert.Single(R1("SWAP_DONE"));
    }

    [Fact]
    public async Task Agv_report_for_other_job_or_finished_job_is_ignored()
    {
        await Send("line/agv/cmd", new { cmd = "SWAP_REQUEST", jobId = "swap-1", dock = "A" });
        var id = Assert.Single(AgvCmds()).Str("id");
        await Agv(id, "ACK", new { jobId = "swap-1", dock = "A" });
        await Agv(id, "AT_DOCK", new { jobId = "swap-x", dock = "A" });   // 다른 교체 건
        using (var t = T()) Assert.Equal(("ACKED", (string?)null), (t.One<AgvTask>("SELECT * FROM agv_tasks")!.Status, t.One<AgvTask>("SELECT * FROM agv_tasks")!.Step));
        await Agv(id, "DONE", new { jobId = "swap-1", dock = "A" });
        await Agv(id, "AT_DOCK", new { jobId = "swap-1", dock = "A" });   // 끝난 작업의 늦은 보고
        using (var t = T()) Assert.Equal("DONE", t.One<AgvTask>("SELECT * FROM agv_tasks")!.Status);
        Assert.Single(R1("SWAP_DONE"));
    }
}
