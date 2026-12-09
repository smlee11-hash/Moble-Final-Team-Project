using System.Windows;
using WpfHmi.App.ViewModels;

namespace WpfHmi.App.Shell;

public partial class ShellWindow : Window
{
    public ShellWindow(ShellViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        // 창을 내리거나 숨기면 카메라 영상 연결을 끊음 (다시 보이면 고른 카메라 하나만 다시 연결)
        if (viewModel.Pages.OfType<MainViewModel>().FirstOrDefault() is { } main)
        {
            void Update() => main.SetWindowShown(IsVisible && WindowState != WindowState.Minimized);
            StateChanged += (_, _) => Update();
            IsVisibleChanged += (_, _) => Update();
        }
    }
}
