namespace LineController;

internal sealed class IntegratedMockR2(bool ready, bool startSucceeds, string? auxLoadScenario = null,
    string? ngExitFixture = null, bool feedFaultFixture = false, bool slowFeedFixture = false,
    string? interruptedFeedFixture = null, string? clampFixture = null, bool manualSpeedUnsupported = false) : IIntegratedR2
{
    private const string MockLcdSessionId = "lcd-mock-1";
    private readonly bool _dropInitialLcdReply = Environment.GetEnvironmentVariable("R1_TEST_LCD_INITIAL_REPLY_LOST") == "1";
    private string? _lcdInitializationId;
    private bool _main;
    private bool _aux;
    private (string LotNo, int RecipeId, int Version)? _recipe;
    private double? _beltSpeed;
    private long _ngExitCount = 4;
    private bool _ngExitBlocked;
    private int _ngExitPolls;
    // 재시작 시험: R1만 다시 켜고 UNO는 공급 중단 고장·밀대 복귀 미확인을 그대로 들고 있는 상황이다.
    private string? _feedFault = interruptedFeedFixture == "boot-return-unknown" ? "FEED_CANCELED" : null;
    private bool _feedFaultTested;
    private bool _initialFeedCompleted;
    private bool _feedClearRejected;
    private string? _simulatedFeedId;
    private TaskCompletionSource<R2Reply>? _interruptedFeed;
    // "boot-reset-unknown": UNO만 리셋돼 fault 없이 밀대 복귀가 UNKNOWN인 상황(U13).
    private bool _returnUnknown = interruptedFeedFixture is "boot-return-unknown" or "boot-reset-unknown";
    private sealed record ClampSample(string? State, string? ActiveId = null, string? LastDoneId = null);
    private ClampSample _clamp = new(clampFixture switch { null => null, "recover" => "UNKNOWN", "closed" => "CLOSED", _ => "OPEN" });
    // 통합 시험: 이 파일이 있는 동안 USB가 끊긴 것처럼 STATE?가 실패한다(같은 R1에서 단절 → 복귀).
    private static readonly string? UsbDropFile = Environment.GetEnvironmentVariable("R1_TEST_R2_USB_DROP_FILE");
    private static bool UsbDropped => UsbDropFile is not null && File.Exists(UsbDropFile);
    public bool? TransportConnected => UsbDropFile is null ? null : !UsbDropped;
    private bool _reportedClampRunning;
    private int _clampFixtureResetCount;
    private int _openReadsBeforeReset;

    public R2Reply State(CancellationToken token, TimeSpan? responseTimeout = null)
    {
        if (UsbDropped)
            throw new IOException("모의 R2 USB 단절");
        // 루프백 시험에서는 배출 중 첫 조회에 감지, 다음 조회에 통과 또는 UNO 카운트 초기화를 모의한다.
        if (_aux && _ngExitPolls > 0 && --_ngExitPolls == 0)
        {
            _ngExitBlocked = false;
            _ngExitCount = ngExitFixture == "reset" ? 0 : _ngExitCount + 1;
        }
        if (Volatile.Read(ref _openReadsBeforeReset) > 0 && Interlocked.Decrement(ref _openReadsBeforeReset) == 0)
            ResetDuringClampFixture();
        return Snapshot();
    }

    private void ResetDuringClampFixture()
    {
        // UNO만 리셋되면 COM 포트는 유지될 수 있다. 상태·완료 캐시·출력·레시피를 초기화한다.
        Interlocked.Increment(ref _clampFixtureResetCount);
        _main = _aux = false;
        _recipe = null;
        _beltSpeed = null;
        _ngExitCount = 0;
        Volatile.Write(ref _clamp, new("UNKNOWN"));
    }

    // 자동 재검 시험은 주 벨트 정지 전 비움, 정지 후 투하 관측 또는 관측 단절을 모의한다.
    private bool? AuxLoadOccupied => auxLoadScenario?.ToLowerInvariant() switch
    {
        "occupied" => true,
        "unknown" => null,
        "true" or "occupied-after-main-stop" => !_main,
        "unknown-after-main-stop" => _main ? false : null,
        null or "" or "false" or "moving" => false,
        _ => null,
    };

    private R2Reply Snapshot()
    {
        var clamp = Volatile.Read(ref _clamp);
        bool exitOccupied = interruptedFeedFixture == "second-interrupted" && _feedFault is not null &&
            File.Exists(Path.Combine(Environment.GetEnvironmentVariable("R1_LOG_DIR") ?? ".", "mock-feed-exit-occupied"));
        return new(null, "STATE", null, null, null, null, null, exitOccupied, false,
            ready && !_returnUnknown ? "ESTIMATED" : "UNKNOWN", _main, _aux || (_main && auxLoadScenario == "moving"),
            Volatile.Read(ref _simulatedFeedId), _feedFault, null, null,
            _recipe?.LotNo, _recipe?.RecipeId, _recipe?.Version, AuxLoadOccupied,
            ngExitFixture is null ? null : _ngExitCount, ngExitFixture is null ? null : _ngExitBlocked,
            BeltSpeedMmPerSecond: _beltSpeed, ClampState: clamp.State,
            ClampBasis: clamp.State switch { null => null, "OPEN" or "CLOSED" => "ESTIMATED", _ => "UNKNOWN" },
            ClampActiveCmdId: clamp.ActiveId)
        { RecipeStatusReported = true };
    }

    public R2Reply? QueryPrevious(string targetCmdId, CancellationToken token)
    {
        if (clampFixture is null)
            return null;
        var state = State(token);
        var clamp = Volatile.Read(ref _clamp);
        if (clampFixture == "close-ack-lost" && state.ClampState == "CLOSED" && targetCmdId == clamp.LastDoneId &&
            !_reportedClampRunning)
        {
            _reportedClampRunning = true;
            return state with { TargetCmdId = targetCmdId, TargetStatus = "RUNNING",
                ClampState = "CLOSING", ClampBasis = "UNKNOWN", ClampActiveCmdId = targetCmdId };
        }
        return state with { TargetCmdId = targetCmdId, TargetStatus = targetCmdId == clamp.LastDoneId ? "DONE" : "UNKNOWN" };
    }

    public async Task<R2Reply> ExecuteClampAsync(string id, string command, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (clampFixture is null)
            throw new InvalidOperationException("모의 고정부가 연결되지 않았습니다.");
        if (command == "AUX_CLAMP_STOP")
        {
            _aux = false;
            Volatile.Write(ref _clamp, new("UNKNOWN"));
            return Snapshot() with { CmdId = id, Status = "DONE" };
        }
        if (_aux)
            throw new InvalidOperationException("모의 보조 벨트가 구동 중입니다.");
        bool open = command == "AUX_CLAMP_OPEN";
        var moving = new ClampSample(open ? "OPENING" : "CLOSING", id);
        Volatile.Write(ref _clamp, moving);
        // 요청이 처리 중일 때 중복 승인과 장비 조회가 들어오는 상황을 시험한다.
        await Task.Delay(350, token).ConfigureAwait(false);
        if (Volatile.Read(ref _clampFixtureResetCount) == 0 &&
            (open ? clampFixture == "reset-open" : clampFixture is "reset-close" or "reset-after-approval"))
        {
            ResetDuringClampFixture();
            throw new TimeoutException("모의 UNO 재부팅으로 고정부 응답 유실");
        }
        bool unconfirmed = clampFixture == (open ? "open-unconfirmed" : "close-unconfirmed");
        var finished = unconfirmed ? new ClampSample("UNKNOWN") : new ClampSample(open ? "OPEN" : "CLOSED", LastDoneId: id);
        if (Interlocked.CompareExchange(ref _clamp, finished, moving) != moving)
            throw new InvalidOperationException("모의 고정부 동작이 중단됐습니다.");
        if (unconfirmed || !open && clampFixture is ("close-lost" or "close-ack-lost"))
            throw new TimeoutException("모의 고정부 완료 응답 유실");
        if (open && clampFixture == "reset-after-approval" && Volatile.Read(ref _clampFixtureResetCount) == 1)
            Volatile.Write(ref _openReadsBeforeReset, 2);
        return Snapshot() with { CmdId = id, Status = "DONE" };
    }

    public bool TryApplyRecipe(string lotNo, int recipeId, int recipeVersion, double beltSpeedMmPerSecond,
        CancellationToken token, TimeSpan? responseTimeout = null)
    {
        token.ThrowIfCancellationRequested();
        // 모의 응답이다. 실제 펄스를 출력하거나 벨트를 구동하지 않는다.
        if (!ready || _main || _aux || !double.IsFinite(beltSpeedMmPerSecond) || beltSpeedMmPerSecond <= 0)
            return false;
        _recipe = (lotNo, recipeId, recipeVersion);
        _beltSpeed = beltSpeedMmPerSecond;
        return true;
    }

    public R2Reply SetMainBeltSpeed(string id, int speedMmPerSecond, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (manualSpeedUnsupported)
            throw new R2CommandRejectedException("MAIN_SET_SPEED", id, "UNSUPPORTED_COMMAND");
        if (!ready || _main)
            throw new InvalidOperationException("모의 R2에서 주 벨트 정지와 공급 준비를 확인하지 못했습니다.");
        _beltSpeed = speedMmPerSecond;
        return Snapshot() with { CmdId = id, Type = null, Status = "DONE", Belt = "MAIN", PulseOutput = false };
    }

    public Task<R2Reply> QueryInspectionDisplaySessionAsync(long? usbSession, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult(Snapshot() with { Type = "LCD_SESSION", LcdSessionId = MockLcdSessionId });
    }

    public Task<R2Reply> SetInspectionDisplayAsync(string id, string lcdSessionId, int displaySeq, string state,
        long? usbSession, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // 모의 R2도 발급한 세션과 초기화 번호를 대조한다. 시험에서는 첫 초기화 DONE만 유실시킬 수 있다.
        if (lcdSessionId != MockLcdSessionId ||
            (displaySeq == 0 ? state != "CLEAR" || _lcdInitializationId is { } prior && prior != id : _lcdInitializationId is null))
            return Task.FromException<R2Reply>(new R2CommandRejectedException("LCD_DISPLAY", id, "LCD_SESSION_UNCONFIRMED"));
        if (displaySeq == 0 && _lcdInitializationId is null)
        {
            _lcdInitializationId = id;
            if (_dropInitialLcdReply)
                return Task.FromException<R2Reply>(new TimeoutException("모의 R2 LCD 초기화 응답 유실"));
        }
        return Task.FromResult(Snapshot() with { CmdId = id, Type = null, Status = "DONE" });
    }

    public R2Reply Execute(string id, string command, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Console.WriteLine($"[모의 R2] {command} · {id}");
        var state = Snapshot() with { CmdId = id, Type = null, Status = "DONE" };
        switch (command)
        {
            case "MAIN_RUN":
            case "MAIN_STOP":
                if (command == "MAIN_STOP" && _interruptedFeed is { } pending)
                {
                    _main = interruptedFeedFixture == "stop-still-on";
                    _feedFault = interruptedFeedFixture == "second-interrupted" ? "EXIT_TIMEOUT" : "FEED_CANCELED";
                    _simulatedFeedId = null;
                    _interruptedFeed = null;
                    pending.SetException(new InvalidOperationException(_feedFault));
                    throw new TimeoutException("모의 R2 주 벨트 정지 응답 유실");
                }
                _main = command == "MAIN_RUN" && startSucceeds;
                return state with { Belt = "MAIN", PulseOutput = _main };
            case "AUX_RUN":
            case "AUX_STOP":
                if (command == "AUX_RUN" && clampFixture is not null && state.ClampState != "OPEN")
                    throw new InvalidOperationException("모의 고정부 열림을 먼저 확인하세요.");
                _aux = command == "AUX_RUN";
                if (_aux && ngExitFixture is not null && id.EndsWith("-aux-discharge", StringComparison.Ordinal))
                {
                    _ngExitBlocked = true;
                    _ngExitPolls = 2;
                }
                return state with { Belt = "AUX", PulseOutput = _aux };
            case "FEED" when feedFaultFixture && !_feedFaultTested && ready && _main:
                _feedFaultTested = true;
                _feedFault = "EXIT_TIMEOUT";
                throw new InvalidOperationException(_feedFault);
            case "FEED" when ready && _main && _feedFault is null:
                return state with { ExitPassed = true };
            case "CLEAR_FEED_FAULT" when feedFaultFixture && !_main && !_aux:
                // 현장 시험 모의 응답이다. 첫 해제는 R2가 거절하고 두 번째는 잠금만 지운 뒤 DONE이 유실된다.
                if (!_feedClearRejected)
                {
                    _feedClearRejected = true;
                    throw new InvalidOperationException("EXIT_BLOCKED");
                }
                _feedFault = null;
                throw new TimeoutException("모의 R2 공급 고장 해제 응답 유실");
            case "CLEAR_FEED_FAULT" when interruptedFeedFixture is not null && !_main && !_aux && !_returnUnknown:
                _feedFault = null;
                return state;
            default:
                throw new InvalidOperationException($"모의 R2에서 {command}을 실행할 수 없습니다.");
        }
    }

    public async Task<R2Reply> ExecuteAsync(string id, string command, CancellationToken token)
    {
        if (command is "PUSHER_EXTEND" or "PUSHER_RETRACT" && ready && !_main && !_aux && _feedFault is null)
        {
            // 수동 밀대 모의는 전진 뒤 공급을 금지하고 별도의 복귀에서만 대기를 복원한다.
            _returnUnknown = command == "PUSHER_EXTEND";
            return Snapshot() with { CmdId = id, Type = null, Status = "DONE",
                PusherPosition = _returnUnknown ? "EXTENDED" : "RETRACTED", PositionBasis = "ESTIMATED" };
        }
        if (command == "FEED" && interruptedFeedFixture is not null && !_feedFaultTested)
        {
            // H-025는 앞 원판의 공급을 마친 뒤 두 번째 공급만 R2가 중단하는 모의다.
            if (interruptedFeedFixture == "second-interrupted" && !_initialFeedCompleted)
            {
                _initialFeedCompleted = true;
                return Execute(id, command, token);
            }
            // 장비 알람 때 R2가 전진·복귀 도중 공급을 끊는 상황을 모의한다.
            _feedFaultTested = _returnUnknown = true;
            _simulatedFeedId = id;
            _interruptedFeed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return await _interruptedFeed.Task.WaitAsync(token).ConfigureAwait(false);
        }
        if (command == "RECOVER_PUSHER" && interruptedFeedFixture is not null && !_main && !_aux && _returnUnknown)
        {
            Volatile.Write(ref _simulatedFeedId, id);
            await Task.Delay(TimeSpan.FromSeconds(2.5), token).ConfigureAwait(false);
            _returnUnknown = false;
            Volatile.Write(ref _simulatedFeedId, null);
            throw new TimeoutException("모의 R2 밀대 후퇴 완료 응답 유실");
        }
        var reply = Execute(id, command, token);
        if (command != "FEED" || !slowFeedFixture)
            return reply;

        // 통합 시험에서 공급의 완료만 7초보다 늦춘다. 상태 조회에는 여전히 응답한다.
        Volatile.Write(ref _simulatedFeedId, id);
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(8.5), token).ConfigureAwait(false);
            return reply;
        }
        finally
        {
            Volatile.Write(ref _simulatedFeedId, null);
        }
    }
}
