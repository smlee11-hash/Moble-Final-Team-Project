using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Options;
using WpfHmi.App.Infrastructure;
using WpfHmi.Core.Models;
using WpfHmi.Core.Options;
using WpfHmi.Core.Store;

namespace WpfHmi.App.ViewModels;

/// <summary>
/// ④ 수동 점검: 자동/수동 전환 + 장치 카드 5개(공급·주 벨트, 고정부·보조 벨트, 로봇, XY 플로터, 카메라). 장치 버튼은 수동 모드에서만 켜짐.
/// 모든 동작은 MANUAL 명령으로 라인 컨트롤러에 보냄 (화면이 장비를 직접 움직이지 않음).
/// </summary>
public sealed partial class ManualViewModel : PageViewModel
{
    private readonly LineStore _store;
    private readonly CommandService _commands;
    private readonly IDialogService _dialog;

    /// <summary>
    /// 명령 기록이 있는 카드: feeder(공급·주 벨트) · clamp(고정부·보조 벨트, 12-07 팀장 결정) · robot · plotter.
    /// 카메라 카드는 영상만 (CAM1 한 장 시험 버튼·AGV 카드는 12-12 시연용 정리로 뺌 — 명령 규격은 그대로).
    /// </summary>
    private static readonly Dictionary<string, string> CardOf = new()
    {
        ["feeder"] = "feeder", ["mainbelt"] = "feeder",
        ["auxbelt"] = "clamp",
        ["robot"] = "robot", ["plotter"] = "plotter",
    };

    public ManualViewModel(LineStore store, CommandService commands, IDialogService dialog, IOptions<LineOptions> options) : base("수동 점검")
    {
        _store = store;
        _commands = commands;
        _dialog = dialog;
        Poses = options.Value.RobotPoses.Select(RobotPoseNames.Choice).ToList();
        SpeedMin = options.Value.MainBeltSpeedMin;
        SpeedMax = options.Value.MainBeltSpeedMax;
        SelectedPose = Poses.FirstOrDefault()?.Id;
        foreach (var card in CardOf.Values.Distinct()) Logs[card] = [];
        _store.PropertyChanged += OnStoreChanged;
        _store.AlarmsChanged += OnAlarmsChanged;
        if (_store.Equip.TryGetValue("mainbelt", out var belt))
            belt.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(EquipItem.Received)) BeltToggleCommand.NotifyCanExecuteChanged(); };
        UpdateMode();
    }

    public LineStore Store => _store;

    // ---------- 자동 / 수동 ----------
    private RunState Run => _store.State?.Run ?? RunState.Booting;
    public bool IsManual => _store.State?.Mode == ControlMode.Manual;
    public bool IsAuto => !IsManual;

    [ObservableProperty] private string _modeText = "";
    [ObservableProperty] private Tone _modeTone = Tone.Neutral;
    [ObservableProperty] private SentCommand? _modeResult;

    /// <summary>보내지 않은 이유 등 안내 한 줄 (비면 숨김).</summary>
    [ObservableProperty] private string _noticeText = "";

    private void OnStoreChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LineStore.State)) UpdateMode();
        if (e.PropertyName is nameof(LineStore.Connection) or nameof(LineStore.LineControllerOnline))
        {
            _linkEpoch++;      // #154 점검: 이전 연결의 고정부 결과·열려 있는 닫기 확인창은 무효
            SetClamp(null);    // 끊김·재연결 → 미확인
        }
    }

    private void OnAlarmsChanged()
    {
        if (_store.ActiveAlarms.Any(a => a.Code is AuxClampCodes.Unconfirmed or SoftwareStopCodes.Alarm)) SetClamp(null);
        UpdateMode();
    }

    // ---------- H-018 소프트웨어 운전 정지 중 수동 구동 잠금 ----------
    /// <summary>line/state ESTOP 또는 SOFTWARE_STOP 알람이 남아 있음 → 장치 버튼 잠금.</summary>
    public bool SoftwareStopped => Run == RunState.EStop || SoftwareStop.Find(_store.ActiveAlarms) is not null;

    /// <summary>잠금 사유 한 줄 (아니면 빈 문자열).</summary>
    public string ManualLockText => SoftwareStopped ? SoftwareStop.ManualLockText : "";

    /// <summary>장치 버튼을 눌러도 됨 = 수동 모드 + 소프트웨어 정지 아님 (최종 허가는 R1 ACK).</summary>
    private bool DevicesOpen => IsManual && !SoftwareStopped;

    // ---------- 고정부 위치 (R1 #147 DONE.result.clampState) ----------
    // R1은 고정부 상태를 line/equip로 보내지 않음 → WPF가 아는 것은 이번 연결에서 받은 수동 고정부 완료 결과뿐.
    // 고정부 알람·소프트웨어 정지·끊김·고정부 명령을 새로 보냄·거부·미확인 → 다시 미확인. 상시 상태 필드는 미정 / 담당 R1 확인.
    private string? _clampState;

    /// <summary>MQTT·R1 연결이 바뀔 때마다 +1. 고정부 결과는 보낸 때와 같은 연결일 때만 위치로 씀, 닫기 확인창 [예] 직전 대조.</summary>
    private long _linkEpoch;

    public string ClampText => $"고정부: {DisplayText.ClampStateText(_clampState)}";
    private bool ClampKnown => _clampState is "OPEN" or "CLOSED";

    private void SetClamp(string? state)
    {
        if (_clampState == state) return;
        _clampState = state;
        OnPropertyChanged(nameof(ClampText));
    }

    public const string ClampUnknownTitle = "고정부 닫기";
    public const string ClampUnknownMessage = "고정부 위치 미확인 — 막대 주변 확인 후 닫기\n\n막대 주변에 손·원판·물건이 없는 것을 확인했습니까?";
    public const string ClampCloseChangedText = "상태가 바뀌어 [고정부 닫기]를 보내지 않음 — 연결·수동 모드·정지 상태를 확인하고 다시 누르세요";

    /// <summary>[고정부 닫기] 확인창 문구. 위치를 알아도 생략하지 않음 (#154 점검) — 아는 위치는 참고로만 적음.</summary>
    private string ClampCloseMessage => ClampKnown
        ? $"막대 주변 확인 후 닫기 (화면 표시: 고정부 {DisplayText.ClampStateText(_clampState)} — 이번 연결의 수동 완료 결과)\n\n막대 주변에 손·원판·물건이 없는 것을 확인했습니까?"
        : ClampUnknownMessage;

    /// <summary>
    /// [고정부 닫기]: 매번 확인창(기본 [아니요]). [예] 직전에 연결 순번·수동 모드·소프트웨어 정지를 다시 대조하고 바뀌었으면 보내지 않고 안내.
    /// </summary>
    private void CloseClamp()
    {
        var epoch = _linkEpoch;
        if (!_dialog.Confirm(ClampUnknownTitle, ClampCloseMessage)) return;
        if (_linkEpoch != epoch || !DevicesOpen)
        {
            NoticeText = ClampCloseChangedText;
            return;
        }
        Send("auxbelt", "clampClose", null);
    }

    private void UpdateMode()
    {
        if (IsManual)
        {
            ModeText = "수동 모드 — 장치를 하나씩 움직일 수 있습니다. 점검이 끝나면 [자동]으로 돌아가세요.";
            ModeTone = Tone.Warn;
        }
        else if (Run == RunState.EStop)
        {
            ModeText = $"■ {DisplayText.SoftwareStopText} 중 — 하드웨어 비상정지 아님. 정지 버튼을 해제하고 운전 화면 [복구 확인]으로 해제하세요.";
            ModeTone = Tone.Alarm;
        }
        else if (Run == RunState.Alarm)
        {
            ModeText = "■ 알람 중 — 알람 화면에서 원인을 처리하고 확인하세요. 수동 전환은 일시정지·정지 가능 상태에서만 됩니다.";
            ModeTone = Tone.Alarm;
        }
        else if (Run == RunState.Booting)
        {
            ModeText = "시작 준비 중 — 장치 응답을 확인하고 있습니다.";
            ModeTone = Tone.Neutral;
        }
        else if (Run is RunState.Paused or RunState.Idle)
        {
            ModeText = $"자동 모드 · {DisplayText.Of(Run)} — [수동]을 누르면 점검할 수 있습니다.";
            ModeTone = Tone.Neutral;
        }
        else
        {
            ModeText = $"자동 운전 중({DisplayText.Of(Run)}) — 수동 버튼은 잠겨 있습니다. 점검하려면 운전 화면에서 일시정지 후 수동으로 바꾸세요.";
            ModeTone = Tone.Neutral;
        }
        OnPropertyChanged(nameof(IsManual));
        OnPropertyChanged(nameof(IsAuto));
        OnPropertyChanged(nameof(SoftwareStopped));
        OnPropertyChanged(nameof(ManualLockText));
        SetManualCommand.NotifyCanExecuteChanged();
        SetAutoCommand.NotifyCanExecuteChanged();
        DoCommand.NotifyCanExecuteChanged();
        BeltToggleCommand.NotifyCanExecuteChanged();
        ApplySpeedCommand.NotifyCanExecuteChanged();
        MovePoseCommand.NotifyCanExecuteChanged();
    }

    // 계획서 9-1: 자동 → 수동은 일시정지·정지 가능 상태에서만 (최종 허가는 라인 컨트롤러)
    private bool CanSetManual() => !IsManual && Run is RunState.Paused or RunState.Idle;
    private bool CanSetAuto() => IsManual;

    [RelayCommand(CanExecute = nameof(CanSetManual))]
    private void SetManual()
    {
        if (!_dialog.Confirm("수동 모드로 전환", "수동 모드에서는 장치를 하나씩 직접 움직입니다.\n자동 운전 버튼은 잠깁니다. 수동으로 바꿀까요?"))
            return;
        ModeResult = _commands.Send(Cmds.SetMode, new Dictionary<string, string> { ["mode"] = "MANUAL" });
    }

    [RelayCommand(CanExecute = nameof(CanSetAuto))]
    private void SetAuto() => ModeResult = _commands.Send(Cmds.SetMode, new Dictionary<string, string> { ["mode"] = "AUTO" });

    // ---------- 장치 동작 ----------
    /// <summary>카드별 최근 명령 (최대 3개, 최근이 위).</summary>
    public Dictionary<string, ObservableCollection<SentCommand>> Logs { get; } = [];

    private bool CanDo(string? _) => DevicesOpen;

    /// <summary>
    /// 버튼 CommandParameter = "device:action" 또는 목표값이 있는 "device:action:value" (예: "robot:gripper:OPEN", "plotter:pen:UP").
    /// 고정부 위치를 모를 때 [고정부 닫기]는 확인창(기본 [아니요]). [고정부 열기]는 그대로 (UNKNOWN 해소 경로, R1 방향).
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanDo))]
    private void Do(string? deviceAction)
    {
        if (!DevicesOpen) return;
        var (device, action, value) = deviceAction?.Split(':') switch
        {
            [var d, var a] => (d, a, (string?)null),
            [var d, var a, var v] => (d, a, v),
            _ => ("", "", null),
        };
        if (device.Length == 0) return;
        if (device == "auxbelt" && action == "clampClose") { CloseClamp(); return; }
        Send(device, action, value);
    }

    public void Send(string device, string action, string? value)
    {
        var args = new Dictionary<string, string> { ["device"] = device, ["action"] = action };
        if (value is not null) args["value"] = value;
        var label = ManualActions.Label(device, action) + (value is null ? "" : $" ({ManualActions.ValueLabel(device, action, value)})");
        NoticeText = "";
        var sent = _commands.Send(Cmds.Manual, args, label);
        if (device == "auxbelt" && action is "clampOpen" or "clampClose") TrackClamp(sent);
        if (!CardOf.TryGetValue(device, out var card)) return;
        var log = Logs[card];
        log.Insert(0, sent);
        while (log.Count > 3) log.RemoveAt(log.Count - 1);
    }

    /// <summary>
    /// 고정부 명령: 보내는 순간 미확인 → 같은 연결에서 온 DONE.result.clampState로 확정. 다른 고정부 명령이 뒤에 나가면 앞 결과는 버림.
    /// #154 점검: 재연결 뒤 결과 조회로 온 이전 연결의 DONE은 명령 이력(카드 기록)에만 남고 현재 위치로 쓰지 않음.
    /// </summary>
    private SentCommand? _clampCmd;

    private void TrackClamp(SentCommand sent)
    {
        _clampCmd = sent;
        var epoch = _linkEpoch;
        SetClamp(null);
        sent.PropertyChanged += (_, e) =>
        {
            if (!ReferenceEquals(_clampCmd, sent) || _linkEpoch != epoch
                || e.PropertyName is not (nameof(SentCommand.Done) or nameof(SentCommand.Result))) return;
            if (sent.Done && sent.Result?.TryGetValue("clampState", out var s) == true) SetClamp(s);
        };
        if (sent.Done && sent.Result?.TryGetValue("clampState", out var now) == true) SetClamp(now);
    }

    /// <summary>
    /// 주 벨트 운전/정지 한 버튼: 지금 돌면 정지, 서 있으면 운전.
    /// R7-05: mainbelt 상태를 못 받았으면(R1 끊김·처음) 켤지 끌지 정할 수 없으므로 막는다.
    /// </summary>
    private bool CanBeltToggle() => DevicesOpen && _store.Equip.TryGetValue("mainbelt", out var b) && b.Received;

    [RelayCommand(CanExecute = nameof(CanBeltToggle))]
    private void BeltToggle()
        => Send("mainbelt", _store.Equip.TryGetValue("mainbelt", out var b) && b.State == EquipState.Run ? "stop" : "run", null);

    /// <summary>
    /// 주 벨트 속도 입력 (mm/s). 결정사항 11-25: 10~60 mm/s 정수 (범위는 Line:MainBeltSpeedMin/Max).
    /// 정수가 아니거나(소수·부호·빈칸) 범위 밖이면 [적용]이 꺼진다. 보내는 값(args.value)은 정수 문자열("25").
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplySpeedCommand))]
    private string _beltSpeedInput = "";

    public int SpeedMin { get; }
    public int SpeedMax { get; }

    /// <summary>입력란 옆 안내 (예: "10~60 정수").</summary>
    public string SpeedRangeText => $"{SpeedMin}~{SpeedMax} 정수";

    /// <summary>입력이 허용 범위의 정수이면 그 값. 숫자만 받는다(소수점·부호·공백 사이 글자 없음).</summary>
    public static int? ParseSpeed(string? text, int min, int max)
    {
        var t = text?.Trim() ?? "";
        if (t.Length is 0 or > 6 || !t.All(char.IsAsciiDigit)) return null;
        var v = int.Parse(t, System.Globalization.CultureInfo.InvariantCulture);
        return v >= min && v <= max ? v : null;
    }

    private int? SpeedValue => ParseSpeed(BeltSpeedInput, SpeedMin, SpeedMax);

    private bool CanApplySpeed() => DevicesOpen && SpeedValue is not null;

    [RelayCommand(CanExecute = nameof(CanApplySpeed))]
    private void ApplySpeed()
    {
        if (SpeedValue is { } v) Send("mainbelt", "speed", v.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>자세 목록: 콤보에는 한글 이름(Name), 고른 값(SelectedPose)과 보내는 movePose 값은 R4 자세 ID.</summary>
    public IReadOnlyList<PoseChoice> Poses { get; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(MovePoseCommand))]
    private string? _selectedPose;

    private bool CanMovePose() => DevicesOpen && !string.IsNullOrEmpty(SelectedPose);

    [RelayCommand(CanExecute = nameof(CanMovePose))]
    private void MovePose() => Send("robot", "movePose", SelectedPose);

    public string PoseHint => "R4가 실물 경로를 확인한 자세만 보냅니다 (보내는 값: 자세 ID)";
}
