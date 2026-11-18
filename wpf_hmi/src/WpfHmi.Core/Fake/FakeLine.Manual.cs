using WpfHmi.Core.Models;
using WpfHmi.Core.Store;

namespace WpfHmi.Core.Fake;

/// <summary>가짜 라인 — 수동 점검 동작, 설비 연결 목록, 레시피 선택.</summary>
public sealed partial class FakeLine
{
    // ---------- 수동 점검 상태 (화면 표시용, 실물값 아님) ----------
    private bool _beltRunning = true;
    private double _beltSpeed = -1;            // -1 = 설정값(MainBeltMmPerSec)
    private bool _feederPushed;
    private bool _gateManualOpen;
    private string _auxManual = "정지";
    private string? _robotPose;
    private bool _gripperOpen = true;
    private bool _penDown;
    private double _plotX, _plotY;
    private string _plotPlace = "원점";

    private double BeltSpeed => _beltSpeed > 0 ? _beltSpeed : _o.MainBeltMmPerSec;
    private string RobotPose => _robotPose ?? (_o.RobotPoses.Length > 0 ? _o.RobotPoses[0] : "대기 자세");

    // ---------- 레시피 ----------
    private string? _recipeName;
    private int? _recipeVersion;
    private (string Name, int Version)? _pendingRecipe;
    public string RecipeName => _recipeName ?? _o.Recipe;
    public int RecipeVersion => _recipeVersion ?? _o.RecipeVersion;

    private void ApplyPendingRecipe()
    {
        if (_pendingRecipe is not { } p) return;
        _recipeName = p.Name;
        _recipeVersion = p.Version;
        _pendingRecipe = null;
        _stateDirty = true;
        Emit("OPERATOR", detail: $"레시피 {p.Name} v{p.Version} 적용");
    }

    /// <summary>MANUAL 명령 (수동 모드에서만). 거부면 이유.</summary>
    private string? ExecuteManual(LineCommand c)
    {
        if (Mode != ControlMode.Manual) return "수동 모드가 아닙니다";
        var device = Arg(c, "device");
        var action = Arg(c, "action");
        var value = Arg(c, "value");
        string? why = (device, action) switch
        {
            ("feeder", "push") => Do(() => _feederPushed = true),
            ("feeder", "retract") => Do(() => _feederPushed = false),
            ("feeder", "feed") => Magazine == 0 ? "매거진이 비었습니다"
                : _feedTimer >= 0 ? "공급 동작 중입니다"
                : Do(() => _feedTimer = 1.0),
            ("mainbelt", "run") => Do(() => _beltRunning = true),
            ("mainbelt", "stop") => Do(() => _beltRunning = false),
            ("mainbelt", "speed") => double.TryParse(value, out var v) && v > 0
                ? Do(() => _beltSpeed = v)
                : "속도 값이 올바르지 않습니다 (mm/s, 0보다 큰 수)",   // 허용 범위는 TODO(R2)
            ("gate", "open") => Do(OpenGateManually),
            ("gate", "close") => Do(() => _gateManualOpen = false),
            ("auxbelt", "toMark") => Do(() => _auxManual = "마킹 위치로 이동함"),
            ("auxbelt", "toBin") => Do(() => _auxManual = "수거함 쪽으로 이동함"),
            ("robot", "home") => Do(() => _robotPose = null),
            ("robot", "gripper") => Do(() => _gripperOpen = !_gripperOpen),
            ("robot", "movePose") => string.IsNullOrWhiteSpace(value) ? "자세 이름이 없습니다"
                : _o.RobotPoses.Length > 0 && !_o.RobotPoses.Contains(value) ? $"모르는 자세입니다 ({value})"
                : Do(() => _robotPose = value),
            ("plotter", "home") => Has("PLOTTER_FAULT") ? "플로터 알람 중입니다. 알람 확인 먼저" : Do(() => { _plotX = 0; _plotY = 0; _plotPlace = "원점"; }),
            ("plotter", "park") => Do(() => _plotPlace = "대기 위치"),
            ("plotter", "pen") => Do(() => _penDown = !_penDown),
            ("plotter", "testDot") => Has("PLOTTER_FAULT") ? "플로터 알람 중입니다. 알람 확인 먼저"
                : Do(() => { _plotX = 10; _plotY = 10; _plotPlace = "시험 점"; }),
            ("agv", "swapA") => StartSwap("A"),
            ("agv", "swapB") => StartSwap("B"),
            ("cam1", "snapTest") => _t < _cam1StaleUntil ? "카메라1 영상이 없습니다"
                : Do(() => Emit("OPERATOR", detail: $"CAM1 시험 촬영 · 기준 마크 3/3 · 판정 {95 + _rng.Next(35)} ms (가짜)")),
            _ => $"모르는 수동 동작입니다 ({device} · {action})",
        };
        if (why is null) Emit("OPERATOR", detail: $"수동 {ManualActions.Label(device, action)}" + (value is null ? "" : $" ({value})"), user: c.User);
        return why;
    }

    private static string? Do(Action a) { a(); return null; }

    private void OpenGateManually()
    {
        _gateManualOpen = true;
        var waiting = Discs.FirstOrDefault(x => x.Location == DiscLocation.Gate);
        if (waiting is not null && _station is null && _flight is null)
        {
            waiting.Location = DiscLocation.InFlight;
            waiting.Pos = 0;
            waiting.FlightTotal = 2.6;
            _flight = waiting;
            _flightLeft = 2.6;
            _flightStuck = false;
        }
    }

    private string? StartSwap(string dockName)
    {
        if (_swapping is not null) return "AGV가 이미 교환 중입니다";
        if (Spare <= 0) return "예비 빈 팔레트가 없습니다";
        var dock = Docks.First(d => d.Name == dockName);
        Spare--;
        _swapping = dock;
        dock.State = "SWAPPING";
        _swapLeft = 8;
        _palletsDirty = true;
        Emit("AGV_SWAP", to: dock.Name, detail: $"도크 {dock.Name} 교환 시작 (수동, 예비 {Spare})");
        return null;
    }

    /// <summary>RECIPE_SELECT: 정지 가능 상태면 바로, 아니면 다음 로트(= 다음 정지 가능)부터.</summary>
    private string? SelectRecipe(LineCommand c)
    {
        var name = Arg(c, "name");
        if (string.IsNullOrWhiteSpace(name) || !int.TryParse(Arg(c, "version"), out var ver)) return "레시피 이름·버전이 없습니다";
        _pendingRecipe = (name, ver);
        if (Run is RunState.Idle or RunState.Booting) ApplyPendingRecipe();
        else Emit("OPERATOR", detail: $"레시피 {name} v{ver} 선택 — 다음 로트부터 (지금 로트가 끝나면 적용)", user: c.User);
        return null;
    }

    // ---------- 설비 연결 (line/link) ----------
    private IReadOnlyList<LinkStatus> Links()
    {
        var comm = _t < _commLostUntil;
        LinkStatus L(string device, string owner, string address, bool ok = true)
            => new(device, owner, address, ok, ok ? 5 + _rng.Next(35) : null, ok ? Now : null);
        // 주소는 실물이 정해지면 R1이 보냄 — 가짜는 "가짜"로만 표시 (지어내지 않음)
        // R1 줄은 R1 예제(contracts/messages r1Online)와 같은 모양: 이름 "라인 컨트롤러 (C#)", owner R1, 지연 없음, lastSeen 있음
        return
        [
            new("라인 컨트롤러 (C#)", LineStore.LineControllerOwner, "가짜 라인 (화면 안 시뮬레이션)", true, null, Now),
            L("아두이노 (공급·벨트·게이트)", "R2", "가짜 장치", !comm),
            L("검사 서비스 (CAM1)", "R3", "가짜 장치", _t >= _cam1StaleUntil),
            L("로봇 서비스 (myCobot·CAM3)", "R4", "가짜 장치"),
            L("마킹 서비스 (플로터·CAM2)", "R5", "가짜 장치", !Has("PLOTTER_FAULT")),
            L("MES 서버", "R6", "가짜 MES (화면 안)"),
            L("AGV", "R6", "가짜 장치"),
        ];
    }

    // ---------- 수동 점검 화면에 쓰는 설비 상태 ----------
    private IEnumerable<EquipStatus> ManualSnapshot()
    {
        yield return new("mainbelt", _beltRunning ? EquipState.Run : EquipState.Idle,
            $"{(_beltRunning ? "운전" : "정지")} · {BeltSpeed:0} mm/s");
        yield return new("auxbelt", _aux is not null ? EquipState.Run : EquipState.Idle,
            _aux is not null ? $"운전 · #{_aux.No:00}" : _auxManual);
        yield return new("plotter", Has("PLOTTER_FAULT") ? EquipState.Down : EquipState.Idle,
            $"{(Has("PLOTTER_FAULT") ? "Alarm" : "Idle")} · {_plotPlace} · X {_plotX:0.00} · Y {_plotY:0.00} · 펜 {(_penDown ? "내림" : "올림")}");
        yield return new("cam2", EquipState.Idle, "영상 정상 (가짜)");
        yield return new("cam3", EquipState.Idle, "영상 정상 (가짜)");
    }
}
