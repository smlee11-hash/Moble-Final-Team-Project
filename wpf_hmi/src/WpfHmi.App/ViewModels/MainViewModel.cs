using System.ComponentModel;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Options;
using WpfHmi.App.Infrastructure;
using WpfHmi.Core.Camera;
using WpfHmi.Core.Mes;
using WpfHmi.Core.Models;
using WpfHmi.Core.Options;
using WpfHmi.Core.Store;

namespace WpfHmi.App.ViewModels;

/// <summary>① 운전 화면: 지표 8 · 라인 상태도(원판 위치) · 운전 조작 · 최근 검사 · 카메라 · 이벤트 기록.</summary>
public sealed partial class MainViewModel : PageViewModel
{
    private readonly LineStore _store;
    private readonly CommandService _commands;
    private readonly IDialogService _dialog;
    private readonly WaferViewModel? _wafer;

    public MainViewModel(LineStore store, CommandService commands, IDialogService dialog, WaferViewModel? wafer = null,
        StartLotService? startLot = null, IOptions<LineOptions>? lineOptions = null, LiveKpiService? liveKpi = null,
        CameraFeed? cameraFeed = null) : base("운전")
    {
        _cameraFeed = cameraFeed;
        if (_cameraFeed is not null)
        {
            _cameraFeed.Changed += OnCameraChanged;
            _cameraFeed.FrameShown += OnCameraChanged;
        }
        _liveKpi = liveKpi;
        if (_liveKpi is not null) _liveKpi.Changed += UpdateLiveKpi;
        R1Status = new R1StatusPanel(store, lineOptions?.Value.R1StateV2 == true);
        _r1StateV2 = lineOptions?.Value.R1StateV2 == true;
        _wafer = wafer;
        _startLot = startLot;
        if (_startLot is not null)
        {
            _startLot.Changed += OnStartLotChanged;
            _startLot.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is nameof(StartLotService.Text) or nameof(StartLotService.Tone)) OnStartLotChanged();
            };
        }
        _store = store;
        _commands = commands;
        _dialog = dialog;
        UpdateNextAction();
        Kpis = [_input, _ok, _ng, _unknown, _yield, _tput, _oee, _uptime];
        _store.PropertyChanged += OnStoreChanged;
        _store.AlarmsChanged += UpdateNextAction;
        _store.AlarmsChanged += OnAlarmsForRecovery;   // 고정부 알람·남은 조건·승인 잠금 (H-016-R7-1)
        _store.AlarmsChanged += () => { NotifySoftwareStop(); NotifyRunButtons(); StartLotCommand.NotifyCanExecuteChanged(); };   // H-018
        _commands.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(CommandService.Last)) OnPropertyChanged(nameof(LastCommand));
            if (e.PropertyName == nameof(CommandService.PauseInProgress)) NotifyRunButtons();
        };
        WaferCells = DieCell.From(null);
        if (_store.Equip.TryGetValue("mainbelt", out var belt)) belt.PropertyChanged += (_, _) => UpdateBelt();
        UpdateBelt();
        if (_store.Equip.TryGetValue("feeder", out var feeder)) feeder.PropertyChanged += (_, _) => UpdateMagazine();
        UpdateMagazine();
        UpdateLiveKpi();
        EventsView = new ListCollectionView(_store.Events) { Filter = o => !OnlyAlarms || o is EventRow { Tone: not Tone.Neutral } };
    }

    // ---------- 이벤트 기록 ----------
    /// <summary>이벤트 기록 보기 (최근이 위, 최대 200건). "알람·경고만" 거르기.</summary>
    public ListCollectionView EventsView { get; }

    [ObservableProperty] private bool _onlyAlarms;

    partial void OnOnlyAlarmsChanged(bool value) => EventsView.Refresh();

    public LineStore Store => _store;

    // ---------- 지표 8 ----------
    private readonly KpiTile _input = new("투입"), _ok = new("OK"), _ng = new("NG"), _unknown = new("판정 불가"),
        _yield = new("수율", "%"), _tput = new("처리량", "장/분"), _oee = new("OEE", "%"), _uptime = new("가동 시간");
    public IReadOnlyList<KpiTile> Kpis { get; }

    /// <summary>수율·처리량·OEE의 출처·마지막 갱신 (MES HTTP). 조회 실패면 경고 색.</summary>
    [ObservableProperty] private string _kpiNote = "";
    [ObservableProperty] private Tone _kpiNoteTone = Tone.Neutral;

    private readonly LiveKpiService? _liveKpi;
    private string? _kpiLot;
    private bool _kpiLotSeen;

    // ---------- 상태도 ----------
    [ObservableProperty] private IReadOnlyList<DiscDot> _discDots = [];
    [ObservableProperty] private IReadOnlyList<SlotCell> _slots = [];
    [ObservableProperty] private string _palletAText = "팔레트 A";
    [ObservableProperty] private string _palletBText = "팔레트 B";
    [ObservableProperty] private string _binText = "-";
    [ObservableProperty] private string _magazineText = DisplayText.UnknownStateText;
    [ObservableProperty] private string _beltText = "주 벨트";

    // ---------- 최근 검사 ----------
    [ObservableProperty] private IReadOnlyList<DieCell> _waferCells;
    [ObservableProperty] private string _inspDisc = "-";
    [ObservableProperty] private string _inspResult = "";
    [ObservableProperty] private Tone _inspTone = Tone.Neutral;
    [ObservableProperty] private string _inspDetail = "검사 결과를 기다리는 중";
    [ObservableProperty] private string _inspTime = "";
    [ObservableProperty] private string _lastNgText = "";

    // ---------- 카메라 ----------
    // 각 카메라 프로그램이 --stream-port로 켠 MJPEG를 받음 (Camera:Cam1Url·Cam2Url·Cam3Url, CameraFeed).
    // 고른 탭 하나만 연결, 다른 화면이거나 창을 내리면 끊음. 주소가 비면 "영상 연결 전".
    private readonly CameraFeed? _cameraFeed;
    private bool _windowShown = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CameraCaption), nameof(CameraTodo))]
    private string _camera = "CAM1";

    /// <summary>카메라 담당 고정 (v0.3 약속 ②): CAM1 R3, CAM2 R5, CAM3 R4.</summary>
    public string CameraCaption => Camera switch
    {
        "CAM1" => "검사 · R3",
        "CAM2" => "마킹 위치 · R5",
        _ => "받침·팔레트 · R4",
    };

    /// <summary>영상이 없을 때 가운데 작은 글 (주소가 없을 때 설정 안내).</summary>
    public string CameraTodo => _cameraFeed?.State is CameraLinkState.Connecting or CameraLinkState.Live or CameraLinkState.Stale
        ? ""
        : $"주소 미정 / 담당 {CameraOwner} 확인 — Camera:{CameraKey}Url";

    private string CameraKey => Camera switch { "CAM1" => "Cam1", "CAM2" => "Cam2", _ => "Cam3" };
    private string CameraOwner => Camera switch { "CAM1" => "R3", "CAM2" => "R5", _ => "R4" };

    /// <summary>오른쪽 아래 상태 ("● 영상 수신" / "영상 끊김 · 마지막 hh:mm:ss" / "영상 연결 전").</summary>
    public string CameraStatus => _cameraFeed?.StatusText is { Length: > 0 } t ? t : "영상 연결 전";

    /// <summary>보일 최신 JPEG (없으면 null → 카메라 모양 + 안내).</summary>
    public byte[]? CameraJpeg => _cameraFeed?.Latest;

    public bool CameraHasVideo => CameraJpeg is not null;
    public bool CameraNoVideo => !CameraHasVideo;

    /// <summary>영상 끊김이면 마지막 장면 위에 노란 띠.</summary>
    public bool CameraStale => _cameraFeed?.State == CameraLinkState.Stale && CameraHasVideo;

    [RelayCommand]
    private void SelectCamera(string cam) => Camera = cam;

    partial void OnCameraChanged(string value) => UpdateCameraLink();

    protected override void OnSelectionChanged(bool selected) => UpdateCameraLink();

    /// <summary>창이 보이는지 (내림·숨김이면 false → 영상 연결 끊음). ShellWindow가 부름.</summary>
    public void SetWindowShown(bool shown)
    {
        _windowShown = shown;
        UpdateCameraLink();
    }

    private void UpdateCameraLink()
    {
        _cameraFeed?.Show(IsSelected && _windowShown ? Camera : null);
        OnCameraChanged();
    }

    private void OnCameraChanged()
    {
        OnPropertyChanged(nameof(CameraJpeg));
        OnPropertyChanged(nameof(CameraHasVideo));
        OnPropertyChanged(nameof(CameraNoVideo));
        OnPropertyChanged(nameof(CameraStatus));
        OnPropertyChanged(nameof(CameraStale));
        OnPropertyChanged(nameof(CameraTodo));
    }

    // ---------- 원판 이력 보기 (② 화면으로) ----------
    private bool CanShowHistory() => _wafer is not null && _store.LastInspection is not null;

    [RelayCommand(CanExecute = nameof(CanShowHistory))]
    private async Task ShowHistory()
    {
        if (_wafer is not null && _store.LastInspection is { } r) await _wafer.ShowDiscAsync(r.Disc);
    }

    // ---------- 운전 조작 ----------
    public SentCommand? LastCommand => _commands.Last;
    private RunState Run => _store.State?.Run ?? RunState.Booting;
    private bool Manual => _store.State?.Mode == ControlMode.Manual;

    // 계획서 9-1 표 + R1 11-17 회신: 운전 상태별 버튼 (최종 허가는 라인 컨트롤러가 ack로)
    // 운전·비우기 결과를 기다리는 동안은 운전·비우기를 잠금 (빠른 두 번 누름·엇갈린 명령 방지).
    // 일시정지는 기다리는 중에도 열어 둠. 단 내가 보낸 일시정지가 진행 중이면 운전·일시정지를 잠금 (R1이 거부함).
    private SentCommand? _runCmd;
    private bool RunCmdPending => _runCmd is { IsFinal: false };
    private bool Pausing => _commands.PauseInProgress;

    /// <summary>MQTT가 끊기면 보내도 R1에 닿지 않으므로 운전 버튼·작업자 신호를 잠금 (계획서 7-2).</summary>
    private bool Online => _store.Connection == ConnectionState.Connected;

    /// <summary>착수를 보낸 뒤 착수 완료(DONE + line/state.lot = 대상)가 아니면 운전 잠금 (ERR·미확인 포함, 11-19).</summary>
    private bool StartLotLocked => _startLot?.RunLocked == true;

    /// <summary>
    /// 라인 컨트롤러(R1)가 살아 있음 — 위쪽 띠 ●와 같은 값 (LineStore.LineControllerOnline, line/link의 R1 줄).
    /// 끊김(○)·미확인(?)이면 운전 시작을 잠금. WPF의 MQTT가 끊기면 LineStore가 null로 바꿈.
    /// </summary>
    private bool LineControllerOnline => _store.LineControllerOnline == true;

    private bool CanRun() => Online && LineControllerOnline && !RunCmdPending && !Pausing && !Manual && !StartLotLocked && !RunHeld
                             && !SoftwareStopped && Run is RunState.Paused or RunState.Draining or RunState.Idle;

    // ---------- H-018 버튼 소프트웨어 운전 정지 (R1 #147 · H-018-R7-1) ----------
    /// <summary>line/state ESTOP이거나 SOFTWARE_STOP 알람이 남아 있음 → [운전]·[착수] 잠금 (R1이 IDLE을 먼저 보내도 알람이 남으면 잠금).</summary>
    public bool SoftwareStopped => Run == RunState.EStop || SoftwareStopAlarmAny is not null;

    /// <summary>받은 목록의 정지 알람 (잠금 판단용 — 연결이 끊겨 예전 목록이어도 잠그는 쪽).</summary>
    private ActiveAlarm? SoftwareStopAlarmAny => SoftwareStop.Find(_store.ActiveAlarms);

    /// <summary>이번 연결에서 받은 최신 line/alarm의 정지 알람 ([복구 확인] 송신용).</summary>
    private ActiveAlarm? SoftwareStopAlarm => _store.AlarmsKnown ? SoftwareStopAlarmAny : null;

    public bool ShowSoftwareStop => SoftwareStopped;
    public string SoftwareStopHeader => SoftwareStop.Header;

    /// <summary>① 버튼 눌림 ② 정지 잠금 ③ 장치별 정지 미확인. 정지가 아니면 빈 문자열.</summary>
    public string SoftwareStopStage => SoftwareStopAlarmAny is { } a ? SoftwareStop.Stage(a)
        : Run == RunState.EStop ? "정지 알람 대기 — R1의 SOFTWARE_STOP 알람을 아직 받지 못했습니다" : "";

    private void NotifySoftwareStop()
    {
        OnPropertyChanged(nameof(SoftwareStopped));
        OnPropertyChanged(nameof(ShowSoftwareStop));
        OnPropertyChanged(nameof(SoftwareStopStage));
    }

    /// <summary>
    /// #87 점검: R1이 line/state runHold:true를 보냄 (Line:R1StateV2 + R1 ● + 새 상태 받음일 때만) → [운전] 잠금.
    /// 모르면(누락·끊김) 막지 않음 — 그때는 R1 ● 조건과 R1의 ACK 거부가 지킴.
    /// </summary>
    private bool RunHeld => _r1StateV2 && _store.R1ExtrasKnown && _store.R1Extras.RunHold == true;

    /// <summary>[운전]이 운전 보류로 잠긴 이유 (버튼 아래 한 줄, 없으면 숨김).</summary>
    public string RunBlockedText => SoftwareStopped ? SoftwareStop.RunLockText
        : RunHeld ? $"[운전] 잠금 · {DisplayText.RunHoldText(_store.R1Extras.RunHoldReason)}" : "";
    private bool CanPause() => Online && !Pausing && Run is RunState.Running or RunState.Draining;
    private bool CanDrain() => Online && !RunCmdPending && !Pausing && Run == RunState.Running;

    private void SendRunCommand(string cmd)
    {
        var sent = _commands.Send(cmd);
        if (cmd != Cmds.Pause) _runCmd = sent;
        sent.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(SentCommand.IsFinal)) NotifyRunButtons(); };
        NotifyRunButtons();
    }

    private void NotifyRunButtons()
    {
        OnPropertyChanged(nameof(RunBlockedText));
        StartRunCommand.NotifyCanExecuteChanged();
        PauseCommand.NotifyCanExecuteChanged();
        DrainCommand.NotifyCanExecuteChanged();
        UpdateNextAction();
    }

    // ---------- 지금 할 일 (W2) ----------
    /// <summary>운전 조작 맨 위 한 줄 (크게). 판단은 Core NextAction 한 곳.</summary>
    [ObservableProperty] private string _nextActionText = "";
    [ObservableProperty] private Tone _nextActionTone = Tone.Neutral;

    private void UpdateNextAction()
    {
        if (_store is null) return;   // 생성 중
        (NextActionText, NextActionTone) = NextAction.Of(Online, _store.LineControllerOnline, _store.State,
            _store.ActiveAlarms, _store.AlarmsKnown, Recovery is not null, CanStartLot(), _startLot?.GateText ?? "", CanRun(),
            _r1StateV2 && _store.R1ExtrasKnown ? _store.R1Extras.RunHold : null, _store.R1Extras.RunHoldReason);
    }
    private bool CanSignal() => Online && Run != RunState.EStop;

    [RelayCommand(CanExecute = nameof(CanRun))]
    private void StartRun() => SendRunCommand(Cmds.Run);

    [RelayCommand(CanExecute = nameof(CanPause))]
    private void Pause() => SendRunCommand(Cmds.Pause);

    [RelayCommand(CanExecute = nameof(CanDrain))]
    private void Drain()
    {
        if (_dialog.Confirm(DisplayText.DrainLabel, "새 원판 공급을 멈추고, 라인에 들어간 원판을 끝까지 처리한 뒤 정지합니다.\n비우고 정지할까요?"))
            SendRunCommand(Cmds.Drain);
    }

    // ---------- 로트 착수 (11-19) ----------
    private readonly StartLotService? _startLot;

    private bool CanStartLot() => _startLot?.CanStart == true && !SoftwareStopped;
    private bool CanRecheckStartLot() => _startLot?.CanRecheck == true;

    /// <summary>[착수 · L-002] — 대기 로트가 없으면 [착수].</summary>
    public string StartLotButtonText => _store.State?.NextLot is { } n ? $"착수 · {n}" : "착수";

    /// <summary>[착수] 아래 한 줄: "MES 예약 로트 L-… 를 장비에 적용" (W2).</summary>
    public string StartLotHint => DisplayText.StartLotHint(_store.State?.NextLot);

    public string StartLotText => _startLot?.ShownText ?? "";
    public Tone StartLotTone => _startLot?.ShownTone ?? Tone.Neutral;
    public bool ShowRecheck => _startLot?.Phase == StartLotPhase.Unconfirmed;
    public bool ShowLockedNote => _startLot?.ShowLockedNote == true;
    public string LockedNote => DisplayText.StartLotLockedNote;

    [RelayCommand(CanExecute = nameof(CanStartLot))]
    private void StartLot() => _startLot?.Start();

    /// <summary>[결과 다시 확인] — 같은 번호로 조회 + line/state 다시 받기. 착수를 다시 보내지 않음.</summary>
    [RelayCommand(CanExecute = nameof(CanRecheckStartLot))]
    private void RecheckStartLot() => _startLot?.Recheck();

    private void OnStartLotChanged()
    {
        OnPropertyChanged(nameof(StartLotText));
        OnPropertyChanged(nameof(StartLotTone));
        OnPropertyChanged(nameof(ShowRecheck));
        OnPropertyChanged(nameof(ShowLockedNote));
        OnPropertyChanged(nameof(StartLotButtonText));
        OnPropertyChanged(nameof(StartLotHint));
        StartLotCommand.NotifyCanExecuteChanged();
        RecheckStartLotCommand.NotifyCanExecuteChanged();
        NotifyRunButtons();
    }

    [RelayCommand(CanExecute = nameof(CanSignal))]
    private void MagRefilled() => _commands.Send(Cmds.MagRefilled);

    [RelayCommand(CanExecute = nameof(CanSignal))]
    private void BinEmptied() => _commands.Send(Cmds.BinEmptied);

    [RelayCommand(CanExecute = nameof(CanSignal))]
    private void PalletReturned() => _commands.Send(Cmds.PalletReturned);

    // ---------- 반영 ----------
    private void OnStoreChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(LineStore.State): UpdateState(); NotifySoftwareStop(); NotifyRunButtons(); break;
            case nameof(LineStore.LineControllerOnline):
                UpdateBelt();
                StartRunCommand.NotifyCanExecuteChanged();   // R1 끊김·미확인·다시 붙음 → 바로 다시 판정
                break;
            case nameof(LineStore.Connection):
                UpdateBelt();
                NotifyRunButtons();
                MagRefilledCommand.NotifyCanExecuteChanged();
                BinEmptiedCommand.NotifyCanExecuteChanged();
                PalletReturnedCommand.NotifyCanExecuteChanged();
                break;
            case nameof(LineStore.Counters): UpdateCounters(); break;
            case nameof(LineStore.Discs): UpdateDiscs(); break;
            case nameof(LineStore.Pallets): UpdatePallets(); break;
            case nameof(LineStore.PalletsKnown): UpdatePallets(); UpdateSpare(); break;   // H-020: 끊기면 칸 점유 미확인
            case nameof(LineStore.LastInspection): UpdateInspection(); break;
            case nameof(LineStore.LastNg): UpdateLastNg(); break;
        }
        if (e.PropertyName is nameof(LineStore.Connection) or nameof(LineStore.LineControllerOnline) or nameof(LineStore.AlarmsKnown))
        {
            NotifySoftwareStop();
            _clampEpoch++;   // 끊김·재연결 → 열려 있는 고정부 확인창 무효 (#116 점검 ②)
            _linkEpoch++;    // R7-21·R7-22: 열려 있는 복구 확인창도 무효 → 재승인
        }
        if (e.PropertyName == nameof(LineStore.LineControllerOnline) && _store.LineControllerOnline == true)
            _clampDoneAlarmIds.Clear();   // R1 재연결 → 완료 목록 비움 (재시작 뒤 같은 번호 재사용 대비)
        if (e.PropertyName is nameof(LineStore.R1Extras) or nameof(LineStore.R1ExtrasKnown) or nameof(LineStore.Connection)
            or nameof(LineStore.AlarmsKnown) or nameof(LineStore.LineControllerOnline)) UpdateRecovery();
        if (e.PropertyName is nameof(LineStore.R1Extras) or nameof(LineStore.R1ExtrasKnown))
        {
            NotifyRunButtons();   // 운전 보류 → [운전] 잠금·이유
            OnPropertyChanged(nameof(StartLotText));   // 진행 중 로트·다음 로트 없음 = 보류 아님 (W2)
            OnPropertyChanged(nameof(StartLotTone));
        }
        if (e.PropertyName is nameof(LineStore.State) or nameof(LineStore.Discs) or nameof(LineStore.DrainFinished)
            or nameof(LineStore.R1Extras) or nameof(LineStore.R1ExtrasKnown) or nameof(LineStore.DiscsReceived)
            or nameof(LineStore.Connection) or nameof(LineStore.LineControllerOnline))
        {
            OnPropertyChanged(nameof(DrainProgressText));
            OnPropertyChanged(nameof(HasDrainProgress));
        }
        UpdateNextAction();
    }

    // ---------- W10 비우고 정지 진행 ----------
    /// <summary>"비우고 정지 중 · 남은 원판 N장" → "비우고 정지 완료 · 남은 원판 0장". 아니면 빈 문자열.</summary>
    /// #106 Codex 점검: 이번 연결에서 line/discs를 받기 전·MQTT/R1 끊김 동안은 남은 수 대신 "미확인" (예전: 0장·끊기기 전 수량).
    /// 비우기 완료 신호(DRAIN_DONE·drainCompleted) 뒤 완료 표시는 그대로.
    public string DrainProgressText => DisplayText.DrainProgress(Run, _commands.PauseInProgress, RemainingDiscs,
        _store.DrainFinished || (_store.R1ExtrasKnown && _store.R1Extras.DrainCompleted == true));
    public bool HasDrainProgress => DrainProgressText.Length > 0;

    private int? RemainingDiscs => _store.Connection == ConnectionState.Connected && _store.LineControllerOnline != false && _store.DiscsReceived
        ? _store.Discs.Count : null;

    private void UpdateState()
    {
        var s = _store.State;
        if (s is null) return;
        _uptime.Value = FormatUptime(s.UptimeSec);
        var lot = LineStateInfo.LotOrNull(s.Lot);
        if (_kpiLotSeen && lot != _kpiLot) _liveKpi?.LotChanged();   // 로트 바뀜(없음 포함) → 앞 로트 KPI를 바로 지우고 다시 조회
        (_kpiLot, _kpiLotSeen) = (lot, true);
        UpdateLiveKpi();   // 운전 상태만 바뀌어도(예: 로트 끝나 IDLE) KPI 표시 여부 다시 판단
        UpdateMagazine();
        StartRunCommand.NotifyCanExecuteChanged();
        PauseCommand.NotifyCanExecuteChanged();
        DrainCommand.NotifyCanExecuteChanged();
        MagRefilledCommand.NotifyCanExecuteChanged();
        BinEmptiedCommand.NotifyCanExecuteChanged();
        PalletReturnedCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(StartLotButtonText));
        OnPropertyChanged(nameof(StartLotHint));
        OnPropertyChanged(nameof(StartLotText));
        OnPropertyChanged(nameof(StartLotTone));
        StartLotCommand.NotifyCanExecuteChanged();
    }

    /// <summary>탄창 표시 = line/equip/feeder. 못 받았으면(R1 끊김 포함) 예전 값 대신 "상태 미확인" (R7-05, EquipItem.DisplayStatus).</summary>
    private void UpdateMagazine()
        => MagazineText = _store.Equip.TryGetValue("feeder", out var f) ? f.DisplayStatus : DisplayText.UnknownStateText;

    /// <summary>
    /// 주 벨트 문구 = line/equip/mainbelt (라인 상태 RUN과 따로 — 실제 출력 상태).
    /// WPF MQTT 끊김·R1 끊김(○)·R1 모름(?)·아직(다시) 못 받음은 "상태 미확인".
    /// </summary>
    private void UpdateBelt()
    {
        var b = _store.Equip.TryGetValue("mainbelt", out var item) ? item : null;
        BeltText = DisplayText.BeltText(Online && LineControllerOnline, b?.Received == true, b?.State ?? EquipState.Idle, b?.Status);
    }

    public static string FormatUptime(double sec)
    {
        var t = TimeSpan.FromSeconds(sec);
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes:00}:{t.Seconds:00}";
    }

    /// <summary>
    /// 지표 8칸 중 투입·OK·NG·판정 불가 = R1 line/counters 그대로 (R1-09). 수율·처리량·OEE는 <see cref="UpdateLiveKpi"/> (MES HTTP).
    /// 본문에 없는 값은 0이 아니라 "미확인".
    /// </summary>
    private void UpdateCounters()
    {
        var c = _store.Counters;
        if (c is null) return;
        static string N(int? v) => v?.ToString() ?? DisplayText.UnknownText;
        _input.Value = N(c.Input);
        _ok.Value = N(c.Ok);
        _ng.Value = N(c.Ng);
        _ng.Tone = c.Ng > 0 ? Tone.Alarm : Tone.Neutral;
        _unknown.Value = N(c.Unknown);
    }

    /// <summary>
    /// 수율·처리량·OEE = MES HTTP 이번 로트 (R1-09, Mes:KpiPollSec마다). line/counters의 같은 이름 값은 쓰지 않는다.
    /// 아직 못 받음·실패·시간 초과·로트 바뀐 직후·MES가 값을 안 줌 → "미확인" (0 아님). 아래 줄에 마지막 갱신 시각.
    /// </summary>
    private void UpdateLiveKpi()
    {
        var k = _liveKpi?.Current;
        var s = _store.State;
        var match = LiveKpi.Match(k, s?.Run, s?.Lot);   // 라인이 RUN 계열이고 같은 로트일 때만 값 (종료 로트 KPI 다시 뜨지 않게)
        var shown = match == LiveKpiMatch.Shown ? k : null;
        static string D(double? v, string f) => v?.ToString(f) ?? DisplayText.UnknownText;
        _yield.Value = D(shown?.YieldPct, "0.0");
        _tput.Value = D(shown?.ThroughputPerMin, "0.0");
        _oee.Value = D(shown?.OeePct, "0");
        (KpiNote, KpiNoteTone) = KpiNoteText(_liveKpi is not null, k, _liveKpi?.UpdatedAt, match, LineStateInfo.LotOrNull(s?.Lot));
    }

    /// <summary>KPI 출처 줄 문구. match = <see cref="LiveKpi.Match"/> (생략하면 k만 보고 판단 — 라인 대조 없음).</summary>
    public static (string Text, Tone Tone) KpiNoteText(bool enabled, LiveKpi? k, DateTime? updatedAt,
        LiveKpiMatch? match = null, string? lineLot = null)
    {
        if (!enabled) return ("수율·처리량·OEE: MES 조회 없음", Tone.Neutral);
        var at = updatedAt is DateTime t ? $"마지막 갱신 {t:HH:mm:ss}" : "갱신 기록 없음";
        if (k is null) return (updatedAt is null ? "수율·처리량·OEE (MES): 조회 중 · 갱신 기록 없음" : $"수율·처리량·OEE (MES): 미확인 · {at}",
            updatedAt is null ? Tone.Neutral : Tone.Warn);
        if (k.LotKey is null || match == LiveKpiMatch.NoLineLot) return ($"수율·처리량·OEE (MES): 진행 중 로트 없음 · {at}", Tone.Neutral);
        if (match == LiveKpiMatch.OtherLot)
            return ($"수율·처리량·OEE (MES): 미확인 · MES 로트 {k.LotNo} ≠ 라인 로트 {lineLot} · {at}", Tone.Warn);
        if (match == LiveKpiMatch.MesLotDone) return ($"수율·처리량·OEE (MES): 미확인 · MES 로트 종료 · {at}", Tone.Warn);
        if (match == LiveKpiMatch.MesLotPending) return ($"수율·처리량·OEE (MES): 미확인 · MES 로트 대기 · {at}", Tone.Warn);
        if (match == LiveKpiMatch.MesLotUnknown) return ($"수율·처리량·OEE (MES): 미확인 · MES 로트 상태 미확인 · {at}", Tone.Warn);
        return ($"수율·처리량·OEE (MES, 로트 {k.LotNo}) · {at}", Tone.Neutral);
    }

    /// <summary>상태도 원판 (R1-09): 받은 목록 그대로 (빈 배열이면 비움). result 생략 = 결과 미정.</summary>
    private void UpdateDiscs()
        => DiscDots = _store.Discs.Select(d => { var (x, y) = DiagramLayout.Of(d); return new DiscDot(d.Disc, x, y, d.Result); }).ToList();

    /// <summary>
    /// 팔레트·수거함 (R1 line/pallets). slots의 null = 확인된 번호 없음, state LOADING 적재 중 / FULL 가득 / SWAPPING 교환 중.
    /// H-020-R7-1: slotStates가 있으면 칸마다 번호 · 번호 없는 점유 · 비움 · 미확인(?)으로, 없으면(null) 예전 번호 기준.
    /// R1·MQTT가 끊겨 line/pallets를 다시 받기 전(PalletsKnown false)에는 slotStates가 있던 도크의 칸 점유를 미확인으로.
    /// spare = 교체용 빈 팔레트 (생략 = 미확인, 0 = 0개). bin·binMax 생략 = 미확인.
    /// </summary>
    private void UpdatePallets()
    {
        var p = _store.Pallets;
        if (p is null) return;
        var known = _store.PalletsKnown;
        var cells = new List<SlotCell>();
        foreach (var (pallet, i) in p.Pallets.Select((x, i) => (x, i)))
        {
            var top = i == 0 ? DiagramLayout.SlotAY : DiagramLayout.SlotBY;
            var states = SlotStatesOf(pallet, known);
            for (var s = 0; s < pallet.Slots.Count; s++)
            {
                var x = DiagramLayout.SlotX + s * DiagramLayout.SlotPitch;
                var no = pallet.Slots[s];
                cells.Add(states is null
                    ? new SlotCell(no is int n ? $"{n:00}" : "", no is not null, x, top)
                    : states[s] switch
                    {
                        SlotState.Occupied => new SlotCell(no is int m ? $"{m:00}" : "", true, x, top,
                            TipText: no is int k ? $"#{k:00} 적재 (CAM3 점유)" : "번호 없는 점유 (CAM3 점유 · R1 적재 기록 없음)"),
                        SlotState.Empty => new SlotCell("", false, x, top, TipText: "비움 (CAM3)"),
                        _ => new SlotCell("?", false, x, top, Unknown: true,
                            TipText: "미확인 (CAM3 관측 만료·교환 중·R1 연결 확인 전)"),
                    });
            }
        }
        Slots = cells;
        if (p.Pallets.Count > 0) PalletAText = PalletText(p.Pallets[0], known);
        if (p.Pallets.Count > 1) PalletBText = PalletText(p.Pallets[1], known);
        BinText = p.Bin is int bin && p.BinMax is int max ? $"{bin} / {max}" : DisplayText.UnknownText;
        UpdateSpare();
    }

    /// <summary>화면에 쓸 칸 점유. slotStates 없음 = null(예전 번호 기준). 연결 확인 전이면 모두 미확인.</summary>
    private static IReadOnlyList<SlotState>? SlotStatesOf(PalletInfo x, bool known)
        => x.SlotStates is not { } s ? null : known ? s : Enumerable.Repeat(SlotState.Unknown, x.Slots.Count).ToList();

    /// <summary>
    /// 팔레트 한 줄. 교환 중(SWAPPING)이 우선. slotStates가 있으면 OCCUPIED 수/칸 수 + "N칸 미확인" + "번호 없는 점유 N칸",
    /// 모든 칸이 미확인이면 "적재 미확인". 없으면 예전처럼 번호가 있는 칸 수.
    /// </summary>
    public static string PalletText(PalletInfo x, bool known = true)
    {
        if (x.State == "SWAPPING") return $"팔레트 {x.Dock} · 교환 중";
        var suffix = x.State switch { "FULL" => " 가득", "LOADING" => " · 적재 중", _ => "" };
        if (SlotStatesOf(x, known) is not { } states)
            return $"팔레트 {x.Dock} {x.Slots.Count(s => s is not null)}/{x.Slots.Count}{suffix}";
        var unknown = states.Count(s => s == SlotState.Unknown);
        if (states.Count > 0 && unknown == states.Count) return $"팔레트 {x.Dock} 적재 미확인 · {unknown}칸 미확인";
        var occupied = states.Count(s => s == SlotState.Occupied);
        var noNumber = states.Select((s, i) => s == SlotState.Occupied && x.Slots[i] is null).Count(b => b);
        var text = $"팔레트 {x.Dock} {occupied}/{states.Count}";
        if (unknown > 0) text += $" · {unknown}칸 미확인";
        if (noNumber > 0) text += $" · 번호 없는 점유 {noNumber}칸";
        return text + suffix;
    }

    /// <summary>
    /// 교체용 빈 팔레트. R1 끊김·MQTT 끊김 동안은 마지막 값 대신 미확인, 재접속 뒤 line/pallets를 다시 받으면 그 값 (Codex 점검 ④).
    /// </summary>
    private void UpdateSpare()
        => SpareText = _store.PalletsKnown && _store.Pallets?.Spare is int spare
            ? $"교체용 빈 팔레트 {spare}개"
            : $"교체용 빈 팔레트 {DisplayText.UnknownText}";

    /// <summary>교체용 빈 팔레트 (line/pallets.spare, R6 계산). 아직 못 받았으면 미확인.</summary>
    [ObservableProperty] private string _spareText = $"교체용 빈 팔레트 {DisplayText.UnknownText}";

    // ---------- 재시작 복구 확인 (contracts/messages/README.md, Line:R1StateV2일 때만) ----------
    private readonly bool _r1StateV2;
    private SentCommand? _recoveryCmd;

    /// <summary>R1이 보낸 restartRecovery (id가 있을 때만). R1 끊김·재접속 뒤 새 상태 전이면 null.</summary>
    private R1RestartRecovery? Recovery => _r1StateV2 && _store.R1ExtrasKnown
        && _store.R1Extras.RestartRecovery is { Id: { Length: > 0 } } r ? r : null;

    /// <summary>
    /// [복구 확인] 하나가 맡는 두 경로 — 섞이지 않게 누를 때 하나만 고름.
    /// 재시작 복구(line/state restartRecovery)가 있으면 그것 먼저 (R1은 재시작 복구 중에는 고정부 열기를 보류함),
    /// 없고 고정부 알람(AUX_CLAMP_UNCONFIRMED)이 있으면 고정부 열기 승인 (H-016-R7-1).
    /// </summary>
    /// H-018-R7-1: 소프트웨어 정지 알람(SOFTWARE_STOP)이 있으면 그것이 맨 먼저 — 정지 잠금 중에는 R1이 다른 복구를 진행하지 않음.
    private enum RecoveryKind { None, SoftwareStop, Restart, AuxClamp }

    private RecoveryKind Kind => SoftwareStopAlarm is not null ? RecoveryKind.SoftwareStop
        : Recovery is not null ? RecoveryKind.Restart
        : ClampAlarm is not null ? RecoveryKind.AuxClamp : RecoveryKind.None;

    /// <summary>[복구 확인] 버튼 보임 = 재시작 복구가 있거나 고정부 알람이 있음 (고정부는 열기 조건이 맞을 때만 켜짐).</summary>
    public bool ShowRecoveryConfirm => Kind != RecoveryKind.None;

    private bool CanConfirmRecovery() => Kind switch
    {
        RecoveryKind.SoftwareStop => CanConfirmSoftwareStop(),
        RecoveryKind.Restart => Online && _recoveryCmd is not { IsFinal: false },
        RecoveryKind.AuxClamp => CanOpenClamp(),
        _ => false,
    };

    [RelayCommand(CanExecute = nameof(CanConfirmRecovery))]
    private void ConfirmRecovery()
    {
        switch (Kind)
        {
            case RecoveryKind.SoftwareStop: ConfirmSoftwareStop(); break;
            case RecoveryKind.Restart: ConfirmRestart(); break;
            case RecoveryKind.AuxClamp: ConfirmClampOpen(); break;
        }
    }

    /// <summary>
    /// R7-21·R1-39: R1 거부 사유로 알게 된 다음 [복구 확인]의 승인 종류 (recoveryId별). 한 번 보내면 지움 — 다시 필요하면 R1이 다시 거부한다.
    /// "retract" = 밀대 후퇴 승인(allowPusherRetract), "clamp" = 고정부 먼저 열기(openClamp).
    /// </summary>
    private (string RecoveryId, string Kind)? _restartNeed;

    /// <summary>연결(MQTT·R1·알람 수신)이 바뀔 때만 +1. 복구 확인창을 연 뒤 바뀌면 그 [예]는 무효 — 재승인.</summary>
    private long _linkEpoch;

    public const string RestartWholeLineTitle = "라인 전체 복구 확인";
    public const string RestartChangedText = "복구 상태가 바뀌었습니다 — 보내지 않음. 최신 상태에서 다시 [복구 확인]";

    /// <summary>R1 거부 사유 → 다음 승인 종류 (R1 IntegratedLineClearance 문구 기준).</summary>
    public static string? RestartNeedOf(string? reason) =>
        reason is null ? null : reason.Contains("후퇴를 승인") ? "retract" : reason.Contains("고정부 먼저 열기") ? "clamp" : null;

    /// <summary>
    /// 확인창 예 → CONFIRM_RESTART_RECOVERY + args.recoveryId(화면이 받은 id). 운전 시작은 따로 [운전].
    /// R7-22: 재시작 전 미완료 원판은 한 장씩 지정할 수 없어(recoveryId·건수만 옴) "라인 전체 복구 확인"으로 묻고, 송신 직전 최신 recoveryId를 다시 본다.
    /// </summary>
    private void ConfirmRestart()
    {
        if (!CanConfirmRecovery() || Recovery is not { } r) return;   // 결과 기다리는 중 다시 눌러도 보내지 않음
        var count = r.UnfinishedCount is int n ? $"{n}건" : "(건수 미확인)";
        var id = r.Id!;
        var need = _restartNeed is { } pending && pending.RecoveryId == id ? pending.Kind : null;
        var (title, text, extra) = need switch
        {
            "retract" => ("밀대 후퇴 승인", AlarmCardViewModel.PusherRetractConfirmText, "allowPusherRetract"),
            "clamp" => ("고정부 먼저 열기", DisplayText.AuxClampConfirmMessage + "\n\n열린 뒤 원판을 빼고 [복구 확인]을 다시 누르세요.", "openClamp"),
            _ => (RestartWholeLineTitle, $"재시작 전 미완료 원판 {count}은 한 장씩 지정할 수 없습니다.\n" +
                  "라인 전체(공급·검사·받침·로봇·마킹 구역)에서 원판 위치를 확인하고 모두 치웠습니까?", (string?)null),
        };
        var epoch = _linkEpoch;
        if (!_dialog.Confirm(title, text)) return;
        if (_linkEpoch != epoch || Recovery?.Id != id || !CanConfirmRecovery())
        {
            SetClampStatus(RestartChangedText, Tone.Warn);
            _store.AddNote("명령", $"{RestartChangedText} (recoveryId {id})", Tone.Warn);
            return;
        }
        var args = new Dictionary<string, string> { ["recoveryId"] = id };
        if (extra is not null) args[extra] = "true";
        _restartNeed = null;   // 승인은 한 번만 쓴다
        var sent = _commands.Send(Cmds.ConfirmRestartRecovery, args, extra is null ? null : title);
        _recoveryCmd = sent;
        _store.AddNote("명령", $"복구 확인 보냄 · {sent.CmdId} · recoveryId {id}", Tone.Neutral);
        // 이벤트 기록: 받음(ACK) 한 번 + 끝(완료·거부+reason·응답 없음·결과 미확인) 한 번
        bool ackLogged = false, finalLogged = false;
        sent.PropertyChanged += (_, e) =>
        {
            if (!finalLogged && sent.IsFinal)
            {
                finalLogged = true;
                _store.AddNote("명령", $"{sent.Text} ({sent.CmdId})", sent.Tone);
                if (sent.Failed && RestartNeedOf(sent.Reason) is { } next)
                {
                    _restartNeed = (id, next);
                    SetClampStatus(next == "retract" ? "다음 [복구 확인] = 밀대 후퇴 승인 (원판·손 확인 뒤)"
                        : "다음 [복구 확인] = 고정부 먼저 열기 (막대 주변 확인 뒤)", Tone.Warn);
                }
                else if (sent.Failed) SetClampStatus($"복구 확인 거부: {sent.Reason}", Tone.Warn);
                else if (sent.Done) SetClampStatus(extra == "openClamp" ? "고정부 열림 확인 — 원판을 뺀 뒤 [복구 확인]" : "복구 확인 완료", Tone.Ok);
                ConfirmRecoveryCommand.NotifyCanExecuteChanged();
            }
            else if (!ackLogged && !sent.IsFinal && e.PropertyName == nameof(SentCommand.Status) && sent.Status.StartsWith("받음"))
            {
                ackLogged = true;
                _store.AddNote("명령", $"{sent.Text} ({sent.CmdId})", sent.Tone);
            }
        };
        ConfirmRecoveryCommand.NotifyCanExecuteChanged();
    }

    // ---------- H-018 정지 해제 승인 (CONFIRM_SOFTWARE_STOP, R1 #147 IntegratedSoftwareStop.ConfirmSoftwareStop) ----------
    private SentCommand? _stopCmd;

    /// <summary>
    /// #154 점검: 해제 승인 결과 대기 (보냄·받음·완료 대기 뒤 결과 조회 중·조회 답 ACK=처리 중). 고정부 열기 승인(R7-31)과 같은 규칙 —
    /// DONE · ERR(거부) · 결과 미확인(found:false·조회 무응답)일 때만 끝으로 보고 최신 알람으로 다시 판정.
    /// </summary>
    private bool StopWaiting => _stopCmd is { } c && !ClampSettled(c);

    /// <summary>
    /// [복구 확인] = 정지 해제 승인 켬: MQTT·R1 연결 + 이번 연결의 SOFTWARE_STOP 알람(ID 있음) + 해제 확인 중(STOP_RESET_PENDING) 아님 +
    /// 내가 보낸 해제 결과 대기 아님. 장치별 미확인·버튼 눌림이어도 보냄 — 최종 판단은 R1 (거부 사유 그대로 표시).
    /// </summary>
    private bool CanConfirmSoftwareStop() => Online && LineControllerOnline && !StopWaiting
        && SoftwareStopAlarm is { AlarmId: { Length: > 0 } } a && !SoftwareStop.Has(a, SoftwareStopCodes.ResetPending);

    /// <summary>확인창(기본 [아니요]) → CONFIRM_SOFTWARE_STOP { alarmId } 한 번. 창이 열린 동안 알람·연결이 바뀌면 보내지 않음. 자동 재시도 없음.</summary>
    private void ConfirmSoftwareStop()
    {
        if (!CanConfirmSoftwareStop() || SoftwareStopAlarm is not { } before) return;
        var epoch = _linkEpoch;
        if (!_dialog.Confirm(SoftwareStop.ConfirmTitle, SoftwareStop.ConfirmMessage)) return;
        if (_linkEpoch != epoch || Kind != RecoveryKind.SoftwareStop || !CanConfirmSoftwareStop() || SoftwareStopAlarm?.AlarmId != before.AlarmId)
        {
            SetClampStatus(RestartChangedText, Tone.Warn);
            _store.AddNote("명령", $"{RestartChangedText} (정지 알람 {before.AlarmId})", Tone.Warn);
            return;
        }
        var sent = _commands.Send(Cmds.ConfirmSoftwareStop, new Dictionary<string, string> { ["alarmId"] = before.AlarmId },
            SoftwareStop.ConfirmTitle, beforeSend: s => _stopCmd = s);
        _store.AddNote("명령", $"정지 해제 승인 보냄 · {sent.CmdId} · 알람 {before.AlarmId}", Tone.Neutral);
        string? logged = null;
        sent.PropertyChanged += (_, _) =>
        {
            if (!ReferenceEquals(_stopCmd, sent)) return;
            UpdateStopStatus();
            if ((sent.IsFinal || sent.Acked) && sent.Text != logged && sent.Status != "결과 확인 중")
            {
                logged = sent.Text;
                _store.AddNote("명령", $"{sent.Text} ({sent.CmdId})", sent.Tone);
            }
            ConfirmRecoveryCommand.NotifyCanExecuteChanged();
        };
        UpdateStopStatus();
        ConfirmRecoveryCommand.NotifyCanExecuteChanged();
    }

    private void UpdateStopStatus()
    {
        if (_stopCmd is not { } s) return;
        if (s.Done) SetClampStatus("정지 해제 완료 — 운전은 [운전]을 따로 누르세요", Tone.Ok);
        else if (s.Failed) SetClampStatus($"정지 해제 거부: {s.Reason}", Tone.Warn);
        else if (s.Status == "결과 미확인") SetClampStatus($"정지 해제 결과 미확인: {s.Reason}", Tone.Warn);
        else if (s.Acked) SetClampStatus("받음 · R1이 장치 잠금 해제를 확인하는 중", Tone.Neutral);
        else if (s.Status == "결과 확인 중") SetClampStatus("정지 해제 결과 조회 중", Tone.Neutral);
        else SetClampStatus("정지 해제 승인 보냄 · R1 응답 대기", Tone.Neutral);
    }

    private void UpdateRecovery()
    {
        OnPropertyChanged(nameof(ShowRecoveryConfirm));
        ConfirmRecoveryCommand.NotifyCanExecuteChanged();
    }

    // ---------- 고정부 열기 승인 (H-016-R7-1, R1 #114 · docs/협의/2026-12-03_고정부_열기승인/요청.md) ----------
    private SentCommand? _clampCmd;

    /// <summary>
    /// DONE으로 끝난 승인의 alarmId (조회로 늦게 받은 DONE 포함). 이 알람은 이미 열렸으므로 다시 승인하지 않음 —
    /// R1이 열림 뒤 알람을 바꾸거나 해제할 때까지. R1은 고정부 알람을 띄울 때마다 새 GUID alarmId를 씀
    /// (line_controller IntegratedLine.cs:766·825). ERR·결과 미확인은 넣지 않음. R1 재연결 때 비움 (재시작 대비).
    /// </summary>
    private readonly HashSet<string> _clampDoneAlarmIds = new(StringComparer.Ordinal);

    /// <summary>연결·R1 연결·알람 수신이 바뀔 때마다 +1. 확인창을 연 뒤 한 번이라도 바뀌면 그 창의 [예]는 무효 (#116 점검 ②).</summary>
    private long _clampEpoch;

    /// <summary>결과가 정해짐: 완료 · 거부 · 결과 미확인. 결과 조회 중·조회 답 ACK(처리 중)는 아직 아님.</summary>
    private static bool ClampSettled(SentCommand c) => c.Done || c.Status is "거부" or "결과 미확인";

    /// <summary>고정부 승인 결과 대기 중 (보냄·결과 조회 중·조회 답 ACK). R1 PENDING 재발행에 기대지 않음.</summary>
    private bool ClampWaiting => _clampCmd is { } c && !ClampSettled(c);

    private void OnAlarmsForRecovery()
    {
        _clampEpoch++;
        UpdateRecovery();
    }

    /// <summary>이번 연결에서 받은 최신 line/alarm의 고정부 알람 (R1·MQTT 끊김 뒤 알람을 다시 받기 전이면 null).</summary>
    private ActiveAlarm? ClampAlarm => _store.AlarmsKnown
        ? _store.ActiveAlarms.FirstOrDefault(a => a.Code == AuxClampCodes.Unconfirmed) : null;

    private static bool Has(ActiveAlarm a, string code) => a.ClearBlockReasons?.Any(r => r.Code == code) == true;

    /// <summary>알람 ID + 남은 조건 코드 — 확인창 [예] 직전에 그대로인지 다시 봄.</summary>
    private static string ClampKey(ActiveAlarm a)
        => a.AlarmId + "|" + string.Join(",", (a.ClearBlockReasons ?? []).Select(r => r.Code).Order(StringComparer.Ordinal));

    /// <summary>
    /// 고정부 승인 버튼 = 아래 4개가 모두 참 (#116 Codex 점검 — 결과별 분기·알람 수신 순번 대신 한 규칙):
    /// ① 승인 결과 대기 아님 ② MQTT·R1 연결
    /// ③ WPF가 가진 최신 알람이 AUX_CLAMP_UNCONFIRMED(ID 있음) + AUX_CLAMP_OPEN_REQUIRED 또는 AUX_CLAMP_PEN_CONFIRM_REQUIRED(R7-26, R1-35),
    ///   AUX_CLAMP_RECOVERY_PENDING 아님 (AUX_CLAMP_REMOVAL_REQUIRED면 열기 조건이 없어 꺼짐)
    /// ④ 그 alarmId가 DONE으로 끝난 승인의 alarmId 목록에 없음.
    /// 자동 재전송 없음 — 작업자가 다시 누르면 새 확인창·새 cmdId.
    /// </summary>
    private bool CanOpenClamp() => !ClampWaiting && Online && LineControllerOnline && ClampAlarm is { } a
        && !string.IsNullOrWhiteSpace(a.AlarmId) && (Has(a, AuxClampCodes.OpenRequired) || Has(a, AuxClampCodes.PenConfirmRequired))
        && !Has(a, AuxClampCodes.RecoveryPending)
        && !_clampDoneAlarmIds.Contains(a.AlarmId);

    /// <summary>
    /// 확인창(기본 [아니요]) → CONFIRM_AUX_CLAMP_OPEN 한 번. 운전은 따로 [운전].
    /// 창을 열 때 승인 기준값(연결·알람 수신 순번 <see cref="_clampEpoch"/>, 알람 ID·조건)을 저장하고, 창이 열린 동안
    /// 끊김·재연결·알람 갱신(같은 ID·같은 내용이어도)이 한 번이라도 있었으면 [예]는 무효 (#116 점검 ②).
    /// R7-26 (R1-35): AUX_CLAMP_PEN_CONFIRM_REQUIRED면 작업자 펜 확인창(세 가지) → penParkConfirmed:"true"를 같이 보냄.
    /// OPEN_REQUIRED면 지금처럼 alarmId만. 창이 열린 동안 같은 alarmId에서 조건만 바뀌어도(ClampKey) [예]는 버림.
    /// </summary>
    private void ConfirmClampOpen()
    {
        if (!CanOpenClamp() || ClampAlarm is not { } before) return;
        var epoch = _clampEpoch;
        var key = ClampKey(before);
        var penConfirm = Has(before, AuxClampCodes.PenConfirmRequired);
        var asked = penConfirm
            ? _dialog.Confirm(DisplayText.AuxClampPenConfirmTitle, DisplayText.AuxClampPenConfirmMessage)
            : _dialog.Confirm(DisplayText.AuxClampConfirmTitle, DisplayText.AuxClampConfirmMessage);
        if (!asked) return;
        if (_clampEpoch != epoch || Kind != RecoveryKind.AuxClamp || !CanOpenClamp() || ClampAlarm is not { } now || ClampKey(now) != key)
        {
            SetClampStatus(DisplayText.AuxClampChangedText, Tone.Warn);
            _store.AddNote("명령", $"{DisplayText.AuxClampChangedText} (알람 {before.AlarmId})", Tone.Warn);
            return;
        }
        var alarmId = now.AlarmId;
        var args = new Dictionary<string, string> { ["alarmId"] = alarmId };
        if (penConfirm) args["penParkConfirmed"] = "true";   // R1 ConfirmAuxClampOpen: 작업자 펜 확인 경로에서만 필수
        // #145 리뷰 · R7-31: 알람 카드 [원판 뺌] 잠금 기준 = 승인 기록(cmdId별 경로·결과). 다른 경로 재승인만으로 앞 기록을 지우지 않음.
        var cycleId = now.CycleId;
        var sent = _commands.Send(Cmds.ConfirmAuxClampOpen, args,
            beforeSend: s =>
            {
                _clampCmd = s;   // 응답이 바로 와도 잠금 판정이 이 번호를 봄
                if (penConfirm) _commands.ClampPenApprovals.RecordPen(alarmId, cycleId, s);
                else _commands.ClampPenApprovals.RecordAutomatic(alarmId, cycleId, s);
            });
        _store.AddNote("명령", $"고정부 열기 승인 보냄{(penConfirm ? " (작업자 펜 확인)" : "")} · {sent.CmdId} · 알람 {alarmId}", Tone.Neutral);
        // 이벤트 기록: 받음 · 결과 미확인 · 늦게 온 완료·거부를 바뀔 때마다 한 줄 (같은 문구는 한 번)
        string? logged = null;
        sent.PropertyChanged += (_, e) =>
        {
            if (sent.Done && _clampDoneAlarmIds.Add(alarmId)) ConfirmRecoveryCommand.NotifyCanExecuteChanged();   // 다음 승인을 보낸 뒤 늦게 온 DONE도
            if (!ReferenceEquals(_clampCmd, sent)) return;
            UpdateClampStatus();
            var settled = sent.IsFinal && sent.Status != "결과 확인 중"   // 조회 답을 기다리는 중간 상태는 남기지 않음
                && e.PropertyName is nameof(SentCommand.Done) or nameof(SentCommand.Failed) or nameof(SentCommand.Unconfirmed) or nameof(SentCommand.Reason);
            var acked = !sent.IsFinal && e.PropertyName == nameof(SentCommand.Status) && sent.Status.StartsWith("받음");
            if ((settled || acked) && sent.Text != logged)
            {
                logged = sent.Text;
                _store.AddNote("명령", $"{sent.Text} ({sent.CmdId})", sent.Tone);
            }
            ConfirmRecoveryCommand.NotifyCanExecuteChanged();
        };
        if (sent.Done) _clampDoneAlarmIds.Add(alarmId);
        UpdateClampStatus();
        ConfirmRecoveryCommand.NotifyCanExecuteChanged();
    }

    /// <summary>[복구 확인] 아래 고정부 승인 진행 한 줄 (ACK 확인 중 · 완료 · 거부+사유 · 결과 미확인). 비면 숨김.</summary>
    [ObservableProperty] private string _clampStatusText = "";
    [ObservableProperty] private Tone _clampStatusTone = Tone.Neutral;

    private void SetClampStatus(string text, Tone tone) => (ClampStatusText, ClampStatusTone) = (text, tone);

    private void UpdateClampStatus()
    {
        if (_clampCmd is not { } s) return;
        if (s.Done) SetClampStatus(DisplayText.AuxClampDoneText, Tone.Ok);
        else if (s.Failed) SetClampStatus(s.Status == "거부" ? DisplayText.AuxClampRejected(s.Reason) : DisplayText.AuxClampUnconfirmed(s.Reason), Tone.Warn);
        else if (s.Status == "결과 미확인") SetClampStatus(DisplayText.AuxClampUnconfirmed(s.Reason), Tone.Warn);
        else if (s.Acked) SetClampStatus(DisplayText.AuxClampCheckingText, Tone.Neutral);   // 받음 · 처리 중 (완료 대기를 넘긴 조회 답 포함)
        else if (s.Status == "결과 확인 중") SetClampStatus(DisplayText.AuxClampQueryingText, Tone.Neutral);
        else SetClampStatus(DisplayText.AuxClampSentText, Tone.Neutral);
    }

    // ---------- R1 상태 (A단계, Line:R1StateV2 — 읽기 전용) ----------
    /// <summary>운전 보류·재시작 복구·MES 저장. 스위치가 꺼져 있으면 Enabled=false로 칸을 숨김.</summary>
    public R1StatusPanel R1Status { get; }

    private void UpdateInspection()
    {
        var r = _store.LastInspection;
        if (r is null) return;
        WaferCells = DieCell.From(r);
        InspDisc = EventText.Disc(r.Disc);
        InspResult = EventText.Of(r.Result);
        InspTone = r.Result switch { InspectResult.Ok => Tone.Ok, InspectResult.Ng => Tone.Alarm, _ => Tone.Neutral };
        InspDetail = r.Result == InspectResult.Unknown
            ? r.FailReason ?? "판정 불가"
            : $"{EventText.DieSummary(r)} · 각도 {r.AngleDeg:+0.0;−0.0}°";
        InspTime = r.ProcMs > 0 ? $"{r.Ts:HH:mm:ss} · {r.ProcMs} ms" : $"{r.Ts:HH:mm:ss}";
        ShowHistoryCommand.NotifyCanExecuteChanged();
    }

    private void UpdateLastNg()
    {
        var r = _store.LastNg;
        if (r is null) return;
        LastNgText = $"{EventText.Disc(r.Disc)} NG · {EventText.DieSummary(r)}";
    }
}
