using System.Text.Json.Nodes;
using WaferMes;
using WaferMes.Data;
using WaferMes.Services;

namespace WaferAgv;

public sealed partial class AgvDispatcher
{
    private (long TaskId, string RequestId, long Generation, DateTime SentAt)? _receiptCheck;

    private void StartVehicleReceiptCheck(AgvTask task, DateTime now)
    {
        var requestId = Guid.NewGuid().ToString("N");
        _receiptCheck = (task.Id, requestId, Volatile.Read(ref _resumeGeneration), now);
        QueueVehicleReceiptQuery(task, requestId);
    }

    private void QueueVehicleReceiptQuery(AgvTask task, string requestId) => Later(Topics.AgvCmd, new JsonObject
    {
        ["cmd"] = ReqNames.AgvReceiptQuery, ["id"] = task.CmdId, ["jobId"] = JobOf(task),
        ["dock"] = task.Dock, ["requestId"] = requestId, ["receiptEpoch"] = task.ReceiptEpoch,
    }, isCurrent: () => _receiptCheck is { } check && check.RequestId == requestId
        && check.Generation == Volatile.Read(ref _resumeGeneration));

    private void RetryVehicleReceiptCheck(Tx t, DateTime now)
    {
        if (_receiptCheck is not { } check || !MqttConnected) return;
        var task = t.One<AgvTask>("SELECT * FROM agv_tasks WHERE id=@TaskId AND status='SENT' AND line_hold='CHECK'", new { check.TaskId });
        if (task == null || check.Generation != Volatile.Read(ref _resumeGeneration))
        {
            _receiptCheck = null;
            return;
        }
        if ((now - check.SentAt).TotalSeconds < O.Agv.DockRetryS) return;
        _receiptCheck = (check.TaskId, check.RequestId, check.Generation, now);
        QueueVehicleReceiptQuery(task, check.RequestId);
    }

    private void HandleVehicleReceipt(Tx t, JsonObject p, DateTime now)
    {
        if (_receiptCheck is not { } check || p.Str("requestId") != check.RequestId
            || check.Generation != Volatile.Read(ref _resumeGeneration)) return;

        var task = t.One<AgvTask>("SELECT * FROM agv_tasks WHERE id=@id AND status='SENT' AND line_hold='CHECK'", new { id = check.TaskId });
        if (task == null || p.Str("id") != task.CmdId || p.Str("jobId") != JobOf(task) || p.Str("dock") != task.Dock) return;

        if (p.Str("status") == "RECEIVED")
        {
            t.Exec("UPDATE agv_tasks SET status='ACKED', acked_at=@now, line_hold=NULL WHERE id=@Id", new { now, task.Id });
            TaskEvent(task, "AGV_RECEIVED", $"{task.CmdId} 차량 수신 확인 · 도크 예약 유지");
        }
        else if (p.Str("status") == "NOT_RECEIVED" && p.Bool("fenced") == true
            && task.ReceiptEpoch != null && p.Str("receiptEpoch") == task.ReceiptEpoch)
        {
            // CHECK가 붙은 동안 이 명령의 발행을 막는다. 차량도 같은 명령 번호의 늦은 도착을 거절해야 한다.
            HoldUndispatchedSwap(t, task);
            Paused = false; // 이 조회는 작업자의 [재개]가 시작했다. 라인 운전 정지와 R1 재요청 조건은 따로 적용된다.
            if (PauseReason == "WPF" && MqttConnected) SendPauseResume("RESUME", "WPF");
            PauseReason = null;
            t.Exec("UPDATE alarms SET cleared_at=@now WHERE code='AGV_NEED_CHECK' AND cleared_at IS NULL", new { now });
            TaskEvent(task, "AGV_NOT_RECEIVED", $"{task.CmdId} 차량 미수신 및 늦은 명령 차단 확인");
        }
        else return; // 모름·응답 유실·단순 IDLE은 예약을 유지한다.

        _receiptCheck = null;
        _changed = true;
    }
}
