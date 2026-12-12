using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Windows.Media;
using WpfHmi.App.Infrastructure;
using WpfHmi.Core.Mes;
using WpfHmi.Core.Models;
using WpfHmi.Core.Sources;
using WpfHmi.Core.Store;

namespace WpfHmi.App.ViewModels;

/// <summary>원판 목록 한 줄. 같은 원판이면 줄 객체는 그대로 두고 내용(Record)만 바꾼다 → 스크롤·선택 유지.</summary>
public sealed partial class DiscRow(DiscRecord record) : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ResultText), nameof(Tone), nameof(Defect), nameof(Location), nameof(Lot))]
    private DiscRecord _record = record;

    /// <summary>줄 구분: 통과 하나 (같은 번호를 다시 넣으면 다른 줄).</summary>
    public string Id => Record.Id;
    public int No => Record.No;
    public string NoText => Record.Pass > 1 ? $"{Record.No:00}·{Record.Pass}" : $"{Record.No:00}";
    public string Time => Record.Time is { } t ? $"{t:HH:mm:ss}" : "-";
    public string ResultText => WaferViewModel.ResultText(Record.Result);
    public Tone Tone => WaferViewModel.ResultTone(Record.Result);
    public string Defect => Record.DefectText;
    public string Location => Record.Location;
    /// <summary>W7: 원판 번호는 로트마다 다시 씀 → 로트 열.</summary>
    public string Lot => Record.Lot;
    public override string ToString() => $"#{NoText} {ResultText} {Defect} {Location}";

    /// <summary>화면에 보이는 내용이 같은가 (목록 안의 이력 단계까지 값으로 비교).</summary>
    public static bool Same(DiscRecord a, DiscRecord b)
        => a.Id == b.Id && a.No == b.No && a.Time == b.Time && a.Result == b.Result && a.Location == b.Location && a.OnLine == b.OnLine
           && a.DefectText == b.DefectText && ReferenceEquals(a.Inspection, b.Inspection) && a.Steps.SequenceEqual(b.Steps);
}

/// <summary>로트 고르기 한 칸 (W7). Key = MES 로트 키, null = 전체 로트.</summary>
public sealed record DiscLotChoice(string? Key, string Text)
{
    public override string ToString() => Text;
}

/// <summary>상세의 "통과" 고르기 한 칸 (같은 번호 재투입 이력).</summary>
public sealed record PassRow(string Key, string Text, bool IsCurrent);

/// <summary>이력 한 줄 (시각 · 단계 · 내용). 아직 안 일어난 단계는 시각 "-".</summary>
public sealed record StepRow(string Time, string Stage, string Text, bool Pending);

/// <summary>② 웨이퍼 맵·이력: 원판 목록(번호·NG만) → 다이 맵·이력·원판 뺌 신호. 지난 기록은 MES에서.</summary>
public sealed partial class WaferViewModel : PageViewModel
{
    private readonly IMesClient _mes;
    private readonly CommandService _commands;
    private readonly IDialogService _dialog;
    private readonly IUiDispatcher _ui;
    private readonly IInspectionPhotoLoader? _photos;
    private bool _reloadQueued;

    public WaferViewModel(IMesClient mes, CommandService commands, IDialogService dialog, IUiDispatcher ui,
        IInspectionPhotoLoader? photos = null) : base("웨이퍼 맵·이력")
    {
        _mes = mes;
        _photos = photos;
        _commands = commands;
        _dialog = dialog;
        _ui = ui;
        _mes.Changed += QueueReload;
        // 다른 화면(알람 카드)에서 같은 처리 건을 보내거나 끝나도 버튼·문구를 다시 계산 (W18·W24)
        _commands.DiscRemovals.Changed += () => _ui.Post(NotifyRemove);
        WaferCells = DieCell.From(null);
    }

    public static string ResultText(InspectResult? r) => r is null ? "검사 전" : EventText.Of(r.Value);
    public static Tone ResultTone(InspectResult? r) => r switch { InspectResult.Ok => Tone.Ok, InspectResult.Ng => Tone.Alarm, _ => Tone.Neutral };

    // ---------- 목록 ----------
    public ObservableCollection<DiscRow> Rows { get; } = [];

    /// <summary>목록 위 개수 요약 (거르기와 상관없이 전체 기준).</summary>
    [ObservableProperty] private string _summary = "";

    /// <summary>번호 찾기 (예: 07). 비우면 전체.</summary>
    [ObservableProperty] private string _searchText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowingAll))]
    private bool _onlyNg;

    /// <summary>[전체] 버튼 (= NG만의 반대).</summary>
    public bool ShowingAll
    {
        get => !OnlyNg;
        set { if (value) OnlyNg = false; }
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DiscRemovedCommand))]
    private DiscRow? _selected;

    private bool _holdReload;   // 거르기 값을 한꺼번에 바꿀 때 조회를 한 번만
    partial void OnSearchTextChanged(string value) { if (!_holdReload) _ = ReloadAsync(); }

    // ---------- 로트 고르기 (W7, 11-30 4-2: 원판 번호가 로트마다 재사용 → "#13"이 여러 건) ----------
    public const string AllLotsText = "전체 로트";

    /// <summary>로트 목록 (맨 앞 "전체 로트"). 기본 = 현재 로트(MES 진행 중 로트, 없으면 전체 로트).</summary>
    public ObservableCollection<DiscLotChoice> Lots { get; } = [new(null, AllLotsText)];

    [ObservableProperty] private DiscLotChoice? _selectedLot;

    /// <summary>작업자가 로트를 직접 골랐음 → 새 로트가 생겨도 따라가지 않음.</summary>
    private bool _lotPicked;
    private bool _settingLot;

    /// <summary>
    /// W19: 작업자가 고른 로트 키 (null = 전체 로트). MES 조회 실패로 목록이 잠깐 비거나 그 로트가 빠져도 이 값은 지우지 않아,
    /// 다시 연결돼 목록에 그 로트가 돌아오면 원래 선택으로 복원한다.
    /// </summary>
    private string? _wantedLot;

    partial void OnSelectedLotChanged(DiscLotChoice? value)
    {
        if (_settingLot) return;
        _lotPicked = true;
        _wantedLot = value?.Key;
        if (!_holdReload) _ = ReloadAsync();
    }

    private void SetLot(DiscLotChoice? lot)
    {
        _settingLot = true;
        SelectedLot = lot;
        _settingLot = false;
    }

    /// <summary>MES 로트 목록으로 고르기 칸을 맞춤 (같은 키면 그대로 두어 선택 유지). 처음·작업자가 안 골랐으면 현재 로트로.</summary>
    private async Task SyncLotsAsync()
    {
        IReadOnlyList<LotSummary> lots;
        try { lots = await _mes.GetLotsAsync(); }
        catch (MesUnavailableException)
        {
            // W19: 로트 목록을 못 받으면 고르기 칸·선택은 그대로 둠 (예전: 목록을 비워 "전체 로트"로 돌아가고 재연결 뒤에도 안 돌아옴)
            if (Lots.Count > 1 || SelectedLot is not null) return;
            lots = [];
        }
        var want = new List<DiscLotChoice> { new(null, AllLotsText) };
        want.AddRange(lots.Select(l => new DiscLotChoice(l.Key, l.Running ? $"{l.LotNo} (진행 중)" : l.LotNo)));
        if (!want.SequenceEqual(Lots))
        {
            var keep = _lotPicked ? _wantedLot : SelectedLot?.Key;
            _settingLot = true;
            Lots.Clear();
            foreach (var c in want) Lots.Add(c);
            SelectedLot = Lots.FirstOrDefault(c => c.Key == keep) ?? Lots[0];
            _settingLot = false;
        }
        if (!_lotPicked)
        {
            var current = lots.FirstOrDefault(l => l.Running);   // 진행 중 로트가 없으면 전체 (끝난 로트 하나로 좁히면 다른 로트 원판이 안 보임)
            SetLot(Lots.FirstOrDefault(c => c.Key == current?.Key) ?? Lots[0]);
        }
        else if (Lots.FirstOrDefault(c => c.Key == _wantedLot) is { } wanted && !ReferenceEquals(wanted, SelectedLot)) SetLot(wanted);   // W19 복원
        else if (SelectedLot is null) SetLot(Lots[0]);
    }
    partial void OnOnlyNgChanged(bool value) { if (!_holdReload) _ = ReloadAsync(); }
    partial void OnSelectedChanged(DiscRow? value)
    {
        ++_detailSeq;   // 고른 원판이 바뀜 → 이전 상세 요청(목록·지난 투입 이력)의 늦은 응답은 버림
        ShowDetail(value?.Record);
        if (value is not null) _ = LoadDetailAsync(value.No, value.Id);
        OnPropertyChanged(nameof(SelectedRemoved));
        OnPropertyChanged(nameof(ShowLastCommand));
        OnPropertyChanged(nameof(RemoveBlockedText));
        OnPropertyChanged(nameof(HasRemoveBlocked));
    }

    /// <summary>② 목록 시각 열 이름 (가짜: 투입 시각, 진짜 MES: 검사 시각).</summary>
    public string TimeHeader => _mes.DiscTimeLabel;
    protected override void OnSelectionChanged(bool selected) { if (selected) _ = ReloadAsync(); }


    /// <summary>다른 화면(운전·알람)에서 "원판 이력 보기": 이 화면으로 와서 그 원판을 고른다.</summary>
    public async Task ShowDiscAsync(int no)
    {
        _holdReload = true;
        SearchText = "";
        OnlyNg = false;
        _lotPicked = false;   // 다른 화면에서 온 원판 = 지금 라인의 원판 → 현재 로트로
        _holdReload = false;
        _wantNo = no;
        IsSelected = true;
        await ReloadAsync();
    }

    private int? _wantNo;

    private void QueueReload()
    {
        if (_reloadQueued) return;
        _reloadQueued = true;
        _ui.Post(() => { _reloadQueued = false; if (IsSelected) _ = ReloadAsync(); });
    }

    public Task ReloadAsync() => TryMesAsync(ReloadCoreAsync);

    private async Task ReloadCoreAsync()
    {
        await SyncLotsAsync();
        var lot = SelectedLot?.Key;
        var all = await _mes.GetDiscsAsync(new DiscQuery(Lot: lot));
        Summary = $"전체 {all.Count} · OK {all.Count(d => d.Result == InspectResult.Ok)} · NG {all.Count(d => d.Result == InspectResult.Ng)}"
                  + $" · 판정 불가 {all.Count(d => d.Result == InspectResult.Unknown)} · 검사 전 {all.Count(d => d.Result is null)}";

        var text = SearchText.Trim().TrimStart('#');
        int? no = int.TryParse(text, out var n) ? n : null;
        IReadOnlyList<DiscRecord> list = text.Length > 0 && no is null ? [] : await _mes.GetDiscsAsync(new DiscQuery(no, OnlyNg, lot));

        var wantNo = _wantNo;
        var keep = Selected?.Id;
        _wantNo = null;
        Merge(list);
        // 다른 화면에서 온 번호 → 그 번호의 가장 최근 통과. 고르던 원판이 거르기로 빠지면 남은 목록의 첫 원판
        var target = (wantNo is int w ? Rows.FirstOrDefault(r => r.No == w) : Rows.FirstOrDefault(r => r.Id == keep)) ?? Rows.FirstOrDefault();
        if (!ReferenceEquals(target, Selected)) Selected = target;
    }

    /// <summary>목록을 통째로 바꾸지 않고 빠진 줄 지우기 · 새 줄 끼우기 · 바뀐 줄 내용만 고치기 (줄 구분 = 통과 하나).</summary>
    private void Merge(IReadOnlyList<DiscRecord> list)
    {
        var want = list.Select(r => r.Id).ToHashSet();
        for (var i = Rows.Count - 1; i >= 0; i--)
            if (!want.Contains(Rows[i].Id)) Rows.RemoveAt(i);
        for (var i = 0; i < list.Count; i++)
        {
            var rec = list[i];
            if (i < Rows.Count && Rows[i].Id == rec.Id)
            {
                if (!DiscRow.Same(Rows[i].Record, rec))
                {
                    Rows[i].Record = rec;
                    if (ReferenceEquals(Rows[i], Selected)) { ShowDetail(rec); _ = LoadDetailAsync(rec.No, rec.Id); }
                }
                continue;
            }
            var existing = Rows.Skip(i).FirstOrDefault(r => r.Id == rec.Id);
            if (existing is not null)
            {
                Rows.Move(Rows.IndexOf(existing), i);
                if (!DiscRow.Same(existing.Record, rec)) existing.Record = rec;
            }
            else Rows.Insert(i, new DiscRow(rec));
        }
        DiscRemovedCommand.NotifyCanExecuteChanged();
    }

    // ---------- 상세 ----------
    [ObservableProperty] private string _detailTitle = "원판을 고르세요";
    [ObservableProperty] private string _detailResult = "";
    [ObservableProperty] private Tone _detailTone = Tone.Neutral;
    [ObservableProperty] private string _detailSub = "";
    [ObservableProperty] private IReadOnlyList<DieCell> _waferCells;
    [ObservableProperty] private IReadOnlyList<StepRow> _steps = [];
    [ObservableProperty] private string _inspectInfo = "";

    /// <summary>MES 한 문장 답 ("7번 원판 … NG 수거함에 있음."). 가짜 MES는 없음.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStory))]
    private string _story = "";
    public bool HasStory => Story.Length > 0;

    /// <summary>같은 번호의 통과 목록 (재투입). 두 번 이상일 때만 보임.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPasses))]
    private IReadOnlyList<PassRow> _passes = [];
    public bool HasPasses => Passes.Count > 1;


    /// <summary>상세를 열 수 없을 때 한 줄 (고른 처리 건을 MES가 못 찾음 — 이때 상세 내용은 비움). 비면 숨김.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDetailNote))]
    private string _detailNote = "";
    public bool HasDetailNote => DetailNote.Length > 0;

    public const string PassNotFoundText = "해당 처리 이력을 찾을 수 없음";

    /// <summary>W7: 상세 제목 = 원판 번호 · 로트 · 처리 번호(cycleId 앞 8자리, 있을 때만) · 몇 번째 통과.</summary>
    public static string DetailTitleOf(DiscRecord r)
        => $"원판 #{r.No:00}"
           + (LineStateInfo.LotOrNull(r.Lot) is { } lot && lot != "-" ? $" · 로트 {lot}" : "")
           + (r.CycleId is { } c ? $" · 처리 {Short(c)}" : "")
           + (r.Pass > 1 ? $" ({r.Pass}번째 통과)" : "");

    private void ShowDetail(DiscRecord? r)
    {
        DetailNote = "";
        if (r is null)
        {
            DetailTitle = "원판을 고르세요"; DetailResult = ""; DetailSub = ""; InspectInfo = ""; Story = ""; Passes = [];
            WaferCells = DieCell.From(null); Steps = [];
            return;
        }
        DetailTitle = DetailTitleOf(r);
        DetailResult = ResultText(r.Result);
        DetailTone = ResultTone(r.Result);
        DetailSub = $"로트 {r.Lot} · 레시피 {r.Recipe} · 지금 위치 {r.Location}";
        WaferCells = DieCell.From(r.Inspection);
        InspectInfo = r.Inspection is not { } i ? ""
            : i.ProcMs > 0 ? $"각도 {i.AngleDeg:+0.0;−0.0}° · 판정 {i.ProcMs} ms" : $"각도 {i.AngleDeg:+0.0;−0.0}°";
        Story = r.Story ?? "";
        Passes = r.Passes?.Select(p => new PassRow(p.Key, $"{p.Pass}번째 · {ResultText(p.Result)} · {p.Location}", p.Key == r.Id)).ToList()
                 ?? (Passes.Any(p => p.Key == r.Id) ? Passes : []);   // 목록 줄엔 통과 목록이 없음 → 같은 원판이면 그대로
        Steps = r.Steps.Select(s => new StepRow(s.Ts is { } t ? $"{t:HH:mm:ss}" : "-", s.Stage, s.Text, s.Ts is null)).ToList();
        ShowPhoto(r);
    }

    // ---------- CAM1 판정 사진 (H-023): 고른 통과의 <inspectionId>.jpg ----------
    public const string NoPhotoText = "저장된 검사 사진 없음";
    public string PhotoGuide => "판정 순간 CAM1 사진 (불량 위치 + 표시)";
    public string PhotoGuideSub => "원판을 고르면 그 검사의 사진이 여기에 나옵니다";

    /// <summary>읽은 사진 (없으면 null).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPhoto), nameof(HasNoPhoto), nameof(ShowPhotoGuide))]
    private ImageSource? _photo;
    public bool HasPhoto => Photo is not null;
    public bool HasNoPhoto => Photo is null;

    /// <summary>검사 ID는 있는데 사진이 없거나 깨짐 (또는 MES 상세에 검사 ID가 없음) → "저장된 검사 사진 없음" + 검사 ID 한 줄.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPhotoGuide))]
    private bool _photoMissing;

    /// <summary>"검사 ID cam1-…" 한 줄 (사진이 있을 때도 아래에 작게).</summary>
    [ObservableProperty] private string _photoIdText = "";

    /// <summary>사진도 "없음" 안내도 아닐 때만 기본 안내 (사진이 있으면 숨김).</summary>
    public bool ShowPhotoGuide => !HasPhoto && !PhotoMissing;

    /// <summary>사진 요청 번호 — 고른 통과가 바뀌면 늘려, 늦게 읽힌 앞 사진이 지금 사진을 덮지 않게.</summary>
    private int _photoSeq;
    private string? _photoKey, _photoId, _photoLoading;

    private void ShowPhoto(DiscRecord? r)
    {
        if (r is null) { SetPhoto(null, null); return; }
        if (r.InspectionId is not { } id)
        {
            if (r.Id == _photoKey) return;   // 같은 통과의 목록 줄 (목록엔 검사 ID가 없음) → 상세에서 읽은 사진 유지
            SetPhoto(r.Id, null);
            // 진짜 MES 상세(통과 목록이 있음)인데 검사 ID가 없음 → 없음 안내. 목록 줄·가짜 MES·검사 전은 기본 안내
            if (r.Passes is not null && r.Result is not null) { PhotoMissing = true; PhotoIdText = "검사 ID 없음"; }
            return;
        }
        if (r.Id == _photoKey && id == _photoId && (HasPhoto || _photoLoading == id)) return;   // 이미 보이거나 읽는 중 (없으면 다시 찾아봄 — R3 저장 중이었을 수 있음)
        SetPhoto(r.Id, id);
        if (_photos is null) { PhotoMissing = true; return; }
        _ = LoadPhotoAsync(_photoSeq, id);
    }

    private void SetPhoto(string? key, string? id)
    {
        ++_photoSeq;
        _photoKey = key;
        _photoId = id;
        _photoLoading = null;
        Photo = null;
        PhotoMissing = false;
        PhotoIdText = id is null ? "" : $"검사 ID {id}";
    }

    private async Task LoadPhotoAsync(int seq, string id)
    {
        _photoLoading = id;
        ImageSource? image;
        try { image = await _photos!.LoadAsync(id); }
        catch (Exception) { image = null; }   // 사진은 보조 정보 — 실패해도 화면은 계속
        if (seq != _photoSeq) return;          // 그사이 다른 통과를 고름 → 버림
        _photoLoading = null;
        Photo = image;
        PhotoMissing = image is null;
    }

    /// <summary>
    /// 상세 조회 — 고른 줄의 처리 건(진짜 MES: cycle_id)으로 연다 (진짜 MES는 목록에 이력·한 문장 답이 없어 따로 조회).
    /// 그새 다른 원판·다른 처리 건을 골랐으면 버림. MES가 그 처리 건을 못 찾으면(404) 상세를 비우고 "해당 처리 이력을 찾을 수 없음".
    /// </summary>
    private Task LoadDetailAsync(int no, string id) => TryMesAsync(async () =>
    {
        var seq = ++_detailSeq;
        var detail = await _mes.GetDiscAsync(no, id);
        if (seq != _detailSeq) return;   // 늦은 응답 (200·404 모두) — 지금 상세를 덮거나 지우지 않음
        if (detail is not null) ShowDetail(detail);
        else ShowNotFound();
    });

    /// <summary>
    /// 상세 요청 번호. 새 요청(목록 선택·지난 투입 이력 버튼)마다, 고른 원판이 바뀔 때마다 늘림 →
    /// 응답이 왔을 때 번호가 다르면 그사이 다른 것을 고른 것이므로 버림.
    /// </summary>
    private int _detailSeq;

    /// <summary>고른 처리 건을 MES가 못 찾음 → 다른 건으로 오해하지 않게 상세를 비우고 안내만 (통과 목록은 남겨 다른 건을 고를 수 있게).</summary>
    private void ShowNotFound()
    {
        var passes = Passes;
        ShowDetail(null);
        DetailTitle = Selected is { } s ? $"원판 #{s.No:00}" : "원판";
        Passes = passes.Select(p => p with { IsCurrent = false }).ToList();
        DetailNote = PassNotFoundText;
    }

    /// <summary>지난 투입 이력에서 처리 건 하나 보기 (그 건의 cycle_id로 조회, 목록 선택은 그대로).</summary>
    [RelayCommand]
    private Task ShowPass(PassRow pass) => TryMesAsync(async () =>
    {
        if (Selected is not { } row) return;
        var seq = ++_detailSeq;
        var detail = await _mes.GetDiscAsync(row.No, pass.Key);
        if (seq != _detailSeq || !ReferenceEquals(row, Selected)) return;   // 그사이 다른 원판·다른 건을 고름
        if (detail is not null) ShowDetail(detail);
        else ShowNotFound();
    });

    // ---------- 버튼: 원판 뺌 신호 (W1, 11-30 #13: 첫 전송 DONE 뒤 또 눌러 거부 문구가 성공을 덮음) ----------
    public SentCommand? LastCommand => _lastCommand;
    private SentCommand? _lastCommand;

    /// <summary>
    /// 원판 뺌 진행·결과는 CommandService.DiscRemovals 한 곳 (W18·W24): 같은 cycleId면 알람 카드에서 보낸 것도 여기 잠금에 반영.
    /// cycleId가 없는 원판은 줄 Id로 이 화면에서만 기억.
    /// </summary>
    private DiscRemovals Removals => _commands.DiscRemovals;

    private static string RemoveKey(DiscRow row) => DiscRemovals.Key(row.Record.CycleId, "wafer:" + row.Id);

    public const string RemovedText = "제거 확인됨 · 라인 대기열에서 지움";
    public const string RemoveConfirmText = "아래 두 가지를 모두 확인했습니까?\n\n1. 원판을 라인에서 손으로 뺐다\n2. 로봇 그리퍼가 비어 있다\n\n라인 대기열에서 이 원판을 지웁니다.";

    /// <summary>고른 원판의 원판 뺌이 끝남 → 버튼 잠금, 결과 줄 대신 "제거 확인됨".</summary>
    public bool SelectedRemoved => Selected is { } s && Removals.IsRemoved(RemoveKey(s));

    /// <summary>진행 중(라인에 있음, 아직 끝나지 않은) 원판에서만. 보내는 중·제거 확인됨이면 잠금.</summary>
    private bool CanRemove() => RemoveEligible && Removals.BlockReason is null;

    /// <summary>진행 중 원판이고 아직 안 보냄(보내는 중·제거 확인됨 아님) — R1 상태로 막는 것(W23)은 빼고.</summary>
    private bool RemoveEligible => Selected is { Record.OnLine: true } s && !Removals.IsRemoved(RemoveKey(s)) && !Removals.IsBusy(RemoveKey(s))
                                   && Tracked(s) != false;

    /// <summary>W21: R1이 지금 추적 중인 원판인가 (null = 모름 → 막지 않음).</summary>
    private bool? Tracked(DiscRow s) => Removals.TrackedByR1(s.Record.No, s.Record.Lot, s.Record.CycleId);

    /// <summary>W23 (R7-17): 누를 수 없는 이유 한 줄 (R1이 보낸 로봇·벨트·공급기 상태 기준). 막지 않으면 빈 문자열.</summary>
    /// W12 (11-30 화면 점검 4-1): 처리 끝난 원판이면 그 이유도 한 줄 (꺼진 버튼마다 이유).
    public string RemoveBlockedText
        => Selected is { Record.OnLine: false } ? BlockedPrefix + FinishedDiscText
            : Selected is { } t && !Removals.IsRemoved(RemoveKey(t)) && Tracked(t) == false ? BlockedPrefix + DiscRemovals.NotTrackedText
            : RemoveEligible && Removals.BlockReason is { } r ? BlockedPrefix + r : "";
    public bool HasRemoveBlocked => RemoveBlockedText.Length > 0;
    public const string BlockedPrefix = "지금 누를 수 없음: ";
    public const string FinishedDiscText = "처리가 끝난 원판 (라인에 없음 — 팔레트·수거함·제거됨)";

    /// <summary>W12: [마킹 확인 사진]·[판정 다시 보기]가 꺼진 이유 (늘 보임). 판정 사진은 위 사진 칸 (H-023).</summary>
    public const string PhotoBlockedText = "[마킹 확인 사진]·[판정 다시 보기]는 준비 중입니다 · CAM1 판정 사진은 위 사진 칸에서 확인";

    /// <summary>원판 뺌 신호: 손으로 뺀 원판을 대기열에서 지움 (신호표 4-4-1). 확인 창 2항목. cycleId가 있으면 cycleId로, 없을 때만 disc.</summary>
    [RelayCommand(CanExecute = nameof(CanRemove))]
    private void DiscRemoved()
    {
        if (!CanRemove()) return;
        var row = Selected!;
        var rec = row.Record;
        var who = rec.CycleId is { } c ? $"#{rec.No:00} 원판 (처리 {Short(c)})" : $"#{rec.No:00} 원판";
        if (!_dialog.Confirm("원판 뺌 신호", who + "\n\n" + RemoveConfirmText)) return;
        var args = DiscRemovals.Args(rec.CycleId, rec.No)!;
        var sent = _commands.Send(Cmds.DiscRemoved, args);
        _lastCommand = sent;
        Removals.Track(RemoveKey(row), sent);   // Changed → NotifyRemove
    }

    private void NotifyRemove()
    {
        OnPropertyChanged(nameof(LastCommand));
        OnPropertyChanged(nameof(SelectedRemoved));
        OnPropertyChanged(nameof(ShowLastCommand));
        OnPropertyChanged(nameof(RemoveBlockedText));
        OnPropertyChanged(nameof(HasRemoveBlocked));
        DiscRemovedCommand.NotifyCanExecuteChanged();
    }

    /// <summary>결과 줄: 고른 원판이 제거 확인됨이면 숨기고 고정 문구만.</summary>
    public bool ShowLastCommand => _lastCommand is not null && !SelectedRemoved;

    /// <summary>처리 번호(cycleId) 앞 8자리.</summary>
    public static string Short(string? cycleId) => cycleId is null ? "" : cycleId.Length > 8 ? cycleId[..8] : cycleId;

    public string PhotoTodo => "준비 중인 기능입니다";
    public string ExcelTodo => "엑셀 내보내기는 준비 중입니다";
}
