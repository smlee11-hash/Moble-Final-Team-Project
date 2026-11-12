using CommunityToolkit.Mvvm.ComponentModel;

namespace WpfHmi.App.ViewModels;

/// <summary>위쪽 탭 6개 화면의 공통 부모. 화면 이름·탭 배지·선택 상태.</summary>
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
}

