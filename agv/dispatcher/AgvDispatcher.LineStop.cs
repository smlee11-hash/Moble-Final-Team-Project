using System.Text.Json.Nodes;
using WaferMes;
using WaferMes.Data;
using WaferMes.Services;

namespace WaferAgv;

public sealed partial class AgvDispatcher
{
    private bool _lineStopped;
    private long _lineStopGeneration;
    private readonly Lock _lineStopIngress = new();
    private int _pendingLineStops;
    private bool LineStopActive => _lineStopped || Volatile.Read(ref _pendingLineStops) > 0;

    // MQTT 수신 대기열에 머무는 동안에도 송신 스레드가 새 발행을 시작하지 못하게 한다.
    public bool QueueLineStopNotice(string topic, string raw)
    {
        if (topic != Topics.LineRunState) return false;
        try
        {
            if ((JsonNode.Parse(raw) as JsonObject)?.Str("run") != "ESTOP") return false;
        }
        catch (System.Text.Json.JsonException) { return false; }
        lock (_lineStopIngress) _pendingLineStops++;
        return true;
    }

    public void FinishLineStopNotice()
    {
        lock (_lineStopIngress) _pendingLineStops--;
    }

    // 라인 운전 정지와 WPF의 차량 일시정지는 별도다. 라인 정지는 차량으로 PAUSE를 발행하지 않는다.
    private void OnLineRunState(JsonObject p, bool retained)
    {
        var run = p.Str("run");
        if (run == "RUNNING" && !retained)
        {
            _lineStopped = false;
            return;
        }
        if (run != "ESTOP") return;

        if (!_lineStopped) _lineStopGeneration++;
        _lineStopped = true;
        using var t = Db.BeginWrite();
        foreach (var task in t.Q<AgvTask>("""
            SELECT * FROM agv_tasks WHERE line_hold IS NULL AND status IN ('QUEUED','WAIT_SPARE','SENT') ORDER BY id
            """))
        {
            if (task.Status == "SENT" && task.DispatchPending != true)
            {
                // 발행을 시작했으면 ACK가 없어도 차가 움직였을 수 있다. 예전 SENT 기록도 미확인이다.
                t.Exec("UPDATE agv_tasks SET line_hold='CHECK' WHERE id=@Id", task);
                RaiseAlarm(t, "AGV_NEED_CHECK", "WARN", $"{task.CmdId} 차량 발행 여부 확인 필요 — 도크 및 팔레트 예약 유지");
                continue;
            }

            HoldUndispatchedSwap(t, task);
        }

        // 해제 응답을 기다리던 중 다시 정지하면 이전 회차의 재요청으로 출발할 수 없다.
        t.Exec("UPDATE agv_tasks SET line_hold='HELD' WHERE line_hold='REOFFERED'");
        _changed = true;
        t.Commit();
    }

    private void HoldUndispatchedSwap(Tx t, AgvTask task)
    {
        if (task.SparePallet != null)
            t.Exec("UPDATE pallets SET status='SPARE' WHERE code=@SparePallet AND status='RESERVED'", task);

        var hold = task.TriggerSrc == "R1" ? "HELD" : "CANCELLED";
        t.Exec("""
            UPDATE agv_tasks SET line_hold=@hold, status='QUEUED', sent_at=NULL, retries=0,
                dispatch_pending=NULL, spare_pallet=NULL, spare_dock=NULL WHERE id=@Id
            """, new { hold, task.Id });
        task.LineHold = hold;
        if (task.Permit == "GRANTED" && task.PermitReq is { } granted)
        {
            RememberDockRequest(t, task.Id, granted, granted: true);
            StartDockRelease(t, task, granted, confirmed: true);
        }
        else if (NextDockReleaseCandidate(t, task) is { } attempted)
            StartDockRelease(t, task, attempted, confirmed: false);
        else if (hold == "CANCELLED")
            EndUndispatchedSwap(t, task);
        TaskEvent(task, "LINE_STOPPED", "라인 운전 정지 · 발행 대기 취소");
    }

    private void RequeueHeldSwap(Tx t, AgvTask task)
    {
        // 차량 미수신 확인 시 이전 차량 명령 번호는 폐기된다. R1 작업 번호·허가 요청 순번은 보존한다.
        t.Exec("""
            UPDATE agv_tasks SET cmd_id=@cmdId, permit=NULL, permit_at=NULL,
                line_hold=NULL, release_req=NULL, release_at=NULL WHERE id=@Id
            """, new { cmdId = NextCmdId(), task.Id });
        t.Exec("DELETE FROM agv_dock_requests WHERE task_id=@Id", task);
    }

    private void EndUndispatchedSwap(Tx t, AgvTask task)
    {
        t.Exec("UPDATE agv_tasks SET status='ERR', error='LINE_STOPPED', done_at=@now WHERE id=@Id", new { now = Now, task.Id });
        if (task.ReqId != null) Reply("SWAP_ERR", ("swapId", task.ReqId), ("dock", task.Dock), ("reason", "LINE_STOPPED"));
    }

    private bool HandleHeldDockReply(Tx t, AgvTask? task, string? dock, string? job, string? requestId, bool granted)
    {
        if (task == null && granted && job != null && dock != null && requestId != null)
            task = t.One<AgvTask>("SELECT * FROM agv_tasks WHERE dock=@dock AND (req_id=@job OR (req_id IS NULL AND cmd_id=@job)) AND line_hold IS NOT NULL ORDER BY id DESC LIMIT 1", new { job, dock });
        if (task == null || task.LineHold is null or "CHECK" || dock != task.Dock || job != JobOf(task)) return false;

        if (granted && requestId != null && (task.PermitReq == requestId || t.Scalar<bool>("""
            SELECT EXISTS(SELECT 1 FROM agv_dock_requests WHERE task_id=@Id AND request_id=@requestId)
            """, new { task.Id, requestId })) && task.Permit != "RELEASED")
        {
            RememberDockRequest(t, task.Id, requestId, granted: true);
            if (task.ReleaseReq == null || task.Permit == "REL_CHECK")
                StartDockRelease(t, task, requestId, confirmed: true);
        }
        return true; // 정지 전 허가 결과는 차량 출발에 사용하지 않는다.
    }

    private bool RecordDockRequestPublishStart(long taskId, string requestId)
    {
        using var t = Db.BeginWrite();
        if (!t.Scalar<bool>("""
            SELECT EXISTS(SELECT 1 FROM agv_tasks WHERE id=@taskId AND permit_req=@requestId AND permit='REQUESTED'
                AND status IN ('QUEUED','WAIT_SPARE') AND line_hold IS NULL)
            """, new { taskId, requestId })) return false;
        RememberDockRequest(t, taskId, requestId);
        t.Commit();
        return true;
    }

    private static void RememberDockRequest(Tx t, long taskId, string requestId, bool granted = false) => t.Exec("""
        INSERT INTO agv_dock_requests(task_id, request_id, granted) VALUES(@taskId, @requestId, @granted)
        ON CONFLICT(request_id) DO UPDATE SET granted=MAX(granted, excluded.granted)
        """, new { taskId, requestId, granted });

    private static string? NextDockReleaseCandidate(Tx t, AgvTask task) => t.Scalar<string>("""
        SELECT request_id FROM agv_dock_requests WHERE task_id=@Id AND mismatch=0 ORDER BY id DESC LIMIT 1
        """, task);

    private void StartDockRelease(Tx t, AgvTask task, string requestId, bool confirmed)
    {
        var permit = confirmed ? "RELEASING" : "REL_CHECK";
        t.Exec("UPDATE agv_tasks SET permit=@permit, release_req=@requestId, release_at=@now WHERE id=@Id",
            new { permit, requestId, now = Now, task.Id });
        QueueDockRelease(task, requestId);
    }

    private void QueueDockRelease(AgvTask task, string requestId) => Later(Topics.AgvLineDockRequest, new JsonObject
    {
        ["type"] = ReqNames.DockAccessRelease, ["jobId"] = JobOf(task), ["dock"] = task.Dock,
        ["requestId"] = requestId, ["reason"] = "NOT_DISPATCHED",
    });

    private void RetryDockReleases(Tx t, DateTime now)
    {
        if (!MqttConnected) return;
        foreach (var task in t.Q<AgvTask>("SELECT * FROM agv_tasks WHERE permit IN ('RELEASING','REL_CHECK') AND release_req IS NOT NULL"))
        {
            if (task.ReleaseAt is { } at && (now - at).TotalSeconds < O.Agv.DockRetryS) continue;
            t.Exec("UPDATE agv_tasks SET release_at=@now WHERE id=@Id", new { now, task.Id });
            QueueDockRelease(task, task.ReleaseReq!);
        }
    }

    private void OnDockReleaseReply(JsonObject p)
    {
        var status = p.Str("status");
        if (p.Str("requestId") is not { Length: > 0 } requestId || status is not ("DONE" or "ERR")) return;
        using var t = Db.BeginWrite();
        var task = t.One<AgvTask>("SELECT * FROM agv_tasks WHERE release_req=@requestId AND permit IN ('RELEASING','REL_CHECK') ORDER BY id DESC LIMIT 1", new { requestId });
        if (task == null || p.Str("dock") != task.Dock || p.Str("jobId") != JobOf(task)) return;

        if (status == "DONE")
            FinishDockRelease(t, task, requestId);
        else if (p.Str("reason") == "PERMIT_MISMATCH")
        {
            t.Exec("UPDATE agv_dock_requests SET mismatch=1 WHERE task_id=@Id AND request_id=@requestId", new { task.Id, requestId });
            if (NextDockReleaseCandidate(t, task) is { } previous)
                StartDockRelease(t, task, previous, confirmed: false);
            else if (task.Permit == "REL_CHECK" && !t.Scalar<bool>("SELECT EXISTS(SELECT 1 FROM agv_dock_requests WHERE task_id=@Id AND granted=1)", task))
                FinishDockRelease(t, task, requestId: null); // 허가를 받은 증거가 없으면 R1의 별도 재요청까지 보류한다.
            else
                TaskEvent(task, "DOCK_RELEASE_ERR", "도크 허가 해제 미확인 (PERMIT_MISMATCH) · 예약 유지");
        }
        else
            TaskEvent(task, "DOCK_RELEASE_ERR", $"도크 허가 해제 미확인 ({p.Str("reason") ?? "ERR"}) · 같은 요청 번호로 재시도");
        _changed = true;
        t.Commit();
    }

    private void FinishDockRelease(Tx t, AgvTask task, string? requestId)
    {
        t.Exec("UPDATE agv_tasks SET permit=@permit, release_req=@requestId, release_at=NULL WHERE id=@Id",
            new { permit = requestId != null ? "RELEASED" : null, requestId, task.Id });
        if (task.LineHold == "CANCELLED" && task.Status != "ERR") EndUndispatchedSwap(t, task);
        else if (task.LineHold == "REOFFERED" && !LineStopActive)
        {
            RequeueHeldSwap(t, task);
            PumpAgv(t);
        }
    }

    // PublishIfAllowedAsync와 라인 정지 처리는 같은 잠금에서 실행된다. 브로커 호출 전에 표식을 저장한다.
    private bool RecordSwapPublishStart(string payload)
    {
        var p = JsonNode.Parse(payload) as JsonObject;
        if (p?.Str("cmd") != "SWAP") return true;
        using var t = Db.BeginWrite();
        var cmdId = p.Str("id");
        var allowed = t.Exec("UPDATE agv_tasks SET dispatch_pending=0 WHERE cmd_id=@cmdId AND status='SENT' AND line_hold IS NULL", new { cmdId }) == 1;
        t.Commit();
        return allowed;
    }
}
