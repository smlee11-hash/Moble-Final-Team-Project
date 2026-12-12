using System.Text;
using System.Text.Json.Nodes;
using WaferMes.Data;
using WaferMes.Services;

namespace WaferMes;

/// <summary>REST API + 실시간 스트림(SSE) + 웹 화면 주소. 표: docs/REST_API.md</summary>
public static class Api
{
    private sealed record LotReq(long? RecipeId, int? Qty, string? Operator, string? ReqId);
    private sealed record RecipeReq(string? Name, double? BeltSpeedMmS, double? IdealCycleS, JsonNode? Params, string? Note);
    private sealed record ByReq(string? By, string? Note);
    private sealed record HoldReq(string? CycleId, string? By, string? Note);
    private sealed record DockReq(string? Dock);
    private sealed record PalletReq(string? Pallet);
    private sealed record AgvRecoveryReq(string? VehicleCmdId, string? Pos, string? FullPallet, string? SparePallet, bool Confirmed);
    private sealed record AssignReq(string? LotNo, string? By);

    public static void Map(WebApplication app)
    {
        var mes = app.Services.GetRequiredService<MesService>();
        var db = mes.Db;
        var opt = mes.O;

        // ─────────────── 화면 (wwwroot/*.html) ───────────────
        foreach (var (path, file) in new[] { ("/", "index.html"), ("/trace", "trace.html"), ("/pallets", "pallets.html"), ("/alarms", "alarms.html"), ("/lots", "lots.html") })
            app.MapGet(path, (IWebHostEnvironment env, HttpContext ctx) =>
            {
                ctx.Response.Headers.CacheControl = "no-cache";   // 화면(html)은 항상 새것 확인 → 새 버전 풀면 바로 반영
                return Results.File(Path.Combine(env.WebRootPath, file), "text/html; charset=utf-8");
            });

        // ─────────────── 상태 ───────────────
        app.MapGet("/api/health", () =>
        {
            var dbOk = true;
            try { using var t = db.Begin(); t.Scalar<long>("SELECT COUNT(*) FROM lots"); } catch { dbOk = false; }
            var now = DateTime.Now;
            return Results.Json(new
            {
                mqtt = mes.MqttConnected, db = dbOk, db_name = db.Describe, received = mes.Received,
                last_seen_s = mes.LastSeen.ToDictionary(kv => kv.Key, kv => Math.Round((now - kv.Value).TotalSeconds, 1)),
                agv = mes.AgvState, agv_state = mes.AgvStateCode(), dispatcher = mes.DispatchState, dispatcher_online = mes.DispatcherOnline(),
                test_mode = opt.TestMode,   // 시험 설정: 로트 '시험: 바로 적용'·AGV 교환 버튼은 이때만
                time = Fmt.Iso(now),
            }, Json.Opts);
        });

        app.MapGet("/api/kpi", (long? lot) => Results.Json(mes.Kpi(lot), Json.Opts));

        // ─────────────── 로트·레시피 ───────────────
        app.MapGet("/api/lots", () =>
        {
            using var t = db.Begin();
            var lots = t.Q<Lot>("SELECT * FROM lots ORDER BY id DESC LIMIT 50");
            // 마감 수량: 투입(fed) · 검사(inspected) · 양품(ok). '귀속 확인 필요' 원판(lot_check)은 확인 전까지 빠짐
            var cnt = t.Q<(long? LotId, long N, long Ok)>("SELECT lot_id, COUNT(*), SUM(CASE WHEN result='OK' THEN 1 ELSE 0 END) FROM discs WHERE lot_check IS NULL AND result<>'NONE' GROUP BY lot_id")
                .Where(x => x.LotId.HasValue).ToDictionary(x => x.LotId!.Value);
            return Results.Json(lots.Select(l => new
            {
                l.Id, lot_no = l.LotNo, l.Status, planned_qty = l.PlannedQty, fed = l.FedCount, l.Operator,
                recipe = Json.Node(l.RecipeSnapshot), started_at = Fmt.Iso(l.StartedAt), ended_at = Fmt.Iso(l.EndedAt),
                reserved_at = Fmt.Iso(l.ReservedAt), activate_cmd_id = l.ActivateCmdId,
                inspected = cnt.TryGetValue(l.Id, out var c) ? c.N : 0, ok = c.Ok,
            }), Json.Opts);
        });

        // 다음 로트 예약 (적용 대기). 실제 적용은 R1 착수 확인(LOT_ACTIVATE) 때
        app.MapPost("/api/lots", async (LotReq? b) => Results.Json(await mes.StartLotAsync(b?.RecipeId, b?.Qty, b?.Operator, b?.ReqId), Json.Opts));
        app.MapPost("/api/lots/pending/cancel", async () => Results.Json(await mes.CancelPendingLotAsync(), Json.Opts));
        // R1 없이 시험할 때만: 라인 확인 없이 예약 로트 바로 적용
        app.MapPost("/api/lots/pending/activate", async (ByReq? b) => Results.Json(await mes.ActivatePendingLotAsync(b?.By ?? "web"), Json.Opts));
        app.MapPost("/api/lots/current/end", async () => Results.Json(await mes.EndLotAsync(), Json.Opts));

        app.MapGet("/api/lots/{id:long}/export.xlsx", (long id) =>
        {
            var k = mes.Kpi(id);
            using var t = db.Begin();
            var lot = t.One<Lot>("SELECT * FROM lots WHERE id=@id", new { id });
            if (lot == null) return Results.NotFound();
            var data = ExcelExport.LotWorkbook(t, lot, k);
            return Results.File(data, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"MES_{lot.LotNo}.xlsx");
        });

        app.MapGet("/api/recipes", () =>
        {
            using var t = db.Begin();
            return Results.Json(t.Q<Recipe>("SELECT * FROM recipes ORDER BY name, version DESC").Select(r => new
            {
                r.Id, r.Name, r.Version, belt_speed_mm_s = r.BeltSpeedMmS, ideal_cycle_s = r.IdealCycleS,
                @params = Json.Node(r.Params), r.Note, created_at = Fmt.Iso(r.CreatedAt),
            }), Json.Opts);
        });

        // 같은 이름이면 버전 +1 (기존 버전은 고치지 않음 → 지난 로트 기록이 바뀌지 않음)
        app.MapPost("/api/recipes", (RecipeReq? b) =>
        {
            var name = b?.Name?.Trim();
            if (string.IsNullOrEmpty(name)) return Results.Json(OpResult.Fail("이름 필요"), Json.Opts, statusCode: 400);
            using var t = db.BeginWrite();
            var v = (t.Scalar<int?>("SELECT MAX(version) FROM recipes WHERE name=@name", new { name }) ?? 0) + 1;
            var id = t.Insert("INSERT INTO recipes(name,version,belt_speed_mm_s,ideal_cycle_s,params,note,created_at) VALUES(@name,@v,@b,@c,@p,@note,@now)",
                new { name, v, b = b!.BeltSpeedMmS ?? 50, c = b.IdealCycleS ?? 12, p = b.Params?.ToJsonString()
                    ?? t.Scalar<string>("SELECT params FROM recipes WHERE name=@name ORDER BY version DESC LIMIT 1", new { name })
                    ?? "{}", note = b.Note, now = DateTime.Now });
            t.Commit();
            return Results.Json(new { ok = true, id, version = v }, Json.Opts);
        });

        // ─────────────── 원판 추적 ───────────────
        // ?no=5 → 5번 원판의 모든 투입 이력 (재투입마다 run_id가 다름). ?unassigned=true → 로트 미지정(lot_id 없음)만
        app.MapGet("/api/discs", (long? lot, string? result, int? limit, int? no, bool? unassigned) =>
        {
            using var t = db.Begin();
            var sql = "SELECT * FROM discs WHERE 1=1" + (lot.HasValue ? " AND lot_id=@lot" : unassigned == true ? " AND lot_id IS NULL" : "") + (result != null ? " AND result=@result" : "")
                      + (no.HasValue ? " AND disc_no=@no" : "") + " ORDER BY id DESC LIMIT @n";
            var rows = t.Q<Disc>(sql, new { lot, result = result?.ToUpperInvariant(), no, n = Math.Min(500, limit ?? 100) });
            return Results.Json(rows.Select(d => mes.DiscSummary(t, d)).ToList(), Json.Opts);   // 연결이 닫히기 전에 목록 완성
        });

        // "7번 원판 어떻게 됐어?" → 최신 통과 + 한 문장 답 + 시간순 기록 + 지난 통과 목록
        // 상세: 최신 투입. ?cycleId=c-018 이면 그 처리 건 (v2), ?runId= 는 예전 형식 (그때 runId = 한 번 투입), ?pass_id= 는 더 예전 방식
        app.MapGet("/api/discs/{no:int}", (int no, long? pass_id, string? runId, string? cycleId) =>
        {
            using var t = db.Begin();
            var passes = t.Q<Disc>("SELECT * FROM discs WHERE disc_no=@no ORDER BY id DESC", new { no });
            if (passes.Count == 0) return Results.Json(new { ok = false, msg = $"{no}번 원판 기록 없음" }, Json.Opts, statusCode: 404);
            var want = cycleId ?? runId;
            var d = cycleId != null ? passes.FirstOrDefault(x => x.CycleId == cycleId)
                : runId != null ? passes.FirstOrDefault(x => x.CycleId == runId) ?? passes.FirstOrDefault(x => x.RunId == runId)
                : pass_id.HasValue ? passes.FirstOrDefault(x => x.Id == pass_id.Value) : passes[0];
            if (d == null)
                return Results.Json(new { ok = false, msg = $"{no}번 원판에 처리 건 {want ?? pass_id?.ToString()} 없음" }, Json.Opts, statusCode: 404);
            var s = mes.DiscSummary(t, d);
            var selectedHold = mes.LatestDiscHold(t, d);
            var lot = d.LotId.HasValue ? t.One<Lot>("SELECT * FROM lots WHERE id=@LotId", d) : null;
            var tl = t.Q<EventRow>("SELECT * FROM events WHERE disc_id=@Id ORDER BY ts, id", d).Select(e => new
            {
                ts = Fmt.IsoMs(e.Ts), e.Name, label = Names.EventKo.GetValueOrDefault(e.Name, e.Name) + (e.Note == MesService.ReceivedOnly ? " (수신만 · 상태 유지)" : ""),
                e.Equip, e.Note, payload = Json.Node(e.Payload),
            });
            var alarms = t.Q<Alarm>("SELECT * FROM alarms WHERE disc_no=@no AND raised_at >= @at ORDER BY raised_at LIMIT 20", new { no, at = d.InspectedAt })
                .Select(a => Fmt.Alarm(a, DateTime.Now));
            return Results.Json(new
            {
                ok = true, story = Story.Of(s), disc = s, lot = lot?.LotNo, timeline = tl, alarms,
                can_hold = MesService.CanHoldDisc(d) && !d.OnHold,
                hold = selectedHold == null ? null : new
                {
                    ack = selectedHold.AckResult, reason = selectedHold.AckReason,
                    released = selectedHold.ReleasedAt != null, release_ack = selectedHold.ReleaseAck,
                    release_reason = selectedHold.ReleaseReason,
                    release_requested = selectedHold.ReleaseCmdId != null,
                    release_unconfirmed = mes.IsDiscReleaseUnconfirmed(selectedHold),
                    separation = selectedHold.Separation, location = selectedHold.Location,
                },
                history = passes.Select(x => new
                {
                    x.Id, run_id = x.RunId, cycle_id = x.CycleId, recipe_version = x.RecipeVersion, lot_check = x.LotCheck, pass = x.PassNo,
                    x.Result, x.State, state_label = DiscState.LabelOf(x.State), inspected_at = Fmt.Iso(x.InspectedAt),
                }),
            }, Json.Opts);
        });

        // 특정 원판 하나 보류 → R1에 HOLD_DISC (R1이 현재 단계를 보고 적용 여부를 답함)
        app.MapPost("/api/discs/{no:int}/hold", async (int no, HoldReq? b) =>
            Results.Json(await mes.HoldDiscAsync(no, b?.CycleId, b?.By ?? "web", b?.Note), Json.Opts));

        // '귀속 확인 필요' 원판 (이벤트의 로트 번호가 없는 로트이거나, 같은 처리 건에 다른 로트 번호가 옴)
        app.MapGet("/api/discs/unassigned", () =>
        {
            using var t = db.Begin();
            var rows = t.Q<Disc>("SELECT * FROM discs WHERE lot_check IS NOT NULL ORDER BY id DESC LIMIT 100");
            var lotNo = t.Q<Lot>("SELECT * FROM lots").ToDictionary(l => l.Id, l => l.LotNo);
            return Results.Json(rows.Select(d => new
            {
                d.Id, disc_no = d.DiscNo, cycle_id = d.CycleId, run_id = d.RunId, d.Result, lot_check = d.LotCheck,
                lot_no = d.LotId is { } li ? lotNo.GetValueOrDefault(li) : null, inspected_at = Fmt.Iso(d.InspectedAt),
                sent_lot_no = t.Scalar<string?>("SELECT payload FROM events WHERE disc_id=@Id ORDER BY id DESC LIMIT 1", d) is { } pl
                    && Json.Node(pl) is System.Text.Json.Nodes.JsonObject po ? po.Str("lotNo") ?? po.Str("lot_no") : null,
            }).ToList(), Json.Opts);
        });
        // 확인한 로트에 붙임 (id = 원판 기록 번호)
        app.MapPost("/api/discs/pass/{id:long}/lot", async (long id, AssignReq? b) =>
            string.IsNullOrWhiteSpace(b?.LotNo) ? Results.Json(OpResult.Fail("로트 번호 필요"), Json.Opts, statusCode: 400)
            : Results.Json(await mes.AssignLotAsync(id, b.LotNo.Trim(), b.By ?? "web"), Json.Opts));

        // ─────────────── 알람·보류 ───────────────
        app.MapGet("/api/alarms", (string? active, int? limit) =>
        {
            using var t = db.Begin();
            var only = active is "1" or "true";
            var rows = t.Q<Alarm>("SELECT * FROM alarms" + (only ? " WHERE cleared_at IS NULL" : "") + " ORDER BY raised_at DESC, id DESC LIMIT @n",
                new { n = Math.Min(500, limit ?? 100) });
            return Results.Json(rows.Select(a => Fmt.Alarm(a, DateTime.Now)), Json.Opts);
        });
        app.MapPost("/api/alarms/{id:long}/ack", async (long id, ByReq? b) => Results.Json(await mes.AckAlarmAsync(id, b?.By ?? "web"), Json.Opts));

        app.MapGet("/api/holds", () =>
        {
            using var t = db.Begin();
            return Results.Json(t.Q<Hold>("SELECT * FROM holds ORDER BY id DESC LIMIT 50").Select(h => new
            {
                h.Id, rule = h.RuleName, h.Die, h.Detail, cmd_id = h.CmdId, triggered_at = Fmt.Iso(h.TriggeredAt),
                released_at = Fmt.Iso(h.ReleasedAt), released_by = h.ReleasedBy, release_note = h.ReleaseNote,
                disc_no = h.DiscNo, pass_id = MesService.HoldDiscId(h), ack_result = h.AckResult, ack_reason = h.AckReason,
                release_cmd_id = h.ReleaseCmdId, release_ack = h.ReleaseAck, release_reason = h.ReleaseReason,
                release_unconfirmed = mes.IsDiscReleaseUnconfirmed(h),
                h.Separation, h.Location, recovered_at = Fmt.Iso(h.RecoveredAt), recovered_by = h.RecoveredBy,
            }), Json.Opts);
        });
        app.MapPost("/api/holds/{id:long}/release", async (long id, ByReq? b) =>
            Results.Json(await mes.ReleaseHoldAsync(id, b?.By ?? "web", b?.Note), Json.Opts));
        // 실물 재검: 분리됐거나 회수 대상인 원판을 작업자가 가져감
        app.MapPost("/api/holds/{id:long}/recovered", async (long id, ByReq? b) =>
            Results.Json(await mes.RecoverHoldAsync(id, b?.By ?? "web", b?.Note), Json.Opts));

        // ─────────────── 팔레트·AGV ───────────────
        app.MapGet("/api/pallets", () => Results.Json(mes.PalletMap(), Json.Opts));
        app.MapPost("/api/agv/dispatch", async (DockReq? b) =>
        {
            if (opt.Line.Kind(b?.Dock) != "LINE") return Results.Json(OpResult.Fail("라인 도크(A/B)만 교환할 수 있음"), Json.Opts, statusCode: 400);
            return Results.Json(await mes.ManualDispatchAsync(b!.Dock!), Json.Opts);
        });
        app.MapPost("/api/pallets/return", async (PalletReq? b) => Results.Json(await mes.ManualReturnAsync(b?.Pallet), Json.Opts));
        app.MapPost("/api/agv/confirm-complete", async (AgvRecoveryReq? b) =>
            Results.Json(await mes.ConfirmAgvCompleteAsync(b?.VehicleCmdId, b?.Pos, b?.FullPallet, b?.SparePallet, b?.Confirmed == true), Json.Opts));

        // ─────────────── 이벤트·실시간 ───────────────
        app.MapGet("/api/events", (int? limit, int? disc) =>
        {
            using var t = db.Begin();
            var rows = t.Q<EventRow>("SELECT * FROM events" + (disc.HasValue ? " WHERE disc_no=@disc" : "") + " ORDER BY id DESC LIMIT @n",
                new { disc, n = Math.Min(1000, limit ?? 100) });
            return Results.Json(rows.Select(e => new
            {
                ts = Fmt.IsoMs(e.Ts), e.Topic, e.Equip, e.Name, label = Names.EventKo.GetValueOrDefault(e.Name, e.Name),
                disc = e.DiscNo, payload = Json.Node(e.Payload),
            }), Json.Opts);
        });

        // Server-Sent Events: 웹 화면이 새로고침 없이 갱신
        app.MapGet("/api/stream", async (HttpContext ctx, LiveHub hub) =>
        {
            ctx.Response.Headers.ContentType = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers["X-Accel-Buffering"] = "no";
            var ch = hub.Subscribe();
            var ct = ctx.RequestAborted;
            try
            {
                await ctx.Response.WriteAsync("retry: 2000\n\n", ct);
                await ctx.Response.Body.FlushAsync(ct);
                while (!ct.IsCancellationRequested)
                {
                    using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    wait.CancelAfter(TimeSpan.FromSeconds(15));
                    string line;
                    try { line = $"data: {await ch.Reader.ReadAsync(wait.Token)}\n\n"; }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { line = ": ping\n\n"; }
                    await ctx.Response.WriteAsync(line, Encoding.UTF8, ct);
                    await ctx.Response.Body.FlushAsync(ct);
                }
            }
            catch (OperationCanceledException) { /* 화면 닫힘 */ }
            finally { hub.Unsubscribe(ch); }
        });
    }
}
