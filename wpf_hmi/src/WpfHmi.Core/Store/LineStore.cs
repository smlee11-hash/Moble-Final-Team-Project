using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using WpfHmi.Core.Models;
using WpfHmi.Core.Sources;

namespace WpfHmi.Core.Store;

/// <summary>설비 하나의 지금 상태 (공정 흐름 띠 칸 하나에 바인딩).</summary>
public sealed partial class EquipItem(string key) : ObservableObject
{
    public string Key { get; } = key;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Tone), nameof(DisplayTone), nameof(DisplayStatus))]
    private EquipState _state = EquipState.Idle;

    /// <summary>한 줄 상태 (받은 원래 값). 데이터 없으면 "-". 화면에는 DisplayStatus를 쓴다.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayTone), nameof(DisplayStatus))]
    private string _status = "-";

    /// <summary>
    /// line/equip/{설비}를 받음 (아직이면 화면은 "상태 미확인"). WPF의 MQTT가 끊기거나 R1이 끊김·모름이 되면 false →
    /// 다시 받을 때까지 상태 미확인.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayTone), nameof(DisplayStatus))]
    private bool _received;

    /// <summary>line/equip/{설비}를 마지막으로 받은 시각 (W3 상세 · 끊겨도 지우지 않음 — "이전 기록" 시각).</summary>
    [ObservableProperty] private DateTime? _updatedAt;

    /// <summary>받은 State 그대로의 색 (원래 값). 화면에는 DisplayTone을 쓴다.</summary>
    public Tone Tone => State switch
    {
        EquipState.Down => Tone.Alarm,
        EquipState.Warn => Tone.Warn,
        _ => Tone.Neutral,
    };

    // R7-05: 화면 표시는 여기 한 곳에서 판정. 못 받았으면(처음·R1 끊김·MQTT 끊김) 끊기기 전 값 대신 "상태 미확인"·회색.
    /// <summary>화면용 한 줄 상태: 받았으면 Status, 아니면 "상태 미확인".</summary>
    public string DisplayStatus => Received ? DisplayText.SiteWords(Status) : DisplayText.UnknownStateText;   // W11: 현장 말로

    /// <summary>화면용 색: 받았으면 Tone, 아니면 회색 (예전 Down 빨강·Warn 노랑이 남지 않게).</summary>
    public Tone DisplayTone => Received ? Tone : Tone.Neutral;
}

/// <summary>
/// 라인 현재 상태를 한 곳에 보관. ILineSource 메시지를 UI 스레드에서 반영한다(화면은 즉시 갱신).
/// 화면(ViewModel)은 이것만 보고 그린다 → 가짜/진짜 소스가 바뀌어도 화면 코드는 그대로.
/// </summary>
public sealed partial class LineStore : ObservableObject
{
    public const int MaxEvents = 200;

    /// <summary>흐름 띠에는 없지만 수동 점검 화면이 보는 설비. TODO(R1): line/equip 이름 확정.</summary>
    public static readonly string[] ExtraEquipKeys = ["mainbelt", "auxbelt", "plotter", "cam2", "cam3"];
    private readonly IUiDispatcher _ui;
    private readonly ILogger _log;

    public LineStore(ILineSource source, IUiDispatcher ui, ILogger<LineStore>? logger = null)
    {
        _ui = ui;
        _log = logger ?? NullLogger<LineStore>.Instance;
        foreach (var key in LineFlow.Stations.Select(s => s.Key).Concat(ExtraEquipKeys)) _equip[key] = new EquipItem(key);
        source.MessageReceived += m => _ui.Post(() => Apply(m));
        source.ConnectionChanged += c => _ui.Post(() =>
        {
            // 끊기면 설비 상태는 "다시 받기 전까지 모름" (재접속 뒤 line/equip/{설비}를 다시 받아야 받음으로)
            if (c != ConnectionState.Connected) ForgetEquipReceived();
            Connection = c;
            // WPF 쪽 연결이 끊기면 R1 생존은 알 수 없음 → 다시 붙으면 유지 발행된 line/link로 다시 채움
            if (c != ConnectionState.Connected) LineControllerOnline = null;
            _log.LogInformation("라인 연결 상태: {State}", c);
        });
        Connection = source.Connection;
    }

    // ---------- 상태 ----------
    [ObservableProperty] private ConnectionState _connection;
    [ObservableProperty] private LineStateInfo? _state;
    [ObservableProperty] private LineCounters? _counters;
    [ObservableProperty] private PalletsInfo? _pallets;
    [ObservableProperty] private IReadOnlyList<DiscPosition> _discs = [];
    [ObservableProperty] private InspectionRecord? _lastInspection;
    [ObservableProperty] private InspectionRecord? _lastNg;
    [ObservableProperty] private DateTime? _lastMessageAt;
    [ObservableProperty] private IReadOnlyList<LinkStatus> _links = [];

    /// <summary>
    /// 비우기 완료 (R1·R7 11-18): DRAIN_DONE 이벤트를 받음. IDLE과 같이 있으면 위쪽 띠 "비우기 완료".
    /// 운전 상태가 IDLE·DRAINING 밖으로 바뀌면 false. 이벤트·상태의 도착 순서는 상관없음.
    /// </summary>
    [ObservableProperty] private bool _drainFinished;

    /// <summary>
    /// line/link에서 라인 컨트롤러로 보는 줄의 owner.
    /// TODO(R1 확인): "owner R1 줄 = 라인 컨트롤러" 규칙 (11-18 R1 main 코드 기준, R1 자신은 owner "R1" 줄 하나뿐).
    /// </summary>
    public const string LineControllerOwner = "R1";

    /// <summary>
    /// 라인 컨트롤러(R1)가 살아 있나: null = 아직 line/link를 못 받음(알 수 없음), true/false = R1 줄의 connected.
    /// R1이 비정상 종료되면 브로커가 LWT(R1 줄만 connected:false)를 보낸다.
    /// TODO(R1: line/link 주기 재발행 여부 확인) — R1이 멈췄지만 TCP는 살아 있으면 LWT가 안 나가 true로 남을 수 있음.
    /// lastSeen으로 오래됨을 판단하는 것은 R1 답을 받은 뒤 정한다 (지금은 구현 안 함).
    /// </summary>
    [ObservableProperty] private bool? _lineControllerOnline;

    // R1이 끊기거나 모름이 되면 설비 상태도 다시 받기 전까지 모름 (R1이 다시 붙어 line/equip을 다시 보내야 받음으로)
    partial void OnLineControllerOnlineChanging(bool? value) { if (value != true) ForgetEquipReceived(); }

    private void ForgetEquipReceived()
    {
        foreach (var e in _equip.Values) e.Received = false;
        R1ExtrasReceived = false;   // R1 신규 필드도 다시 받기 전까지 미확인 (예전 값이 되살아나지 않게)
        PalletsReceived = false;    // 교체용 빈 팔레트 수도 (Codex 점검 ④)
        DiscsReceived = false;      // W21: R1이 추적 중인 원판 목록도
        AlarmsReceived = false;     // 알람 [확인됨]도
    }

    // ---------- 끊긴 동안 마지막 값이 남지 않게 (교체용 빈 팔레트·알람 [확인됨]) ----------

    /// <summary>line/pallets를 (MQTT 재접속·R1 복귀 뒤) 다시 받음. 끊기면 false. R1 끊김 중 받은 것은 치지 않음.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PalletsKnown))]
    private bool _palletsReceived;

    /// <summary>W21: line/discs를 (MQTT 재접속·R1 복귀 뒤) 다시 받음. 끊기면 false — 그동안은 R1 추적 원판을 모름.</summary>
    [ObservableProperty] private bool _discsReceived;

    /// <summary>line/alarm을 (MQTT 재접속·R1 복귀 뒤) 다시 받음. 끊기면 false. R1 끊김 중 받은 것은 치지 않음.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AlarmsKnown))]
    private bool _alarmsReceived;

    /// <summary>
    /// 교체용 빈 팔레트(spare)를 화면에 써도 됨: MQTT 연결 + R1 끊김 아님 + 그 뒤 line/pallets를 받음.
    /// R1 모름(null: 시작·재접속 직후)은 허용 — 유지 발행된 pallets가 line/link보다 먼저 올 수 있음 (설비 상태와 같은 규칙).
    /// </summary>
    public bool PalletsKnown => Connection == ConnectionState.Connected && LineControllerOnline != false && PalletsReceived;

    /// <summary>알람 [확인됨]을 화면에 써도 됨: 조건은 PalletsKnown과 같고 line/alarm 기준.</summary>
    public bool AlarmsKnown => Connection == ConnectionState.Connected && LineControllerOnline != false && AlarmsReceived;

    // ---------- R1 신규 line/state 필드 (A단계, Line:R1StateV2일 때 화면 표시) ----------

    /// <summary>마지막으로 받은 line/state의 R1 신규 필드 (없으면 Empty).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(R1ExtrasKnown))]
    private R1StateExtras _r1Extras = R1StateExtras.Empty;

    /// <summary>R1 신규 필드를 (MQTT 재접속·R1 복귀 뒤) 다시 받음. 끊기면 false.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(R1ExtrasKnown))]
    private bool _r1ExtrasReceived;

    /// <summary>화면에 R1 신규 필드를 써도 됨: MQTT 연결 + R1 ● + 그 뒤 line/state를 받음. 아니면 전부 미확인.</summary>
    public bool R1ExtrasKnown => Connection == ConnectionState.Connected && LineControllerOnline == true && R1ExtrasReceived;

    partial void OnConnectionChanged(ConnectionState value) => NotifyKnown();
    partial void OnLineControllerOnlineChanged(bool? value) => NotifyKnown();

    private void NotifyKnown()
    {
        OnPropertyChanged(nameof(R1ExtrasKnown));
        OnPropertyChanged(nameof(PalletsKnown));
        OnPropertyChanged(nameof(AlarmsKnown));
    }

    /// <summary>화면이 남기는 기록 한 줄 (R1 이벤트가 아님). 예: MES 저장 지연 경고 (켜질 때 한 번).</summary>
    public void AddNote(string category, string text, Tone tone)
    {
        Events.Insert(0, new EventRow(--_noteId, DateTime.Now, category, text, tone));
        while (Events.Count > MaxEvents) Events.RemoveAt(Events.Count - 1);
    }

    private long _noteId;

    private readonly Dictionary<string, EquipItem> _equip = [];
    public IReadOnlyDictionary<string, EquipItem> Equip => _equip;

    /// <summary>활성 알람·경고 (최근이 위).</summary>
    public ObservableCollection<ActiveAlarm> ActiveAlarms { get; } = [];

    /// <summary>이벤트 기록 (최근이 위, 최대 MaxEvents).</summary>
    public ObservableCollection<EventRow> Events { get; } = [];

    [ObservableProperty] private int _alarmCount;
    [ObservableProperty] private int _warnCount;

    /// <summary>알람 요약에 보여 줄 한 건: 알람이 있으면 가장 최근 알람, 없으면 가장 최근 경고.</summary>
    [ObservableProperty] private ActiveAlarm? _topAlarm;

    /// <summary>활성 알람 목록을 다 바꾼 뒤 한 번 (목록을 비웠다 채우는 중간 상태는 알리지 않음).</summary>
    public event Action? AlarmsChanged;

    /// <summary>R1이 도크 팔레트 교체를 보고함 (운전 화면의 직전 칸 관측을 지울 때 사용).</summary>
    public event Action<string>? PalletSwapReported;

    /// <summary>명령 응답 (CommandService가 구독).</summary>
    public event Action<CommandAck>? AckReceived;

    /// <summary>결과 조회의 답 (CommandService가 구독, 7-5).</summary>
    public event Action<CommandResult>? ResultReceived;

    // ---------- 반영 ----------
    public void Apply(LineMessage message)
    {
        LastMessageAt = DateTime.Now;
        switch (message)
        {
            case StateMessage m:
                // 비우기 완료 표시는 다른 운전 상태(운전·일시정지·알람 …)로 바뀌면 끝
                if (m.State.Run is not (RunState.Idle or RunState.Draining)) DrainFinished = false;
                // R1 신규 필드: 메시지마다 통째로 바꿈 (빠진 필드는 미확인). R1 끊김 중 받은 것은 받음으로 치지 않음 (R7-04와 같게)
                if (LineControllerOnline != false)
                {
                    R1Extras = m.Extras ?? R1StateExtras.Empty;
                    R1ExtrasReceived = true;
                }
                State = m.State;
                break;
            case CountersMessage m: Counters = m.Counters; break;
            case PalletsMessage m:
                Pallets = m.Pallets;
                if (LineControllerOnline != false) PalletsReceived = true;   // 유지 발행 재수신이면 복원
                break;
            case DiscsMessage m:
                Discs = m.Discs;
                if (LineControllerOnline != false) DiscsReceived = true;
                break;
            case EquipMessage m:
                // R7-04: R1 끊김(false) 중 받은 설비 상태는 무시 (State·Status·Received 모두 그대로).
                // 예전 값이 "받음"이 되면 R1 복귀 뒤 새 값 없이 표시되고, 예전 Down이면 흐름 띠에 빨간 칸이 생김.
                // R1 모름(null: 시작·WPF 재접속 직후)은 반영 — 유지 발행된 equip이 line/link보다 먼저 오기 때문.
                // TODO(R1 확인): R1이 복귀할 때 line/link(true)를 line/equip보다 먼저 보내는지, 복귀 뒤 설비 상태를 전부 다시 발행하는지.
                // equip을 먼저 보내면 그 새 값도 무시돼 다음 변화까지 "상태 미확인"으로 남는다 (안전한 쪽이라 이대로 둠).
                if (LineControllerOnline == false)
                {
                    _log.LogDebug("R1 끊김 중 받은 설비 상태 무시 {Equip} {State}", m.Equip.Key, m.Equip.State);
                    break;
                }
                if (!_equip.TryGetValue(m.Equip.Key, out var item))
                    _equip[m.Equip.Key] = item = new EquipItem(m.Equip.Key);
                item.State = m.Equip.State;
                item.Status = m.Equip.Sub;
                item.Received = true;
                item.UpdatedAt = DateTime.Now;
                break;
            case EventMessage m:
                if (m.Event.Inspection is { } insp)
                {
                    LastInspection = insp;
                    if (insp.Result == InspectResult.Ng) LastNg = insp;
                }
                if (m.Event.Type == "DRAIN_DONE") DrainFinished = true;
                if (m.Event is { Type: "AGV_SWAP", To: { } dock } && dock is "A" or "B")
                    PalletSwapReported?.Invoke(dock);
                var row = EventText.ToRow(m.Event);
                if (m.Event.Type == "ALARM") _log.LogWarning("{Category} {Text}", row.Category, row.Text);
                else if (m.Event.Type is "ALARM_CLEARED" or "RUN_STATE" or "DISC_REMOVED" or "OPERATOR") _log.LogInformation("{Category} {Text}", row.Category, row.Text);
                Events.Insert(0, row);
                while (Events.Count > MaxEvents) Events.RemoveAt(Events.Count - 1);
                break;
            case AlarmsMessage m:
                ActiveAlarms.Clear();
                foreach (var a in m.Alarms.OrderByDescending(a => a.Ts)) ActiveAlarms.Add(a);
                AlarmCount = ActiveAlarms.Count(a => a.Level == AlarmLevel.Alarm);
                WarnCount = ActiveAlarms.Count(a => a.Level == AlarmLevel.Warn);
                TopAlarm = ActiveAlarms.FirstOrDefault(a => a.Level == AlarmLevel.Alarm) ?? ActiveAlarms.FirstOrDefault();
                if (LineControllerOnline != false) AlarmsReceived = true;   // 유지 발행 재수신이면 [확인됨] 복원
                AlarmsChanged?.Invoke();
                break;
            case LinksMessage m:
                Links = MergeLinks(Links, m.Links);
                LineControllerOnline = Links.FirstOrDefault(l => l.Owner == LineControllerOwner)?.Connected;
                break;
            case AckMessage m:
                AckReceived?.Invoke(m.Ack);
                break;
            case ResultMessage m:
                ResultReceived?.Invoke(m.Result);
                break;
        }
    }

    /// <summary>
    /// 새 line/link 목록을 이전 목록에 합친다 (장비 구분 = owner + device).
    /// 새 목록에 있는 줄은 새 값, 이전에 있었는데 빠진 줄은 Connected=null(알 수 없음)로 남긴다 — 끊김이라고 단정하지 않음.
    /// 순서는 이전 순서 유지, 새로 생긴 줄은 뒤에.
    /// TODO(R1 확인): R1이 평소에도 일부 장비만 담아 보내면 그 밖의 장비가 "알 수 없음"으로 보임 → 늘 전체 목록을 보내는지 확인.
    /// </summary>
    public static IReadOnlyList<LinkStatus> MergeLinks(IReadOnlyList<LinkStatus> previous, IReadOnlyList<LinkStatus> incoming)
    {
        static (string, string) Key(LinkStatus l) => (l.Owner, l.Device);
        var fresh = new Dictionary<(string, string), LinkStatus>();
        foreach (var l in incoming) fresh[Key(l)] = l;

        var merged = new List<LinkStatus>(previous.Count + incoming.Count);
        foreach (var old in previous)
            merged.Add(fresh.Remove(Key(old), out var now) ? now : old with { Connected = null, LatencyMs = null });
        merged.AddRange(incoming.Where(l => fresh.ContainsKey(Key(l))));
        return merged;
    }
}
