using CommunityToolkit.Mvvm.ComponentModel;
using WpfHmi.Core.Mes;

namespace WpfHmi.App.ViewModels;

/// <summary>위쪽 탭 6개 화면의 공통 부모. 화면 이름·탭 배지·선택 상태·MES 조회 실패 안내.</summary>
public abstract partial class PageViewModel : ObservableObject
{
    protected PageViewModel(string title) => Title = title;

    public string Title { get; }

    /// <summary>탭 배지 (예: "▲ 1", "■ 2"). 비어 있으면 숨김.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBadge))]
    private string _badgeText = "";

    public bool HasBadge => !string.IsNullOrEmpty(BadgeText);

    [ObservableProperty]
    private bool _isSelected;

    partial void OnIsSelectedChanged(bool value) => OnSelectionChanged(value);

    /// <summary>이 화면이 열리거나(true) 닫힐 때(false). 화면 열 때 새로 조회하는 데 쓴다.</summary>
    protected virtual void OnSelectionChanged(bool selected) { }

    /// <summary>MES 조회가 안 될 때 화면 위에 보이는 글 (비면 숨김). 화면 값은 마지막으로 받은 것 그대로.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMesNote))]
    private string _mesNote = "";

    public bool HasMesNote => MesNote.Length > 0;

    /// <summary>MES 조회를 감싼다: 실패하면 화면 값은 그대로 두고 안내 글만 (화면이 멈추거나 비지 않게). 성공하면 true.</summary>
    protected async Task<bool> TryMesAsync(Func<Task> work)
    {
        try
        {
            await work();
            MesNote = "";
            return true;
        }
        catch (MesUnavailableException ex)
        {
            MesNote = ex.NotYet ? ex.Message : $"■ {ex.Message} · 화면 값은 마지막으로 받은 것 (오래됨)";
            return false;
        }
    }
}
