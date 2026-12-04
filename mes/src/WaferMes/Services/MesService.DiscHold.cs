using System.Text.Json.Nodes;
using WaferMes.Data;

namespace WaferMes.Services;

public sealed partial class MesService
{
    private static readonly TimeSpan DiscReleaseResponseWait = TimeSpan.FromSeconds(45);

    public static bool CanHoldDisc(Disc d) =>
        d.DiscNo.HasValue && !string.IsNullOrWhiteSpace(d.CycleId) && d.FinishedAt == null && !DiscState.Final.Contains(d.State);

    public bool IsDiscReleaseUnconfirmed(Hold h) =>
        h.RuleName == "DISC" && h.ReleasedAt == null && h.ReleaseCmdId != null && h.ReleaseAck == null
        && h.ReleaseRequestedAt is { } requested && Now - requested >= DiscReleaseResponseWait;

    public async Task<OpResult> ReleaseHoldAsync(long id, string by, string? note)
    {
        var r = await Locked(() =>
        {
            using var t = Db.BeginWrite();
            var h = t.One<Hold>("SELECT * FROM holds WHERE id=@id", new { id });
            if (h == null || h.ReleasedAt != null) return OpResult.Fail("이미 해제됐거나 없는 보류");
            var now = Now;
            if (h.RuleName == "DISC") return RequestDiscRelease(t, h, by, note, now);

            var cid = NextCmdId();
            t.Exec("UPDATE holds SET released_at=@now, released_by=@by, release_note=@note, release_cmd_id=@cid WHERE id=@id",
                new { now, by, note = string.IsNullOrEmpty(note) ? null : Trunc(note, 200), cid, id });
            LaterCmd(new { id = cid, cmd = "RELEASE_FEED", hold = h.Id, by, ts = Fmt.IsoMs(now) });
            ClearSpcHoldAlarm(t, by, now);
            t.Commit();
            Dirty("alarms", "kpi");
            Notify("hold", ("text", $"보류 해제 ({by}) {note}"));
            return new OpResult(true, "공급 재개 명령 보냄");
        });
        await FlushAsync();
        return r;
    }

    private OpResult RequestDiscRelease(Tx t, Hold h, string by, string? note, DateTime now)
    {
        var d = HoldDisc(t, h);
        if (d == null || !CanHoldDisc(d) || h.Separation is "SEPARATED" or "FAILED" or "RECOVER")
            return OpResult.Fail("제자리 보류한 처리 건을 확인할 수 없습니다. 최종 위치가 확인된 원판은 회수로 기록하세요.");

        if (h.ReleaseCmdId != null && h.ReleaseAck == null && !IsDiscReleaseUnconfirmed(h))
            return OpResult.Fail("기존 해제 요청의 라인 응답을 기다리는 중입니다.");

        // 응답만 유실됐을 수 있으므로 미확인이면 같은 명령·대상·요청자·시각으로 다시 조회한다.
        bool retry = IsDiscReleaseUnconfirmed(h);
        var cid = retry ? h.ReleaseCmdId! : NextCmdId();
        var requestedAt = retry ? h.ReleaseRequestedAt!.Value : now;
        if (!retry)
        {
            t.Exec("""
                UPDATE holds SET released_by=@by, release_note=@note, release_cmd_id=@cid,
                  release_requested_at=@now, release_ack=NULL, release_reason=NULL WHERE id=@Id
                """, new { h.Id, by, note = string.IsNullOrEmpty(note) ? null : Trunc(note, 200), cid, now });
        }

        LaterCmd(new JsonObject
        {
            ["id"] = cid, ["cmd"] = "RELEASE_DISC", ["holdId"] = h.CmdId, ["cycleId"] = d.CycleId,
            ["discNo"] = d.DiscNo, ["by"] = retry ? h.ReleasedBy : by, ["ts"] = Fmt.IsoMs(requestedAt),
        });
        t.Commit();
        Notify("hold", ("disc", d.DiscNo), ("id", d.Id),
            ("text", retry ? $"{d.DiscNo}번 원판 해제 결과 재확인 요청 ({cid})" : $"{d.DiscNo}번 원판 보류 해제 요청 ({cid})"));
        return new OpResult(true, retry ? "같은 해제 요청의 결과를 다시 확인합니다." : "해제 요청 보냄 · 라인 완료 응답까지 보류 유지");
    }

    private void ClearSpcHoldAlarm(Tx t, string by, DateTime now)
    {
        if (t.Scalar<long?>("SELECT id FROM holds WHERE released_at IS NULL LIMIT 1") == null)
            t.Exec("UPDATE alarms SET acked_at=COALESCE(acked_at,@now), acked_by=COALESCE(acked_by,@by), cleared_at=@now WHERE code='SPC_HOLD' AND cleared_at IS NULL",
                new { now, by });
    }

    /// <summary>외부 요청은 화면에서 선택한 원판 번호와 처리 건을 함께 대조한다.</summary>
    public Task<OpResult> HoldDiscAsync(int no, string? cycleId, string by, string? reason) =>
        string.IsNullOrWhiteSpace(cycleId)
            ? Task.FromResult(OpResult.Fail("원판 처리 건 번호가 필요합니다."))
            : RequestDiscHoldAsync(no, cycleId, by, reason);

    /// <summary>이전 내부 호출은 진행 건 한 개를 유일하게 식별할 수 있을 때만 받는다.</summary>
    public Task<OpResult> HoldDiscAsync(int no, string by, string? reason) =>
        RequestDiscHoldAsync(no, null, by, reason);

    private async Task<OpResult> RequestDiscHoldAsync(int no, string? cycleId, string by, string? reason)
    {
        var r = await Locked(() =>
        {
            using var t = Db.BeginWrite();
            var candidates = t.Q<Disc>("""
                SELECT * FROM discs WHERE disc_no=@no AND cycle_id IS NOT NULL AND (@cycleId IS NULL OR cycle_id=@cycleId)
                  AND finished_at IS NULL AND state NOT IN @final LIMIT 2
                """, new { no, cycleId, final = DiscState.Final });
            if (candidates is not [var d] || !CanHoldDisc(d))
                return OpResult.Fail($"{no}번의 현재 처리 건을 한 건으로 확인할 수 없습니다.");
            if (FindDiscHold(t, d, openOnly: true) != null)
                return OpResult.Fail($"{no}번의 해당 처리 건은 이미 보류 중입니다.");
            var now = Now;
            var cid = NextCmdId();
            var why = string.IsNullOrWhiteSpace(reason) ? "확인 필요" : Trunc(reason.Trim(), 150);
            var cmd = new JsonObject
            {
                ["id"] = cid, ["cmd"] = "HOLD_DISC", ["discNo"] = no, ["cycleId"] = d.CycleId, ["runId"] = d.RunId, ["reason"] = why, ["by"] = by, ["ts"] = Fmt.IsoMs(now),
            };
            // H-009: 현재 R1 연결에서 만든 요청임을 표시한다. 값이 없으면 기존 형식으로 보낸다(이전 R1 호환).
            if (_r1ConnectionId != null) cmd["r1ConnectionId"] = _r1ConnectionId;
            else Console.Error.WriteLine($"[MES] HOLD_DISC {cid}: R1 연결 ID 없음(R1 오프라인 또는 line/link 미수신) — r1ConnectionId 없이 보냄");
            LaterCmd(cmd);
            t.Exec("""
                INSERT INTO holds(rule_name,die,lot_id,disc_ids,detail,cmd_id,triggered_at,disc_no)
                VALUES('DISC',NULL,@lot,@ids,@detail,@cid,@now,@no)
                """, new { lot = d.LotId, ids = Json.Ser(new[] { d.Id }), detail = $"{no}번 원판 보류: {why} ({by})", cid, now, no });
            d.OnHold = true;
            SaveDisc(t, d);
            t.Commit();
            Dirty("kpi");
            Notify("hold", ("disc", no), ("id", d.Id), ("text", $"{no}번 원판 보류 요청 ({cid}) — 라인 응답 대기"));
            return new OpResult(true, $"{no}번 원판 보류 요청 보냄 ({cid})");
        });
        await FlushAsync();
        return r;
    }

    public Hold? LatestDiscHold(Tx t, Disc d) => FindDiscHold(t, d);

    private static Hold? FindDiscHold(Tx t, Disc d, bool openOnly = false, bool withSeparation = false) =>
        t.One<Hold>("""
            SELECT h.* FROM holds h WHERE h.rule_name='DISC' AND h.disc_no=@DiscNo
              AND (@openOnly=0 OR h.released_at IS NULL) AND (@withSeparation=0 OR h.separation IS NOT NULL)
              AND EXISTS (SELECT 1 FROM json_each(CASE WHEN json_valid(h.disc_ids) THEN h.disc_ids ELSE '[]' END) WHERE value=@Id)
            ORDER BY h.id DESC LIMIT 1
            """, new { d.Id, d.DiscNo, openOnly, withSeparation });

    private void ClearDiscHoldIfClosed(Tx t, Disc d)
    {
        if (t.Scalar<long>("""
            SELECT COUNT(*) FROM holds h WHERE h.released_at IS NULL
              AND EXISTS (SELECT 1 FROM json_each(CASE WHEN json_valid(h.disc_ids) THEN h.disc_ids ELSE '[]' END) WHERE value=@Id)
            """, d) != 0) return;
        d.OnHold = false;
        SaveDisc(t, d);
        Dirty("kpi", "alarms");
    }

    /// <summary>line/mes/cmd/result: 원래 보류 ID나 그 보류의 현재 해제 요청 ID에만 반영한다.</summary>
    private void OnCmdAck(Tx t, JsonObject p, DateTime now)
    {
        var res = (p.Str("result") ?? "ACK").ToUpperInvariant();
        var cid = p.Str("cmdId") ?? p.Str("id");
        if (res == "ACK" || string.IsNullOrWhiteSpace(cid)) return;

        var h = t.One<Hold>("SELECT * FROM holds WHERE cmd_id=@cid", new { cid });
        if (h == null)
        {
            if (t.One<Hold>("SELECT * FROM holds WHERE release_cmd_id=@cid", new { cid }) is { } release)
                OnReleaseAck(t, release, res, p.Str("reason") is { } reason ? Trunc(reason, 200) : null, now);
            return;
        }

        var step = p.Str("holdPoint") ?? p.Str("step");
        var ack = Trunc(res + (step != null ? ":" + step : ""), 30);
        if (h.RuleName != "DISC")
        {
            t.Exec("UPDATE holds SET ack_result=@ack WHERE id=@Id", new { ack, h.Id });
            if (res == "ALREADY_FINISHED" && h.ReleasedAt == null)
                t.Exec("UPDATE holds SET released_at=@now, released_by='line', release_note='이미 처리된 원판' WHERE id=@Id", new { now, h.Id });
            Notify("hold", ("disc", h.DiscNo), ("text", $"공급 보류 라인 응답: {res}"));
            return;
        }

        if (h.ReleasedAt != null || res is not ("IN_MOTION" or "HOLD_APPLIED" or "DONE" or "ALREADY_FINISHED" or "ERR"))
            return;
        var last = h.AckResult?.Split(':', 2)[0];
        if (last is ("HOLD_APPLIED" or "DONE" or "ALREADY_FINISHED") && res is ("IN_MOTION" or "ERR"))
            return;
        if (last == "ALREADY_FINISHED") return;

        var why = p.Str("reason") is { } rejection ? Trunc(rejection, 200) : null;
        t.Exec("UPDATE holds SET ack_result=@ack, ack_reason=@why WHERE id=@Id", new { ack, why, h.Id });
        var d = HoldDisc(t, h);
        if (res == "ERR")
        {
            t.Exec("UPDATE holds SET released_at=@now, released_by='line', release_note=@why WHERE id=@Id",
                new { now, why, h.Id });
            if (d != null) ClearDiscHoldIfClosed(t, d);
        }
        else if (res == "ALREADY_FINISHED" && h.Separation is not ("SEPARATED" or "RECOVER"))
        {
            // 접수한 이송이 끝났으면 최종 적재·수거 위치를 보고 회수 대상으로 표시한다.
            var loc = FinalLocation(d);
            t.Exec("UPDATE holds SET separation=@sep, location=@loc WHERE id=@Id",
                new { sep = loc == null ? "FAILED" : "RECOVER", loc, h.Id });
        }

        var status = res switch
        {
            "HOLD_APPLIED" or "DONE" => "제자리 보류",
            "IN_MOTION" => "정지·위치 확인 중",
            "ALREADY_FINISHED" => "접수 후 기존 이송 완료",
            "ERR" => "요청 거절",
            _ => res,
        };
        Notify("hold", ("disc", h.DiscNo), ("id", d?.Id),
            ("text", $"{h.DiscNo}번 원판 보류: {status}" + (step == null ? "" : $" ({step})") + (why == null ? "" : $" — {why}")));
    }

    private void OnReleaseAck(Tx t, Hold h, string res, string? reason, DateTime now)
    {
        var disc = h.RuleName == "DISC";
        if (disc && (h.ReleasedAt != null || h.ReleaseAck != null || res is not ("DONE" or "ERR"))) return;
        t.Exec("UPDATE holds SET release_ack=@res, release_reason=@reason WHERE id=@Id", new { res = Trunc(res, 30), reason, h.Id });
        var d = disc ? HoldDisc(t, h) : null;
        if (disc && res == "DONE")
        {
            t.Exec("UPDATE holds SET released_at=@now WHERE id=@Id", new { now, h.Id });
            if (d != null) ClearDiscHoldIfClosed(t, d);
            ClearSpcHoldAlarm(t, h.ReleasedBy ?? "line", now);
        }
        var what = disc ? $"{h.DiscNo}번 원판 보류 해제" : "공급 재개";
        Notify("hold", ("disc", h.DiscNo), ("id", d?.Id),
            ("text", $"{what} 라인 응답: {(res == "DONE" ? "해제됨(라인 확인)" : res)}" + (reason == null ? "" : $" — {reason}")));
    }
}
