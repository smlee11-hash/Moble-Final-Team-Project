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
/// ④ 수동 점검: 자동/수동 전환 + 장치 카드 6개. 장치 버튼은 수동 모드에서만 켜짐.
/// 모든 동작은 MANUAL 명령으로 라인 컨트롤러에 보냄 (화면이 장비를 직접 움직이지 않음).
/// </summary>
public sealed partial class ManualViewModel : PageViewModel
{
    private readonly LineStore _store;
    private readonly CommandService _commands;
    private readonly IDialogService _dialog;

    /// <summary>카드 이름: feeder(공급·주 벨트) · gate(게이트·보조 벨트) · robot · plotter · camera · agv.</summary>
    private static readonly Dictionary<string, string> CardOf = new()
    {
        ["feeder"] = "feeder", ["mainbelt"] = "feeder",
        ["gate"] = "gate", ["auxbelt"] = "gate",
        ["robot"] = "robot", ["plotter"] = "plotter", ["cam1"] = "camera", ["agv"] = "agv",
    };

    public ManualViewModel(LineStore store, CommandService commands, IDialogService dialog, IOptions<LineOptions> options) : base("수동 점검")
    {
        _store = store;
        _commands = commands;
        _dialog = dialog;
        Poses = options.Value.RobotPoses;
        SpeedMin = options.Value.MainBeltSpeedMin;
        SpeedMax = options.Value.MainBeltSpeedMax;
        SelectedPose = Poses.FirstOrDefault();
        foreach (var card in CardOf.Values.Distinct()) Logs[card] = [];
        _store.PropertyChanged += OnStoreChanged;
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

    private void OnStoreChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LineStore.State)) UpdateMode();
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
            ModeText = "■ 비상정지 중 — 모든 장치가 멈춰 있습니다. 라인 옆 비상정지 버튼을 해제한 뒤 알람 화면에서 확인하세요.";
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

    private bool CanDo(string? _) => IsManual;

    /// <summary>버튼 CommandParameter = "device:action" (예: "gate:open").</summary>
    [RelayCommand(CanExecute = nameof(CanDo))]
    private void Do(string? deviceAction)
    {
        if (deviceAction?.Split(':') is not [var device, var action]) return;
        Send(device, action, null);
    }

    public void Send(string device, string action, string? value)
    {
        var args = new Dictionary<string, string> { ["device"] = device, ["action"] = action };
        if (value is not null) args["value"] = value;
        var label = ManualActions.Label(device, action) + (value is null ? "" : $" ({value})");
        var sent = _commands.Send(Cmds.Manual, args, label);
        if (!CardOf.TryGetValue(device, out var card)) return;
        var log = Logs[card];
        log.Insert(0, sent);
        while (log.Count > 3) log.RemoveAt(log.Count - 1);
    }

    /// <summary>
    /// 주 벨트 운전/정지 한 버튼: 지금 돌면 정지, 서 있으면 운전.
    /// R7-05: mainbelt 상태를 못 받았으면(R1 끊김·처음) 켤지 끌지 정할 수 없으므로 막는다.
    /// </summary>
    private bool CanBeltToggle() => IsManual && _store.Equip.TryGetValue("mainbelt", out var b) && b.Received;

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

    private bool CanApplySpeed() => IsManual && SpeedValue is not null;

    [RelayCommand(CanExecute = nameof(CanApplySpeed))]
    private void ApplySpeed()
    {
        if (SpeedValue is { } v) Send("mainbelt", "speed", v.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    public IReadOnlyList<string> Poses { get; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(MovePoseCommand))]
    private string? _selectedPose;

    private bool CanMovePose() => IsManual && !string.IsNullOrEmpty(SelectedPose);

    [RelayCommand(CanExecute = nameof(CanMovePose))]
    private void MovePose() => Send("robot", "movePose", SelectedPose);

    public string PoseTodo => "자세 목록은 dev/robot_teach 예시(가상). 실물 티칭 후 로봇 서비스가 보내게 — TODO(R4)";
    public string CameraTodo => "영상 전달 방식 합의 전 — TODO(R3·R4·R5)";
}
