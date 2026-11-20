using System.Diagnostics;
using System.Text.Json;
using Moble.LineContracts;

namespace LineController;

internal sealed record LineOutput(string Topic, object Body, bool Retain = false);

internal sealed partial class IntegratedLine(IIntegratedR2 r2, LineJournal log, string r2Address, MesPendingStore pendingMes,
    bool allowConcurrentMarking = false)
{
    private static readonly TimeSpan DeviceReplyLifetime = TimeSpan.FromSeconds(7);
    private static readonly TimeSpan WaferProgressTimeout = TimeSpan.FromSeconds(45);
    private readonly Stopwatch _uptime = new();
    private readonly Dictionary<string, CommandAck> _replies = new(StringComparer.Ordinal);
    private readonly Queue<LineCommand> _operatorRequests = new();
    private readonly Dictionary<string, LoadingSlot> _slots = new[] { "A1", "A2", "A3", "A4", "B1", "B2", "B3", "B4" }
        .ToDictionary(id => id, id => new LoadingSlot(id), StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _camEmptySlots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Id, long Sent)> _polls = new();
    private readonly Dictionary<string, DateTimeOffset> _readyUntil = new();
    private readonly Dictionary<string, DateTimeOffset> _operationalUntil = new();
    private readonly HashSet<string> _acceptedMarkArrivals = new(StringComparer.Ordinal);
    private readonly List<LineOutput> _output = [];
    private readonly Dictionary<string, string> _swapJobs = new();
    private readonly Dictionary<string, DateTimeOffset> _swapStarted = new();
    private readonly HashSet<string> _blockedDocks = new();
    private SequentialWaferController? _sequence;
    private string? _runId;
    private bool _mainOn;
    private bool _mainStopRequired;
    private bool _auxOn;
    private bool _auxStopRequired;
    private bool _loadPositionClear;
    private bool _penClear;
    private string? _cam1Session;
    private int _lastPassSeq = -1;
    private bool _cam1ZoneEmpty;
    private bool _agvIdle;
    private bool _mesWritable;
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
    private RunState _state = RunState.Idle;

    public static readonly string[] InputTopics =
    [
        LineTopics.Command, LineTopics.CommandResultRequest,
        "line/r3/reply", "line/r3/event", "line/r4/reply", "line/r4/event",
        "line/r5/reply", "line/r5/event", "mes/line/reply", "mes/line/event/result", MesDiscCommandTopic, MesLotTopic,
        DockAccessRequestTopic, MesLotActivateResultTopic,
    ];

    public LineStateInfo State => new(_state, ControlMode.Auto, _appliedLot?.RecipeName ?? "",
        _appliedLot?.RecipeVersion ?? 0, _appliedLot?.Number ?? "", _uptime.Elapsed.TotalSeconds, _nextLotNumber);
    public ActiveAlarm[] ActiveAlarms => _activeAlarm is { } alarm ? [alarm] : [];
    public bool HasPendingOperator => _operatorRequests.Count > 0;
    private SingleWaferCycle? Wafer => _sequence?.ActiveCycle;
    private SingleWaferCycle? _auxiliaryWafer;
    private DateTimeOffset _auxiliaryProgress;
    private bool HasActiveWafer => Wafer is { Completed: false } || _auxiliaryWafer is { Completed: false };
    private SingleWaferCycle? MarkingWafer => _auxiliaryWafer ?? Wafer;

    public IReadOnlyList<LineOutput> Receive(string topic, byte[] payload, CancellationToken token) => Process(() =>
    {
        using var document = JsonDocument.Parse(payload);
        JsonElement body = document.RootElement;
        if (body.ValueKind != JsonValueKind.Object)
            return;
        log.Write("receive", new { topic, body });
        if (topic == LineTopics.Command)
            HandleOperator(body, token);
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
                Send(LineTopics.CommandResult, new CommandResult(id, previous is not null, previous?.Status, previous?.Reason));
            }
        }
        else
            ReportDevice(topic, body);
    }, token);

    public IReadOnlyList<LineOutput> Tick(CancellationToken token)
    {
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
            operation();
            InvalidateRobotSlots();
            if (advance && !HasPendingOperator)
                Advance(token);
        }
        catch (JsonException error)
        {
            log.Write("invalid-message", error.Message);
        }
        catch (Exception error) when (error is IOException or TimeoutException or InvalidDataException or InvalidOperationException
            or UnauthorizedAccessException)
        {
            Alarm(error.Message, token);
        }
        PublishEquipment();
        return _output.ToArray();
    }

    private void HandleOperator(JsonElement body, CancellationToken token)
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

        Reply(id, AckStatus.Ack);
        _operatorRequests.Enqueue(command);
    }

    private void ExecuteOperator(LineCommand command, CancellationToken token)
    {
        string id = command.CmdId!;
        try
        {
            switch (command.Cmd)
            {
                case "RUN":
                    Start(id, token);
                    break;
                case "START_LOT":
                    StartLot(id, command.Args?.GetValueOrDefault("lotNo"), token);
                    break;
                case "DRAIN" when _state == RunState.Running:
                    _sequence!.TryBeginDrain();
                    SetState(RunState.Draining);
                    Reply(id, AckStatus.Done);
                    break;
                case "PAUSE" when _state is RunState.Running or RunState.Draining && !_drainPaused:
                    // 진행 중인 한 장을 처리한 뒤 정지한다. 그동안 새 공급은 차단한다.
                    _sequence!.TryBeginDrain();
                    _pauseId = id;
                    _drainPaused = true;
                    SetState(RunState.Draining);
                    break;
                case "ALARM_ACK" when _activeAlarm is { } alarm && command.Args?.GetValueOrDefault("alarmId") == alarm.AlarmId:
                    EmitEvent("OPERATOR", alarm.Disc, "알람 확인", level: alarm.Level, alarmId: alarm.AlarmId, user: command.User);
                    Reply(id, AckStatus.Err, "알람 원인이 남아 있습니다. 장비와 원판 상태를 확인하세요.");
                    break;
                default:
                    Reply(id, AckStatus.Err, "현재 상태에서 실행할 수 없는 명령입니다.");
                    break;
            }
        }
        catch (Exception error) when (error is IOException or TimeoutException or InvalidDataException or InvalidOperationException
            or UnauthorizedAccessException)
        {
            Reply(id, AckStatus.Err, error.Message);
            Alarm(error.Message, token);
        }
    }

    private void Start(string id, CancellationToken token)
    {
        if (_lotRecipeUnconfirmed)
        {
            Reply(id, AckStatus.Err, "새 로트의 장비 적용과 MES 활성화가 확인될 때까지 운전을 보류합니다.");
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
        if (_state is not (RunState.Idle or RunState.Paused or RunState.Draining) || _drainPaused ||
            !Ready("r3") || !Ready("r5") ||
            (_state == RunState.Draining ? RobotFault() is not null : !CanRequestRobotPickup))
        {
            Reply(id, AckStatus.Err, "운전 상태와 CAM1·로봇·CAM3·CAM2·플로터의 최신 준비 응답을 확인하세요.");
            return;
        }

        var state = ObserveR2(token);
        if (!state.FeederReady || state.AuxPulseOutput != _auxOn || state.MainPulseOutput != _mainOn)
        {
            Reply(id, AckStatus.Err, "R2 공급 준비와 벨트 출력을 확인할 수 없습니다.");
            return;
        }
        if (_state == RunState.Draining)
        {
            if (!_sequence!.TryCancelDrain(true))
            {
                Reply(id, AckStatus.Err, "정지 처리 중입니다. 정지 상태를 확인한 뒤 다시 요청하세요.");
                return;
            }
        }
        else
        {
            Belt("MAIN", true, NewId(), token);
            _runId = _state == RunState.Paused && _runId is not null ? _runId : NewId();
            _sequence = new SequentialWaferController(NewId());
            _uptime.Restart();
        }

        SetState(RunState.Running);
        Reply(id, AckStatus.Done);
    }

    private void Advance(CancellationToken token)
    {
        if (_state is not (RunState.Running or RunState.Draining))
            return;
        if (!Operational("r3") || !Operational("r5"))
        {
            Alarm("필수 장비의 정상 상태를 확인할 수 없어 작업을 보류했습니다.", token,
                !Operational("r3") ? "CAM1_STALE" : "COMM_LOST");
            return;
        }

        if (RobotFault() is { } robotFault)
        {
            Alarm(robotFault.Reason, token, robotFault.Code);
            return;
        }

        if (_auxiliaryWafer is { } auxiliary)
        {
            if (_discHold?.CycleId != auxiliary.CycleId && !AdvanceTrackedWafer(auxiliary, _auxiliaryProgress, token))
                return;
            if (auxiliary.Completed)
            {
                RecordWaferCompletion(auxiliary);
                _auxiliaryWafer = null;
            }
        }
        if (Wafer is { Completed: false } wafer && _discHold?.CycleId != wafer.CycleId)
        {
            if (!AdvanceTrackedWafer(wafer, _cycleProgress, token))
                return;
        }

        if (Wafer is { Completed: true } completed && _activeRecorded != completed.CycleId)
        {
            _activeRecorded = completed.CycleId;
            RecordWaferCompletion(completed);
        }

        // 동시 운전에서는 R4가 이송을 끝내고 대기 자세로 돌아온 뒤 마킹 중인 원판을 보조 구간으로 넘긴다.
        if (allowConcurrentMarking && _auxiliaryWafer is null && _state == RunState.Running && CanRequestRobotPickup &&
            _sequence?.DetachMarkingCycle() is { } detached)
        {
            _auxiliaryWafer = detached;
            _auxiliaryProgress = _cycleProgress;
            log.Write("overlap-marking", new { detached.CycleId });
        }

        RequestSwaps();
        if (_state == RunState.Draining)
        {
            if (_auxiliaryWafer is null && _activeRobotCommand is null && _sequence!.TryRequestDrainStop(!_auxOn) is { } id)
            {
                Belt("MAIN", false, id, token);
                if (_sequence.ReportDrainStop(id, false) == DrainStopResult.Drained)
                {
                    _uptime.Stop();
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

        if (CanRequestRobotPickup && Wafer is not { Completed: false })
            TryFeed(token);
    }

    private bool AdvanceTrackedWafer(SingleWaferCycle wafer, DateTimeOffset progress, CancellationToken token)
    {
        if (!wafer.Completed && DateTimeOffset.UtcNow - progress > WaferProgressTimeout)
        {
            Alarm("현재 원판의 처리 결과를 제한 시간 안에 확인하지 못했습니다.", token);
            return false;
        }
        if (!wafer.Completed)
            AdvanceWafer(wafer, token);
        return true;
    }

    private void RecordWaferCompletion(SingleWaferCycle completed)
    {
        var outcome = completed.LoadingCompleted ? "LOADED" : completed.Reject?.Outcome.ToString().ToUpperInvariant() ?? "REMOVED";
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
            _binConfirmed = true;
            string detail = reject.Outcome switch
            {
                MarkOutcome.Ok => "마킹 성공",
                MarkOutcome.Failed => "마킹 실패",
                _ => "마킹 생략",
            };
            EmitEvent("BINNED", disc, detail);
        }
        RecordMes("DISC_COMPLETED", completed, new { outcome });
        CompleteMesDiscCommands(completed);
    }

    private void RecordWaferProgress(SingleWaferCycle wafer)
    {
        if (wafer == _auxiliaryWafer)
            _auxiliaryProgress = DateTimeOffset.UtcNow;
        else
            _cycleProgress = DateTimeOffset.UtcNow;
    }

    private void TryFeed(CancellationToken token)
    {
        if (_appliedLot is not { } lot || LotChangePending || !Ready("r3") || !_cam1ZoneEmpty ||
            _cam1Session is null || _lastPassSeq < 0)
            return;

        var slot = _slots.Values.FirstOrDefault(candidate => candidate.State == LoadingSlotState.Empty &&
            IsCamSlotEmpty(candidate.SlotId) && !_blockedDocks.Contains(candidate.SlotId[..1]));
        if (slot is null)
            return;
        var r2State = ObserveR2(token);
        // R2에 FEED를 보내기 전에 이 원판의 로트와 레시피를 고정한다. MES가 이후 바뀌어도 같은 원판에는 기존 값을 쓴다.
        if (_sequence!.TryRequestNextFeed(r2State.MainPulseOutput == true, r2State.FeederReady,
                _cam1Session, _lastPassSeq, slot, new WaferLot(lot.Number, lot.RecipeVersion)) is not { } next)
            return;

        _cam1ZoneEmpty = false;
        _cycleProgress = DateTimeOffset.UtcNow;
        var result = R2Command(next.FeedCmdId, "FEED", token);
        if (result.ExitPassed == true)
        {
            next.ReportFeedExit(next.FeedCmdId);
            log.Write("exit-ir", new { next.CycleId, next.FeedCmdId });
            // R2 출구 IR 통과 시점에는 원판 번호를 모른다. 투입 수를 먼저 기록하고 검사 결과를 같은 cycleId로 연결한다.
            RecordMes("EXIT_IR", next, new { equip = "feeder", value = 1 });
        }
        var returned = result.ReturnState switch
        {
            "CONFIRMED" => PusherReturn.Confirmed,
            "ESTIMATED" => PusherReturn.Estimated,
            _ => PusherReturn.Unknown,
        };
        next.ReportFeedDone(next.FeedCmdId, result.ExitPassed == true, result.PusherOutput != false, returned);
        if (!next.FeedCompleted)
            throw new InvalidDataException("R2 IR 통과·복귀·밀대 출력 상태를 확인하지 못했습니다.");
    }

    private void Poll(CancellationToken token)
    {
        CheckLotStartTimeout();
        var now = DateTimeOffset.UtcNow;
        if (now < _nextPoll)
            return;
        _nextPoll = now.AddSeconds(2);
        if (_queryRestoredSwap && _dockReservation is { } restored)
        {
            _queryRestoredSwap = false;
            Send("line/mes/cmd", new { cmd = "SWAP_STATUS?", jobId = restored.JobId, dock = restored.Dock });
        }
        PollR2Equipment(token);
        foreach (string device in new[] { "r3", "r4", "r5", "mes" })
        {
            string id = NewId();
            _polls[device] = (id, Stopwatch.GetTimestamp());
            Send($"line/{device}/cmd", new { cmdId = id, cmd = "STATE?" });
        }
        if (_mesWritable && Ready("mes"))
        {
            foreach (var entry in pendingMes.InOrder())
            {
                if (now - entry.LastSent < TimeSpan.FromSeconds(5))
                    continue;
                entry.LastSent = now;
                Send("line/mes/event", entry.Body);
            }
        }
        foreach (var pair in _swapStarted.ToArray())
        {
            if (now - pair.Value < TimeSpan.FromSeconds(60))
                continue;
            _swapStarted.Remove(pair.Key);
            log.Write("swap-unconfirmed", new { dock = pair.Key });
        }
    }

    private bool Ready(string device) =>
        _readyUntil.TryGetValue(device, out var until) && until > DateTimeOffset.UtcNow;

    private bool Operational(string device) =>
        _operationalUntil.TryGetValue(device, out var until) && until > DateTimeOffset.UtcNow;

    private bool IsCamSlotEmpty(string slot) =>
        _camEmptySlots.TryGetValue(slot, out var until) && until > DateTimeOffset.UtcNow;

    private void Belt(string belt, bool run, string id, CancellationToken token)
    {
        if (run)
        {
            if (belt == "MAIN") _mainStopRequired = true;
            else _auxStopRequired = true;
        }
        R2Command(id, $"{belt}_{(run ? "RUN" : "STOP")}", token).RequireBelt(belt, run);
        if (belt == "MAIN") _mainOn = _mainStopRequired = run;
        else _auxOn = _auxStopRequired = run;
        RecordBeltEquipment(belt, run);
    }

    private R2Reply R2Command(string id, string command, CancellationToken token)
    {
        log.Write("r2-request", new { id, command });
        var reply = r2.Execute(id, command, token);
        log.Write("r2-reply", reply);
        return reply;
    }

    public void StopOutputs()
    {
        foreach (var (belt, needsStop) in new[] { ("MAIN", _mainStopRequired), ("AUX", _auxStopRequired) })
        {
            if (!needsStop) continue;
            try
            {
                // MQTT가 끊겨도 USB가 연결돼 있으면 R2 정지를 시도한다.
                r2.Execute(NewId(), $"{belt}_STOP", CancellationToken.None).RequireBelt(belt, false);
                if (belt == "MAIN") _mainOn = _mainStopRequired = false;
                else _auxOn = _auxStopRequired = false;
                RecordBeltEquipment(belt, false);
            }
            catch (Exception error)
            {
                RecordBeltEquipment(belt, null);
                Console.Error.WriteLine($"R2 {belt} 정지 미확인 · {error.Message}");
            }
        }
    }

    private void Alarm(string reason, CancellationToken token, string code = "R1_FAULT")
    {
        token.ThrowIfCancellationRequested();
        if (_state == RunState.Alarm) return;
        if (_pauseId is { } id) Reply(id, AckStatus.Err, reason);
        _pauseId = null;
        _uptime.Stop();
        SetState(RunState.Alarm);
        // 원인이 해소되기 전에는 WPF가 다시 연결해도 같은 활성 알람을 받는다.
        string alarmId = (_eventId + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        int? disc = Wafer?.Inspection?.DiscNo ?? Wafer?.Arrival?.DiscNo;
        _activeAlarm = new ActiveAlarm(alarmId, code, AlarmLevel.Alarm, DateTimeOffset.UtcNow,
            "라인 운전 보류", reason, disc, "장비 상태와 원판 위치를 확인하세요.");
        Send(LineTopics.Alarms, ActiveAlarms, retain: true);
        EmitEvent("ALARM", disc, reason, level: AlarmLevel.Alarm, alarmId: alarmId);
        StopOutputs();
    }

    private void SetState(RunState state)
    {
        _state = state;
        ApplyMesLotIfStopped();
        Send(LineTopics.State, State, true);
    }

    private void Reply(string id, AckStatus status, string? reason = null)
    {
        var reply = new CommandAck(id, status, reason);
        _replies[id] = reply;
        Send(LineTopics.CommandAck, reply);
    }

    private void EmitEvent(string type, int? disc = null, string? detail = null, string? to = null,
        AlarmLevel? level = null, string? alarmId = null, string? user = null) =>
        Send(LineTopics.Event, new LineEvent(++_eventId, DateTimeOffset.UtcNow, type, disc, to, detail, level, alarmId, user));

    private void Send(string topic, object body, bool retain = false)
    {
        _output.Add(new(topic, body, retain));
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
