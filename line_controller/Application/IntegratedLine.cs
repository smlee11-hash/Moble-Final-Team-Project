using System.Diagnostics;
using System.Text.Json;
using Moble.LineContracts;

namespace LineController;

internal sealed record LineOutput(string Topic, object Body, bool Retain = false, bool WhileSoftwareStopped = false,
    string? StopResetId = null);

internal sealed partial class IntegratedLine(IIntegratedR2 r2, LineJournal log, string r2Address, MesPendingStore pendingMes,
    Stopwatch processUptime, bool allowConcurrentFeed = false, bool verifyActiveRecipes = true)
{
    private static readonly TimeSpan DeviceReplyLifetime = TimeSpan.FromSeconds(7);
    private static readonly TimeSpan WaferProgressTimeout = TimeSpan.FromSeconds(45);
    private readonly Dictionary<string, CommandAck> _replies = new(StringComparer.Ordinal);
    private readonly Queue<LineCommand> _operatorRequests = new();
    private readonly Dictionary<string, LoadingSlot> _slots = new[] { "A1", "A2", "A3", "A4", "B1", "B2", "B3", "B4" }
        .ToDictionary(id => id, id => new LoadingSlot(id), StringComparer.Ordinal);
    private readonly Dictionary<string, (SlotObservation State, DateTimeOffset ValidUntil)> _camSlots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Id, long Sent)> _polls = new();
    private readonly Dictionary<string, DateTimeOffset> _readyUntil = new();
    private readonly Dictionary<string, DateTimeOffset> _operationalUntil = new();
    private readonly HashSet<string> _acceptedMarkArrivals = new(StringComparer.Ordinal);
    private readonly List<LineOutput> _output = [];
    private readonly Dictionary<string, string> _swapJobs = new();
    private readonly Dictionary<string, DateTimeOffset> _swapStarted = new();
    private readonly HashSet<string> _blockedDocks = new();
    private SequentialWaferController? _sequence;
    private PendingFeed? _pendingFeed;
    private string? _runId;
    private bool _mainOn;
    private bool _mainStopRequired;
    private bool _mainStopUnconfirmed;
    private bool _auxOn;
    private bool _auxStopRequired;
    private bool _auxStopUnconfirmed;
    private bool _penClear;
    private string? _cam1Session;
    private int _lastPassSeq = -1;
    private bool _cam1ZoneEmpty;
    private bool _agvIdle;
    private bool _mesWritable;
    private int? _mesAvailableSpare;
    private DateTimeOffset _nextPoll;
    private DateTimeOffset _cycleProgress;
    private long _eventId;
    private ActiveAlarm? _activeAlarm;
    private string? _pauseId;
    private string? _activeRecorded;
    private string? _inspectionRecorded;
    private string? _markRecorded;
    private long _markRequestedAt;
    private bool _drainPaused;
    private bool _drainCompleted;
    private RunState _state = RunState.Idle;
    private LineStateInfo? _lastPublishedState;

    private sealed record PendingFeed(SingleWaferCycle Wafer, Task<R2Reply> Result)
    {
        public (JsonElement Body, IReadOnlyList<MarkTarget> Targets)? EarlyInspection { get; set; }
    }

    public static readonly string[] InputTopics =
    [
        LineTopics.Command, LineTopics.CommandResultRequest,
        "line/r3/reply", "line/r3/event", "line/r4/reply", "line/r4/event",
        "line/r5/reply", "line/r5/event", "mes/line/reply", "mes/line/event/result", MesDiscCommandTopic, MesLotTopic,
        DockAccessRequestTopic, MesLotActivateResultTopic,
    ];

    private LineStateInfo State
    {
        get
        {
            string? reason = RunHoldReason() ?? SupplySlotWaitReason();
            string? startLotReason = StartLotBlockReason();
            return new(_state, _mode, _appliedLot?.RecipeName ?? "", _appliedLot?.RecipeVersion ?? 0,
                _appliedLot?.Number ?? "", Math.Floor(processUptime.Elapsed.TotalSeconds), _nextLotNumber,
                RunHold: reason is not null, RunHoldReason: reason, MesStorage: StorageStatus(),
                DrainCompleted: _drainCompleted,
                RestartRecovery: _restartRecovery ?? _lotRecovery?.OperatorClearanceRequest,
                StartLotAllowed: startLotReason is null, StartLotBlockReason: startLotReason);
        }
    }

    public LineStateInfo InitialStateForPublish()
    {
        ResetActiveRecipeObservations();
        var state = State;
        _lastPublishedState = state with { UptimeSec = 0 };
        return state;
    }
    public ActiveAlarm[] ActiveAlarms => _activeAlarm is { } alarm ? [alarm] : [];
    public bool HasPendingOperator => _operatorRequests.Count > 0;
    private SingleWaferCycle? Wafer => _sequence?.ActiveCycle;
    private SingleWaferCycle? _auxiliaryWafer;
    private DateTimeOffset _auxiliaryProgress;
    private IEnumerable<SingleWaferCycle> ActiveWafers =>
        new[] { _auxiliaryWafer, _palletWafer, Wafer }.OfType<SingleWaferCycle>().Where(wafer => !wafer.Completed);
    private bool HasActiveWafer => ActiveWafers.Any();
    private SingleWaferCycle? MarkingWafer => _auxiliaryWafer ?? Wafer;

    public IReadOnlyList<LineOutput> Receive(string topic, byte[] payload, long receivedAt, CancellationToken token) => Process(() =>
    {
        using var document = JsonDocument.Parse(payload);
        JsonElement body = document.RootElement;
        if (body.ValueKind != JsonValueKind.Object)
            return;
        log.Write("receive", new { topic, body });
        if (topic == LineTopics.Command)
            HandleOperator(body, receivedAt);
        else if (topic == MesDiscCommandTopic)
            HandleMesDiscCommand(body);
        else if (topic == MesLotTopic)
            ReceiveMesLot(body);
        else if (topic == DockAccessRequestTopic)
            ReportDockAccess(body);
        else if (topic == LineTopics.CommandResultRequest)
        {
            if (body.Str("cmdId") is { } id)
            {
                var previous = _replies.GetValueOrDefault(id);
                Send(LineTopics.CommandResult, new CommandResult(id, previous is not null, previous?.Status,
                    previous?.Reason, previous?.Result));
            }
        }
        else
            ReportDevice(topic, body, receivedAt, token);
    }, token);

    public IReadOnlyList<LineOutput> Tick(CancellationToken token)
    {
        if (CurrentSoftwareStop is not null)
            return Process(() =>
            {
                if (_operatorRequests.TryDequeue(out var pending))
                    ExecuteOperator(pending, token);
                PollSoftwareStop(token);
            }, token, advance: false);
        if (_pendingFeed is { Result.IsCompleted: true })
            return Process(() => CompleteFeed(token), token);
        if (_pendingPusherRecovery is { Result.IsCompleted: true })
            return Process(() => CompletePusherRecovery(token), token, advance: false);
        if (_clampMotion is { CanReadResult: true })
            return Process(() => CompleteClampMotion(token), token);
        if (_manualDeviceCommand is { UsbResult.IsCompleted: true })
            return Process(() => CompleteManualPusher(token), token, advance: false);
        // RUN 완료를 먼저 발행할 수 있도록 다음 FEED는 별도 처리 차례로 넘긴다.
        if (_operatorRequests.TryDequeue(out var command))
            return Process(() => ExecuteOperator(command, token), token, advance: false);
        return Process(() => Poll(token), token);
    }

    private IReadOnlyList<LineOutput> Process(Action operation, CancellationToken token, bool advance = true)
    {
        _output.Clear();
        try
        {
            ApplySoftwareStop();
            operation();
            ApplySoftwareStop();
            InvalidateRobotSlots();
            UpdateMesStorageFlags(DateTimeOffset.UtcNow);
            if (!StopForMesWriteFailure(token) && advance && !HasPendingOperator)
                Advance(token);
            StopForMesWriteFailure(token);
            UpdateMesStorageFlags(DateTimeOffset.UtcNow);
            UpdateLineClearance();
            if (CurrentSoftwareStop is null)
            {
                CheckIdleClamp(token);
                RenewClampAlarmAfterLoss();
                CheckClampPenApproval();
                AdvanceInterruptedFeedRecovery();
                TryClearOperatorAlarm(token);
            }
            PublishSoftwareStopAlarm();
            UpdateInspectionDisplay(token);
        }
        catch (JsonException error)
        {
            log.Write("invalid-message", error.Message);
        }
        catch (Exception error) when (error is IOException or TimeoutException or InvalidDataException or InvalidOperationException
            or UnauthorizedAccessException)
        {
            Alarm(error.Message, token, error is ClampPositionException ? ClampAlarmCode : "R1_FAULT");
        }
        PublishState();
        PublishDiscPositions();
        PublishCounters();
        PublishPallets();
        PublishEquipment();
        FlushCounterCheckpoint();
        return _output.ToArray();
    }

    private void HandleOperator(JsonElement body, long receivedAt)
    {
        var command = body.Deserialize<LineCommand>(LineMessageJson.Options);
        if (command?.CmdId is not { Length: > 0 } id)
            return;
        if (_replies.TryGetValue(id, out var previous))
        {
            Send(LineTopics.CommandAck, previous);
            return;
        }
        if (command.Ts is null || string.IsNullOrWhiteSpace(command.User) || string.IsNullOrWhiteSpace(command.Cmd))
        {
            Reply(id, AckStatus.Err, "운전 요청에 ts, user, cmd가 필요합니다.");
            return;
        }
        if (receivedAt <= _stopClearedAt && _stopClearedAt != 0)
        {
            Reply(id, AckStatus.Err, "정지 전에 접수된 요청입니다. 현재 화면에서 다시 요청하세요.");
            return;
        }
        if (CurrentSoftwareStop is not null && command.Cmd is not ("ALARM_ACK" or "CONFIRM_SOFTWARE_STOP"))
        {
            Reply(id, AckStatus.Err, "소프트웨어 운전 정지 상태입니다. 현장에서 확인한 뒤 잠금을 해제하세요.");
            return;
        }

        Reply(id, AckStatus.Ack);
        _operatorRequests.Enqueue(command);
    }

    private void ExecuteOperator(LineCommand command, CancellationToken token)
    {
        string id = command.CmdId!;
        try
        {
            if (CurrentSoftwareStop is not null && command.Cmd is not ("ALARM_ACK" or "CONFIRM_SOFTWARE_STOP"))
            {
                Reply(id, AckStatus.Err, "소프트웨어 운전 정지로 요청을 중단했습니다.");
                return;
            }
            switch (command.Cmd)
            {
                case "RUN":
                    Start(id, token);
                    break;
                case "START_LOT":
                    StartLot(id, command.Args?.GetValueOrDefault("lotNo"));
                    break;
                case "CONFIRM_SOFTWARE_STOP" when CurrentSoftwareStop is not null:
                    ConfirmSoftwareStop(command, token);
                    break;
                case "DRAIN" when _state == RunState.Running && _discHold is null:
                    _sequence!.TryBeginDrain();
                    SetState(RunState.Draining);
                    Reply(id, AckStatus.Done);
                    break;
                case "PAUSE" when _state is RunState.Running or RunState.Draining && !_drainPaused && _discHold is null:
                    // 진행 중인 한 장을 처리한 뒤 정지한다. 그동안 새 공급은 차단한다.
                    _sequence!.TryBeginDrain();
                    _pauseId = id;
                    _drainPaused = true;
                    SetState(RunState.Draining);
                    break;
                case "ALARM_ACK":
                case "MAG_REFILLED":
                case "BIN_EMPTIED":
                case "DISC_REMOVED":
                case "CONFIRM_AUX_CLAMP_OPEN":
                case "CONFIRM_AUX_DISCHARGE":
                case "CONFIRM_RESTART_RECOVERY":
                case "SET_MODE":
                case "MANUAL":
                    ExecuteOperatorService(command, token);
                    break;
                default:
                    Reply(id, AckStatus.Err, "현재 상태에서 실행할 수 없는 명령입니다.");
                    break;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (_replies.GetValueOrDefault(id)?.Status == AckStatus.Ack)
                Reply(id, AckStatus.Err, "처리 중 MQTT 연결이 끊겼습니다. 장비의 현재 상태를 확인하세요.");
            throw;
        }
        catch (Exception error) when (error is IOException or TimeoutException or InvalidDataException or InvalidOperationException
            or UnauthorizedAccessException)
        {
            Reply(id, AckStatus.Err, error.Message);
            Alarm(error.Message, token, error is ClampPositionException ? ClampAlarmCode : "R1_FAULT");
        }
    }

    private void Start(string id, CancellationToken token)
    {
        if (_mode != ControlMode.Auto)
        {
            Reply(id, AckStatus.Err, "자동 모드로 전환한 뒤 운전을 시작하세요.");
            return;
        }
        if (RunHoldReason() is { } holdReason)
        {
            Reply(id, AckStatus.Err, holdReason);
            return;
        }
        if (_state != RunState.Draining && StorageFeedHoldReason is { } storageReason)
        {
            Reply(id, AckStatus.Err, storageReason);
            return;
        }
        if (_appliedLot is null)
        {
            Reply(id, AckStatus.Err, "로트 없음 — MES에서 로트를 만드세요");
            return;
        }
        if (LotChangePending)
        {
            Reply(id, AckStatus.Err, "로트가 변경됐습니다. 라인을 비우고 정지한 뒤 다시 시작하세요.");
            return;
        }
        if (RunStateHoldReason() is { } stateReason)
        {
            Reply(id, AckStatus.Err, stateReason);
            return;
        }

        if (_state == RunState.Draining)
        {
            if (DrainingDeviceHoldReason(token) is { } drainingReason)
            {
                Reply(id, AckStatus.Err, drainingReason);
                return;
            }
            if (ActiveRecipeHoldReason() is { } changedRecipe)
            {
                Reply(id, AckStatus.Err, changedRecipe);
                return;
            }
            if (!_sequence!.TryCancelDrain(true))
            {
                Reply(id, AckStatus.Err, "정지 처리 중입니다. 정지 상태를 확인한 뒤 다시 요청하세요.");
                return;
            }
        }
        else
        {
            if (StoppedDeviceHoldReason(token) is { } deviceReason)
            {
                Reply(id, AckStatus.Err, deviceReason);
                return;
            }
            if (RestoreActiveBeltSpeed(token) is { } restoreReason)
            {
                Reply(id, AckStatus.Err, restoreReason);
                return;
            }
            if (ActiveRecipeHoldReason() is { } changedRecipe)
            {
                Reply(id, AckStatus.Err, changedRecipe);
                return;
            }
            if (_recheckAtAuxEntry is { Completed: false } && _r2Observed?.AuxLoadOccupied != true)
            {
                Reply(id, AckStatus.Err, "보조 벨트 투입부의 재검 원판을 시작 IR로 다시 확인하세요.");
                return;
            }
            RequireOpenClamp(LatestClampState);
            Belt("MAIN", true, NewId(), token);
            StartCounterRun();
            if (!_resumeAfterRecheck)
            {
                _sequence = new SequentialWaferController(NewId());
                _pickupClearance = null;
                _pickupFeedWait = null;
            }
            else
                _cycleProgress = _auxiliaryProgress = _palletProgress = DateTimeOffset.UtcNow;
            _resumeAfterRecheck = false;
            _recheckAtAuxEntry = null;
        }

        SetState(RunState.Running);
        Reply(id, AckStatus.Done);
    }

    private void Advance(CancellationToken token)
    {
        if (CurrentSoftwareStop is not null)
            return;
        if (_state == RunState.Alarm)
            RecordFinishedDuringDeviceStop();
        if (_state is not (RunState.Running or RunState.Draining))
            return;
        if (R5Unhealthy)
        {
            Alarm(R5UnhealthyReason, token, R5UnhealthyAlarm);
            return;
        }
        if (MarkingWafer is { } marking && AuxMarkArrivalExpired(marking, Stopwatch.GetTimestamp()))
        {
            const string reason = "보조 벨트 구동 확인 후 10초 안에 CAM2 마킹 위치 도착을 확인하지 못했습니다.";
            Alarm(reason, token, AuxMarkArrivalTimeoutAlarm, auxiliaryFirst: true, affectedWafer: marking);
            return;
        }
        if (!_lotRecipeUnconfirmed && ActiveRecipeHoldReason() is { } recipeReason)
        {
            Alarm(recipeReason, token, "ACTIVE_RECIPE_UNCONFIRMED");
            return;
        }
        if (!Operational("r3") || !Operational("r5"))
        {
            Alarm("필수 장비의 정상 상태를 확인할 수 없어 작업을 보류했습니다.", token,
                !Operational("r3") ? "CAM1_STALE" : "COMM_LOST");
            return;
        }

        if (RobotFault() is { } robotFault)
        {
            // R4의 DONE 뒤 CAM3 적재 확인이 끊긴 경우에도 기존 [원판 뺌]으로 복구할 수 있게 한다.
            // 예약 해제는 작업자 요청과 정지·비움 확인을 모두 받은 뒤에만 진행한다.
            if (robotFault.Code == "R4_UNHEALTHY")
                (_palletWafer ?? Wafer)?.ReportPlacementVerificationInterrupted();
            Alarm(robotFault.Reason, token, robotFault.Code, affectedWafer: WaferForRobotCommand(_activeRobotCommand));
            return;
        }

        // 재검 요청 중에도 두 카메라가 서로 다른 번호를 읽으면 우선 정지한다. 기존 검사·도착 시간 대기는 유지한다.
        if (Wafer is { Completed: false } tracked && (_discHold is null || tracked.HasConflictingDiscNumbers) &&
            CheckCameraProgress(tracked, Stopwatch.GetTimestamp(), token))
            return;

        if (_discHold is { } hold)
        {
            AdvanceDiscRecheck(hold, token);
            return;
        }

        if (!AdvancePalletTransfer(token))
            return;
        if (_auxiliaryWafer is { } auxiliary)
        {
            if (!AdvanceTrackedWafer(auxiliary, _auxiliaryProgress, token))
                return;
            if (auxiliary.Completed)
            {
                RecordWaferCompletion(auxiliary);
                _auxiliaryWafer = null;
                if (_localMesWriteError is not null)
                    return;
            }
        }
        if (Wafer is { Completed: false } wafer)
        {
            if (allowConcurrentFeed && WaitingForEarlierWafer(wafer))
                _cycleProgress = DateTimeOffset.UtcNow;
            if (!AdvanceTrackedWafer(wafer, _cycleProgress, token))
                return;
        }

        if (Wafer is { Completed: true } completed && _activeRecorded != completed.CycleId)
        {
            _activeRecorded = completed.CycleId;
            RecordWaferCompletion(completed);
        }

        TransferClearPickupForOverlap();

        // 만재 직후 반대편에 새 빈 칸이 보이면 공급기가 대기 중이어도 그 도크로 전환한다.
        // 교체 완료가 먼저 와도 방금 비운 팔레트로 바로 되돌아가지 않는다.
        if (_loadingDock is { } currentDock && DockIsFull(currentDock) && FindFeedSlot() is { } nextSlot)
            SelectLoadingDock(nextSlot);

        RequestSwaps();
        if (_state == RunState.Draining)
        {
            if (_auxiliaryWafer is null && _palletWafer is null && _activeRobotCommand is null &&
                _sequence!.TryRequestDrainStop(!_auxOn) is { } id)
            {
                Belt("MAIN", false, id, token);
                if (_sequence.ReportDrainStop(id, false) == DrainStopResult.Drained)
                {
                    _controlledStop = true;
                    _clearanceBoundary = Stopwatch.GetTimestamp();
                    _nextPoll = DateTimeOffset.MinValue;
                    // WPF가 재접속해도 DRAIN 완료를 알 수 있도록 정지 상태와 함께 먼저 발행한다.
                    // PAUSE는 같은 정지 흐름을 사용하지만 비우기 완료로 표시하지 않는다.
                    if (!_drainPaused)
                        CloseCounterRun();
                    _drainCompleted = !_drainPaused;
                    SetState(_drainPaused ? RunState.Paused : RunState.Idle);
                    if (_pauseId is { } pause)
                        Reply(pause, AckStatus.Done);
                    else
                        EmitEvent("DRAIN_DONE");
                    _pauseId = null;
                    _drainPaused = false;
                }
            }
            return;
        }

        TryFeed(token);
    }

    private bool AdvanceTrackedWafer(SingleWaferCycle wafer, DateTimeOffset progress, CancellationToken token)
    {
        // CAM1·CAM3는 각자의 신호부터 제한 시간을 센다. 공급·이송·보조 벨트의 감시는 별도다.
        if (wafer == Wafer && wafer.FeedCompleted && (wafer.Inspection is null || wafer.Arrival is null))
            return true;
        if (!wafer.Completed && DateTimeOffset.UtcNow - progress > WaferProgressTimeout)
        {
            wafer.ReportPlacementVerificationInterrupted();
            // 4차 ②: 원 DONE 뒤 NG 인계(RELEASED·CLEAR_AUX)를 기다리다 시간 초과한 경우만 보조 벨트 복구로 분류한다.
            // 확인된 제거 뒤 알람이 풀리게 한다. 그 밖의 시간 초과 분류는 그대로다.
            bool handoffTimedOut = wafer.Reject is { RobotHandoffComplete: false } && _slotVerifyWait?.Wafer == wafer;
            string code = wafer.Reject?.IsDischarging == true ? AuxDischargeUnconfirmed :
                wafer.Reject is not null && (wafer.Reject.RobotHandoffComplete || handoffTimedOut) ? AuxRecoveryRequired :
                wafer.Pickup is not null ? "R4_PICK_FAILED" : "R1_FAULT";
            Alarm("현재 원판의 처리 결과를 제한 시간 안에 확인하지 못했습니다.", token, code,
                auxiliaryFirst: wafer.Reject is not null, affectedWafer: wafer);
            return false;
        }
        if (!wafer.Completed)
            AdvanceWafer(wafer, token);
        return true;
    }

    private void RecordWaferCompletion(SingleWaferCycle completed)
    {
        var outcome = completed.Removed ? "REMOVED" :
            completed.LoadingCompleted ? "LOADED" : completed.Reject?.Outcome.ToString().ToUpperInvariant() ?? "REMOVED";
        int? disc = completed.Inspection?.DiscNo ?? completed.Arrival?.DiscNo;
        if (completed.Pickup is { } pick && completed.LoadingCompleted)
        {
            var angle = _slots[pick.Slot].Angle;
            // R4 복귀와 CAM3의 실제 점유 확인이 모두 끝난 칸을 MES 팔레트 이력에 반영한다.
            RecordMes("SLOT_VERIFIED", completed, new { equip = "robot", dock = pick.Slot[..1], slot = pick.Slot,
                occupied = true, angleResult = angle.ToString().ToUpperInvariant() });
            _lastLoadAngle = angle;
            string detail = angle switch
            {
                SlotAngle.Ok => "방향 정상",
                SlotAngle.Ng => "방향 이상",
                _ => "방향 미확인",
            };
            EmitEvent("PLACED", disc, detail, to: $"팔레트 {pick.Slot[..1]}-{pick.Slot[1..]}");
        }
        if (completed.Reject is { Completed: true } reject)
        {
            if (_ngExitWatch?.Wafer == completed)
            {
                _ngExitWatch = null;
                if (!HasOtherAuxiliaryWafer(completed))
                {
                    _auxMarkOccupied = false;
                    _auxEmptyAt = Stopwatch.GetTimestamp();
                }
            }
            RecordAuxEmpty(completed);
            _binEmptyReported = false;
            _binConfirmed = true;
            EmitEvent("BINNED", disc, reject.OutcomeDetail);
        }
        RecordMes("DISC_COMPLETED", completed, new { outcome });
        RecordClearanceCompletion(completed);
        CompleteMesDiscCommands(completed);
    }

    private void RecordWaferProgress(SingleWaferCycle wafer)
    {
        if (wafer == _auxiliaryWafer)
            _auxiliaryProgress = DateTimeOffset.UtcNow;
        else
            _cycleProgress = DateTimeOffset.UtcNow;
    }

    private bool CanCheckSupplySlot =>
        _state == RunState.Running && Wafer is not { Completed: false } &&
        CanSupplyAfterPickup() &&
        _pendingFeed is null && _appliedLot is not null && !LotChangePending &&
        Ready("r3") && _cam1ZoneEmpty && _cam1Session is not null && _lastPassSeq >= 0;

    private LoadingSlot? FindFeedSlot()
    {
        var allowedDuringTransfer = _nextSlotObservationExpires > DateTimeOffset.UtcNow && CanUsePickupSlotCandidate()
            ? _nextSlotDuringTransfer : null;
        var available = _slots.Values.Where(candidate => AvailableFeedSlot(candidate) &&
            (IsCamSlotEmpty(candidate.SlotId) || candidate == allowedDuringTransfer));
        // 사용 도크가 잠깐 가려져도 반대편으로 이동하지 않는다. 실제 만재에서만 전환한다.
        if (_loadingDock is not { } dock)
            return available.FirstOrDefault();
        return available.FirstOrDefault(slot => slot.SlotId.StartsWith(dock, StringComparison.Ordinal)) ??
            (DockIsFull(dock) ? available.FirstOrDefault(slot => !slot.SlotId.StartsWith(dock, StringComparison.Ordinal)) : null);
    }

    private string? SupplySlotWaitReason()
    {
        // WPF 표시용이다. 공급에 쓰는 칸과 같은 후보를 검사하고, 기존 알람이나 운전 시작 판단은 그대로 둔다.
        if (!CanCheckSupplySlot || FindFeedSlot() is not null)
            return null;
        string current = _loadingDock is { } dock ? $" · 현재 적재 도크 {dock}" : "";
        return $"새 원판 공급 대기{current} · {DockSupplyWaitReason("A")} · {DockSupplyWaitReason("B")}";
    }

    private string DockSupplyWaitReason(string dock)
    {
        if (_blockedDocks.Contains(dock))
            return $"{dock} 교환 중";
        var states = _slots.Keys.Where(slot => slot.StartsWith(dock, StringComparison.Ordinal)).Select(CamSlotState).ToArray();
        if (DockIsFull(dock) || states.All(state => state == SlotObservation.Occupied))
            return $"{dock} 만재";
        if (_slots.Values.Any(slot => slot.SlotId.StartsWith(dock, StringComparison.Ordinal) &&
            AvailableFeedSlot(slot) && IsCamSlotEmpty(slot.SlotId)))
            return $"{dock} 빈 칸 확인";
        if (states.Any(state => state == SlotObservation.Unknown))
            return $"{dock} 인식 미확인";
        return $"{dock} 사용 가능한 칸 없음";
    }

    private void TryFeed(CancellationToken token)
    {
        if (!CanCheckSupplySlot || _appliedLot is not { } lot || _cam1Session is not { } session)
        {
            if (_pickupClearance is not null && _state == RunState.Running)
                LogPickupFeedWait(PickupSupplyWaitReason());
            return;
        }
        if (FindFeedSlot() is null)
        {
            LogPickupFeedWait(SupplySlotWaitReason());
            return;
        }
        ObserveStorageVolume();
        UpdateMesStorageFlags(DateTimeOffset.UtcNow);
        if (StorageFeedHoldReason is { } storageHold)
        {
            LogPickupFeedWait(storageHold);
            return;
        }
        var r2State = ObserveR2(token);
        if (ActiveRecipeHoldReason() is { } recipeReason)
        {
            Alarm(recipeReason, token, "ACTIVE_RECIPE_UNCONFIRMED");
            return;
        }
        if (_state != RunState.Running || CurrentSoftwareStop is not null)
            return;
        var pickupEvidence = PickupSupplyEvidence();
        if (_pickupClearance is not null && pickupEvidence is null)
        {
            LogPickupFeedWait("현재 픽업의 ABOVE 또는 CAM3 받침 비움 확인 대기");
            return;
        }
        if (r2State.MainPulseOutput != true || !r2State.FeederReady)
        {
            LogPickupFeedWait("주 벨트 구동 또는 공급기 대기 미확인");
            return;
        }
        if (FindFeedSlot() is not { } slot)
        {
            LogPickupFeedWait(SupplySlotWaitReason());
            return;
        }
        SelectLoadingDock(slot);
        // R2에 FEED를 보내기 전에 이 원판의 로트와 레시피를 고정한다. MES가 이후 바뀌어도 같은 원판에는 기존 값을 쓴다.
        if (_sequence!.TryRequestNextFeed(r2State.MainPulseOutput == true, r2State.FeederReady,
                session, _lastPassSeq, slot, new WaferLot(lot.Number, lot.RecipeVersion, lot.Recipe.Int("id"))) is not { } next)
            return;

        _cam1ZoneEmpty = false;
        _lastFeedFailure = null;
        _cycleProgress = DateTimeOffset.UtcNow;
        BeforeWaferMotion(next.CycleId, lot.Number);
        try
        {
            if (_pickupClearance is { } pickup && pickupEvidence is { } evidence)
                log.Write("pickup-supply-request", new { pickup.CycleId, cmdId = pickup.CommandId, feedId = next.FeedCmdId,
                    basis = evidence.Basis, elapsedMs = Stopwatch.GetElapsedTime(evidence.Observation.ReceivedAt).TotalMilliseconds });
            _pickupClearance = null;
            _pickupFeedWait = null;
            log.Write("r2-request", new { id = next.FeedCmdId, command = "FEED", next.CycleId, slot = slot.SlotId });
            // 실물 FEED의 복귀 대기 중에도 R3·R5 상태와 WPF 명령을 기존 처리 루프에서 받는다.
            _pendingFeed = new(next, r2.ExecuteAsync(next.FeedCmdId, "FEED", token));
        }
        catch (Exception e) when (e is IOException or TimeoutException or InvalidOperationException or InvalidDataException
            or UnauthorizedAccessException)
        {
            ReportFeedFailure(e, token);
            return;
        }
        // 모의 공급은 즉시 끝날 수 있다. 실물 결과는 다음 처리 차례에 같은 원판에만 적용한다.
        CompleteFeed(token);
    }

    private void CompleteFeed(CancellationToken token)
    {
        if (_pendingFeed is not { Result.IsCompleted: true } feed)
            return;
        _pendingFeed = null;
        R2Reply result;
        try
        {
            result = feed.Result.GetAwaiter().GetResult();
            log.Write("r2-reply", result);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // MQTT가 끊긴 세션에서 기다리던 공급이다. 같은 FEED를 보내지 않고 원래 건을 장비 상태와 대조한다.
            RecoverInterruptedFeed(feed, token);
            return;
        }
        catch (Exception e) when (e is IOException or TimeoutException or InvalidOperationException or InvalidDataException
            or UnauthorizedAccessException)
        {
            if (ReferenceEquals(Wafer, feed.Wafer) && !feed.Wafer.Completed)
            {
                ReportFeedFailure(e, token);
                PublishEarlyInspection(feed);
            }
            return;
        }

        ApplyFeedResult(feed, result, token);
    }

    private void ApplyFeedResult(PendingFeed feed, R2Reply result, CancellationToken token)
    {
        if (!ReferenceEquals(Wafer, feed.Wafer) || feed.Wafer.Completed)
            return;
        var next = feed.Wafer;
        if (result.ExitPassed == true)
        {
            next.ReportFeedExit(next.FeedCmdId, Stopwatch.GetTimestamp());
            log.Write("exit-ir", new { next.CycleId, next.FeedCmdId });
            // R2 출구 IR 통과 시점에는 원판 번호를 모른다. 투입 수를 먼저 기록하고 검사 결과를 같은 cycleId로 연결한다.
            RecordMes("EXIT_IR", next, new { equip = "feeder", value = 1 });
            CountInput(next);
        }
        var returned = result.ReturnState switch
        {
            "CONFIRMED" => PusherReturn.Confirmed,
            "ESTIMATED" => PusherReturn.Estimated,
            _ => PusherReturn.Unknown,
        };
        next.ReportFeedDone(next.FeedCmdId, result.ExitPassed == true, result.PusherOutput != false, returned);
        if (!next.FeedCompleted)
            AlarmOnFeedFailure(result.Fault ?? "R2 IR 통과·복귀·밀대 출력 상태를 확인하지 못했습니다.", token);
        PublishEarlyInspection(feed);
    }

    private void PublishEarlyInspection(PendingFeed feed)
    {
        if (feed.EarlyInspection is { } inspection)
            PublishInspection(feed.Wafer, inspection.Body, inspection.Targets);
    }

    private void Poll(CancellationToken token)
    {
        if (CurrentSoftwareStop is not null)
        {
            PollSoftwareStop(token);
            return;
        }
        ExpireSnapTest();
        ExpireManualDeviceCommand();
        ExpireLotStartClearance();
        CheckLotStartTimeout();
        CheckPreviousRecipeRestoreTimeout();
        CheckActiveRecipeTimeout();
        PollRestoredSwap();
        var now = DateTimeOffset.UtcNow;
        if (now < _nextPoll)
            return;
        _nextPoll = now.AddSeconds(2);
        PollR2Equipment(token);
        if (CurrentSoftwareStop is not null)
            return;
        PollRobotRecovery();
        PollLotRecovery();
        PollPreviousRecipeRestore(token);
        PollActiveRecipe(token);
        foreach (string device in new[] { "r3", "r4", "r5", "mes" })
        {
            // 착수 전용 CAM1 조회는 답이 올 때까지 일반 주기 조회가 덮어쓰지 않는다.
            if (device != "r3" || _lotStartClearance is null)
                RequestDeviceState(device);
        }
        PollMesStorage(now);
        foreach (var pair in _swapStarted.ToArray())
        {
            if (now - pair.Value < TimeSpan.FromSeconds(60))
                continue;
            _swapStarted.Remove(pair.Key);
            if (_dockReservation is { ManualOperatorId: { } operatorId } dock && dock.Dock == pair.Key)
            {
                CompleteManualSwap(operatorId, "AGV 수동 교환 완료가 미확인입니다. 같은 작업의 상태를 확인합니다.");
                _restoredSwapQuery = new(0, 0);
            }
            log.Write("swap-unconfirmed", new { dock = pair.Key });
        }
    }

    private string RequestDeviceState(string device)
    {
        string id = NewId();
        _polls[device] = (id, Stopwatch.GetTimestamp());
        Send($"line/{device}/cmd", new { cmdId = id, cmd = "STATE?" }, whileSoftwareStopped: true);
        return id;
    }

    private bool Ready(string device) =>
        _readyUntil.TryGetValue(device, out var until) && until > DateTimeOffset.UtcNow;

    private bool Operational(string device) =>
        _operationalUntil.TryGetValue(device, out var until) && until > DateTimeOffset.UtcNow;

    private SlotObservation CamSlotState(string slot) =>
        _camSlots.TryGetValue(slot, out var observation) && observation.ValidUntil > DateTimeOffset.UtcNow
            ? observation.State : SlotObservation.Unknown;

    private bool IsCamSlotEmpty(string slot) => CamSlotState(slot) == SlotObservation.Empty;

    private void Belt(string belt, bool run, string id, CancellationToken token, bool requireStopReply = false)
    {
        if (run)
        {
            if (CurrentSoftwareStop is not null)
                throw new InvalidOperationException("소프트웨어 운전 정지 상태입니다.");
            if (belt == "AUX" && UseAuxClamp)
                RequireOpenClamp(ObserveClampState(token));
            BeforeWaferMotion();
            if (belt == "MAIN") _mainStopRequired = true;
            else _auxStopRequired = true;
            R2Command(id, $"{belt}_RUN", token).RequireBelt(belt, true);
            if (belt == "MAIN") _mainOn = true;
            else _auxOn = true;
            RecordBeltEquipment(belt, true);
            return;
        }

        StopBelt(belt, id, token, recordRequest: true, requireStopReply);
    }

    private void StopBelt(string belt, string id, CancellationToken token, bool recordRequest, bool requireStopReply = false)
    {
        if (belt == "MAIN") _mainStopRequired = _mainStopUnconfirmed = true;
        else _auxStopRequired = _auxStopUnconfirmed = true;
        try
        {
            // 알람·종료 정지는 파일 기록에 실패해도 명령부터 보낸다.
            var reply = recordRequest ? R2Command(id, $"{belt}_STOP", token) : r2.Execute(id, $"{belt}_STOP", token);
            reply.RequireBelt(belt, false);
            ConfirmBeltStopped(belt);
        }
        catch (Exception error) when (error is TimeoutException or InvalidDataException or IOException or InvalidOperationException
            or UnauthorizedAccessException)
        {
            RecordBeltEquipment(belt, null);
            log.Write("r2-stop-unconfirmed", new { belt, id, error = error.Message });
            // STOP을 보낸 뒤 새로 요청한 STATE?에서 해당 출력이 꺼졌다고 확인될 때만 정지로 인정한다.
            PollR2Equipment(token, alarmOnDisconnect: false);
            if (requireStopReply)
                throw new ClampPositionException("마킹 위치에서 보조 벨트의 정지 명령 완료 응답을 확인하지 못했습니다.");
            if (belt == "MAIN" ? _mainStopUnconfirmed : _auxStopUnconfirmed)
                throw;
        }
    }

    private void ConfirmBeltStopped(string belt)
    {
        if (belt == "MAIN") _mainOn = _mainStopRequired = _mainStopUnconfirmed = false;
        else _auxOn = _auxStopRequired = _auxStopUnconfirmed = false;
        RecordBeltEquipment(belt, false);
    }

    private R2Reply R2Command(string id, string command, CancellationToken token)
    {
        log.Write("r2-request", new { id, command });
        var reply = r2.Execute(id, command, token);
        log.Write("r2-reply", reply);
        return reply;
    }

    public void StopOutputs(bool auxiliaryFirst = false)
    {
        // 고정부 정지와 벨트 정지를 같은 USB 연결에 연달아 넣고, 각 정지 결과를 따로 확인한다.
        var clampStop = StopPendingClamp();
        var main = ("MAIN", _mainStopRequired);
        var auxiliary = ("AUX", _auxStopRequired);
        foreach (var (belt, needsStop) in auxiliaryFirst ? new[] { auxiliary, main } : new[] { main, auxiliary })
        {
            if (!needsStop) continue;
            try
            {
                // MQTT가 끊겨도 USB가 연결돼 있으면 R2 정지를 시도한다.
                StopBelt(belt, NewId(), CancellationToken.None, recordRequest: false);
            }
            catch (Exception error)
            {
                RecordBeltEquipment(belt, null);
                Console.Error.WriteLine($"R2 {belt} 정지 미확인 · {error.Message}");
            }
        }
        if (clampStop is { } stop)
        {
            try
            {
                var reply = stop.Result.GetAwaiter().GetResult();
                log.Write("r2-request", new { id = stop.Id, command = "AUX_CLAMP_STOP" });
                log.Write("r2-reply", reply);
            }
            catch (Exception error) when (IsClampTransportError(error))
            {
                log.Write("aux-clamp-stop-unconfirmed", new { stop.Id, error = error.Message });
            }
            if (stop.OperatorCmdId is { } approval)
                Reply(approval, AckStatus.Err, "고정부 열기 결과를 확인하지 못했습니다. 정지 상태를 확인하세요.");
        }
    }

    private void Alarm(string reason, CancellationToken token, string code = "R1_FAULT",
        bool auxiliaryFirst = false, SingleWaferCycle? affectedWafer = null)
    {
        token.ThrowIfCancellationRequested();
        if (_state == RunState.Alarm || CurrentSoftwareStop is not null) return;
        bool clampRecovery = code == ClampAlarmCode || _clampHoldingWafer || _clampMotion is not null;
        if (_clampHoldingWafer || _clampMotion is not null)
            _clampMustRecover = true;
        // 기록 장치에 오류가 있어도 상태 발행과 로그 기록보다 먼저 실제 벨트 정지를 시도한다.
        StopOutputs(auxiliaryFirst);
        if (_pauseId is { } id) Reply(id, AckStatus.Err, reason);
        _pauseId = null;
        // R1-36: 알람으로 끝난 일시정지는 대기 표시도 지운다. 남으면 [운전]이 내부 상태로 계속 거부된다.
        _drainPaused = false;
        _alarmRaisedAt = Stopwatch.GetTimestamp();
        _nextPoll = DateTimeOffset.MinValue;
        SetState(RunState.Alarm);
        // 원인이 해소되기 전에는 WPF가 다시 연결해도 같은 활성 알람을 받는다.
        string alarmId = NewId();
        var candidates = ActiveOperatorWafers();
        var affected = affectedWafer ?? (candidates.Length == 1 ? candidates[0] : null);
        if (clampRecovery && code == FeedFaultAlarm &&
            MarkingWafer is { Completed: false, Reject: not null } atClamp && atClamp != Wafer)
            affected = atClamp; // 고정부에 남은 앞 원판부터 작업자가 정리한다.
        if (affected is { } first && SupportsAutomaticAlarmClear(clampRecovery ? ClampAlarmCode : code))
            QueueInterruptedFeedRecovery(first.CycleId, afterSoftwareStop: false);
        // R2·R5나 레시피 오류 중에도 정상 연결된 R4의 원래 결과는 기존 경로로 받는다.
        if (code is "R4_RESULT_TIMEOUT" or "R4_COMMAND_MISMATCH" or "R4_UNHEALTHY" ||
            code == "COMM_LOST" && RobotFault() is not null)
            BeginRobotRecovery();
        BeginPendingHandoffRecovery();
        int? disc = affected is null ? null : ObservedDisc(affected);
        _activeAlarm = new ActiveAlarm(alarmId, clampRecovery ? ClampAlarmCode : code, AlarmLevel.Alarm, DateTimeOffset.UtcNow,
            clampRecovery ? "NG 고정부 위치 확인 필요" : "라인 운전 보류", reason, disc, "장비 상태와 원판 위치를 확인하세요.",
            CycleId: affected?.CycleId ?? _manualFeedCycle, Location: OperatorWaferLocation(affected));
        Send(LineTopics.Alarms, ActiveAlarms, retain: true);
        EmitEvent("ALARM", disc, reason, level: AlarmLevel.Alarm, alarmId: alarmId, cycleId: _activeAlarm.CycleId);
        FailPendingDiscRecheck(reason);
    }

    private void SetState(RunState state)
    {
        _state = state;
        ApplyMesLotIfStopped();
        PublishState();
    }

    // R1-36: [운전]을 실제로 막는 조건 하나만 구체적으로 돌려준다.
    private string? RunStateHoldReason()
    {
        if (_drainPaused)
            return "일시정지 처리 중입니다. 진행 중인 원판 처리가 끝난 뒤 다시 요청하세요.";
        return _state switch
        {
            RunState.Idle or RunState.Paused or RunState.Draining => null,
            RunState.Running => "이미 운전 중입니다.",
            RunState.EStop => "비상정지 상태입니다. 현장에서 해제한 뒤 다시 요청하세요.",
            RunState.Alarm => "알람을 먼저 해제하세요.",
            _ => $"현재 상태({_state})에서는 운전을 시작할 수 없습니다.",
        };
    }

    private string? DrainingDeviceHoldReason(CancellationToken token)
    {
        if (!Ready("r3"))
            return "CAM1 응답 없음 · 검사 장비의 준비 응답을 확인하세요.";
        if (!Ready("r5"))
            return "R5 응답 없음 · CAM2·플로터의 준비 응답을 확인하세요.";
        if (RobotFault() is { } fault)
            return RobotFaultReason(fault);
        var belts = ObserveR2(token);
        if (!belts.FeederReady)
            return belts.Fault is not null ? "R2 공급기 오류를 해제하세요." : "R2 공급기가 대기 상태가 아닙니다.";
        if (belts.MainPulseOutput != _mainOn)
            return "R2 주 벨트 출력이 운전 기록과 다릅니다. 벨트 상태를 확인하세요.";
        if (belts.AuxPulseOutput != _auxOn)
            return "R2 보조 벨트 출력이 운전 기록과 다릅니다. 벨트 상태를 확인하세요.";
        return null;
    }

    private static string RobotFaultReason((string Code, string Reason) fault) =>
        fault.Code == "COMM_LOST" ? "R4 응답 없음 · 로봇·CAM3의 상태 응답을 확인하세요." : fault.Reason;

    private string RobotNotReadyReason() =>
        RobotFault() is { } fault ? RobotFaultReason(fault)
        : _activeRobotCommand is not null ? "R4 이송 작업이 아직 끝나지 않았습니다."
        : _dockReservation?.GrantedRequestId is not null || _dockPaused ? "AGV 도크 작업이 끝났는지 확인하세요."
        : "R4 로봇이 대기 자세가 아닙니다.";

    private string? RunHoldReason()
    {
        if (CurrentSoftwareStop is { } stop)
            return SoftwareStopBlocks(stop).FirstOrDefault()?.Reason ?? "현장을 확인한 뒤 [복구 확인]을 누르세요.";
        if (_restartRecovery is { } recovery)
            return $"재시작 전 미완료 {recovery.UnfinishedCount}건 · 원판의 위치를 현장에서 확인한 뒤 [복구 확인]을 누르세요.";
        if (_lotStartClearance is not null)
            return LotStartCheckingCam1;
        if (_lotRecipeUnconfirmed)
            return LotCameraOccupancyReason() ?? LotRecoveryReason();
        if (R5Unhealthy)
            return R5UnhealthyReason;
        if (_activeAlarm is { Code: "ACTIVE_RECIPE_UNCONFIRMED" } recipeAlarm)
            return ActiveRecipeHoldReason() ?? recipeAlarm.Detail;
        if (_activeAlarm is { } alarm && _state == RunState.Alarm)
            return alarm.ClearBlockReasons?.FirstOrDefault()?.Reason ?? alarm.Detail;
        return RecheckHoldReason() ?? ActiveRecipeHoldReason();
    }

    private void PublishState()
    {
        // 착수 실패·복구는 운전 모드가 IDLE인 채로 바뀔 수 있다. WPF 재접속에도 최신 보류 사유를 보낸다.
        // 운전 상태 변화는 즉시 전송한다. 시간만 바뀌는 갱신은 MQTT 세션에서 매초 보낸다.
        UpdateFirstLotClearanceRequest();
        var state = State;
        var comparable = state with { UptimeSec = 0 };
        if (comparable == _lastPublishedState)
            return;
        Send(LineTopics.State, state, retain: true);
        _lastPublishedState = comparable;
    }

    private void Reply(string id, AckStatus status, string? reason = null, JsonElement? result = null)
    {
        var reply = new CommandAck(id, status, reason, result);
        _replies[id] = reply;
        Send(LineTopics.CommandAck, reply);
    }

    private void EmitEvent(string type, int? disc = null, string? detail = null, string? to = null,
        AlarmLevel? level = null, string? alarmId = null, string? user = null, string? cycleId = null) =>
        Send(LineTopics.Event, new LineEvent(++_eventId, DateTimeOffset.UtcNow, type, disc, to, detail, level, alarmId, user, cycleId));

    private void Send(string topic, object body, bool retain = false, bool whileSoftwareStopped = false, string? stopResetId = null)
    {
        _output.Add(new(topic, body, retain, whileSoftwareStopped, stopResetId));
        log.Write("send", new { topic, body });
    }

    private static string NewId() => R2SerialSession.NewCommandId();
}

internal static class DeviceJson
{
    public static string? Str(this JsonElement body, string name) =>
        body.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString() : null;
    public static int? Int(this JsonElement body, string name) =>
        body.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out int value) ? value : null;
    public static bool IsTrue(this JsonElement body, string name) =>
        body.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.True;
}
