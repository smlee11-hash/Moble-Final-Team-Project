using WpfHmi.Core.Models;
using WpfHmi.Core.Sources;
using WpfHmi.Core.Store;

namespace WpfHmi.Core.Mes;

/// <summary>
/// 가짜 MES: 진짜 MES처럼 라인 메시지를 받아 원판 이력·알람 이력을 모아 둔다 (메모리, 껐다 켜면 사라짐).
/// 화면은 IMesClient만 보므로 진짜 MES(Http.HttpMesClient, Mes:Mode=http)로 바꿔도 화면 코드는 그대로.
/// </summary>
public sealed partial class FakeMesClient : IMesClient
{
    private readonly object _gate = new();
    private readonly Dictionary<int, Disc> _discs = [];
    private readonly Dictionary<string, AlarmHistoryRow> _alarms = [];
    private readonly Dictionary<string, List<int>> _palletDiscs = [];
    private string _lot = "-", _recipe = "-";

    private readonly List<RecipeInfo> _recipes = [];
    private IReadOnlyList<RecipeField> _fields = [];

    private readonly Func<DateTime> _clock;

    /// <param name="clock">설비 상태 시간 계산용 시계 (테스트에서 바꿔 끼움).</param>
    public FakeMesClient(ILineSource source, RecipeFile? recipes = null, Func<DateTime>? clock = null)
    {
        _clock = clock ?? (() => DateTime.Now);
        source.MessageReceived += OnMessage;
        if (recipes is not null)
        {
            _fields = recipes.ToFields();
            _recipes.AddRange(recipes.ToRecipes());
        }
    }

    // ---------- 레시피 ----------
    public Task<IReadOnlyList<RecipeField>> GetRecipeFieldsAsync() => Task.FromResult(_fields);

    public Task<IReadOnlyList<RecipeInfo>> GetRecipesAsync()
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<RecipeInfo>>(
                _recipes.OrderBy(r => r.Name).ThenByDescending(r => r.Version).ToList());
    }

    public Task<RecipeInfo> SaveRecipeAsync(string name, IReadOnlyDictionary<string, string> values, string author, string note, int? baseVersion = null)
    {
        RecipeInfo saved;
        lock (_gate)
        {
            var next = _recipes.Where(r => r.Name == name).Select(r => r.Version).DefaultIfEmpty(0).Max() + 1;
            saved = new RecipeInfo(name, next, DateTime.Now, author, note, new Dictionary<string, string>(values));
            _recipes.Add(saved);
        }
        Changed?.Invoke();
        return Task.FromResult(saved);
    }

    public event Action? Changed;

    // ---------- 조회 ----------
    public Task<IReadOnlyList<DiscRecord>> GetDiscsAsync(DiscQuery query)
    {
        lock (_gate)
        {
            IEnumerable<Disc> q = _discs.Values.OrderByDescending(d => d.No);
            if (query.No is int n) q = q.Where(d => d.No == n);
            if (query.OnlyNg) q = q.Where(d => d.Result is InspectResult.Ng or InspectResult.Unknown);
            if (query.Lot is { } lot) q = q.Where(d => d.Lot == lot);   // 가짜 로트 키 = 로트 번호
            return Task.FromResult<IReadOnlyList<DiscRecord>>(q.Select(ToRecord).ToList());
        }
    }

    public Task<DiscRecord?> GetDiscAsync(int no, string? key = null)
    {
        lock (_gate)
            return Task.FromResult(_discs.TryGetValue(no, out var d) ? ToRecord(d) : null);
    }

    public Task<IReadOnlyList<AlarmHistoryRow>> GetAlarmsAsync(DateTime from)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<AlarmHistoryRow>>(
                _alarms.Values.Where(a => a.RaisedAt >= from).OrderByDescending(a => a.RaisedAt).ToList());
    }

    // ---------- 모으기 ----------
    private void OnMessage(LineMessage m)
    {
        var changed = false;
        lock (_gate)
        {
            switch (m)
            {
                case StateMessage s:
                    _lot = s.State.Lot ?? "-";
                    _recipe = $"{s.State.Recipe} v{s.State.RecipeVersion}";
                    break;
                case DiscsMessage d:
                    foreach (var p in d.Discs)
                        if (_discs.TryGetValue(p.Disc, out var disc) && disc.OnLine)
                        {
                            var loc = Where(p.Location);
                            if (disc.Location != loc) { disc.Location = loc; changed = true; }
                        }
                    break;
                case EventMessage e:
                    changed = OnEvent(e.Event);
                    break;
                case CountersMessage c:
                    _lastCounters = c.Counters;
                    break;
                case EquipMessage q:
                    TrackEquip(q.Equip);
                    break;
                case AlarmsMessage a:
                    TrackSpc(a.Alarms);
                    // 새로 생긴 알람만 이력에 추가 (코드·제목·내용은 활성 알람 목록에서)
                    foreach (var x in a.Alarms.Where(x => !_alarms.ContainsKey(x.AlarmId)))
                    {
                        _alarms[x.AlarmId] = new AlarmHistoryRow(x.AlarmId, x.Code, x.Level, x.Ts, x.Title, x.Detail, null, null, "-", "-");
                        if (x.Code == "ID_MISMATCH" && x.Disc is int n && _discs.TryGetValue(n, out var dd))
                            dd.Result = InspectResult.Unknown;   // 번호 불일치 → 그 원판은 판정 불가
                        changed = true;
                    }
                    break;
            }
        }
        if (changed) Changed?.Invoke();
    }

    private bool OnEvent(LineEvent e)
    {
        Disc? d = e.Disc is int no ? _discs.GetValueOrDefault(no) : null;
        switch (e.Type)
        {
            case "DISC_FED" when e.Disc is int fed:
                _discs[fed] = new Disc(fed, e.Ts, _lot, _recipe);
                _discs[fed].Done["투입"] = (e.Ts, "매거진 → 주 벨트 (출구 IR)");
                return true;
            case "INSPECTED" or "INSPECT_FAIL" when d is not null && e.Inspection is { } r:
                d.Result = r.Result;
                d.Inspection = r;
                d.Done["검사"] = (e.Ts, InspectText(r));
                return true;
            case "PLACED" when d is not null:
                if (e.To == "보조 벨트")
                {
                    d.Done["로봇"] = (e.Ts, "받침 → 보조 벨트 (PICK_NG)");
                    d.Location = "보조 벨트";
                }
                else
                {
                    d.Done["로봇"] = (e.Ts, $"받침 → {e.To} ({e.Detail})");
                    d.Location = e.To ?? "팔레트";
                    d.OnLine = false;
                    var dock = e.To?.Replace("팔레트 ", "").Split('-')[0] ?? "?";
                    if (!_palletDiscs.TryGetValue(dock, out var list)) _palletDiscs[dock] = list = [];
                    list.Add(d.No);
                }
                return true;
            case "MARK_START" when d is not null:
                d.Location = "보조 벨트(마킹)";
                return true;
            case "MARK_DONE" when d is not null:
                d.Done["마킹"] = (e.Ts, e.Detail ?? "마킹 완료");
                return true;
            case "BINNED" when d is not null:
                d.Done["수거"] = (e.Ts, $"수거함 ({e.Detail})");
                d.Location = "수거함";
                d.OnLine = false;
                return true;
            case "AGV_SWAP" when e.To is { } dockName && e.Detail?.Contains("완료") == true:
                if (_palletDiscs.Remove(dockName, out var moved))
                    foreach (var n in moved)
                        if (_discs.TryGetValue(n, out var x))
                        {
                            x.Done["반출"] = (e.Ts, $"팔레트 {dockName} → AGV 반출");
                            x.Location = "팔레트(반출)";
                        }
                return true;
            case "DISC_REMOVED" when d is not null:
                d.Done["제거"] = (e.Ts, $"작업자가 뺌 ({e.User ?? "-"})");
                d.Location = "작업자 제거";
                d.OnLine = false;
                return true;
            case "ALARM_CLEARED" when e.AlarmId is { } id && _alarms.TryGetValue(id, out var row):
            {
                var auto = e.User is null || e.User.StartsWith("자동");
                _alarms[id] = row with { AckAt = auto ? null : e.Ts, ClearedAt = e.Ts, Handler = e.User ?? "자동" };
                return true;
            }
        }
        return false;
    }

    // ---------- 만들기 ----------
    private static string Where(DiscLocation l) => l switch
    {
        DiscLocation.MainBelt => "주 벨트",
        DiscLocation.Gate => "게이트 앞",
        DiscLocation.InFlight => "받침으로 이동",
        DiscLocation.Station => "받침",
        DiscLocation.Robot => "로봇",
        DiscLocation.AuxBelt => "보조 벨트",
        _ => "-",
    };

    private static string InspectText(InspectionRecord r)
    {
        if (r.Result == InspectResult.Unknown) return $"판정 불가 · {r.FailReason}";
        var bad = r.Dies.Where(x => x.State != DieState.Normal).ToList();
        var where = bad.Count == 0 ? "" : " · 위치 " + string.Join(", ", bad.Where(b => b.XMm is not null).Select(b => $"({b.XMm:+0.0;−0.0}, {b.YMm:+0.0;−0.0})")) + " mm";
        return $"{EventText.Of(r.Result)} · {EventText.DieSummary(r)}{where} · {r.ProcMs} ms";
    }

    /// <summary>원판 결과에 따라 지나갈 단계 (안 일어난 단계는 시각 없이 "대기").</summary>
    private static readonly string[] OkPath = ["투입", "검사", "로봇", "반출"];
    private static readonly string[] NgPath = ["투입", "검사", "로봇", "마킹", "수거"];
    private static readonly string[] UnknownPath = ["투입", "검사", "로봇", "수거"];

    private static DiscRecord ToRecord(Disc d)
    {
        var path = d.Result switch
        {
            InspectResult.Ok => OkPath,
            InspectResult.Ng => NgPath,
            InspectResult.Unknown => UnknownPath,
            _ => ["투입", "검사"],
        };
        var steps = new List<HistoryStep>();
        foreach (var stage in path)
            steps.Add(d.Done.TryGetValue(stage, out var v) ? new HistoryStep(v.Ts, stage, v.Text) : new HistoryStep(null, stage, "대기"));
        if (d.Done.TryGetValue("제거", out var rm))
        {
            steps.RemoveAll(s => s.Ts is null);
            steps.Add(new HistoryStep(rm.Ts, "제거", rm.Text));
        }
        var defect = d.Inspection is null ? "-"
            : d.Result == InspectResult.Unknown ? d.Inspection.FailReason ?? "판정 불가"
            : d.Result == InspectResult.Ng ? EventText.DieSummary(d.Inspection) : "-";
        return new DiscRecord(d.No, d.FedAt, d.Result, defect, d.Location, d.OnLine, d.Inspection, steps, d.Lot, d.Recipe, Key: d.No.ToString());
    }

    private sealed class Disc(int no, DateTime fedAt, string lot, string recipe)
    {
        public int No { get; } = no;
        public DateTime FedAt { get; } = fedAt;
        public string Lot { get; } = lot;
        public string Recipe { get; } = recipe;
        public InspectResult? Result { get; set; }
        public InspectionRecord? Inspection { get; set; }
        public string Location { get; set; } = "주 벨트";
        public bool OnLine { get; set; } = true;
        public Dictionary<string, (DateTime Ts, string Text)> Done { get; } = [];
    }
}
