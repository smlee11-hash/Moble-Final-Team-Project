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
    [NotifyPropertyChangedFor(nameof(Tone))]
    private EquipState _state = EquipState.Idle;

    /// <summary>한 줄 상태. 데이터 없으면 "-".</summary>
    [ObservableProperty] private string _status = "-";

    public Tone Tone => State switch
    {
        EquipState.Down => Tone.Alarm,
        EquipState.Warn => Tone.Warn,
        _ => Tone.Neutral,
    };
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
            Connection = c;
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
            case StateMessage m: State = m.State; break;
            case CountersMessage m: Counters = m.Counters; break;
            case PalletsMessage m: Pallets = m.Pallets; break;
            case DiscsMessage m: Discs = m.Discs; break;
            case EquipMessage m:
                if (!_equip.TryGetValue(m.Equip.Key, out var item))
                    _equip[m.Equip.Key] = item = new EquipItem(m.Equip.Key);
                item.State = m.Equip.State;
                item.Status = m.Equip.Sub;
                break;
            case EventMessage m:
                if (m.Event.Inspection is { } insp)
                {
                    LastInspection = insp;
                    if (insp.Result == InspectResult.Ng) LastNg = insp;
                }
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
                AlarmsChanged?.Invoke();
                break;
            case LinksMessage m:
                Links = m.Links;
                break;
            case AckMessage m:
                AckReceived?.Invoke(m.Ack);
                break;
            case ResultMessage m:
                ResultReceived?.Invoke(m.Result);
                break;
        }
    }
}
