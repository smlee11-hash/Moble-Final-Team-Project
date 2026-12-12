using System.ComponentModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Options;
using WpfHmi.App.ViewModels;
using WpfHmi.Core.Camera;
using WpfHmi.Core.Mes;
using WpfHmi.Core.Models;
using WpfHmi.Core.Options;
using WpfHmi.Core.Store;

namespace WpfHmi.App.Shell;

/// <summary>공통 틀(B안): 위쪽 띠 · 위쪽 탭 · 공정 흐름 띠(+ 알람 요약) · 화면 전환. 데이터는 LineStore에서.</summary>
public sealed partial class ShellViewModel : ObservableObject
{
    private readonly LineStore _store;
    private readonly CommandService _commands;
    private readonly DispatcherTimer _clockTimer;
    private bool _windowShown = true;

    public ShellViewModel(
        LineStore store, CommandService commands,
        IOptions<LineOptions> lineOptions,
        MainViewModel main, WaferViewModel wafer, AlarmViewModel alarm,
        ManualViewModel manual, StatsViewModel stats, RecipeViewModel recipe,
        IOptions<DevOptions>? dev = null, MesStatus? mesStatus = null, CameraFeed? cameraFeed = null)
    {
        CameraPreview = new CameraPreviewViewModel(cameraFeed);
        IsResendEnabled = dev?.Value.AllowResend == true;
        _mesStatus = mesStatus ?? new MesStatus();
        _mesStatus.PropertyChanged += (_, _) => UpdateMes();
        UpdateMes();
        _store = store;
        _commands = commands;
        _commands.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(CommandService.PauseInProgress)) OnPropertyChanged(nameof(RunStateText));
        };
        var line = lineOptions.Value;
        _r1StateV2 = line.R1StateV2;
        OperatorName = string.IsNullOrWhiteSpace(line.Operator) ? "-" : line.Operator;
        IsFakeMode = line.IsFake;
        BrokerText = $"MQTT {line.BrokerHost}";
        AlarmPage = alarm;

        Pages = [main, wafer, alarm, manual, stats, recipe];
        foreach (var p in Pages)
            p.PropertyChanged += OnPagePropertyChanged;
        main.IsSelected = true;

        FlowNodes = LineFlow.Stations.Select(s => new FlowNodeViewModel(s, store.Equip[s.Key])
        {
            NoAlarmReason = () => DisplayText.NoAlarmDownText(_store.ActiveAlarms.Count > 0,
                _store.R1ExtrasKnown ? _store.R1Extras.RunHold : null, _store.R1Extras.RunHoldReason, _commands.LastRejectText),
        }).ToList();
        _commands.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(CommandService.LastRejectText)) RefreshFlowReasons(); };
        _store.PropertyChanged += (_, e) => { if (e.PropertyName is nameof(LineStore.R1Extras) or nameof(LineStore.R1ExtrasReceived)) RefreshFlowReasons(); };
        _store.AlarmsChanged += RefreshFlowReasons;

        _store.PropertyChanged += OnStoreChanged;
        _store.AlarmsChanged += UpdateAlarms;
        UpdateState();
        UpdateAlarms();

        Now = DateTime.Now;
        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) => Now = DateTime.Now;
        _clockTimer.Start();
    }

    private void RefreshFlowReasons()
    {
        foreach (var node in FlowNodes) node.RefreshReason();
    }

    // ---------- 탭 · 화면 ----------
    public IReadOnlyList<PageViewModel> Pages { get; }
    public AlarmViewModel AlarmPage { get; }
    public CameraPreviewViewModel CameraPreview { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WindowTitle))]
    private PageViewModel? _currentPage;

    public void SetWindowShown(bool shown)
    {
        _windowShown = shown;
        UpdateCameraPreview();
    }

    partial void OnCurrentPageChanged(PageViewModel? value) => UpdateCameraPreview();

    private void UpdateCameraPreview()
    {
        var cameraPage = CurrentPage is (MainViewModel or ManualViewModel);
        if (!cameraPage) CameraPreview.IsEnlarged = false;   // 크게 보기는 카메라 화면에서만 (창을 내렸다 올리면 그대로)
        CameraPreview.SetVisible(_windowShown && cameraPage);
    }

    public string WindowTitle => $"웨이퍼 검사 라인 · {CurrentPage?.Title}";

    private void OnPagePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(PageViewModel.IsSelected) || sender is not PageViewModel page || !page.IsSelected)
            return;
        foreach (var p in Pages)
            if (!ReferenceEquals(p, page))
                p.IsSelected = false;
        CurrentPage = page;
        if (ReferenceEquals(page, AlarmPage)) MarkAlarmsSeen();
    }

    [RelayCommand]
    private void OpenAlarmPage() => AlarmPage.IsSelected = true;

    // ---------- 위쪽 띠 ----------
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RunStateText), nameof(RunTone))]
    private RunState _runState = RunState.Booting;

    /// <summary>
    /// 운전 상태 글자. R1은 일시정지를 받으면 DRAINING을 거쳐 PAUSED로 가므로,
    /// 내가 보낸 일시정지가 진행 중이면 "비우기 중" 대신 일시정지로 보여 준다 (R1 11-17 ②).
    /// </summary>
    public string RunStateText => DisplayText.RunText(RunState, _commands.PauseInProgress, DrainDone);

    /// <summary>
    /// 비우기 완료 판정. Line:R1StateV2 꺼짐 = W-9 방식(DRAIN_DONE 이벤트 + IDLE).
    /// 켜짐 = 같은 line/state의 run=IDLE + drainCompleted=true만 따름 (R1-07, 이벤트는 이력에만). 모르면(R1 끊김 등) 일반 표시.
    /// </summary>
    private bool DrainDone => _r1StateV2
        ? _store.R1ExtrasKnown && _store.R1Extras.DrainCompleted == true
        : _store.DrainFinished;

    private readonly bool _r1StateV2;
    public Tone RunTone => DisplayText.ToneOf(RunState);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ControlModeText))]
    private ControlMode _controlMode = ControlMode.Auto;

    public string ControlModeText => DisplayText.Of(ControlMode);

    [ObservableProperty] private string _recipeText = "-";

    /// <summary>"현재 L-001 · 다음 L-002 (적용 대기)" / "로트 없음" (11-19). 레시피는 현재 로트 것.</summary>
    [ObservableProperty] private string _lotText = DisplayText.NoLotText;

    // 연결 표시 (●/○)
    [ObservableProperty] private bool _lineControllerConnected;
    [ObservableProperty] private bool _mqttConnected;

    // MES ●○?: 가짜 MES는 늘 ●, 진짜 MES는 마지막 조회 성공 ● / 실패 ○ / 켜고 첫 조회 전 ? (W-8)
    private readonly MesStatus _mesStatus;
    [ObservableProperty] private bool _mesConnected;
    [ObservableProperty] private string _mesDot = "?";
    [ObservableProperty] private string _mesToolTip = "";

    private void UpdateMes()
    {
        var s = _mesStatus;
        MesConnected = s.IsOnline;
        MesDot = s.Online switch { true => s.Warning.Length > 0 ? "▲" : "●", false => "○", null => "?" };
        MesToolTip = !s.IsHttp ? "가짜 MES (이번 실행 동안 받은 라인 기록)"
            : $"MES {s.Address}" + (s.Warning.Length > 0 ? $" · {s.Warning}" : "") + (s.StaleText.Length > 0 ? $" · {s.StaleText}" : "");
    }

    public bool IsFakeMode { get; }
    public bool IsMqttMode => !IsFakeMode;

    /// <summary>개발 기능(같은 번호 다시 보내기)이 켜져 있음 → 위쪽에 표시해서 평소 운전에 켜 둔 채로 두지 않게.</summary>
    public bool IsResendEnabled { get; }

    /// <summary>mqtt 모드의 위쪽 칩: 어느 브로커에 붙는지.</summary>
    public string BrokerText { get; }

    /// <summary>
    /// 라인 컨트롤러 ●/○/? — 가짜·mqtt 같은 규칙. 판정은 LineStore.LineControllerOnline (line/link의 R1 줄) 한 곳.
    /// ● R1 connected:true / ○ R1 connected:false (LWT 포함) / ? line/link를 아직 못 받음 또는 WPF의 MQTT가 끊김
    /// (WPF가 끊겼을 뿐 R1은 살아 있을 수 있으므로 ○가 아니라 ?. 다시 붙으면 유지 발행된 line/link로 ●/○).
    /// </summary>
    [ObservableProperty] private string _lineControllerDot = "?";

    /// <summary>MQTT 연결이 끊겨 화면 값이 마지막으로 받은 값(오래됨)일 때.</summary>
    [ObservableProperty] private bool _isStale;

    public string OperatorName { get; }

    [ObservableProperty] private DateTime _now;

    private void OnStoreChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(LineStore.State) or nameof(LineStore.Connection) or nameof(LineStore.LineControllerOnline)) UpdateState();
        if (e.PropertyName is nameof(LineStore.DrainFinished) or nameof(LineStore.R1Extras) or nameof(LineStore.R1ExtrasKnown))
            OnPropertyChanged(nameof(RunStateText));
        if (e.PropertyName == nameof(LineStore.TopAlarm)) UpdateAlarms();
    }

    private void UpdateState()
    {
        var connected = _store.Connection == ConnectionState.Connected;
        var online = connected ? _store.LineControllerOnline : null;
        LineControllerConnected = online == true;           // 글자 색
        R1Offline = online != true;
        AlarmPage.R1Offline = R1Offline;
        LineControllerDot = online switch { true => "●", false => "○", null => "?" };
        if (IsMqttMode)
        {
            MqttConnected = connected;
            IsStale = !connected && _store.LastMessageAt is not null;
        }
        var s = _store.State;
        if (s is null) return;
        var wasEStop = RunState == RunState.EStop;
        RunState = s.Run;
        ControlMode = s.Mode;
        if (wasEStop != (RunState == RunState.EStop)) UpdateAlarms();
        RecipeText = $"{s.Recipe} v{s.RecipeVersion}";
        LotText = DisplayText.LotText(s.Lot, s.NextLot);
        OnPropertyChanged(nameof(RunStateText));
    }

    // ---------- R1 미연결 · 이전 기록 (W4, 11-30 A11 · R7-06) ----------
    /// <summary>
    /// 라인 컨트롤러가 ●가 아님 (○ 끊김 · ? 아직 모름 · WPF MQTT 끊김). 이때 공정 칸·현재 로트·알람은 유지 발행된
    /// 예전 값(예: 11-28 로트·알람)일 수 있으므로 흐리게 + "R1 미연결 · 이전 기록". R1 connected 확인 뒤 정상 표시.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OfflineOpacity), nameof(AlarmOfflineOpacity))]
    private bool _r1Offline = true;

    public const string R1OfflineText = "R1 미연결 · 이전 기록";
    public double OfflineOpacity => R1Offline ? 0.45 : 1.0;

    /// <summary>알람 요약은 덜 흐리게 — 이전 기록이라도 걸린 알람의 제목·내용은 읽혀야 함 (#87 점검).</summary>
    public double AlarmOfflineOpacity => R1Offline ? AlarmViewModel.OfflineAlarmOpacity : 1.0;

    // ---------- 공정 흐름 띠 + 알람 요약 ----------
    public IReadOnlyList<FlowNodeViewModel> FlowNodes { get; }

    /// <summary>W3: 누른 공정 칸 (아래 상세). 같은 칸을 다시 누르거나 [닫기]면 null.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFlowDetail))]
    private FlowNodeViewModel? _selectedFlowNode;
    public bool HasFlowDetail => SelectedFlowNode is not null;

    partial void OnSelectedFlowNodeChanged(FlowNodeViewModel? oldValue, FlowNodeViewModel? newValue)
    {
        if (oldValue is not null) oldValue.IsOpen = false;
        if (newValue is not null) newValue.IsOpen = true;
    }

    [RelayCommand]
    private void ToggleFlowNode(FlowNodeViewModel? node)
        => SelectedFlowNode = node is null || ReferenceEquals(node, SelectedFlowNode) ? null : node;

    [ObservableProperty] private bool _hasAlarmSummary;

    /// <summary>작업자가 아직 알람 화면에서 보지 않은 새 알람·경고가 있음 → 알람 요약 깜빡임.</summary>
    [ObservableProperty] private bool _hasUnseenAlarm;

    private readonly HashSet<string> _seen = [];

    private void MarkAlarmsSeen()
    {
        foreach (var a in _store.ActiveAlarms) _seen.Add(a.AlarmId);
        HasUnseenAlarm = false;
    }
    [ObservableProperty] private Tone _alarmSummaryTone = Tone.Neutral;
    [ObservableProperty] private string _alarmSummaryLevel = "";
    [ObservableProperty] private string _alarmSummaryText = "";

    private void UpdateAlarms()
    {
        if (AlarmPage.IsSelected) MarkAlarmsSeen();
        else HasUnseenAlarm = _store.ActiveAlarms.Any(a => !_seen.Contains(a.AlarmId));

        // 개수는 화면 묶음 기준: 알람은 한 건씩, 경고는 같은 종류를 하나로 (AlarmGroup)
        var groups = AlarmGroup.Make(_store.ActiveAlarms);
        var top = _store.TopAlarm;
        var alarms = groups.Count(g => g.Level == AlarmLevel.Alarm);
        var warns = groups.Count - alarms;
        HasAlarmSummary = top is not null;
        AlarmPage.BadgeText = alarms > 0 ? $"■ {alarms + warns}" : warns > 0 ? $"▲ {warns}" : "";
        // 소프트웨어 운전 정지(line/state ESTOP, H-018-R7-1)는 알람·경고보다 먼저, 가장 잘 보이는 자리에
        if (RunState == RunState.EStop)
        {
            AlarmSummaryTone = Tone.Alarm;
            AlarmSummaryLevel = "■ " + DisplayText.SoftwareStopText;
            AlarmSummaryText = "하드웨어 비상정지 아님 — 정지 버튼 해제·현장 확인 뒤 운전 화면 [복구 확인]";
            return;
        }
        if (top is null)
        {
            AlarmSummaryTone = Tone.Neutral;
            AlarmSummaryLevel = "알람·경고 없음";
            AlarmSummaryText = "지난 기록은 알람 화면에서";
            return;
        }
        AlarmSummaryTone = alarms > 0 ? Tone.Alarm : Tone.Warn;
        AlarmSummaryLevel = alarms > 0
            ? $"■ 알람 {alarms}" + (warns > 0 ? $" · ▲ 경고 {warns}" : "")
            : $"▲ 경고 {warns}";
        var topCount = groups.First(g => g.Items.Contains(top)).Count;
        AlarmSummaryText = $"{top.Ts:HH:mm:ss} {top.Title}" + (topCount > 1 ? $" ×{topCount}" : top.Disc is int n ? $" #{n:00}" : "");
    }
}
