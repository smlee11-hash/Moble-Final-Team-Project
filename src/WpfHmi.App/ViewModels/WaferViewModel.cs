using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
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
    [NotifyPropertyChangedFor(nameof(ResultText), nameof(Tone), nameof(Defect), nameof(Location))]
    private DiscRecord _record = record;

    public int No => Record.No;
    public string NoText => $"{Record.No:00}";
    public string Time => $"{Record.FedAt:HH:mm:ss}";
    public string ResultText => WaferViewModel.ResultText(Record.Result);
    public Tone Tone => WaferViewModel.ResultTone(Record.Result);
    public string Defect => Record.DefectText;
    public string Location => Record.Location;
    public override string ToString() => $"#{NoText} {ResultText} {Defect} {Location}";

    /// <summary>화면에 보이는 내용이 같은가 (목록 안의 이력 단계까지 값으로 비교).</summary>
    public static bool Same(DiscRecord a, DiscRecord b)
        => a.No == b.No && a.Result == b.Result && a.Location == b.Location && a.OnLine == b.OnLine
           && a.DefectText == b.DefectText && ReferenceEquals(a.Inspection, b.Inspection) && a.Steps.SequenceEqual(b.Steps);
}

/// <summary>이력 한 줄 (시각 · 단계 · 내용). 아직 안 일어난 단계는 시각 "-".</summary>
public sealed record StepRow(string Time, string Stage, string Text, bool Pending);

/// <summary>② 웨이퍼 맵·이력: 원판 목록(번호·NG만) → 다이 맵·이력·원판 뺌 신호. 지난 기록은 MES에서.</summary>
public sealed partial class WaferViewModel : PageViewModel
{
    private readonly IMesClient _mes;
    private readonly CommandService _commands;
    private readonly IDialogService _dialog;
    private readonly IUiDispatcher _ui;
    private bool _reloadQueued;

    public WaferViewModel(IMesClient mes, CommandService commands, IDialogService dialog, IUiDispatcher ui) : base("웨이퍼 맵·이력")
    {
        _mes = mes;
        _commands = commands;
        _dialog = dialog;
        _ui = ui;
        _mes.Changed += QueueReload;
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
    partial void OnOnlyNgChanged(bool value) { if (!_holdReload) _ = ReloadAsync(); }
    partial void OnSelectedChanged(DiscRow? value) => ShowDetail(value?.Record);
    protected override void OnSelectionChanged(bool selected) { if (selected) _ = ReloadAsync(); }


    /// <summary>다른 화면(운전·알람)에서 "원판 이력 보기": 이 화면으로 와서 그 원판을 고른다.</summary>
    public async Task ShowDiscAsync(int no)
    {
        _holdReload = true;
        SearchText = "";
        OnlyNg = false;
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

    public async Task ReloadAsync()
    {
        var all = await _mes.GetDiscsAsync(new DiscQuery());
        Summary = $"전체 {all.Count} · OK {all.Count(d => d.Result == InspectResult.Ok)} · NG {all.Count(d => d.Result == InspectResult.Ng)}"
                  + $" · 판정 불가 {all.Count(d => d.Result == InspectResult.Unknown)} · 검사 전 {all.Count(d => d.Result is null)}";

        var text = SearchText.Trim().TrimStart('#');
        int? no = int.TryParse(text, out var n) ? n : null;
        IReadOnlyList<DiscRecord> list = text.Length > 0 && no is null ? [] : await _mes.GetDiscsAsync(new DiscQuery(no, OnlyNg));

        var keep = _wantNo ?? Selected?.No;
        _wantNo = null;
        Merge(list);
        // 고르던 원판이 거르기로 빠지면 남은 목록의 첫 원판을 고른다
        var target = Rows.FirstOrDefault(r => r.No == keep) ?? Rows.FirstOrDefault();
        if (!ReferenceEquals(target, Selected)) Selected = target;
    }

    /// <summary>목록을 통째로 바꾸지 않고 빠진 줄 지우기 · 새 줄 끼우기 · 바뀐 줄 내용만 고치기.</summary>
    private void Merge(IReadOnlyList<DiscRecord> list)
    {
        var want = list.Select(r => r.No).ToHashSet();
        for (var i = Rows.Count - 1; i >= 0; i--)
            if (!want.Contains(Rows[i].No)) Rows.RemoveAt(i);
        for (var i = 0; i < list.Count; i++)
        {
            var rec = list[i];
            if (i < Rows.Count && Rows[i].No == rec.No)
            {
                if (!DiscRow.Same(Rows[i].Record, rec))
                {
                    Rows[i].Record = rec;
                    if (ReferenceEquals(Rows[i], Selected)) ShowDetail(rec);
                }
                continue;
            }
            var existing = Rows.Skip(i).FirstOrDefault(r => r.No == rec.No);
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

    private void ShowDetail(DiscRecord? r)
    {
        if (r is null)
        {
            DetailTitle = "원판을 고르세요"; DetailResult = ""; DetailSub = ""; InspectInfo = "";
            WaferCells = DieCell.From(null); Steps = [];
            return;
        }
        DetailTitle = $"원판 #{r.No:00}";
        DetailResult = ResultText(r.Result);
        DetailTone = ResultTone(r.Result);
        DetailSub = $"로트 {r.Lot} · 레시피 {r.Recipe} · 지금 위치 {r.Location}";
        WaferCells = DieCell.From(r.Inspection);
        InspectInfo = r.Inspection is { } i && i.ProcMs > 0 ? $"각도 {i.AngleDeg:+0.0;−0.0}° · 판정 {i.ProcMs} ms" : "";
        Steps = r.Steps.Select(s => new StepRow(s.Ts is { } t ? $"{t:HH:mm:ss}" : "-", s.Stage, s.Text, s.Ts is null)).ToList();
    }

    // ---------- 버튼 ----------
    public SentCommand? LastCommand => _lastCommand;
    private SentCommand? _lastCommand;

    private bool CanRemove() => Selected?.Record.OnLine == true;

    /// <summary>원판 뺌 신호: 손으로 뺀 원판을 대기열에서 지움 (신호표 4-4-1). 확인 창.</summary>
    [RelayCommand(CanExecute = nameof(CanRemove))]
    private void DiscRemoved()
    {
        var no = Selected!.No;
        if (!_dialog.Confirm("원판 뺌 신호", $"#{no:00} 원판을 손으로 뺐습니까?\n라인 대기열에서 이 원판을 지웁니다."))
            return;
        _lastCommand = _commands.Send(Cmds.DiscRemoved, new Dictionary<string, string> { ["disc"] = no.ToString() });
        OnPropertyChanged(nameof(LastCommand));
    }

    public string PhotoTodo => "사진 저장 위치·형식 합의 전 — TODO(R3·R5·R6)";
    public string ExcelTodo => "엑셀 내보내기는 MES(R6) 기능 — TODO(R6) GET /export.xlsx";
}
