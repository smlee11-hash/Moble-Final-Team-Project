using System.Text.Json.Nodes;
using WaferMes;
using WaferMes.Data;
using WaferMes.Services;

namespace WaferAgv;

public sealed partial class AgvDispatcher
{
    private const string ConfirmComplete = "SWAP_CONFIRM_COMPLETE";
    private const string ManualDone = "SWAP_MANUAL_DONE";
    private DateTime? _recoverySentAt;

    private OpResult ConfirmVehicleRecovery(JsonObject p, DateTime now)
    {
        if (!O.Agv.UseV4Docks || !Paused || !MqttConnected || !O.Compat.SwapOnMesTopic)
            return OpResult.Fail("v4 배차 일시정지와 R1 연결 설정을 확인하세요.");
        if (p.Bool("confirmed") != true || p.Str("pos") is not ("XA" or "XB") ||
            p.Str("vehicleCmdId") is not { Length: > 0 } vehicleCmdId)
            return OpResult.Fail("같은 작업의 팔레트 배치와 차량 이탈을 현장에서 확인하세요.");
        var pos = p.Str("pos");

        using var t = Db.BeginWrite();
        var task = t.One<AgvTask>("SELECT * FROM agv_tasks WHERE cmd_id=@vehicleCmdId", new { vehicleCmdId });
        if (task == null || p.Str("fullPallet") != task.FullPallet || p.Str("sparePallet") != task.SparePallet ||
            task.FullPallet == null || task.SparePallet == null)
            return OpResult.Fail("교체 작업 번호와 팔레트 번호를 다시 확인하세요.");
        if (task.Status == "DONE" && task.RecoveryReq != null)
        {
            SwapStatus(task, again: true);
            return new(true, "이미 수동 완료된 교체입니다. R1에 완료를 다시 알렸습니다.");
        }
        if (!Active.Contains(task.Status) || task.Permit != "GRANTED" || task.PermitReq == null ||
            task.ReqId == null || task.ReceiptEpoch == null || task.LineHold is not (null or "CHECK"))
            return OpResult.Fail("기존 도크 허가가 남은 교체만 확인할 수 있습니다.");
        if (VehicleEpoch(now) != task.ReceiptEpoch || AgvState.Str("id") != task.CmdId ||
            AgvState.Str("jobId") != JobOf(task) || AgvState.Str("dock") != task.Dock ||
            AgvState.Str("pos") != pos || AgvState.Bool("interrupted") != true || AgvState.Bool("recoveryReady") != true)
            return OpResult.Fail("v4 화면의 차량 대기 위치와 반출·예비 팔레트 상태를 확인하세요.");
        if (!RecoveryPalletsMatch(t, task))
            return OpResult.Fail("MES 팔레트 번호와 도크 점유 기록을 먼저 확인하세요.");

        if (task.RecoveryReq != null && task.RecoveryPos != pos)
            return OpResult.Fail("이미 요청한 대기 위치의 확인 응답을 기다리고 있습니다.");
        task.RecoveryReq ??= Guid.NewGuid().ToString("N");
        task.RecoveryPos = pos;
        t.Exec("""
            UPDATE agv_tasks SET recovery_req=@RecoveryReq, recovery_pos=@RecoveryPos, line_hold=NULL,
                status=CASE WHEN status='SENT' THEN 'ACKED' ELSE status END WHERE id=@Id
            """, task);
        TaskEvent(task, ConfirmComplete, $"작업자 교체·이탈 확인 · 차량 대기 위치 {pos}");
        t.Commit();
        QueueVehicleRecovery(task, now, confirm: true);
        return new(true, "차량 확인을 요청했습니다. 도크 예약은 차량이 응답할 때까지 유지합니다.");
    }

    private void QueueVehicleRecovery(AgvTask task, DateTime now, bool confirm)
    {
        _recoverySentAt = now;
        Later(Topics.AgvCmd, new JsonObject
        {
            ["cmd"] = ConfirmComplete, ["id"] = task.CmdId, ["jobId"] = JobOf(task), ["dock"] = task.Dock,
            ["requestId"] = task.RecoveryReq, ["receiptEpoch"] = task.ReceiptEpoch, ["pos"] = task.RecoveryPos,
            ["confirm"] = confirm,
        });
    }

    private void RetryVehicleRecovery(Tx t, DateTime now)
    {
        if (!MqttConnected || !Paused || _recoverySentAt is { } at && (now - at).TotalSeconds < O.Agv.DockRetryS) return;
        if (t.One<AgvTask>("""
            SELECT * FROM agv_tasks WHERE recovery_req IS NOT NULL AND permit='GRANTED' AND status IN ('ACKED','RUNNING') LIMIT 1
            """) is { } task)
            QueueVehicleRecovery(task, now, confirm: false);
    }

    private void FinishVehicleRecovery(Tx t, JsonObject p, DateTime now)
    {
        var task = t.One<AgvTask>("SELECT * FROM agv_tasks WHERE cmd_id=@id", new { id = p.Str("id") });
        if (task?.RecoveryReq == null || p.Str("requestId") != task.RecoveryReq || p.Str("pos") != task.RecoveryPos ||
            p.Str("receiptEpoch") != task.ReceiptEpoch || p.Str("jobId") != JobOf(task) || p.Str("dock") != task.Dock)
            return;
        if (task.Status == "DONE")
        {
            SwapStatus(task, again: true);
            return;
        }
        if (task.Status is not ("ACKED" or "RUNNING") || task.Permit != "GRANTED") return;
        if (!RecoveryPalletsMatch(t, task))
        {
            RaiseAlarm(t, "AGV_RECOVERY_PALLETS", "ALARM", "수동 교체의 도크 점유 기록 불일치 · 기존 예약 유지");
            return;
        }

        t.Exec("""
            UPDATE agv_tasks SET full_removed_at=COALESCE(full_removed_at,@now), empty_placed_at=COALESCE(empty_placed_at,@now),
                error=NULL WHERE id=@Id
            """, new { now, task.Id });
        AgvDone(t, task, now);
        t.Exec("""
            UPDATE alarms SET cleared_at=@now WHERE code IN ('AGV_NEED_CHECK','AGV_RECOVERY_PALLETS')
                AND equip='agv' AND cleared_at IS NULL
            """, new { now });
        task.Status = "DONE";
        task.Step = "DONE";
        TaskEvent(task, ManualDone, $"수동 교체 및 이탈 확인 완료 · {task.RecoveryPos}");
        SwapStatus(task, again: false);
    }

    private bool RecoveryPalletsMatch(Tx t, AgvTask task) =>
        t.Scalar<int>("SELECT COUNT(*) FROM pallets WHERE code IN (@FullPallet,@SparePallet)", task) == 2
        && !t.Scalar<bool>("""
            SELECT EXISTS(SELECT 1 FROM pallets WHERE dock IN (@Dock,@outDock) AND code NOT IN (@FullPallet,@SparePallet))
            """, new { task.Dock, task.FullPallet, task.SparePallet, outDock = OutDockFor(task.Dock) });
}
