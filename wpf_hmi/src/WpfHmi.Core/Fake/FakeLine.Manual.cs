using WpfHmi.Core.Models;
using WpfHmi.Core.Store;

namespace WpfHmi.Core.Fake;

/// <summary>가짜 라인 — 수동 점검 동작, 설비 연결 목록, 지금 레시피.</summary>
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
    private string _clampState = "UNKNOWN";   // R1 #147 DONE.result.clampState 흉내 (시작은 미확인)

    /// <summary>이번 수동 명령의 DONE.result (R1 #147 흉내). 없으면 null.</summary>
    private IReadOnlyDictionary<string, string?>? _manualResult;

    private double BeltSpeed => _beltSpeed > 0 ? _beltSpeed : _o.MainBeltMmPerSec;
    private string RobotPose => _robotPose ?? (_o.RobotPoses.Length > 0 ? _o.RobotPoses[0] : RobotPoseNames.R4Ids[0]);

    // ---------- 레시피 (지금 로트의 레시피 — 로트·레시피는 MES가 정함, 11-18) ----------
    private string? _recipeName;
    private int? _recipeVersion;
    public string RecipeName => _recipeName ?? _o.Recipe;
    public int RecipeVersion => _recipeVersion ?? _o.RecipeVersion;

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
            // W14: 실물과 같은 검사 — 10~60 mm/s 정수 (결정사항 11-25). 예전엔 "0보다 큰 수"만 봐서 0.5·200도 받았음
            ("mainbelt", "speed") => int.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var v)
                                     && v >= _o.ManualSpeedMin && v <= _o.ManualSpeedMax
                ? Do(() => _beltSpeed = v)
                : $"속도 값이 올바르지 않습니다 ({_o.ManualSpeedMin}~{_o.ManualSpeedMax} mm/s 정수)",
            // R1 #147: 고정부·보조 벨트 (게이트·toMark·toBin은 화면에서 삭제 — 아래 가짜 시험용 처리는 그대로 둠)
            ("auxbelt", "clampOpen" or "clampClose") => Do(() =>
            {
                _clampState = action == "clampOpen" ? "OPEN" : "CLOSED";
                _manualResult = new Dictionary<string, string?> { ["clampState"] = _clampState, ["clampBasis"] = "ESTIMATED" };
            }),
            ("auxbelt", "run") => _clampState != "OPEN" ? "고정부 열림을 확인하세요." : Do(() => _auxManual = "운전"),
            ("auxbelt", "stop") => Do(() => _auxManual = "정지"),
            ("gate", "open") => Do(OpenGateManually),
            ("gate", "close") => Do(() => _gateManualOpen = false),
            ("auxbelt", "toMark") => Do(() => _auxManual = "마킹 위치로 이동함"),
            ("auxbelt", "toBin") => Do(() => _auxManual = "수거함 쪽으로 이동함"),
            ("robot", "home") => Do(() => _robotPose = null),
            ("robot", "gripper") => value is "OPEN" or "CLOSED" ? Do(() => _gripperOpen = value == "OPEN")
                : "그리퍼 목표를 OPEN 또는 CLOSED로 지정하세요.",
            ("robot", "movePose") => string.IsNullOrWhiteSpace(value) ? "자세 이름이 없습니다"
                : _o.RobotPoses.Length > 0 && !_o.RobotPoses.Contains(value) ? $"모르는 자세입니다 ({value})"
                : Do(() => _robotPose = value),
            ("plotter", "home") => Has("PLOTTER_FAULT") ? "플로터 알람 중입니다. 알람 확인 먼저" : Do(() => { _plotX = 0; _plotY = 0; _plotPlace = "원점"; }),
            ("plotter", "park") => Do(() => _plotPlace = "대기 위치"),
            ("plotter", "pen") => value is "UP" or "DOWN" ? Do(() => _penDown = value == "DOWN")
                : "펜 목표를 UP 또는 DOWN으로 지정하세요.",
            ("plotter", "testDot") => Has("PLOTTER_FAULT") ? "플로터 알람 중입니다. 알람 확인 먼저"
                : Do(() =>
                {
                    _plotX = 10; _plotY = 10; _plotPlace = "시험 점";
                    _manualResult = new Dictionary<string, string?> { ["pointVerified"] = null };   // 가짜는 CAM2 판정 없음
                }),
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
        // 실물 R1처럼 운전·비우기 중(또는 수동 모드에서 켬)일 때만 "운전" — 알람·일시정지·대기면 R1은 주 벨트 출력을 끔
        // (12-01 R1 로그: 알람과 함께 mainbelt IDLE "펄스 출력 꺼짐"). W23 [원판 뺌] 잠금이 가짜 라인에서도 실물과 같게.
        var beltOn = _beltRunning && (Run is RunState.Running or RunState.Draining || Mode == ControlMode.Manual);
        yield return new("mainbelt", beltOn ? EquipState.Run : EquipState.Idle,
            $"{(beltOn ? "운전" : "정지")} · {BeltSpeed:0} mm/s");
        yield return new("auxbelt", _aux is not null ? EquipState.Run : EquipState.Idle,
            _aux is not null ? $"운전 · #{_aux.No:00}" : _auxManual);
        yield return new("plotter", Has("PLOTTER_FAULT") ? EquipState.Down : EquipState.Idle,
            $"{(Has("PLOTTER_FAULT") ? "Alarm" : "Idle")} · {_plotPlace} · X {_plotX:0.00} · Y {_plotY:0.00} · 펜 {(_penDown ? "내림" : "올림")}");
        yield return new("cam2", EquipState.Idle, "영상 정상 (가짜)");
        yield return new("cam3", EquipState.Idle, "영상 정상 (가짜)");
    }
}
