using System.Diagnostics;
using System.Text.Json;
using Moble.LineContracts;

namespace LineController;

internal sealed partial class IntegratedLine
{
    private const string SoftwareStopRecord = "software-stop";
    private const string SoftwareStopAlarmCode = "SOFTWARE_STOP";
    private const string SoftwareStopRecoveryAlarm = "SOFTWARE_STOP_RECOVERY";
    private static readonly string[] SoftwareStopDevices = ["r4", "r5"];
    private static readonly TimeSpan SoftwareStopResetLimit = TimeSpan.FromSeconds(10);
    private readonly object _softwareStopGate = new();
    private readonly Dictionary<string, long> _equipmentStopConfirmed = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _equipmentResetConfirmed = new(StringComparer.Ordinal);
    private SoftwareStopEpisode? _softwareStop;
    private SoftwareStopEpisode? _savedSoftwareStop;
    private bool _softwareStopRestorePending;
    private string? _shownStopId;
    private long _stopClearedAt;
    private long _stopPollAt;
    private long _r2SoftwareStopReadAt;
    private R2Reply? _r2SoftwareStopStatus;
    private SoftwareStopReset? _softwareStopReset;
    private Task<R2Reply>? _r2StopRequest;
    private ActiveAlarm? _alarmBeforeSoftwareStop;
    private string? _softwareStopFeedRecoveryCycle;

    internal sealed record SoftwareStopEpisode(string Id, string? R2Token, long? UsbSession);
    private sealed record SoftwareStopReset(string OperatorId, string RequestId, string StopId, string R2Token, long? UsbSession,
        long SentAt, CancellationTokenSource Cancellation)
    {
        public Task<R2Reply>? UsbResult { get; set; }
    }

    public event Action? SoftwareStopSignaled;
    public SoftwareStopEpisode? CurrentSoftwareStop => Volatile.Read(ref _softwareStop);
    public SoftwareStopEpisode? SoftwareStopForPublish
    {
        get
        {
            lock (_softwareStopGate)
                return _softwareStopRestorePending ? null : _softwareStop;
        }
    }

    public void InitializeSoftwareStop()
    {
        if (pendingMes.ReadLineState(SoftwareStopRecord) is { } saved)
        {
            if (saved.Deserialize<SoftwareStopEpisode>(LineMessageJson.Options) is not { Id.Length: > 0 } stop)
                throw new InvalidDataException("저장된 소프트웨어 정지 잠금을 읽을 수 없습니다.");
            _softwareStop = stop with { UsbSession = null };
            _savedSoftwareStop = stop;
            _softwareStopRestorePending = true;
            _state = RunState.EStop;
        }
        r2.StopButtonChanged += ObserveSoftwareStopSignal;
    }

    // USB 수신 스레드는 잠금 신호만 전달한다. 장비 응답·디스크·일반 MQTT 작업 완료를 기다리지 않는다.
    private void ObserveSoftwareStopSignal(R2Reply signal)
    {
        if (signal.Stop is not (1 or 2) && signal.StopPressed != true && signal.StopLocked != true)
            return;

        lock (_softwareStopGate)
        {
            var current = _softwareStop;
            string? token = ValidSoftwareStopToken(signal);
            // 재시작 중에는 저장된 ID를 보내지 않는다. 재시작 뒤 새 버튼 눌림은 우선 정지로 바로 반영한다.
            if (_softwareStopRestorePending &&
                (signal is not { Type: "STOP_BUTTON", StopPressed: true } || token is null || current?.R2Token == token))
                return;
            if (current is not null && (token is null ||
                current.R2Token == token && (current.UsbSession is null || current.UsbSession == signal.UsbSession)))
                return;
            // 잠금 복구 과정에서 보호 정지로 새 잠금을 확인할 수 있다. 버튼을 다시 누른 경우에는 별도 건이다.
            var stop = current is { R2Token: null }
                ? current with { R2Token = token, UsbSession = signal.UsbSession }
                : new SoftwareStopEpisode(NewId(), token, signal.UsbSession);
            Volatile.Write(ref _softwareStop, stop);
            _softwareStopRestorePending = false;
        }
        SoftwareStopSignaled?.Invoke();
    }

    private static string? ValidSoftwareStopToken(R2Reply reply) =>
        reply.StopToken is { Length: > 0 and <= 48 } value &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_') ? value : null;

    private void RebindRestoredSoftwareStop(R2Reply status)
    {
        if (status is not { StopLocked: true, StopPressed: not null } || !R2OutputsAreStopped(status) ||
            ValidSoftwareStopToken(status) is not { } token)
            return;

        lock (_softwareStopGate)
        {
            if (!_softwareStopRestorePending)
                return;
            // R4·R5는 해제한 ID를 거절한다. 현재 UNO 토큰을 유지하고 MQTT 정지 건만 새로 만든다.
            Volatile.Write(ref _softwareStop, new SoftwareStopEpisode(NewId(), token, status.UsbSession));
            _softwareStopRestorePending = false;
        }
        log.Write("software-stop-restored-with-new-id", new { usbSession = status.UsbSession });
        SoftwareStopSignaled?.Invoke();
    }

    internal static LineOutput[] SoftwareStopRequests(SoftwareStopEpisode stop, string connectionId) =>
        SoftwareStopDevices.Select(device => SoftwareStopRequest(stop, connectionId, device)).ToArray();

    private static LineOutput SoftwareStopRequest(SoftwareStopEpisode stop, string connectionId, string device) =>
        new($"line/{device}/cmd", new
        {
            cmdId = StopCommandId(stop.Id, connectionId, device),
            cmd = "SOFTWARE_STOP",
            stopId = stop.Id,
        }, WhileSoftwareStopped: true);

    private static string StopCommandId(string stopId, string connectionId, string device) =>
        $"{stopId}-{connectionId}-{device}-stop";

    private static string ResetCommandId(SoftwareStopReset reset, string device) =>
        $"{reset.RequestId}-{device}-reset";

    private void ApplySoftwareStop()
    {
        if (CurrentSoftwareStop is not { } stop)
            return;
        if (stop.Id != _shownStopId)
        {
            _alarmBeforeSoftwareStop ??= _activeAlarm?.Code == SoftwareStopAlarmCode ? null : _activeAlarm;
            _shownStopId = stop.Id;
            _state = RunState.EStop;
            _alarmRaisedAt = Stopwatch.GetTimestamp();
            _stopPollAt = 0;
            _equipmentStopConfirmed.Clear();
            CancelSoftwareStopReset("정지 버튼이 다시 작동했습니다. 현재 정지 상태를 확인하세요.");
            _activeAlarm = new(stop.Id, SoftwareStopAlarmCode, AlarmLevel.Alarm, DateTimeOffset.UtcNow,
                "소프트웨어 운전 정지", "정지 버튼 입력으로 운전을 잠갔습니다.",
                Fix: "버튼을 해제하고 각 장치가 멈췄는지 확인한 뒤 [복구 확인]을 누르세요.");
            CancelInterruptedOperation();
            EmitEvent("ALARM", detail: _activeAlarm.Detail, level: AlarmLevel.Alarm, alarmId: stop.Id);
            log.Write("software-stop-latched", new { stop.Id });
        }
        if (SoftwareStopForPublish?.Id != stop.Id || stop == _savedSoftwareStop)
            return;
        try
        {
            pendingMes.SaveLineState(SoftwareStopRecord, JsonSerializer.SerializeToElement(stop, LineMessageJson.Options));
            _savedSoftwareStop = stop;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            log.Write("software-stop-storage-unconfirmed", error.Message);
        }
    }

    private void CancelInterruptedOperation()
    {
        const string reason = "소프트웨어 운전 정지로 요청을 중단했습니다. 현장에서 현재 상태를 확인하세요.";
        InterruptManualDeviceCommand(reason);
        while (_operatorRequests.TryDequeue(out var command))
            Reply(command.CmdId!, AckStatus.Err, reason);
        if (_pauseId is { } pauseId)
            Reply(pauseId, AckStatus.Err, reason);
        if (_lotStartClearance is { } clearance)
            Reply(clearance.CommandId, AckStatus.Err, reason);
        _lotStartClearance = null;
        if (_lotStart is not null)
            FailLotStart(reason);
        if (_pendingPusherRecovery is { } pusher)
            Reply(pusher.Command.CmdId!, AckStatus.Err, reason);
        if (_clampMotion?.OperatorCmdId is { } clamp)
            Reply(clamp, AckStatus.Err, reason);
        if (_pendingSnap is { } snap)
            Reply(snap.OperatorId, AckStatus.Err, reason);
        if (_clampHoldingWafer || _clampMotion is not null)
            _clampMustRecover = true;

        // 중단된 명령의 성공을 추정하지 않는다. 처리 건·칸 예약은 기존 현장 복구에서 확인한다.
        _pendingFeed = null;
        _pendingPusherRecovery = null;
        _pendingSnap = null;
        _clampMotion = null;
        _pauseId = null;
        _drainPaused = _drainCompleted = _resumeAfterRecheck = false;
        _mainStopRequired = _mainStopUnconfirmed = _auxStopRequired = _auxStopUnconfirmed = true;
        _r2Observed = null;
        _robotState = null;
        _penClear = _plotterParked = _r5RecoveryParked = false;
        _stationEmptyAt = _auxEmptyAt = 0;
        _camSlots.Clear();
        _readyUntil.Clear();
        _operationalUntil.Clear();
        _polls.Clear();
        _clearanceBoundary = _alarmRaisedAt;
        InvalidateFirstLotClearance();
        InvalidateClampPenApproval();
        InterruptNgExitWatch();
        BeginRobotRecovery();
        FailPendingDiscRecheck(reason);
    }

    private bool ReportSoftwareStopReply(string topic, JsonElement body, long receivedAt)
    {
        string? device = topic switch { "line/r4/reply" => "r4", "line/r5/reply" => "r5", _ => null };
        if (device is null || CurrentSoftwareStop is not { } stop || _r1ConnectionId is not { } connection ||
            body.Str("stopId") != stop.Id)
            return false;
        if (body.Str("cmdId") == StopCommandId(stop.Id, connection, device))
        {
            if (body.Str("status") == "ERR")
                log.Write("software-stop-device-unconfirmed", new { device, stop.Id, reason = body.Str("reason") });
            // 정지 DONE은 그 명령의 결과다. 오래된 DONE 재전송으로 현재 상태를 덮지 않도록 최신 STATE만 복구에 쓴다.
            return true;
        }
        if (_softwareStopReset is not { } reset || reset.StopId != stop.Id || receivedAt < reset.SentAt ||
            body.Str("cmdId") != ResetCommandId(reset, device))
            return false;
        if (body.Str("status") == "DONE" && body.IsTrue("stopped") && body.TryGetProperty("stopLocked", out var locked) &&
            locked.ValueKind == JsonValueKind.False)
            _equipmentResetConfirmed.TryAdd(device, receivedAt);
        else if (body.Str("status") is "DONE" or "ERR")
            RearmSoftwareStop($"{device.ToUpperInvariant()}의 잠금 해제를 확인하지 못했습니다.");
        return true;
    }

    private bool SoftwareStopIsConfirmed(string device) =>
        _equipmentStopConfirmed.TryGetValue(device, out long reportedAt) && reportedAt >= _alarmRaisedAt &&
        Stopwatch.GetElapsedTime(reportedAt) < DeviceReplyLifetime;

    private void ReportSoftwareStopState(string device, JsonElement body, long requestedAt, long receivedAt)
    {
        if (device is not ("r4" or "r5") || requestedAt < _alarmRaisedAt ||
            CurrentSoftwareStop is not { } stop)
            return;
        // 해제 DONE 뒤에 발행한 조회가 정지·해제를 확인하지 못하면 복구를 취소하고 다시 잠근다.
        // 해제 전에 발행한 조회는 응답이 늦게 들어와도 최신 해제 판단에 사용하지 않는다.
        if (_softwareStopReset is { } reset && reset.StopId == stop.Id &&
            _equipmentResetConfirmed.TryGetValue(device, out long confirmedAt) && requestedAt >= confirmedAt &&
            (body.Str("status") == "ERR" || body.Str("stopId") != stop.Id || !body.IsTrue("stopped") ||
                !body.TryGetProperty("stopLocked", out var locked) || locked.ValueKind != JsonValueKind.False))
        {
            RearmSoftwareStop($"{device.ToUpperInvariant()}의 최신 정지·해제 상태를 확인하지 못했습니다.");
            return;
        }
        if (body.Str("status") != "ERR" && body.Str("stopId") == stop.Id &&
            body.IsTrue("stopped") && body.IsTrue("stopLocked"))
            _equipmentStopConfirmed[device] = receivedAt;
        else
            _equipmentStopConfirmed.Remove(device);
    }

    private static bool R2OutputsAreStopped(R2Reply? status) => status is
        { MainPulseOutput: false, AuxPulseOutput: false, PusherOutput: false, ActiveCmdId: null, ClampActiveCmdId: null };

    private R2Reply? FreshSoftwareStopR2 =>
        r2.TransportConnected is not false && _r2SoftwareStopReadAt >= _alarmRaisedAt &&
        Stopwatch.GetElapsedTime(_r2SoftwareStopReadAt) < DeviceReplyLifetime ? _r2SoftwareStopStatus : null;

    private void PollR2SoftwareStop(CancellationToken token)
    {
        _r2SoftwareStopStatus = null;
        _r2SoftwareStopReadAt = Stopwatch.GetTimestamp();
        try
        {
            var status = r2.SoftwareStopState(token);
            ObserveSoftwareStopSignal(status);
            RebindRestoredSoftwareStop(status);
            _r2SoftwareStopStatus = status;
            if (R2OutputsAreStopped(status))
            {
                ConfirmBeltStopped("MAIN");
                ConfirmBeltStopped("AUX");
            }
        }
        catch (Exception error) when (IsClampTransportError(error))
        {
            log.Write("r2-software-stop-state-unconfirmed", error.Message);
        }
    }

    private AlarmClearBlockReason[] SoftwareStopBlocks(SoftwareStopEpisode stop)
    {
        var reasons = new List<AlarmClearBlockReason>();
        var supply = FreshSoftwareStopR2;
        if (supply?.StopPressed == true)
            reasons.Add(new("STOP_BUTTON_PRESSED", "현장의 정지 버튼을 해제하세요."));
        else if (supply?.StopPressed != false)
            reasons.Add(new("STOP_BUTTON_UNCONFIRMED", "R2의 최신 정지 버튼 상태를 확인하세요."));
        if (!R2OutputsAreStopped(supply) || supply?.StopLocked != true || stop.R2Token is null ||
            supply.StopToken != stop.R2Token)
            reasons.Add(new("R2_STOP_UNCONFIRMED", "R2 벨트·밀대·고정부 정지와 잠금을 확인하세요."));
        if (!SoftwareStopIsConfirmed("r4"))
            reasons.Add(new("R4_STOP_UNCONFIRMED", "R4 로봇의 실제 정지와 잠금 응답을 확인하세요."));
        if (!SoftwareStopIsConfirmed("r5"))
            reasons.Add(new("R5_STOP_UNCONFIRMED", "R5 플로터의 실제 정지와 잠금 응답을 확인하세요."));
        if (SoftwareStopForPublish is null)
            reasons.Add(new("STOP_RECORD_UNCONFIRMED", "R2의 현재 잠금과 정지 출력을 확인한 뒤 새 정지 건으로 복구합니다."));
        else if (_savedSoftwareStop != stop)
            reasons.Add(new("STOP_RECORD_UNCONFIRMED", "R1의 정지 잠금 기록을 저장하지 못했습니다."));
        return reasons.ToArray();
    }

    private void ConfirmSoftwareStop(LineCommand command, CancellationToken token)
    {
        var stop = CurrentSoftwareStop!;
        if (Argument(command, "alarmId") != stop.Id)
        {
            Reply(command.CmdId!, AckStatus.Err, "현재 소프트웨어 정지 알람에서 다시 확인하세요.");
            return;
        }
        if (_softwareStopReset is not null)
        {
            Reply(command.CmdId!, AckStatus.Err, "이미 장치 잠금 해제 결과를 확인하고 있습니다.");
            return;
        }
        PollR2SoftwareStop(token);
        var blocks = SoftwareStopBlocks(CurrentSoftwareStop!);
        if (CurrentSoftwareStop?.Id != stop.Id || blocks.Length != 0)
        {
            Reply(command.CmdId!, AckStatus.Err, blocks.FirstOrDefault()?.Reason ??
                "정지 상태가 변경됐습니다. 현재 알람에서 다시 확인하세요.");
            return;
        }
        _equipmentResetConfirmed.Clear();
        var reset = new SoftwareStopReset(command.CmdId!, NewId(), stop.Id, stop.R2Token!, FreshSoftwareStopR2!.UsbSession,
            Stopwatch.GetTimestamp(), CancellationTokenSource.CreateLinkedTokenSource(token));
        _softwareStopReset = reset;
        foreach (string device in SoftwareStopDevices)
            Send($"line/{device}/cmd", new
            {
                cmdId = ResetCommandId(reset, device), cmd = "SOFTWARE_STOP_RESET", stopId = stop.Id,
            }, whileSoftwareStopped: true, stopResetId: stop.Id);
    }

    private void CancelSoftwareStopReset(string reason)
    {
        if (_softwareStopReset is not { } reset)
            return;
        _softwareStopReset = null;
        reset.Cancellation.Cancel();
        reset.Cancellation.Dispose();
        _equipmentResetConfirmed.Clear();
        Reply(reset.OperatorId, AckStatus.Err, reason);
    }

    private void RearmSoftwareStop(string reason)
    {
        CancelSoftwareStopReset(reason);
        lock (_softwareStopGate)
        {
            var stop = _softwareStop!;
            Volatile.Write(ref _softwareStop, stop with { Id = NewId() });
        }
        SoftwareStopSignaled?.Invoke();
    }

    private void OnSoftwareStopMqttDisconnect()
    {
        _equipmentStopConfirmed.Clear();
        _r2SoftwareStopStatus = null;
        if (_softwareStopReset is not null)
            RearmSoftwareStop("MQTT 연결이 끊겨 장치 잠금 해제 결과를 확인하지 못했습니다.");
    }

    private void PollSoftwareStop(CancellationToken token)
    {
        if (_softwareStopReset is { } reset)
        {
            if (Stopwatch.GetElapsedTime(reset.SentAt) >= SoftwareStopResetLimit)
                RearmSoftwareStop("장치 잠금 해제 응답을 확인하지 못했습니다. 다시 정지 확인을 요청합니다.");
            else if (reset.UsbResult?.IsCompleted == true)
                CompleteSoftwareStopReset(reset, token);
            else if (reset.UsbResult is null && _equipmentResetConfirmed.Count == SoftwareStopDevices.Length)
            {
                // R4와 R5가 같은 정지 건을 모두 해제해야 R2 구동 잠금을 풀 수 있다.
                PollR2SoftwareStop(token);
                if (CurrentSoftwareStop?.Id == reset.StopId && FreshSoftwareStopR2 is
                    { StopPressed: false, StopLocked: true } status && status.StopToken == reset.R2Token &&
                    status.UsbSession == reset.UsbSession && R2OutputsAreStopped(status))
                    reset.UsbResult = r2.ResetSoftwareStopAsync(NewId(), reset.R2Token, reset.UsbSession,
                        reset.Cancellation.Token);
                else
                    RearmSoftwareStop("R2 버튼 해제와 정지 상태를 다시 확인하세요.");
            }
        }

        if (CurrentSoftwareStop is null)
            return;
        if (_stopPollAt != 0 && Stopwatch.GetElapsedTime(_stopPollAt) < TimeSpan.FromSeconds(2))
            return;
        _stopPollAt = Stopwatch.GetTimestamp();
        string? observedStopId = CurrentSoftwareStop?.Id;
        PollR2Equipment(token, alarmOnDisconnect: false);
        PollR2SoftwareStop(token);
        if (CurrentSoftwareStop?.Id != observedStopId)
            return; // 새 알람을 먼저 적용하고 이전 조회를 지운 뒤, 새 건의 상태를 조회한다.
        foreach (string device in new[] { "r3", "r4", "r5", "mes" })
            RequestDeviceState(device);
        PollMesStorage(DateTimeOffset.UtcNow);
        PollRestoredSwap();
        if (_r2StopRequest is { IsCompleted: true } sent)
        {
            if (sent.IsFaulted)
                log.Write("r2-software-stop-unconfirmed", sent.Exception!.GetBaseException().Message);
            _r2StopRequest = null;
        }
        if (_softwareStopReset is null && _r2StopRequest is null && FreshSoftwareStopR2 is { StopLocked: false })
            _r2StopRequest = r2.ExecuteAsync(NewId(), "SOFTWARE_STOP", token);
        if (_softwareStopReset is null && _r1ConnectionId is { } connection && SoftwareStopForPublish is { } latest)
        {
            // 이미 정지한 장비는 같은 cmdId를 다시 받아도 동작하지 않고 기존 결과만 회신한다.
            foreach (string device in SoftwareStopDevices)
            {
                if (SoftwareStopIsConfirmed(device))
                    continue;
                var request = SoftwareStopRequest(latest, connection, device);
                Send(request.Topic, request.Body, whileSoftwareStopped: true);
            }
        }
    }

    private void CompleteSoftwareStopReset(SoftwareStopReset reset, CancellationToken token)
    {
        try
        {
            var result = reset.UsbResult!.GetAwaiter().GetResult();
            PollR2SoftwareStop(token);
            if (result is not { StopPressed: false, StopLocked: false } || result.StopToken != reset.R2Token ||
                result.UsbSession != reset.UsbSession || FreshSoftwareStopR2 is not
                { StopPressed: false, StopLocked: false } status || status.StopToken != reset.R2Token ||
                status.UsbSession != reset.UsbSession || !R2OutputsAreStopped(status))
            {
                RearmSoftwareStop("R2의 최신 해제 응답과 정지 출력을 확인하지 못했습니다.");
                return;
            }
            lock (_softwareStopGate)
            {
                if (_softwareStop?.Id != reset.StopId)
                    return;
                HoldDockSwapBeforeStopReset();
                pendingMes.ClearLineState(SoftwareStopRecord);
                _stopClearedAt = Stopwatch.GetTimestamp();
                Volatile.Write(ref _softwareStop, null);
            }
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is
            IOException or InvalidOperationException or TimeoutException or UnauthorizedAccessException or OperationCanceledException)
        {
            log.Write("software-stop-reset-unconfirmed", error.Message);
            RearmSoftwareStop("장치 잠금 해제 또는 복구 기록을 확인하지 못했습니다.");
            return;
        }

        _softwareStopReset = null;
        reset.Cancellation.Dispose();
        _savedSoftwareStop = null;
        _shownStopId = null;
        _nextPoll = DateTimeOffset.MinValue;
        _readyUntil.Clear();
        _operationalUntil.Clear();
        _alarmRaisedAt = Stopwatch.GetTimestamp();
        bool recoveryNeeded = HasActiveWafer || _unfinishedCycles.Count != 0 || _clampMustRecover ||
            _discHold is not null || _r2Observed?.FeederReady != true || _alarmBeforeSoftwareStop is not null;
        // 검사 전 공급이 멈춰도 R1에 처리 건이 있다. WPF는 이 번호로 제거와 밀대 후퇴 승인을 보낸다.
        var markingWafer = ActiveWafers.FirstOrDefault(wafer => wafer.Reject is { MarkArrivalId: not null, IsDischarging: false })
            ?? ActiveWafers.FirstOrDefault(wafer => wafer.Reject?.MarkArrivalId is not null);
        var interruptedFeed = IsInterruptedFeed(Wafer) ? Wafer : null;
        var recoveryWafer = markingWafer ?? interruptedFeed;
        var priorAlarm = _alarmBeforeSoftwareStop;
        if (recoveryWafer is not null && priorAlarm is { Code: "COMM_LOST" or ClampAlarmCode, CycleId: null })
        {
            // 통신이 끊길 때 고정부가 닫혀 있으면 고정부 알람이 남는다. 두 경우 모두 먼저 정리할 원판을 지정한다.
            string detail = $"중단된 원판과 장비의 대기 상태를 확인하세요. 이전 알람({priorAlarm.Code}) · {priorAlarm.Detail}";
            string alarmId = NewId();
            bool clampRecovery = _clampMustRecover || priorAlarm?.Code == ClampAlarmCode;
            _activeAlarm = new(alarmId, clampRecovery ? ClampAlarmCode : SoftwareStopRecoveryAlarm, AlarmLevel.Alarm,
                DateTimeOffset.UtcNow, "정지 뒤 현장 조치 필요", detail, Disc: ObservedDisc(recoveryWafer),
                CycleId: recoveryWafer.CycleId, Location: OperatorWaferLocation(recoveryWafer));
            EmitEvent("ALARM", ObservedDisc(recoveryWafer), detail, level: AlarmLevel.Alarm, alarmId: alarmId,
                cycleId: recoveryWafer.CycleId);
        }
        else
        {
            _activeAlarm = priorAlarm ?? (recoveryNeeded ? new(NewId(),
                _clampMustRecover ? ClampAlarmCode : SoftwareStopRecoveryAlarm, AlarmLevel.Alarm, DateTimeOffset.UtcNow,
                "정지 뒤 현장 조치 필요", "중단된 원판과 장비의 대기 상태를 확인하세요.",
                Disc: recoveryWafer is null ? null : ObservedDisc(recoveryWafer), CycleId: recoveryWafer?.CycleId,
                Location: OperatorWaferLocation(recoveryWafer)) : null);
        }
        _alarmBeforeSoftwareStop = null;
        _softwareStopFeedRecoveryCycle = markingWafer is not null && _activeAlarm?.CycleId == markingWafer.CycleId
            ? interruptedFeed?.CycleId : null;
        SetState(recoveryNeeded ? RunState.Alarm : RunState.Idle);
        Send(LineTopics.Alarms, ActiveAlarms, retain: true);
        EmitEvent("ALARM_CLEARED", detail: "정지 잠금 해제 · 별도 운전 시작 필요", alarmId: reset.StopId);
        Reply(reset.OperatorId, AckStatus.Done);
    }

    private void AdvanceSoftwareStopRecovery()
    {
        if (_state != RunState.Alarm || _softwareStopFeedRecoveryCycle is not { } cycle ||
            _activeAlarm is not { CycleId: { } firstCycle } alarm || firstCycle == cycle ||
            _localMesWriteError is not null || _removalAwaitingStorage.ContainsKey(firstCycle) ||
            ActiveWafers.Any(wafer => wafer.CycleId == firstCycle))
            return;

        if (Wafer is not { } supply || supply.CycleId != cycle || !IsInterruptedFeed(supply))
        {
            _softwareStopFeedRecoveryCycle = null;
            return;
        }

        // 앞 원판의 제거를 확정한 뒤 WPF가 뒤 원판을 별도 건으로 승인할 수 있게 한다.
        string alarmId = NewId();
        const string detail = "마킹 위치 원판을 정리했습니다. 공급 중단 원판과 밀대 상태를 확인하세요.";
        bool keepClampRecovery = alarm.Code == ClampAlarmCode;
        if (keepClampRecovery && _approvedClampAlarmId == alarm.AlarmId)
            _approvedClampAlarmId = alarmId; // 기존 고정부 열림 승인과 R2 레시피 재확인 조건을 유지한다.
        _activeAlarm = new(alarmId, keepClampRecovery ? ClampAlarmCode : SoftwareStopRecoveryAlarm, AlarmLevel.Alarm,
            DateTimeOffset.UtcNow, "공급 중단 원판 확인 필요", detail, Disc: ObservedDisc(supply),
            CycleId: cycle, Location: OperatorWaferLocation(supply));
        _alarmRaisedAt = Stopwatch.GetTimestamp();
        _nextPoll = DateTimeOffset.MinValue;
        Send(LineTopics.Alarms, ActiveAlarms, retain: true);
        EmitEvent("ALARM", ObservedDisc(supply), detail, level: AlarmLevel.Alarm, alarmId: alarmId, cycleId: cycle);
    }

    private void PublishSoftwareStopAlarm()
    {
        if (CurrentSoftwareStop is not { } stop || _activeAlarm is not { Code: SoftwareStopAlarmCode } alarm)
            return;
        var blocks = SoftwareStopBlocks(stop);
        if (_softwareStopReset is not null)
            blocks = [new("STOP_RESET_PENDING", "장치 잠금 해제와 정지 상태를 확인하고 있습니다.")];
        if (alarm.ClearBlockReasons?.SequenceEqual(blocks) == true)
            return;
        _activeAlarm = alarm with { ClearBlockReasons = blocks };
        Send(LineTopics.Alarms, ActiveAlarms, retain: true);
    }
}
