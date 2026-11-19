using System.Windows;
using WpfHmi.Core.Sources;

namespace WpfHmi.App.Infrastructure;

/// <summary>백그라운드에서 온 데이터를 WPF UI 스레드로 넘긴다 (UI를 막지 않음).</summary>
public sealed class WpfDispatcher : IUiDispatcher
{
    public void Post(Action action)
    {
        var d = Application.Current?.Dispatcher;
        if (d is null) return;
        if (d.CheckAccess()) action();
        else d.BeginInvoke(action);
    }
}

/// <summary>확인 창 (비우기·수동 전환·원판 뺌·레시피 새 버전 저장). 테스트에서 바꿔 끼울 수 있게 인터페이스로.</summary>
public interface IDialogService
{
    bool Confirm(string title, string message);
}

public sealed class DialogService : IDialogService
{
    public bool Confirm(string title, string message)
        => MessageBox.Show(Application.Current.MainWindow!, message, title,
               MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
}
