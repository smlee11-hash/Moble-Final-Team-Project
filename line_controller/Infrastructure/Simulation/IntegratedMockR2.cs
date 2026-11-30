namespace LineController;

internal sealed class IntegratedMockR2(bool ready, bool startSucceeds, string? auxLoadScenario = null,
    string? ngExitFixture = null, bool feedFaultFixture = false, bool slowFeedFixture = false,
    string? interruptedFeedFixture = null) : IIntegratedR2
{
    private bool _main;
    private bool _aux;
    private (string LotNo, int RecipeId, int Version)? _recipe;
    private double? _beltSpeed;
    private long _ngExitCount = 4;
    private bool _ngExitBlocked;
    private int _ngExitPolls;
    private string? _feedFault;
    private bool _feedFaultTested;
    private bool _feedClearRejected;
    private string? _simulatedFeedId;
    private TaskCompletionSource<R2Reply>? _interruptedFeed;
    private bool _returnUnknown;

    public R2Reply State(CancellationToken token, TimeSpan? responseTimeout = null)
    {
        // 루프백 시험에서는 배출 중 첫 조회에 감지, 다음 조회에 통과 또는 UNO 카운트 초기화를 모의한다.
        if (_aux && _ngExitPolls > 0 && --_ngExitPolls == 0)
        {
            _ngExitBlocked = false;
            _ngExitCount = ngExitFixture == "reset" ? 0 : _ngExitCount + 1;
        }
        return Snapshot();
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

    private R2Reply Snapshot() =>
        new(null, "STATE", null, null, null, null, null, false, false,
            ready && !_returnUnknown ? "ESTIMATED" : "UNKNOWN", _main, _aux || (_main && auxLoadScenario == "moving"),
            Volatile.Read(ref _simulatedFeedId), _feedFault, null, null,
            _recipe?.LotNo, _recipe?.RecipeId, _recipe?.Version, AuxLoadOccupied,
            ngExitFixture is null ? null : _ngExitCount, ngExitFixture is null ? null : _ngExitBlocked,
            BeltSpeedMmPerSecond: _beltSpeed)
        { RecipeStatusReported = true };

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
        if (!ready || _main)
            throw new InvalidOperationException("모의 R2에서 주 벨트 정지와 공급 준비를 확인하지 못했습니다.");
        _beltSpeed = speedMmPerSecond;
        return Snapshot() with { CmdId = id, Type = null, Status = "DONE", Belt = "MAIN", PulseOutput = false };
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
                    _feedFault = "FEED_CANCELED";
                    _simulatedFeedId = null;
                    _interruptedFeed = null;
                    pending.SetException(new InvalidOperationException(_feedFault));
                    throw new TimeoutException("모의 R2 주 벨트 정지 응답 유실");
                }
                _main = command == "MAIN_RUN" && startSucceeds;
                return state with { Belt = "MAIN", PulseOutput = _main };
            case "AUX_RUN":
            case "AUX_STOP":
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
        if (command == "FEED" && interruptedFeedFixture is not null && !_feedFaultTested)
        {
            // R4 오류 때 R2가 전진·복귀 도중 공급을 끊는 상황을 모의한다.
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
