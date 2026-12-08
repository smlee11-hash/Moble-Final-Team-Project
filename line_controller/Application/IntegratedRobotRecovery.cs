using System.Diagnostics;
using System.Text.Json;
using Moble.LineContracts;

namespace LineController;

internal sealed partial class IntegratedLine
{
    private RobotRecovery? _robotRecovery;
    private SlotVerifyWait? _slotVerifyWait;
    private static readonly TimeSpan SlotVerifyQueryAfter = TimeSpan.FromSeconds(5);

    // #139 연동: DONE 뒤 SLOT_VERIFIED를 기다리는 OK 원판. 일정 시간 없으면 원 이송 ID로 RESULT?를 묻는다.
    private sealed class SlotVerifyWait(SingleWaferCycle wafer, string cmdId, long doneAt)
    {
        public SingleWaferCycle Wafer { get; } = wafer;
        public string CmdId { get; } = cmdId;
        public long DoneAt { get; } = doneAt;
        public long WaitingSince { get; set; } = doneAt;
        public string? QueryId { get; set; }
    }

    private void PollSlotVerification()
    {
        if (_slotVerifyWait is not { } wait)
            return;
        if (wait.Wafer.Completed || wait.Wafer.LoadingCompleted || wait.Wafer.Reject?.RobotHandoffComplete == true ||
            _robotRecovery?.Wafer == wait.Wafer)
        {
            _slotVerifyWait = null;
            return;
        }
        if (Stopwatch.GetElapsedTime(wait.WaitingSince) < SlotVerifyQueryAfter)
            return;
        wait.QueryId = NewId();
        wait.WaitingSince = Stopwatch.GetTimestamp();
        log.Write("r4-slot-verify-query", new { wait.CmdId, wait.QueryId });
        Send("line/r4/cmd", new { cmd = "RESULT?", cmdId = wait.QueryId, targetCmdId = wait.CmdId });
    }

    private bool ReportSlotVerifyResult(JsonElement body, CancellationToken token)
    {
        if (_slotVerifyWait is not { QueryId: { } queryId } wait || body.Str("cmdId") != queryId ||
            body.Str("targetCmdId") != wait.CmdId)
            return false;
        log.Write("r4-slot-verify-result", body);
        if (wait.Wafer.Pickup is { } pick && body.TryGetProperty("slotVerification", out var verification) &&
            verification.ValueKind == JsonValueKind.Object && verification.Str("slot") == pick.Slot)
        {
            var state = verification.Str("state") switch
            {
                "OCCUPIED" => SlotObservation.Occupied, "EMPTY" => SlotObservation.Empty, _ => SlotObservation.Unknown,
            };
            var angle = verification.Str("angleResult") switch
            {
                "OK" => SlotAngle.Ok, "NG" => SlotAngle.Ng, _ => SlotAngle.Unknown,
            };
            ApplyPlacementVerification(wait.Wafer, wait.CmdId, pick.Slot, state, angle, token);
        }
        else if (wait.Wafer.Reject is { RobotHandoffComplete: false } reject && body.IsTrue("released") && body.IsTrue("clearAux"))
        {
            // R4의 인계 보고만으로 확정하지 않는다. 조회 이후의 R2 보조 벨트 시작 IR 점유와 벨트 정지를 함께 본다.
            if (_r2Observed is { AuxLoadOccupied: true, AuxPulseOutput: false } && _r2ClearanceSample >= wait.DoneAt &&
                Stopwatch.GetElapsedTime(_r2ClearanceSample) < DeviceReplyLifetime)
            {
                reject.ReportRobotHandoff(wait.CmdId, released: true, clearAux: true);
                log.Write("r4-handoff-restored", new { wait.CmdId, wait.Wafer.CycleId });
            }
            else
                log.Write("r4-handoff-unconfirmed", new { wait.CmdId, aux = _r2Observed?.AuxLoadOccupied });
        }
        return true;
    }

    private void ApplyPlacementVerification(SingleWaferCycle wafer, string cmdId, string slot,
        SlotObservation state, SlotAngle angle, CancellationToken token)
    {
        if (wafer.Pickup is not { } pick || pick.CmdId != cmdId || pick.Slot != slot || wafer.LoadingCompleted)
            return;
        wafer.ReportLoadingVerification(cmdId, slot, state, angle);
        if (state == SlotObservation.Occupied || _state is not (RunState.Running or RunState.Draining))
            return;

        // R1-23: 확인 실패는 즉시 알리되 예약은 보존한다. 이후 CAM3의 새 SLOT_STATE로 칸을 다시 확인한다.
        _robotRecovery = new(wafer, cmdId) { Status = _slotVerifyWait?.CmdId == cmdId ? "DONE" : null };
        _slotVerifyWait = null;
        string target = ObservedDisc(wafer) is int disc ? $"{disc:00}번 원판의 목표 칸 {slot}" : $"목표 칸 {slot}";
        string detail = state == SlotObservation.Empty
            ? $"CAM3가 {target}을 빈 칸으로 확인했습니다. 픽업 받침과 그리퍼에서 원판 위치를 확인하세요."
            : $"{target}의 적재를 확인할 수 없습니다. CAM3 가림을 해소하고 해당 칸을 다시 확인하세요.";
        Alarm(detail, token, "R4_PICK_FAILED", affectedWafer: wafer);
    }

    private sealed class RobotRecovery(SingleWaferCycle wafer, string targetId)
    {
        public SingleWaferCycle Wafer { get; } = wafer;
        public string TargetId { get; } = targetId;
        public string? QueryId { get; set; }
        public long QueriedAt { get; set; }
        public string? Status { get; set; }
        public SlotObservation Slot { get; set; }
        public long SlotObservedAt { get; set; }
        public SlotAngle? VerifiedAngle { get; set; }
        public bool Released { get; set; }
        public bool ClearAux { get; set; }
    }

    // 3차 [2]: 원 DONE 뒤 인계가 미확정인 NG 이송은 알람 때 수동 복구 경로(로봇 정지·받침·시작 IR 확인)로 넘긴다.
    private void BeginPendingHandoffRecovery()
    {
        if (_robotRecovery is null && _slotVerifyWait is { Wafer.Reject: { RobotHandoffComplete: false } } wait &&
            !wait.Wafer.Completed)
        {
            _robotRecovery = new(wait.Wafer, wait.CmdId);
            _slotVerifyWait = null;
            log.Write("r4-handoff-recovery", new { wait.CmdId, wait.Wafer.CycleId });
        }
    }

    private void BeginRobotRecovery()
    {
        if (_robotRecovery is null && _activeRobotCommand is { } target && WaferForRobotCommand(target) is { } wafer)
            _robotRecovery = new(wafer, target);
    }

    private void PollRobotRecovery()
    {
        PollSlotVerification();
        if (_interruptedRecheckId is { } id && Ready("mes") && _mesDiscReplies.TryGetValue(id, out var previous))
        {
            Send(MesDiscResultTopic, previous);
            _interruptedRecheckId = null;
        }
        if (_robotRecovery is not { } recovery)
            return;
        if (recovery.Wafer.Completed)
        {
            _robotRecovery = null;
            return;
        }
        if (TryReconcileRobotPickup(recovery) || recovery.Status == "ERR" || RecoveryDoneWithEvidence(recovery) ||
            recovery.QueryId is not null && Stopwatch.GetElapsedTime(recovery.QueriedAt) < DeviceReplyLifetime)
            return;

        recovery.QueryId = NewId();
        recovery.QueriedAt = Stopwatch.GetTimestamp();
        Send("line/r4/cmd", new { cmd = "RESULT?", cmdId = recovery.QueryId, targetCmdId = recovery.TargetId });
    }

    private void ReportRobotRecovery(JsonElement body, long receivedAt, CancellationToken token)
    {
        if (ReportSlotVerifyResult(body, token))
            return;
        if (_robotRecovery is not { QueryId: not null } recovery || body.Str("cmdId") != recovery.QueryId ||
            body.Str("targetCmdId") != recovery.TargetId || receivedAt < recovery.QueriedAt ||
            Stopwatch.GetElapsedTime(recovery.QueriedAt, receivedAt) >= DeviceReplyLifetime ||
            body.Str("targetStatus") is not ("RUNNING" or "DONE" or "ERR" or "UNKNOWN"))
            return;

        recovery.Status = body.Str("targetStatus");
        if (body.TryGetProperty("slotVerification", out var verification) && verification.ValueKind == JsonValueKind.Object)
            RecordRecoverySlotVerification(recovery, verification);
        recovery.Released |= body.IsTrue("released");
        recovery.ClearAux |= body.IsTrue("clearAux");
        log.Write("r4-recovery-result", body);
        TryReconcileRobotPickup(recovery);
    }

    private bool ObserveRecoveredRobotCommand(JsonElement body)
    {
        if (_robotRecovery is not { } recovery || body.Str("cmdId") != recovery.TargetId)
            return false;
        if (body.Str("status") is "DONE" or "ERR" && recovery.Status is not ("DONE" or "ERR"))
            recovery.Status = body.Str("status");
        switch (body.Str("type"))
        {
            case "SLOT_VERIFIED":
                RecordRecoverySlotVerification(recovery, body);
                break;
            case "RELEASED":
                recovery.Released = true;
                break;
            case "CLEAR_AUX":
                recovery.ClearAux = true;
                break;
        }
        TryReconcileRobotPickup(recovery);
        return true;
    }

    private static void RecordRecoverySlotVerification(RobotRecovery recovery, JsonElement verification)
    {
        if (recovery.Wafer.Pickup is not { } pick || verification.Str("slot") != pick.Slot)
            return;
        recovery.VerifiedAngle = verification.Str("state") == "OCCUPIED" ? verification.Str("angleResult") switch
        {
            "OK" => SlotAngle.Ok, "NG" => SlotAngle.Ng, _ => SlotAngle.Unknown,
        } : null;
    }

    private void ObserveRecoverySlot(string slot, JsonElement body, long receivedAt)
    {
        if (_robotRecovery is not { } recovery || recovery.Wafer.Pickup?.Slot != slot || receivedAt < _alarmRaisedAt ||
            receivedAt < recovery.SlotObservedAt)
            return;
        recovery.SlotObservedAt = receivedAt;
        recovery.Slot = body.IsTrue("palletPresent") ? body.Str("state") switch
        {
            "EMPTY" => SlotObservation.Empty, "OCCUPIED" => SlotObservation.Occupied, _ => SlotObservation.Unknown,
        } : SlotObservation.Unknown;
        TryReconcileRobotPickup(recovery);
    }

    // #139 연동: 원 명령 DONE만 먼저 오고 칸 검증·인계 근거가 없으면 RESULT?로 다시 묻는다.
    private static bool RecoveryDoneWithEvidence(RobotRecovery recovery) =>
        recovery.Status == "DONE" && (recovery.Wafer.Pickup is not null ? recovery.VerifiedAngle is not null
            : recovery.Wafer.Reject is null || recovery.Released && recovery.ClearAux);

    private bool RecoveryRobotParked =>
        _robotState is { Healthy: true, Ready: true, Busy: false, AtStandby: true, ActiveCmdId: null, GripperEmpty: true } state &&
        state.RequestedAt >= _alarmRaisedAt && state.ValidUntil > DateTimeOffset.UtcNow;

    private bool FreshRecoverySlot(RobotRecovery recovery, SlotObservation state) =>
        recovery.Slot == state && recovery.SlotObservedAt >= _alarmRaisedAt &&
        recovery.SlotObservedAt != 0 && Stopwatch.GetElapsedTime(recovery.SlotObservedAt) < DeviceReplyLifetime;

    private bool TryReconcileRobotPickup(RobotRecovery recovery)
    {
        if (recovery.Status != "DONE" || !RecoveryRobotParked)
            return false;
        var wafer = recovery.Wafer;
        if (wafer.Pickup is { } pick)
        {
            if (!FreshRecoverySlot(recovery, SlotObservation.Occupied) || recovery.VerifiedAngle is not { } angle)
                return false;
            wafer.ReportLoadingVerification(pick.CmdId, pick.Slot, SlotObservation.Occupied, angle);
            wafer.ReportRobotReturned(pick.CmdId);
            if (!wafer.LoadingCompleted)
                return false;
        }
        else if (wafer.Reject is { } reject)
        {
            if (!recovery.Released || !recovery.ClearAux ||
                _r2Observed is not { AuxLoadOccupied: true, AuxPulseOutput: false } ||
                _r2ClearanceSample < _alarmRaisedAt || Stopwatch.GetElapsedTime(_r2ClearanceSample) >= DeviceReplyLifetime)
                return false;
            reject.ReportRobotHandoff(recovery.TargetId, released: true, clearAux: true);
            wafer.ReportRobotReturned(recovery.TargetId);
            log.Write("r4-handoff-restored", new { recovery.TargetId, wafer.CycleId });
        }
        else
            return false;

        SetRobotCommand(null);
        _robotRecovery = null;
        return true;
    }
}
