using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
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

/// <summary>레시피 값 한 칸 (읽기 전용). 비교를 켜면 이전 버전 값, 다르면 굵게.</summary>
public sealed partial class RecipeFieldVm(RecipeField field, string value) : ObservableObject
{
    public RecipeField Field { get; } = field;
    public string Label => Field.Label;
    public string Unit => Field.Unit;
    public string Owner => Field.Owner;

    /// <summary>MES 값 (빈 값 = params에 없음 → "-").</summary>
    public string Value { get; } = value;
    public string Display => Value.Length == 0 ? "-" : Value;

    /// <summary>비교할 이전 버전 값 (비교 켰을 때만).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCompare), nameof(CompareDiffers))]
    private string? _compareValue;

    public bool HasCompare => CompareValue is not null;
    public bool CompareDiffers => CompareValue is not null && CompareValue != Display;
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

/// <summary>
/// ⑥ 레시피·설비: 레시피 목록·값 보기·이전 버전 비교 + 설비 연결 표. 읽기 전용.
/// 레시피 원본 관리(새 버전·값 편집·버전 이력)는 R6 MES 웹 「로트 · 레시피」 — WPF는 현재 적용 레시피 보기·비교만 (11-18 결정 유지, 12-09 팀장 결정).
/// </summary>
public sealed partial class RecipeViewModel : PageViewModel
{
    private readonly IMesClient _mes;
    private readonly LineStore _store;
    private IReadOnlyList<RecipeField> _fields = [];
    private IReadOnlyList<RecipeInfo> _all = [];

    public RecipeViewModel(IMesClient mes, LineStore store, CommandService commands, IDialogService dialog, IOptions<LineOptions> options)
        : base("레시피·설비")
    {
        _mes = mes;
        _store = store;
        _store.PropertyChanged += OnStoreChanged;
    }

    protected override void OnSelectionChanged(bool selected) { if (selected) _ = ReloadAsync(); }

    // ---------- 레시피 목록 ----------
    public ObservableCollection<RecipeCard> Recipes { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedTitle), nameof(CompareLabel), nameof(CanCompare))]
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
                g.Select(f => new RecipeFieldVm(f, value.Info.Values.GetValueOrDefault(f.Key, ""))).ToList()))
            .ToList();
        ExtraParams = value is null ? "" : RecipeFormat.Extras(value.Info.ParamsJson);
    }

    // ---------- 값 보기 ----------
    [ObservableProperty] private IReadOnlyList<RecipeGroupVm> _groups = [];
    private IEnumerable<RecipeFieldVm> AllFields => Groups.SelectMany(g => g.Fields);

    /// <summary>칸에 없는 params 값 ("inspect.blur = 3"). 없으면 "".</summary>
    [ObservableProperty] private string _extraParams = "";

    public string EditNote => "레시피 수정·새 버전은 MES 웹 「로트 · 레시피」에서";

    // ---------- 이전 버전과 비교 ----------
    private RecipeInfo? Previous => Selected is null ? null
        : _all.Where(r => r.Name == Selected.Info.Name && r.Version < Selected.Info.Version).OrderByDescending(r => r.Version).FirstOrDefault();

    public bool CanCompare => Previous is not null;
    public string CompareLabel => Previous is { } p ? $"v{p.Version}와 비교" : "비교할 이전 버전 없음";

    [ObservableProperty] private bool _comparing;

    partial void OnComparingChanged(bool value)
    {
        var prev = value ? Previous : null;
        foreach (var f in AllFields)
            f.CompareValue = prev is null ? null : prev.Values.GetValueOrDefault(f.Field.Key, "") is { Length: > 0 } v ? v : "-";
    }

    // ---------- 설비 연결 ----------
    [ObservableProperty] private IReadOnlyList<LinkRow> _links = [];

    public string ReconnectTodo => "다시 연결 명령은 아직 신호표·데이터목록에 없음 — TODO(R1)";
    public string LinkNote => "PING/PONG 1 s · 3 s 없으면 통신 끊김 알람 (신호표 2절 시작값). 주소는 실물이 정해지면 라인 컨트롤러가 보냄 — TODO(R1)";
}
