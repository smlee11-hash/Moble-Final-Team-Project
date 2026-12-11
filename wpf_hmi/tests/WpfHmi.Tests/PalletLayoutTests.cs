using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WpfHmi.App.Shell;
using WpfHmi.App.Views;
using WpfHmi.Core.Models;
using WpfHmi.Core.Sources;

namespace WpfHmi.Tests;

public class PalletLayoutTests
{
    [Fact]
    public async Task 기본_현장_최소_창에서_팔레트와_수동_카메라_배치를_확인한다()
    {
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                CheckWindows();
                result.SetResult();
            }
            catch (Exception error)
            {
                result.SetException(error);
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await result.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private static void CheckWindows()
    {
        // 가짜 라인으로 화면을 구성하고 렌더링 리소스만 읽는다.
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        try
        {
            foreach (var path in new[] { "Themes/Colors", "Themes/Typography", "Themes/Controls", "Themes/Converters", "Views/PageTemplates" })
                app.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri($"/WpfHmi;component/{path}.xaml", UriKind.Relative)
                });

            foreach (var size in new[] { new Size(1440, 900), new Size(1920, 1040), new Size(1280, 700) })
            {
                CheckPalletRows(size);
                CheckManualCamera(size);
            }
        }
        finally
        {
            app.Shutdown();
        }
    }

    private static void CheckManualCamera(Size size)
    {
        var rig = new Rig();
        var shell = rig.Shell();
        var window = new ShellWindow(shell) { Width = size.Width, Height = size.Height };
        var content = (FrameworkElement)window.Content;
        rig.Manual.IsSelected = true;
        content.Measure(size);
        content.Arrange(new Rect(size));
        content.UpdateLayout();

        var manual = Assert.Single(Visuals<ManualView>(content));
        var cameras = Visuals<RadioButton>(manual).ToDictionary(button => (string)button.Content);
        Assert.Equal(3, cameras.Count);
        foreach (var name in new[] { "CAM2", "CAM3", "CAM1" })
        {
            var button = cameras[name];
            Assert.Same(shell.CameraPreview, button.DataContext);
            Assert.True(button.IsEnabled);
            button.Command.Execute(button.CommandParameter);
            Assert.True(button.IsChecked);
            Assert.Single(cameras.Values, camera => camera.IsChecked == true);
        }
        var video = Assert.Single(Visuals<Viewbox>(manual), view => view.Name == "CameraViewport");
        var snap = Assert.Single(Visuals<Button>(manual), button => Equals(button.CommandParameter, "cam1:snapTest"));
        Assert.True(video.ActualHeight >= 95, $"{size}: 수동 점검 영상 영역이 작거나 숨겨짐");
        Assert.True(Bounds(video, manual).Bottom <= Bounds(snap, manual).Top, $"{size}: 영상과 CAM1 시험 버튼이 겹침");
        window.Close();
    }

    private static void CheckPalletRows(Size size)
    {
        var rig = new Rig();
        rig.State(RunState.Running);
        var window = new ShellWindow(rig.Shell()) { Width = size.Width, Height = size.Height };
        var content = (FrameworkElement)window.Content;
        var occupied = SlotState.Occupied;
        var empty = SlotState.Empty;
        var unknown = SlotState.Unknown;

        Verify([7, null, null, null], [occupied, empty, empty, empty], "적재 중");
        Verify([null, null, null, null], [unknown, unknown, unknown, unknown], "적재 미확인");
        Verify([7, null, null, null], [occupied, empty, empty, unknown], "1칸 미확인");
        Verify([null, null, null, null], [occupied, occupied, empty, empty], "번호 없는 점유 2칸");
        Verify([7, null, null, null], [occupied, occupied, empty, unknown], "번호 없음");
        rig.Source.Push(new EquipMessage(new EquipStatus("robot", EquipState.Run, "이송 작업 중")));
        Verify([null, null, null, null], [unknown, unknown, unknown, unknown], "갱신 대기");

        var bitmap = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(content);
        window.Close();

        void Verify(int?[] numbers, SlotState[] states, string statusContains)
        {
            rig.Source.Push(new PalletsMessage(new PalletsInfo(
                [new("A", numbers, "LOADING", states), new("B", numbers, "LOADING", states)], null, null, null)));
            content.Measure(size);
            content.Arrange(new Rect(size));
            content.UpdateLayout();

            var diagram = Assert.Single(Visuals<LineDiagram>(content));
            var canvas = Assert.IsType<Canvas>(Assert.IsType<Viewbox>(diagram.Content).Child);
            var slots = Assert.IsType<ItemsControl>(diagram.FindName("PalletSlots"));
            var rows = Visuals<Border>(slots).Where(b => b.Name == "cell")
                .Select(b => Bounds(b, canvas)).OrderBy(b => b.Top).ThenBy(b => b.Left).ToArray();
            Assert.Equal(8, rows.Length);

            CheckRow("A", rows.Take(4));
            CheckRow("B", rows.Skip(4));
            Assert.True(rows[0].Bottom <= Bounds(Assert.IsType<TextBlock>(diagram.FindName("PalletBTitle")), canvas).Top,
                $"{size}: 팔레트 B 제목이 A 칸과 겹침");

            void CheckRow(string dock, IEnumerable<Rect> row)
            {
                var title = Assert.IsType<TextBlock>(diagram.FindName($"Pallet{dock}Title"));
                var status = Assert.IsType<TextBlock>(diagram.FindName($"Pallet{dock}Status"));
                Assert.StartsWith($"팔레트 {dock}", title.Text);
                Assert.Contains(statusContains, status.Text);
                Fits(title);
                Fits(status);
                var titleBounds = Bounds(title, canvas);
                var statusBounds = Bounds(status, canvas);
                Assert.True(titleBounds.Bottom <= statusBounds.Top, $"{size}: 팔레트 {dock} 제목과 상태가 겹침");
                Assert.True(statusBounds.Right <= canvas.Width, $"{size}: 팔레트 {dock} 상태가 캔버스를 벗어남");
                Assert.All(row, cell => Assert.True(statusBounds.Bottom <= cell.Top && cell.Right <= canvas.Width && cell.Bottom <= canvas.Height,
                    $"{size}: 팔레트 {dock} 상태와 칸이 겹치거나 칸이 캔버스를 벗어남"));
            }

            void Fits(TextBlock text)
            {
                var measure = new FormattedText(text.Text, CultureInfo.GetCultureInfo("ko-KR"), text.FlowDirection,
                    new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch), text.FontSize, text.Foreground,
                    VisualTreeHelper.GetDpi(text).PixelsPerDip);
                Assert.True(measure.WidthIncludingTrailingWhitespace <= text.ActualWidth + 0.5 && measure.Height <= text.ActualHeight + 0.5,
                    $"{size}: '{text.Text}'에 {measure.WidthIncludingTrailingWhitespace:F1}×{measure.Height:F1} DIP 필요, " +
                    $"실제 {text.ActualWidth:F1}×{text.ActualHeight:F1} DIP");
            }
        }
    }

    private static Rect Bounds(FrameworkElement element, Visual ancestor)
        => element.TransformToAncestor(ancestor).TransformBounds(new Rect(element.RenderSize));

    private static IEnumerable<T> Visuals<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match) yield return match;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Visuals<T>(VisualTreeHelper.GetChild(root, i)))
                yield return child;
    }
}
