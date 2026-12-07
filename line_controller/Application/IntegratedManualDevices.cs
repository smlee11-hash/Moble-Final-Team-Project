using System.Diagnostics;
using System.Text.Json;
using Moble.LineContracts;

namespace LineController;

internal sealed partial class IntegratedLine
{
    private static readonly TimeSpan ManualDeviceTimeout = TimeSpan.FromSeconds(20);
    private ManualDeviceCommand? _manualDeviceCommand;
    private (string Device, long Since)? _manualMotionUnconfirmed;

    private sealed record ManualDeviceCommand(string OperatorId, string Id, string Device, string Command,
        string? Target, long SentAt, long? UsbSession = null, Task<R2Reply>? UsbResult = null);

    private string? ExecuteAdditionalManualAction(LineCommand command, (string Device, string Action) action,
        CancellationToken token)
    {
        string? value = Argument(command, "value");
        if (action is ("auxbelt", "toMark") or ("auxbelt", "toBin"))
            return "보조 벨트는 수동 [운전] 또는 [정지]를 사용하세요.";
        if (action is ("gate", _))
            return "게이트는 수동 점검 대상에서 제외됐습니다.";
        if (action is ("agv", "swapA" or "swapB"))
            return BeginManualSwap(command.CmdId!, action.Action == "swapA" ? "A" : "B", token);
        if (action is ("auxbelt", "run" or "clampOpen" or "clampClose") or ("feeder", "push" or "retract"))
            return BeginManualR2Action(command.CmdId!, action, token);

        var (device, hardwareCommand, target) = action switch
        {
            ("robot", "home") => ("r4", "ROBOT_HOME", null),
            ("robot", "gripper") => ("r4", "GRIPPER_SET", value),
            ("robot", "movePose") => ("r4", "ROBOT_MOVE_POSE", value),
            ("plotter", "home") => ("r5", "PLOTTER_HOME", null),
            ("plotter", "park") => ("r5", "PLOTTER_PARK", null),
            ("plotter", "pen") => ("r5", "PEN_SET", value),
            ("plotter", "testDot") => ("r5", "PLOTTER_TEST_DOT", null),
            _ => ("", "", null),
        };
        if (device.Length == 0)
            return "WPF 수동 점검의 장비와 동작 이름을 확인하세요.";
        if (hardwareCommand == "GRIPPER_SET" && target is not ("OPEN" or "CLOSED"))
            return "그리퍼 목표를 OPEN 또는 CLOSED로 지정하세요.";
        if (hardwareCommand == "PEN_SET" && target is not ("UP" or "DOWN"))
            return "펜 목표를 UP 또는 DOWN으로 지정하세요.";
        if (hardwareCommand == "ROBOT_MOVE_POSE" &&
            (string.IsNullOrWhiteSpace(target) || target.Length > 64 || target.Any(char.IsControl)))
            return "로봇에 등록한 자세 ID를 입력하세요.";
        if (ManualStoppedOutputs(token) is { } stoppedReason)
            return stoppedReason;
        if (device == "r4")
        {
            if (!ManualDeviceStationary("r4"))
                return "R4 로봇의 최신 정지 상태를 확인하세요.";
            if (!_plotterParked || !Ready("r5"))
                return "R5 펜이 대기 위치인지 확인하세요.";
        }
        else if (!RobotAtStandby || !ManualDeviceStationary("r5"))
            return "로봇 대기 자세와 R5의 진행 중인 동작이 없는지 확인하세요.";

        long sentAt = Stopwatch.GetTimestamp();
        string id = NewId();
        // 수동 명령을 보낸 뒤에는 그 이전 상태로 다른 장비의 이동을 허용하지 않는다.
        if (device == "r4")
        {
            _robotState = null;
            _robotCommandChangedAt = sentAt;
            _camEmptySlots.Clear();
        }
        else
        {
            _penClear = _plotterParked = _r5RecoveryParked = _r5ReportedNoActiveMark = false;
            _r5ClearancePoll = 0;
        }
        _polls.Remove(device);
        _readyUntil.Remove(device);
        _nextPoll = DateTimeOffset.MinValue;
        _manualDeviceCommand = new(command.CmdId!, id, device, hardwareCommand, target, sentAt);
        object request = hardwareCommand switch
        {
            "ROBOT_MOVE_POSE" => new { cmdId = id, cmd = hardwareCommand, args = new { poseId = target } },
            "GRIPPER_SET" or "PEN_SET" => new { cmdId = id, cmd = hardwareCommand, args = new { target } },
            _ => new { cmdId = id, cmd = hardwareCommand },
        };
        Send($"line/{device}/cmd", request);
        return null;
    }

    private string? ManualStoppedOutputs(CancellationToken token)
    {
        if (_dockReservation is not null || _dockPaused || HasActiveWafer)
            return "진행 중인 원판 이송과 AGV 도크 작업을 먼저 끝내세요.";
        if (BeltStopHoldReason(!_mainOn && !_mainStopRequired, !_auxOn && !_auxStopRequired) is { } reason)
            return reason;
        if (ManualMotionHoldReason() is { } motionReason)
            return motionReason;
        var supply = ObserveR2(token, TimeSpan.FromMilliseconds(500));
        if (CurrentSoftwareStop is not null)
            return "소프트웨어 운전 정지 상태입니다.";
        if (BeltStopHoldReason(supply.MainPulseOutput == false, supply.AuxPulseOutput == false) is { } outputReason)
            return outputReason;
        return supply is { PusherOutput: false, ActiveCmdId: null, ClampActiveCmdId: null, Fault: null }
            ? null : "R2 밀대와 고정부가 멈췄는지 확인하세요.";
    }

    private string? BeginManualR2Action(string operatorId, (string Device, string Action) action, CancellationToken token)
    {
        if (action == ("auxbelt", "run") && _auxOn)
            return ObserveR2(token, TimeSpan.FromMilliseconds(500)).AuxPulseOutput == true
                ? null : "R2의 보조 벨트 운전 출력을 확인하지 못했습니다.";
        if (ManualStoppedOutputs(token) is { } reason)
            return reason;
        if (!RobotAtStandby || !_plotterParked || !Ready("r5"))
            return "로봇과 플로터 펜의 대기 위치를 확인하세요.";

        var supply = _r2Observed!;
        if (action == ("auxbelt", "run"))
        {
            if (!supply.FeederReady)
                return "공급기 대기와 밀대 복귀를 확인하세요.";
            Belt("AUX", true, operatorId, token);
            return null;
        }
        if (action.Device == "auxbelt")
        {
            bool open = action.Action == "clampOpen";
            string target = open ? "OPEN" : "CLOSED";
            if (!supply.FeederReady || supply.ClampState is not ("OPEN" or "CLOSED" or "UNKNOWN"))
                return "R2의 공급기 대기와 고정부 상태를 확인하세요.";
            if (ClampAt(supply, target) && !_clampMustRecover)
                ReplyManualClamp(operatorId, target);
            else
                BeginClampMotion(open, supply, wafer: null, operatorId, token);
            return null;
        }

        bool extend = action.Action == "push";
        if (supply.ExitBlocked != false || (extend && !supply.FeederReady))
            return "공급기 출구를 비우고 밀대 대기 상태를 확인하세요.";
        string cmd = extend ? "PUSHER_EXTEND" : "PUSHER_RETRACT";
        string id = NewId();
        // FEED를 쓰면 전진과 복귀가 함께 실행된다. 이 버튼은 선택한 방향만 한 번 움직인다.
        log.Write("r2-request", new { id, command = cmd, operatorCmdId = operatorId });
        _manualDeviceCommand = new(operatorId, id, "r2", cmd, extend ? "EXTENDED" : "RETRACTED",
            Stopwatch.GetTimestamp(), supply.UsbSession, r2.ExecuteAsync(id, cmd, token));
        return null;
    }

    private void CompleteManualPusher(CancellationToken token)
    {
        var pending = _manualDeviceCommand!;
        try
        {
            var reply = pending.UsbResult!.GetAwaiter().GetResult();
            log.Write("r2-reply", reply);
            var latest = ObserveR2(token, TimeSpan.FromMilliseconds(500));
            bool retracted = pending.Target == "RETRACTED";
            if (CurrentSoftwareStop is not null || reply.CmdId != pending.Id || reply.UsbSession != pending.UsbSession ||
                latest.UsbSession != pending.UsbSession || reply.Status != "DONE" || reply.PusherPosition != pending.Target ||
                reply.PositionBasis is not ("ESTIMATED" or "CONFIRMED") || reply.PusherOutput != false ||
                latest is not { MainPulseOutput: false, AuxPulseOutput: false, PusherOutput: false, ActiveCmdId: null, Fault: null } ||
                (retracted ? latest.ReturnState is not ("ESTIMATED" or "CONFIRMED") : latest.ReturnState != "UNKNOWN"))
                throw new InvalidDataException("같은 R2 연결에서 밀대 위치 결과와 최신 정지 상태를 확인하지 못했습니다.");
            _manualDeviceCommand = null;
            Reply(pending.OperatorId, AckStatus.Done, result: JsonSerializer.SerializeToElement(new
            {
                pusherPosition = reply.PusherPosition, positionBasis = reply.PositionBasis, pusherOutput = false,
            }, LineMessageJson.Options));
        }
        catch (Exception error) when (IsClampTransportError(error) || error is OperationCanceledException && !token.IsCancellationRequested)
        {
            log.Write("r2-manual-pusher-unconfirmed", new { pending.Id, error = error.Message });
            InterruptManualDeviceCommand($"R2 밀대 동작을 확인하지 못했습니다. {error.Message}");
        }
    }

    private bool ReportManualDeviceReply(string topic, JsonElement body, long receivedAt)
    {
        if (_manualDeviceCommand is not { UsbResult: null } pending || topic != $"line/{pending.Device}/reply" ||
            body.Str("cmdId") != pending.Id)
            return false;
        if (receivedAt < pending.SentAt || Stopwatch.GetElapsedTime(pending.SentAt, receivedAt) >= ManualDeviceTimeout)
            return true;
        switch (body.Str("status"))
        {
            case "DONE":
                _manualDeviceCommand = null;
                var result = body.TryGetProperty("result", out var value) && value.ValueKind == JsonValueKind.Object
                    ? value.Clone() : (JsonElement?)null;
                Reply(pending.OperatorId, AckStatus.Done, result: result);
                _nextPoll = DateTimeOffset.MinValue;
                break;
            case "ERR":
                InterruptManualDeviceCommand(body.Str("reason") ?? "설비의 수동 동작을 완료하지 못했습니다.");
                break;
        }
        return true;
    }

    private void ExpireManualDeviceCommand()
    {
        if (_manualDeviceCommand is { UsbResult: null } pending && Stopwatch.GetElapsedTime(pending.SentAt) >= ManualDeviceTimeout)
            InterruptManualDeviceCommand("설비의 수동 동작 완료를 확인하지 못했습니다. 현장에서 상태를 확인하세요.");
    }

    private void InterruptManualDeviceCommand(string reason)
    {
        if (_manualDeviceCommand is not { } pending)
            return;
        _manualDeviceCommand = null;
        if (pending.UsbResult is { } result)
            _ = result.ContinueWith(task => { _ = task.Exception; }, TaskScheduler.Default);
        if (pending.Device is "r4" or "r5")
            _manualMotionUnconfirmed = (pending.Device, Stopwatch.GetTimestamp());
        _nextPoll = DateTimeOffset.MinValue;
        Reply(pending.OperatorId, AckStatus.Err, reason);
    }

    private bool ManualDeviceStationary(string device, long after = 0) => device == "r4"
        ? _robotState is { Healthy: true, Busy: false, ActiveCmdId: null } state &&
            state.RequestedAt >= after && state.ValidUntil > DateTimeOffset.UtcNow
        : Operational("r5") && _r5ReportedNoActiveMark && _r5ClearancePoll >= after;

    private string? ManualMotionHoldReason()
    {
        if (_manualMotionUnconfirmed is not { } hold)
            return null;
        if (!ManualDeviceStationary(hold.Device, hold.Since))
            return $"{hold.Device.ToUpperInvariant()} 수동 동작 뒤 최신 정지 상태를 확인하세요.";
        _manualMotionUnconfirmed = null;
        return null;
    }

    private void ReplyManualClamp(string id, string position) =>
        Reply(id, AckStatus.Done, result: JsonSerializer.SerializeToElement(
            new { clampState = position, clampBasis = "ESTIMATED" }, LineMessageJson.Options));
}
