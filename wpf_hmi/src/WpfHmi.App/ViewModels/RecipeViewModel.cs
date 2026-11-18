using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Options;
using WpfHmi.App.Infrastructure;
using WpfHmi.Core.Mes;
using WpfHmi.Core.Models;
using WpfHmi.Core.Options;
using WpfHmi.Core.Store;

namespace WpfHmi.App.ViewModels;

/// <summary>레시피 목록 한 칸.</summary>
public sealed partial class RecipeCard(RecipeInfo info) : ObservableObject
{
    public RecipeInfo Info { get; } = info;
    public string Title => $"{Info.Name} v{Info.Version}";
    [ObservableProperty] private bool _inUse;
    public string Sub => string.Join(" · ", new[]
    {
        InUse ? "사용 중" : null,
        $"{Info.CreatedAt:MM-dd}",
        Info.Author is "" or "-" ? null : Info.Author,
        string.IsNullOrWhiteSpace(Info.Note) ? null : Info.Note,
    }.Where(x => x is not null));
    partial void OnInUseChanged(bool value) => OnPropertyChanged(nameof(Sub));
    public override string ToString() => $"{Title} {Sub}";
}

/// <summary>레시피 값 한 칸 (편집 가능). 바뀌면 노랑, 숫자가 아니면 빨강 테두리.</summary>
public sealed partial class RecipeFieldVm(RecipeField field, string original) : ObservableObject
{
    public RecipeField Field { get; } = field;
    public string Label => Field.Label;
    public string Unit => Field.Unit;
    public bool IsChoice => Field.Kind == "choice";
    public bool IsNumber => !IsChoice;
    public IReadOnlyList<string> Choices => Field.Choices ?? [];
    public string Original { get; } = original;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Changed), nameof(Invalid), nameof(Tone))]
    private string _value = original;

    /// <summary>비교할 이전 버전 값 (비교 켰을 때만).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCompare), nameof(CompareDiffers))]
    private string? _compareValue;

    public bool Changed => Value.Trim() != Original;
    public bool Invalid => IsNumber && !double.TryParse(Value, NumberStyles.Float, CultureInfo.InvariantCulture, out _);
    public Tone Tone => Invalid ? Tone.Alarm : Changed ? Tone.Warn : Tone.Neutral;
    public bool HasCompare => CompareValue is not null;
    public bool CompareDiffers => CompareValue is not null && CompareValue != Original;
}

public sealed record RecipeGroupVm(string Title, IReadOnlyList<RecipeFieldVm> Fields);

/// <summary>설비 연결 표 한 줄.</summary>
public sealed record LinkRow(LinkStatus Link)
{
    public string Device => Link.Device;
    public string Owner => Link.Owner;
    public string Address => Link.Address;
    /// <summary>null = 새 목록에서 빠진 장비 (예: R1 LWT로 R1 줄만 옴) → 끊김이 아니라 알 수 없음, 회색.</summary>
    public string StateText => Link.Connected switch { true => "● 연결", false => "○ 끊김", null => "? 알 수 없음" };
    public Tone Tone => Link.Connected == false ? Tone.Alarm : Tone.Neutral;
    public string Latency => Link.LatencyMs is int ms ? $"{ms} ms" : "-";
}

/// <summary>⑥ 레시피·설비: 레시피 목록·값 편집·새 버전 저장·다음 로트에 사용 + 설비 연결 표.</summary>
public sealed partial class RecipeViewModel : PageViewModel
{
    private readonly IMesClient _mes;
    private readonly LineStore _store;
    private readonly CommandService _commands;
    private readonly IDialogService _dialog;
    private readonly string _operator;
    private IReadOnlyList<RecipeField> _fields = [];
    private IReadOnlyList<RecipeInfo> _all = [];

    public RecipeViewModel(IMesClient mes, LineStore store, CommandService commands, IDialogService dialog, IOptions<LineOptions> options)
        : base("레시피·설비")
    {
        _mes = mes;
        _store = store;
        _commands = commands;
        _dialog = dialog;
        _operator = string.IsNullOrWhiteSpace(options.Value.Operator) ? "-" : options.Value.Operator;
        _store.PropertyChanged += OnStoreChanged;
    }

    protected override void OnSelectionChanged(bool selected) { if (selected) _ = ReloadAsync(); }

    // ---------- 레시피 목록 ----------
    public ObservableCollection<RecipeCard> Recipes { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedTitle), nameof(CompareLabel), nameof(CanCompare))]
    [NotifyCanExecuteChangedFor(nameof(UseForNextLotCommand))]
    private RecipeCard? _selected;

    public string SelectedTitle => Selected?.Title ?? "레시피를 고르세요";

    public Task ReloadAsync() => TryMesAsync(ReloadCoreAsync);

    private async Task ReloadCoreAsync()
    {
        _fields = await _mes.GetRecipeFieldsAsync();
        _all = await _mes.GetRecipesAsync();
        var keep = Selected?.Title;
        Recipes.Clear();
        foreach (var r in _all) Recipes.Add(new RecipeCard(r));
        MarkInUse();
        Selected = Recipes.FirstOrDefault(c => c.Title == keep) ?? Recipes.FirstOrDefault(c => c.InUse) ?? Recipes.FirstOrDefault();
    }

    private void MarkInUse()
    {
        var s = _store.State;
        foreach (var c in Recipes) c.InUse = s is not null && c.Info.Name == s.Recipe && c.Info.Version == s.RecipeVersion;
        UseForNextLotCommand.NotifyCanExecuteChanged();
    }

    private void OnStoreChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LineStore.State)) MarkInUse();
        if (e.PropertyName == nameof(LineStore.Links)) Links = _store.Links.Select(l => new LinkRow(l)).ToList();
    }

    partial void OnSelectedChanged(RecipeCard? value)
    {
        Comparing = false;
        Groups = value is null ? [] : _fields
            .GroupBy(f => (f.Group, f.Owner))
            .Select(g => new RecipeGroupVm($"{g.Key.Group} ({g.Key.Owner})",
                g.Select(f => Watch(new RecipeFieldVm(f, value.Info.Values.GetValueOrDefault(f.Key, "")))).ToList()))
            .ToList();
        RefreshEdit();
    }

    private RecipeFieldVm Watch(RecipeFieldVm f)
    {
        f.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(RecipeFieldVm.Value)) RefreshEdit(); };
        return f;
    }

    // ---------- 값 편집 ----------
    [ObservableProperty] private IReadOnlyList<RecipeGroupVm> _groups = [];
    [ObservableProperty] private string _editState = "";
    private IEnumerable<RecipeFieldVm> AllFields => Groups.SelectMany(g => g.Fields);

    private void RefreshEdit()
    {
        var changed = AllFields.Count(f => f.Changed);
        var bad = AllFields.Count(f => f.Invalid);
        EditState = bad > 0 ? $"숫자가 아닌 값 {bad}개 — 고쳐야 저장할 수 있습니다"
                  : changed > 0 ? $"바뀐 값 {changed}개 — [새 버전으로 저장]을 누르면 v{NextVersion}이 됩니다 (기존 버전은 그대로)"
                  : "";
        SaveNewVersionCommand.NotifyCanExecuteChanged();
        ResetEditsCommand.NotifyCanExecuteChanged();
    }

    private int NextVersion => Selected is null ? 1 : _all.Where(r => r.Name == Selected.Info.Name).Select(r => r.Version).DefaultIfEmpty(0).Max() + 1;

    private bool CanSave() => Selected is not null && AllFields.Any(f => f.Changed) && !AllFields.Any(f => f.Invalid);

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveNewVersion()
    {
        var name = Selected!.Info.Name;
        var diff = string.Join("\n", AllFields.Where(f => f.Changed).Select(f => $"· {f.Label}: {f.Original} → {f.Value.Trim()} {f.Unit}"));
        if (!_dialog.Confirm("레시피 새 버전 저장", $"{name} v{NextVersion}으로 저장합니다 (MES에 기록).\n\n{diff}\n\n저장할까요?"))
            return;
        var values = AllFields.ToDictionary(f => f.Field.Key, f => f.Value.Trim());
        var saved = await _mes.SaveRecipeAsync(name, values, _operator, $"v{Selected.Info.Version}에서 {AllFields.Count(f => f.Changed)}개 변경");
        _all = await _mes.GetRecipesAsync();
        Recipes.Clear();
        foreach (var r in _all) Recipes.Add(new RecipeCard(r));
        MarkInUse();
        Selected = Recipes.First(c => c.Info.Name == saved.Name && c.Info.Version == saved.Version);
        SaveResult = $"{saved.Name} v{saved.Version} 저장됨 — 쓰려면 [다음 로트에 사용]";
    }

    [ObservableProperty] private string _saveResult = "";

    private bool CanReset() => AllFields.Any(f => f.Changed);

    [RelayCommand(CanExecute = nameof(CanReset))]
    private void ResetEdits()
    {
        foreach (var f in AllFields) f.Value = f.Original;
    }

    // ---------- 이전 버전과 비교 ----------
    private RecipeInfo? Previous => Selected is null ? null
        : _all.Where(r => r.Name == Selected.Info.Name && r.Version < Selected.Info.Version).OrderByDescending(r => r.Version).FirstOrDefault();

    public bool CanCompare => Previous is not null;
    public string CompareLabel => Previous is { } p ? $"v{p.Version}와 비교" : "비교할 이전 버전 없음";

    [ObservableProperty] private bool _comparing;

    partial void OnComparingChanged(bool value)
    {
        var prev = value ? Previous : null;
        foreach (var f in AllFields) f.CompareValue = prev?.Values.GetValueOrDefault(f.Field.Key, "-");
    }

    // ---------- 다음 로트에 사용 ----------
    [ObservableProperty] private SentCommand? _useResult;

    private bool CanUse() => Selected is { InUse: false };

    [RelayCommand(CanExecute = nameof(CanUse))]
    private void UseForNextLot()
    {
        var r = Selected!.Info;
        if (!_dialog.Confirm("레시피 변경", $"{r.Name} v{r.Version}을(를) 사용합니다.\n레시피는 로트 시작 때 고정되므로 지금 로트가 끝난 뒤(다음 로트)부터 적용됩니다.\n바꿀까요?"))
            return;
        UseResult = _commands.Send(Cmds.RecipeSelect, new Dictionary<string, string> { ["name"] = r.Name, ["version"] = r.Version.ToString() });
    }

    // ---------- 설비 연결 ----------
    [ObservableProperty] private IReadOnlyList<LinkRow> _links = [];

    public string ReconnectTodo => "다시 연결 명령은 아직 신호표·데이터목록에 없음 — TODO(R1)";
    public string LinkNote => "PING/PONG 1 s · 3 s 없으면 통신 끊김 알람 (신호표 2절 시작값). 주소는 실물이 정해지면 라인 컨트롤러가 보냄 — TODO(R1)";
}
