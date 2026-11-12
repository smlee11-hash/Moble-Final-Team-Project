using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace WpfHmi.App.Views;

public partial class MainView : UserControl
{
    public MainView() => InitializeComponent();

    /// <summary>[작업자 신호 ▾]를 누르면 아래로 목록을 연다 (화면 동작만, 명령은 ViewModel).</summary>
    private void OperatorSignal_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button) return;
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.DataContext = button.DataContext;
        menu.IsOpen = true;
    }
}
