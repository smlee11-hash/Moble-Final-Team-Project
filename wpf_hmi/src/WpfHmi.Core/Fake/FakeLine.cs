using WpfHmi.Core.Models;
using WpfHmi.Core.Options;

namespace WpfHmi.Core.Fake;

/// <summary>
/// 가짜 라인 — 7단계_상태기계_v0.1 · 신호표 v0.3을 단순하게 흉내 낸 시뮬레이션.
/// 시간은 Step(dt)으로만 흐른다(타이머 없음) → 테스트에서 같은 시드로 같은 흐름을 재현.
/// 결과는 화면이 받는 것과 같은 LineMessage로 내보낸다. **숫자는 실물값이 아니다.**
/// </summary>
public sealed partial class FakeLine
{
    private readonly FakeOptions _o;
    private readonly Random _rng;
    private readonly DateTime _t0;
    private readonly Func<DateTime>? _clock;
    private readonly List<LineMessage> _out = [];
    private double _t;          // 시뮬 시각 (s)
    private long _eventId;
    private int _alarmSeq;

    /// <param name="startTime">시뮬 시각의 시작 (테스트용, 시각 = 시작 + 시뮬 초).</param>
    /// <param name="clock">주면 이벤트 시각을 이 시계로 찍음 (실행 중 = 실제 시계 → 배속이어도 화면 시계와 맞음).</param>
    public FakeLine(FakeOptions options, DateTime? startTime = null, Func<DateTime>? clock = null)
    {
        _clock = clock;
        _o = options;
        _rng = options.Seed == 0 ? new Random() : new Random(options.Seed);
        _t0 = startTime ?? DateTime.Now;
        Magazine = _o.MagazineCount;
        Spare = _o.SpareStart;
        Docks = [new Dock("A", _o.PalletSlots), new Dock("B", _o.PalletSlots)];
        if (_o.FastScenario)
        {
            Bin = _o.BinMax - 1;
            for (var i = 0; i < _o.PalletSlots - 1; i++) Docks[0].Slots[i] = 90 + i;
        }
        InitLots();
        _stateDirty = _palletsDirty = _alarmsDirty = true;
    }

    // ===================== 상태 =====================
    public RunState Run { get; private set; } = RunState.Booting;
    public ControlMode Mode { get; private set; } = ControlMode.Auto;
    private RunState _beforeAlarm = RunState.Running;
    public int Magazine { get; private set; }
    public int Bin { get; private set; }
    public int Spare { get; private set; }
    public Dock[] Docks { get; }
    public List<ActiveAlarm> Alarms { get; } = [];
    public List<Disc> Discs { get; } = [];
    public int Input { get; private set; }
    public int OkCount { get; private set; }
    public int NgCount { get; private set; }
    public int UnknownCount { get; private set; }
    public double SimTime => _t;

    private int _nextDisc = 1;
    private double _feedTimer = -1;            // 밀대 동작 중 남은 시간
    private Disc? _flight;                     // 게이트 → 받침 이동 중
    private double _flightLeft;
    private bool _flightStuck;
    private Disc? _station;
    private double _stationMeasure;
    private RobotJob? _robot;
    private Disc? _aux;
    private AuxPhase _auxPhase;
    private double _auxLeft;
    private string? _auxMarkingDie;
    private bool _plotterStopped;
    private Dock? _swapping;
    private double _swapLeft;
    private bool _noSpareRaised;
    private double _runTime, _activeTime;
    private readonly Queue<double> _finished = new();
    private readonly Dictionary<string, List<int>> _spcStreak = new() { ["D1"] = [], ["D2"] = [], ["D3"] = [], ["D4"] = [] };
    private readonly HashSet<string> _armed = [];   // 다음 한 번 일으킬 오류
    private double _cam1StaleUntil = -1, _commLostUntil = -1;
    private double _lastCountersAt = -10;
    private bool _stateDirty, _palletsDirty, _alarmsDirty;
    private readonly Dictionary<string, EquipStatus> _lastEquip = [];
    private readonly Dictionary<string, CommandAck> _done = [];
    private readonly List<(double At, CommandAck Ack)> _pendingAcks = [];
    private string? _pauseCmdId;              // 처리 중인 일시정지 명령 (라인이 비면 PAUSED + DONE)
    private double _estopCheckUntil = -1;     // 비상정지 해제 뒤 장비 확인이 끝나는 시각
    private const double EStopCheckSec = 3;

    private bool AlarmActive => Alarms.Any(a => a.Level == AlarmLevel.Alarm);
    private bool CanFeed => Run == RunState.Running && !AlarmActive && Magazine > 0 && _t >= _commLostUntil;
    private bool CanMoveOn => (Run is RunState.Running or RunState.Draining) && !AlarmActive;
    private DateTime Now => _clock?.Invoke() ?? _t0.AddSeconds(_t);

    // ===================== 한 걸음 =====================

    /// <summary>시간을 dt초 진행하고, 그동안 생긴 메시지를 돌려준다.</summary>
    public IReadOnlyList<LineMessage> Step(double dt)
    {
        _t += dt;
        if (Run != RunState.Booting) _runTime += dt;
        if (Run is RunState.Running or RunState.Draining) _activeTime += dt;

        if (Run == RunState.Booting && _t >= 2.0)
        {
            SetRun(RunState.Running);
            Emit("READY");
        }

        // 비상정지: 모든 장치 즉시 정지·상태 유지 (상태기계 1절). 명령 결과·상태·지표만 계속 알림
        if (Run != RunState.EStop)
        {
            StepFeeder(dt);
            StepMainBelt(dt);
            StepGate(dt);
            StepStation(dt);
            StepRobot(dt);
            StepAux(dt);
            StepAgv(dt);
            StepDrain();
        }
        else if (_estopCheckUntil >= 0 && _t >= _estopCheckUntil)
        {
            // 비상정지 해제 뒤 장비 확인 끝 → 원판이 남았으면 일시정지, 비었으면 정지 가능 (R1 11-17 ④)
            _estopCheckUntil = -1;
            SetRun(Discs.Count > 0 ? RunState.Paused : RunState.Idle);
            Emit("OPERATOR", detail: $"장비 상태 확인 끝 → {DisplayText.Of(Run)}");
        }

        // 시간 지나 할 일 (착수 적용 등) — 비상정지 중에도 응답은 보냄
        StepLater();

        // 명령 결과는 비상정지 중에도 보냄 (안 보내면 화면에 "응답 없음"이 뜸)
        foreach (var (at, ack) in _pendingAcks.Where(p => p.At <= _t).ToList())
        {
            _pendingAcks.Remove((at, ack));
            _out.Add(new AckMessage(ack));
        }
        return Flush();
    }

    private void StepFeeder(double dt)
    {
        if (_feedTimer >= 0)
        {
            _feedTimer -= dt;
            if (_feedTimer < 0)
            {
                if (Arm("FEED_JAM") || _rng.NextDouble() < _o.ProbFeedJam)
                {
                    Raise("FEED_JAM", "밀었는데 출구 IR이 안 바뀜 (1회 다시 밀기도 실패)");
                    return;
                }
                Magazine--;
                Input++;
                var d = new Disc(_nextDisc++);
                Discs.Add(d);
                Emit("DISC_FED", d.No);
                _stateDirty = true;
            }
            return;
        }
        // 인터록 ①: 운전 · 알람 없음 · 비우기 아님 · 게이트 앞~공급부 벨트에 원판 없음 · 매거진 있음
        if (Run == RunState.Running && !AlarmActive && Magazine == 0 && !Has("MAG_EMPTY"))
            Raise("MAG_EMPTY", "매거진에 원판이 없어 새 공급을 멈췄습니다");   // W11: 예전 "매거진 바닥 IR 빔 → 공급 중지" (실물엔 이 센서 없음, 가짜 전용)
        if (CanFeed && !Discs.Any(x => x.Location == DiscLocation.MainBelt))
            _feedTimer = 1.0;
    }

    private void StepMainBelt(double dt)
    {
        // 주 벨트는 운전 중 멈추지 않음 (알람·일시정지에도 돎) → 원판은 게이트 앞에서 기다림
        if (!_beltRunning) return;   // 수동으로 멈춘 경우만
        foreach (var d in Discs.Where(x => x.Location == DiscLocation.MainBelt).ToList())
        {
            var before = d.Mm;
            d.Mm = Math.Min(_o.MainBeltLengthMm, d.Mm + BeltSpeed * dt);
            if (before < _o.Cam1AtMm && d.Mm >= _o.Cam1AtMm) Inspect(d);
            if (d.Mm >= _o.MainBeltLengthMm) d.Location = DiscLocation.Gate;
        }
    }

    private void Inspect(Disc d)
    {
        var procMs = 95 + _rng.Next(35);
        var angle = Math.Round(_rng.NextDouble() * 40 - 20, 1);
        InspectionRecord rec;
        if (_t < _cam1StaleUntil)
        {
            rec = new(d.No, Now, InspectResult.Unknown, [], angle, 0, "카메라1 영상 없음");
            Emit("INSPECT_FAIL", d.No, inspection: rec);
        }
        else
        {
            var r = _rng.NextDouble();
            var result = r < _o.ProbOk ? InspectResult.Ok : r < _o.ProbOk + _o.ProbNg ? InspectResult.Ng : InspectResult.Unknown;
            if (result == InspectResult.Unknown)
            {
                rec = new(d.No, Now, result, [], angle, procMs, "기준 마크 못 찾음");
                Emit("INSPECT_FAIL", d.No, inspection: rec);
            }
            else
            {
                var dies = new[] { "D1", "D2", "D3", "D4" }.Select(n => new DieResult(n, DieState.Normal)).ToArray();
                if (result == InspectResult.Ng)
                {
                    var count = _rng.NextDouble() < 0.75 ? 1 : 2;
                    foreach (var i in Enumerable.Range(0, 4).OrderBy(_ => _rng.Next()).Take(count))
                    {
                        var kind = _rng.NextDouble() switch { < 0.45 => DieState.Open, < 0.75 => DieState.Bridge, < 0.95 => DieState.MissingPad, _ => DieState.Other };
                        // 불량 위치: 스티커 중심 기준 mm, 그 다이(8.5 mm, 스티커 v0.2) 안에서. 기준은 TODO(R3)
                        var (sx, sy) = StickerGeometry.Sign(dies[i].Name);
                        double InDie() => StickerGeometry.DieCenterMm + (_rng.NextDouble() - 0.5) * StickerGeometry.DieMm * 0.9;
                        dies[i] = dies[i] with
                        {
                            State = kind,
                            XMm = Math.Round(sx * InDie(), 1),
                            YMm = Math.Round(sy * InDie(), 1),
                        };
                    }
                }
                rec = new(d.No, Now, result, dies, angle, procMs);
                Emit("INSPECTED", d.No, inspection: rec);
                CheckSpc(rec);
            }
        }
        d.Result = rec.Result;
        d.Inspection = rec;
        switch (rec.Result)
        {
            case InspectResult.Ok: OkCount++; break;
            case InspectResult.Ng: NgCount++; break;
            default: UnknownCount++; break;
        }
    }

    private void CheckSpc(InspectionRecord rec)
    {
        foreach (var die in rec.Dies)
        {
            var streak = _spcStreak[die.Name];
            if (die.State == DieState.Normal) { streak.Clear(); continue; }
            streak.Add(rec.Disc);
            if (streak.Count == 3)
                Raise("SPC_ALARM", $"{die.Name} 위치 불량 3연속 ({string.Join("·", streak.Select(n => $"#{n:00}"))})");
        }
    }

    private void StepGate(double dt)
    {
        if (_flight is not null)
        {
            if (_flightStuck) return;
            _flightLeft -= dt;
            _flight.Pos = Math.Clamp(1 - _flightLeft / _flight.FlightTotal, 0, 1);
            if (_flight.FlightTotal > 6 && _flightLeft <= _flight.FlightTotal - 4.0 && !_flightStuck)
            {
                // 도착 제한 시간을 넘음 → 걸림
                _flightStuck = true;
                Raise("STATION_ARRIVE_FAIL", $"게이트 연 뒤 제한 시간 안에 받침 도착 없음 — 원판 #{_flight.No:00}", _flight.No);
                return;
            }
            if (_flightLeft <= 0)
            {
                var d = _flight;
                _flight = null;
                if (d.FlightTotal > 4.0)
                    Raise("STATION_DELAY", $"게이트 연 뒤 {d.FlightTotal:0.0} s (기준 4 s). 원판은 도착함", d.No);
                d.Location = DiscLocation.Station;
                d.Pos = 0;
                _station = d;
                _stationMeasure = 0.5;
            }
            return;
        }
        // 인터록 ②: 알람 없음 · 대기 원판 · 받침 빔 · 로봇 이탈 · IN_FLIGHT 꺼짐
        var waiting = Discs.FirstOrDefault(x => x.Location == DiscLocation.Gate);
        if (waiting is null || !CanMoveOn || _station is not null || (_robot is not null && !_robot.ClearedStation)) return;
        var total = 2.6;
        if (Arm("STATION_ARRIVE_FAIL") || _rng.NextDouble() < _o.ProbStationFail) total = 99;
        else if (Arm("STATION_DELAY") || _rng.NextDouble() < _o.ProbStationDelay) total = 4.6;
        waiting.Location = DiscLocation.InFlight;
        waiting.Pos = 0;
        waiting.FlightTotal = total;
        _flight = waiting;
        _flightLeft = total;
        _flightStuck = false;
    }

    private void StepStation(double dt)
    {
        if (_station is null || _stationMeasure <= 0) return;
        _stationMeasure -= dt;
        if (_stationMeasure > 0) return;
        if (Arm("ID_MISMATCH") || _rng.NextDouble() < _o.ProbIdMismatch)
        {
            Raise("ID_MISMATCH", $"CAM3가 읽은 번호가 대기열과 다름 → #{_station.No:00} 판정 불가 처리", _station.No);
            if (_station.Result == InspectResult.Ok) OkCount--;
            else if (_station.Result == InspectResult.Ng) NgCount--;
            if (_station.Result != InspectResult.Unknown) UnknownCount++;
            _station.Result = InspectResult.Unknown;
        }
    }

    private void StepAgv(double dt)
    {
        if (_swapping is not null)
        {
            _swapLeft -= dt;
            if (_swapLeft <= 0)
            {
                Array.Clear(_swapping.Slots);
                _swapping.State = "LOADING";
                Emit("AGV_SWAP", to: _swapping.Name, detail: $"도크 {_swapping.Name} 교환 완료 → 빈 팔레트");
                _swapping = null;
                _palletsDirty = true;
            }
            return;
        }
        var full = Docks.FirstOrDefault(d => d.State == "FULL");
        if (full is null) return;
        if (Spare <= 0)
        {
            if (!_noSpareRaised) { Raise("NO_SPARE", "가득 찬 팔레트를 바꿀 예비 빈 팔레트가 없음"); _noSpareRaised = true; }
            return;
        }
        Spare--;
        _swapping = full;
        _swapping.State = "SWAPPING";
        _swapLeft = 8;
        Emit("AGV_SWAP", to: full.Name, detail: $"도크 {full.Name} 교환 시작 (예비 {Spare})");
        _palletsDirty = true;
    }

    private void StepDrain()
    {
        if (Run == RunState.Draining && _feedTimer < 0 && Discs.Count == 0)
        {
            if (_pauseCmdId is { } id)
            {
                // 일시정지로 비운 것 → PAUSED + 일시정지 완료, DRAIN_DONE은 안 보냄 (R1 11-17 ②)
                _pauseCmdId = null;
                SetRun(RunState.Paused);
                Finish(new CommandAck(id, AckStatus.Done));
                return;
            }
            SetRun(RunState.Idle);
            _drainCompleted = true;   // R1-07: 같은 line/state에 IDLE + drainCompleted
            _stateDirty = true;
            Emit("DRAIN_DONE");
        }
    }

    /// <summary>처리 중인 일시정지를 거부로 끝냄 (알람·비상정지).</summary>
    private void FailPause(string reason)
    {
        if (_pauseCmdId is not { } id) return;
        _pauseCmdId = null;
        Finish(new CommandAck(id, AckStatus.Err, reason));
    }

    private void Finish(CommandAck ack)
    {
        _done[ack.CmdId] = ack;
        _pendingAcks.Add((_t, ack));
    }

    // ===================== 알람 =====================

    private bool Has(string code) => Alarms.Any(a => a.Code == code);

    private bool Arm(string code) => _armed.Remove(code);

    private void Raise(string code, string detail, int? disc = null)
    {
        var info = AlarmCatalog.Get(code);
        var a = new ActiveAlarm($"A{++_alarmSeq}", code, info.Level, Now, info.Title, detail, disc, info.Fix);
        Alarms.Add(a);
        _alarmsDirty = true;
        Emit("ALARM", disc, detail: $"{info.Title} — {detail}", level: info.Level, alarmId: a.AlarmId);
        if (info.Level == AlarmLevel.Alarm && Run is RunState.Running or RunState.Draining or RunState.Paused)
        {
            FailPause($"알람 발생으로 일시정지가 중단됐습니다 ({info.Title})");
            _beforeAlarm = Run;
            SetRun(RunState.Alarm);
        }
    }

    /// <summary>원인이 남았으면 거부 이유, 없으면 null (신호표 8절 공통 ③).</summary>
    private string? CauseRemains(ActiveAlarm a) => a.Code switch
    {
        "BIN_FULL" when Bin >= _o.BinMax => $"수거함이 아직 가득합니다 ({Bin}/{_o.BinMax}). 비운 뒤 [수거함 비움] 신호를 먼저 보내세요",
        "STATION_ARRIVE_FAIL" or "PICK_FAIL" or "GATE_PASS" when a.Disc is int n && Discs.Any(d => d.No == n)
            => $"#{n:00} 원판이 아직 라인에 있습니다. 원판을 빼고 [원판 뺌] 신호를 먼저 보내세요",
        "COMM_LOST" when _t < _commLostUntil => "아직 통신이 돌아오지 않았습니다",
        "CAM1_STALE" when _t < _cam1StaleUntil => "카메라1 영상이 아직 없습니다",
        "MAG_EMPTY" when Magazine == 0 => "매거진이 아직 비어 있습니다. 보충 후 [매거진 보충] 신호를 먼저 보내세요",
        "NO_SPARE" when Spare == 0 && Docks.Any(d => d.State == "FULL") => "예비 빈 팔레트가 아직 없습니다. [빈 팔레트 반납] 신호를 먼저 보내세요",
        _ => null,
    };

    private void ClearAlarm(ActiveAlarm a, string user)
    {
        Alarms.Remove(a);
        _alarmsDirty = true;
        if (a.Code == "NO_SPARE") _noSpareRaised = false;
        if (a.Code == "PLOTTER_FAULT") _plotterStopped = false;
        Emit("ALARM_CLEARED", a.Disc, detail: a.Title, level: a.Level, alarmId: a.AlarmId, user: user);
        if (Run == RunState.Alarm && !AlarmActive)
            SetRun(_beforeAlarm);
    }

    private void SetRun(RunState s)
    {
        if (Run == s) return;
        Run = s;
        if (s != RunState.Idle) _drainCompleted = false;
        _stateDirty = true;
        Emit("RUN_STATE", detail: DisplayText.Of(s));
    }

    // ===================== 내보내기 =====================

    private void Emit(string type, int? disc = null, InspectionRecord? inspection = null, string? to = null, string? detail = null,
        AlarmLevel? level = null, string? alarmId = null, string? user = null)
        => _out.Add(new EventMessage(new LineEvent(++_eventId, Now, type, disc, inspection, to, detail, level, alarmId, user)));

    private IReadOnlyList<LineMessage> Flush()
    {
        if (_stateDirty || Math.Floor(_t) != Math.Floor(_t - 1e-9) || _t - _lastCountersAt >= 1)
        {
            _out.Add(new StateMessage(new LineStateInfo(Run, Mode, RecipeName, RecipeVersion, _lot, _runTime, _next?.Lot), R1Extras()));
            _stateDirty = false;
        }
        if (_t - _lastCountersAt >= 1)
        {
            _lastCountersAt = _t;
            _out.Add(new CountersMessage(Counters()));
            _out.Add(new LinksMessage(Links()));
        }
        foreach (var e in EquipSnapshot().Concat(ManualSnapshot()))
            if (!_lastEquip.TryGetValue(e.Key, out var prev) || prev != e)
            {
                _lastEquip[e.Key] = e;
                _out.Add(new EquipMessage(e));
            }
        _out.Add(new DiscsMessage(Discs.Select(d => new DiscPosition(d.No, d.Location, DiscPos(d), d.Result)).ToList()));
        if (_palletsDirty)
        {
            _palletsDirty = false;
            _out.Add(new PalletsMessage(Pallets()));
        }
        if (_alarmsDirty)
        {
            _alarmsDirty = false;
            _out.Add(new AlarmsMessage(Alarms.ToList()));
        }
        var result = _out.ToList();
        _out.Clear();
        return result;
    }

    private double DiscPos(Disc d) => d.Location switch
    {
        DiscLocation.MainBelt => d.Mm / _o.MainBeltLengthMm,
        DiscLocation.InFlight => d.Pos,
        DiscLocation.AuxBelt => d.Pos,
        _ => 0,
    };

    public LineCounters Counters()
    {
        var inspected = OkCount + NgCount + UnknownCount;
        while (_finished.Count > 0 && _finished.Peek() < _t - 300) _finished.Dequeue();
        var windowMin = Math.Max(1, Math.Min(5, _runTime / 60));
        var tput = _finished.Count / windowMin;
        var avail = _runTime > 0 ? _activeTime / _runTime : 0;
        var perf = Math.Min(1, tput / _o.TargetPerMin);
        var qual = inspected > 0 ? (double)(OkCount + NgCount) / inspected : 0;
        var yield = inspected > 0 ? 100.0 * OkCount / inspected : 0;
        if (!_o.CountersKpi) return new LineCounters(Input, OkCount, NgCount, UnknownCount);   // R1처럼 네 값만
        return new LineCounters(Input, OkCount, NgCount, UnknownCount, Math.Round(yield, 1), Math.Round(tput, 1),
            Math.Round(100 * avail * perf * qual), Math.Round(100 * avail), Math.Round(100 * perf), Math.Round(100 * qual));
    }

    private PalletsInfo Pallets()
        => new(Docks.Select(d => new PalletInfo(d.Name, d.Slots.ToArray(), d.State)).ToList(),
            _o.R1Spare switch { "omit" => null, "zero" => 0, _ => Spare }, Bin, _o.BinMax);

    // ---------- R1 신규 line/state 필드 (시험 선택, FakeOptions.R1*) ----------
    private bool _drainCompleted;

    /// <summary>시험 선택이 하나도 없으면 null (지금 가짜 라인 그대로). 값은 R1 확인요청서(11-21) 예시와 같게.</summary>
    private R1StateExtras? R1Extras()
    {
        var o = _o;
        if (o.R1RunHold == "" && o.R1RestartRecovery <= 0 && o.R1MesStorage == "" && !o.R1DrainCompleted && o.R1StartLot == "") return null;
        bool? hold = o.R1RunHold switch { "on" or "on-noreason" => true, "off" => false, _ => null };
        var reason = o.R1RunHold == "on"
            ? (o.R1RestartRecovery > 0 ? $"재시작 전 미완료 {o.R1RestartRecovery}건 · 원판의 위치를 현장에서 확인한 뒤 [복구 확인]을 누르세요."
                                       : "새 로트의 장비 적용과 MES 활성화가 확인될 때까지 운전을 보류합니다.")
            : null;
        var recovery = o.R1RestartRecovery > 0 ? new R1RestartRecovery("recovery-01", o.R1RestartRecovery) : null;
        var storage = o.R1MesStorage switch
        {
            "normal" => new R1MesStorage(0, 0, false, false, false, null),
            "delayed" => new R1MesStorage(128, 1, true, false, false, null),
            "feedhold" => new R1MesStorage(49900, 0, true, true, true, "로컬 저장 여유 부족으로 새 투입을 보류합니다."),
            _ => null,
        };
        var (allowed, blockReason) = StartLotGate(o.R1StartLot);
        return new R1StateExtras(hold, reason, recovery, storage, o.R1DrainCompleted ? _drainCompleted && Run == RunState.Idle : null,
            allowed, blockReason);
    }

    /// <summary>R1이 보낼 [착수] 가능 여부 흉내 (시험용 문구). "auto"는 IDLE + 대기 로트만 본다 — 실제 R1은 비움·복구·MES 대조까지 판단.</summary>
    private (bool? Allowed, string? Reason) StartLotGate(string mode) => mode switch
    {
        "auto" when Run != RunState.Idle => (false, "라인이 비고 정지한 IDLE에서만 착수할 수 있습니다."),
        "auto" when _next is null => (false, "착수할 대기 로트가 없습니다."),
        "auto" => (true, null),
        "block" => (false, "이전 레시피를 복구하는 중이라 착수를 보류합니다. (가짜 라인 시험)"),
        "block-noreason" => (false, null),
        _ => (null, null),
    };

    // ===================== 안쪽 타입 =====================

    public sealed class Disc(int no)
    {
        public int No { get; } = no;
        public DiscLocation Location { get; set; } = DiscLocation.MainBelt;
        public double Mm { get; set; }
        public double Pos { get; set; }
        public double FlightTotal { get; set; }
        public InspectResult? Result { get; set; }
        public InspectionRecord? Inspection { get; set; }
    }

    public sealed class Dock(string name, int slots)
    {
        public string Name { get; } = name;
        public int?[] Slots { get; } = new int?[slots];
        public string State { get; set; } = "LOADING";
        public int Filled => Slots.Count(s => s is not null);
    }

    private sealed class RobotJob(Disc disc, Dock? dock, int slot)
    {
        public Disc Disc { get; } = disc;
        public Dock? Dock { get; } = dock;   // null = 보조 벨트(NG·판정 불가)
        public int Slot { get; } = slot;
        public double T { get; set; }
        public bool Retried { get; set; }
        public bool MissAgain { get; set; }
        public bool ClearedStation { get; set; }
        public bool Placed { get; set; }
        public bool Failed { get; set; }
    }

    private enum AuxPhase { ToMark, Marking, ToBin }
}
