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
            CheckPoseCombo();
        }
        finally
        {
            app.Shutdown();
        }
    }

    private static void CheckManualCamera(Size window)
    {
        // 실제 창 안쪽 크기 (Windows 10 테두리 8px×2·제목줄 약 31px을 뺌) — 창 크기 그대로 재면 1280×700에서 잘림을 놓침
        var size = new Size(window.Width - 16, window.Height - 39);
        var rig = new Rig();
        var shell = rig.Shell();
        var shellWindow = new ShellWindow(shell) { Width = window.Width, Height = window.Height };
        var content = (FrameworkElement)shellWindow.Content;
        rig.Manual.IsSelected = true;
        Layout();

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
        Assert.True(video.ActualHeight >= 95, $"{size}: 수동 점검 영상 영역이 작거나 숨겨짐");

        // 시연용 정리: [한 장 찍어 판정해 보기 (CAM1)]와 AGV 카드(도크 A·B 교환) 없음
        var buttons = Visuals<Button>(manual).ToList();
        Assert.DoesNotContain(buttons, b => b.CommandParameter is string p && (p.StartsWith("cam1:") || p.StartsWith("agv:")));
        Assert.DoesNotContain(Visuals<TextBlock>(manual), t => t.Text.Contains("한 장 찍어") || t.Text.Contains("도크 A 교환") || t.Text.Contains("도크 B 교환"));
        Assert.DoesNotContain(Visuals<TextBlock>(manual), t => t.Text is "AGV" || t.Inlines.OfType<System.Windows.Documents.Run>().Any(r => r.Text == "AGV"));

        // 남은 카드 5개: 빈칸 없이, 겹치지 않고, 화면 안에
        var names = new[] { "FeederCard", "ClampCard", "RobotCard", "PlotterCard", "CameraCard" };
        var cards = names.Select(n => Assert.IsAssignableFrom<FrameworkElement>(manual.FindName(n))).ToArray();
        Assert.Equal(5, Visuals<Border>(manual).Count(b => b.Style == manual.TryFindResource("Card") && b.Name.EndsWith("Card")));
        var rects = cards.Select(c => Bounds(c, manual)).ToArray();
        for (var i = 0; i < rects.Length; i++)
        {
            Assert.True(rects[i].Width > 0 && rects[i].Height > 0, $"{size}: {names[i]} 숨겨짐");
            Assert.True(rects[i].Right <= manual.ActualWidth + 0.5, $"{size}: {names[i]} 오른쪽 잘림");
            for (var j = i + 1; j < rects.Length; j++)
                Assert.False(Rect.Intersect(rects[i], rects[j]) is { IsEmpty: false, Width: > 0.5, Height: > 0.5 }, $"{size}: {names[i]}·{names[j]} 겹침");
        }
        var box = rects.Aggregate(Rect.Union);
        var filled = rects.Sum(r => r.Width * r.Height);
        Assert.True(filled >= 0.9 * box.Width * box.Height, $"{size}: 카드 사이 빈칸 ({filled / (box.Width * box.Height):P0}만 채움)");
        Assert.True(rects[4].Width >= rects[0].Width, $"{size}: 카메라 카드가 좁음");
        for (var i = 0; i < cards.Length; i++)
        {
            // 카드 안쪽(여백 제외)을 벗어나면 실제 화면에서 잘려 보임 (12-12 1280×700 [적용])
            var pad = ((Border)cards[i]).Padding;
            foreach (var control in Visuals<Control>(cards[i]).Where(c => c is Button or TextBox or ComboBox && c.Visibility == Visibility.Visible && c.ActualWidth > 0))
            {
                var r = Bounds(control, manual);
                Assert.True(r.Right <= rects[i].Right - pad.Right + 0.5 && r.Left >= rects[i].Left + pad.Left - 0.5,
                    $"{size}: {names[i]} 안 '{(control as ContentControl)?.Content ?? control.Name}'이 카드 안쪽을 벗어남 ({r.Right:F0} > {rects[i].Right - pad.Right:F0})");
            }
        }

        // 영상 위 손 모양 커서 + "클릭하면 크게 보기" (수동 점검만)
        var enlarge = Assert.Single(Visuals<Button>(manual), b => b.Name == "EnlargeCamera");
        Assert.Equal(Visibility.Visible, enlarge.Visibility);
        Assert.Equal(System.Windows.Input.Cursors.Hand, enlarge.Cursor);
        Assert.Equal("클릭하면 크게 보기", enlarge.ToolTip);

        // 크게 보기: 화면 대부분, 16:9, 같은 카메라, 안에서 전환, [닫기]·Esc
        var overlay = Assert.IsAssignableFrom<FrameworkElement>(shellWindow.FindName("CameraOverlay"));
        Assert.NotEqual(Visibility.Visible, overlay.Visibility);
        cameras["CAM2"].Command.Execute("CAM2");
        enlarge.Command.Execute(enlarge.CommandParameter);
        Layout();
        Assert.True(shell.CameraPreview.IsEnlarged);
        Assert.Equal(Visibility.Visible, overlay.Visibility);
        var big = Assert.IsAssignableFrom<FrameworkElement>(shellWindow.FindName("CameraBigViewport"));
        var bigRect = Bounds(big, content);
        Assert.True(bigRect.Width * bigRect.Height >= 0.45 * size.Width * size.Height, $"{size}: 크게 보기가 작음 {bigRect}");
        Assert.InRange(bigRect.Width / bigRect.Height, 16 / 9.0 - 0.02, 16 / 9.0 + 0.02);
        Assert.True(bigRect.Right <= size.Width + 0.5 && bigRect.Bottom <= size.Height + 0.5, $"{size}: 크게 보기 잘림");
        var bigTabs = Visuals<RadioButton>(overlay).ToDictionary(button => (string)button.Content);
        Assert.Equal(3, bigTabs.Count);
        Assert.True(bigTabs["CAM2"].IsChecked);
        bigTabs["CAM3"].Command.Execute("CAM3");
        Assert.Equal("CAM3", shell.CameraPreview.Camera);
        var close = Assert.IsType<Button>(shellWindow.FindName("CameraOverlayClose"));
        Assert.Equal("닫기", close.Content);
        close.Command.Execute(null);
        Layout();
        Assert.False(shell.CameraPreview.IsEnlarged);
        Assert.NotEqual(Visibility.Visible, overlay.Visibility);
        Assert.True(cameras["CAM3"].IsChecked);                                   // 닫은 뒤 고른 카메라 유지

        enlarge.Command.Execute(null);
        var esc = Assert.Single(shellWindow.InputBindings.OfType<System.Windows.Input.KeyBinding>(), k => k.Key == System.Windows.Input.Key.Escape);
        esc.Command.Execute(esc.CommandParameter);
        Assert.False(shell.CameraPreview.IsEnlarged);

        // 운전 탭은 그대로 (크게 보기 버튼 없음)
        rig.Main.IsSelected = true;
        Layout();
        var main = Assert.Single(Visuals<MainView>(content));
        Assert.All(Visuals<Button>(main).Where(b => b.Name == "EnlargeCamera"), b => Assert.NotEqual(Visibility.Visible, b.Visibility));
        shellWindow.Close();

        void Layout()
        {
            content.Measure(size);
            content.Arrange(new Rect(size));
            content.UpdateLayout();
        }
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

    private static void CheckPoseCombo()
    {
        // 자세 콤보: 한글 이름을 보이고, 고르면 ID가 SelectedPose(= movePose 값)로 들어간다.
        var size = new Size(1424, 861);
        var rig = new Rig();
        var shell = rig.Shell();
        var shellWindow = new ShellWindow(shell) { Width = 1440, Height = 900 };
        var content = (FrameworkElement)shellWindow.Content;
        rig.Manual.IsSelected = true;
        rig.State(RunState.Idle, ControlMode.Manual);
        content.Measure(size);
        content.Arrange(new Rect(size));
        content.UpdateLayout();

        var manual = Assert.Single(Visuals<ManualView>(content));
        var combo = Assert.Single(Visuals<ComboBox>(manual), c => ReferenceEquals(c.ItemsSource, rig.Manual.Poses));
        Assert.Equal("CENTER", combo.SelectedValue);
        foreach (var name in new[] { "NG 벨트 위", "팔레트 A 3번 칸 위", "대기 자세" })
        {
            combo.SelectedIndex = rig.Manual.Poses.ToList().FindIndex(p => p.Name == name);
            content.UpdateLayout();
            var id = rig.Manual.Poses[combo.SelectedIndex].Id;
            Assert.Equal(id, rig.Manual.SelectedPose);
            Assert.Equal(name, combo.Text);
            rig.Manual.MovePoseCommand.Execute(null);
            Assert.Equal(id, rig.Source.Sent[^1].Args!["value"]);
        }
    }

    private static IEnumerable<T> Visuals<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match) yield return match;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Visuals<T>(VisualTreeHelper.GetChild(root, i)))
                yield return child;
    }
}
