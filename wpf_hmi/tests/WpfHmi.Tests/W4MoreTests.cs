using WpfHmi.App.ViewModels;
using WpfHmi.Core.Fake;
using WpfHmi.Core.Models;

namespace WpfHmi.Tests;

public class W4MoreTests
{
    // ---------- 1. 목록을 통째로 바꾸지 않음 (스크롤·선택 유지) ----------
    [Fact]
    public async Task 새_기록이_와도_같은_원판_줄과_선택은_그대로다()
    {
        var rig = new Rig();
        var line = new FakeLine(Pipe.Quiet());
        Pipe.Run(line, rig.Source, 120);
        rig.Wafer.IsSelected = true;
        await rig.Wafer.ReloadAsync();

        var oldRows = rig.Wafer.Rows.ToList();
        var pick = oldRows[^1];                 // 가장 오래된 원판을 고름 (스크롤해서 본 상황)
        rig.Wafer.Selected = pick;

        Pipe.Run(line, rig.Source, 60);         // 새 원판 투입·이동
        await rig.Wafer.ReloadAsync();

        Assert.Same(pick, rig.Wafer.Selected);
        Assert.True(rig.Wafer.Rows.Count > oldRows.Count);
        Assert.All(oldRows, r => Assert.Contains(r, rig.Wafer.Rows));       // 같은 줄 객체가 남아 있음
        Assert.Equal(rig.Wafer.Rows.Select(r => r.No).OrderByDescending(n => n), rig.Wafer.Rows.Select(r => r.No));
    }

    [Fact]
    public async Task 원판_목록_위에_개수_요약()
    {
        var rig = new Rig();
        Pipe.Run(new FakeLine(Pipe.Quiet()), rig.Source, 120);
        await rig.Wafer.ReloadAsync();
        var n = rig.Wafer.Rows.Count;
        Assert.StartsWith($"전체 {n} · OK ", rig.Wafer.Summary);
        Assert.Contains("판정 불가", rig.Wafer.Summary);

        rig.Wafer.OnlyNg = true;                // 거르기와 상관없이 전체 기준
        await rig.Wafer.ReloadAsync();
        Assert.StartsWith($"전체 {n} ·", rig.Wafer.Summary);
    }

    // ---------- 2. 새 알람 깜빡임 + 경과 시간 ----------
    [Fact]
    public void 새_알람은_알람_화면을_열_때까지_깜빡인다()
    {
        var rig = new Rig();
        var shell = rig.Shell();
        Assert.False(shell.HasUnseenAlarm);

        rig.Source.Push(new AlarmsMessage([Rig.Alarm("a1", AlarmLevel.Alarm, "수거함 가득", 1)]));
        Assert.True(shell.HasUnseenAlarm);

        shell.OpenAlarmPageCommand.Execute(null);
        Assert.False(shell.HasUnseenAlarm);

        // 알람 화면을 보고 있을 때 온 알람은 바로 본 것으로
        rig.Source.Push(new AlarmsMessage([Rig.Alarm("a1", AlarmLevel.Alarm, "수거함 가득", 1), Rig.Alarm("w1", AlarmLevel.Warn, "받침 지연", 2)]));
        Assert.False(shell.HasUnseenAlarm);

        // 다른 화면으로 간 뒤 새로 온 것은 다시 깜빡임
        shell.Pages[0].IsSelected = true;
        rig.Source.Push(new AlarmsMessage([Rig.Alarm("a1", AlarmLevel.Alarm, "수거함 가득", 1), Rig.Alarm("w1", AlarmLevel.Warn, "받침 지연", 2), Rig.Alarm("a2", AlarmLevel.Alarm, "집기 실패", 3)]));
        Assert.True(shell.HasUnseenAlarm);
    }

    [Theory]
    [InlineData(0.4, "방금")]
    [InlineData(42, "42초째")]
    [InlineData(132, "2분 12초째")]
    [InlineData(3900, "1시간 05분째")]
    public void 경과_시간_표시(double sec, string text)
        => Assert.Equal(text, AlarmCardViewModel.FormatElapsed(TimeSpan.FromSeconds(sec)));

    [Fact]
    public void 카드의_경과_시간은_시각을_넣으면_바뀐다()
    {
        var rig = new Rig();
        var raised = DateTime.Today.AddHours(10);
        rig.Source.Push(new AlarmsMessage([new ActiveAlarm("a1", "BIN_FULL", AlarmLevel.Alarm, raised, "수거함 가득", "-", null, "-")]));
        rig.AlarmPage.Tick(raised.AddSeconds(75));
        Assert.Equal("1분 15초째", rig.AlarmPage.Cards.Single().Elapsed);
    }

    // ---------- 3. 알람 이력 기간·거르기 ----------
    [Fact]
    public async Task 알람_이력은_알람만_거를_수_있고_요약이_붙는다()
    {
        var rig = new Rig();
        rig.Source.Push(new AlarmsMessage([
            new ActiveAlarm("a1", "BIN_FULL", AlarmLevel.Alarm, DateTime.Now.AddMinutes(-2), "수거함 가득", "-", null, "-"),
            new ActiveAlarm("w1", "STATION_DELAY", AlarmLevel.Warn, DateTime.Now.AddMinutes(-1), "받침 지연", "-", 9, "-")]));
        rig.AlarmPage.IsSelected = true;
        await rig.AlarmPage.ReloadAsync();
        Assert.Equal(2, rig.AlarmPage.History.Count);
        Assert.Equal("2건 · 알람 1 · 경고 1 · 걸려 있음 2", rig.AlarmPage.HistorySummary);

        rig.AlarmPage.OnlyAlarms = true;
        await rig.AlarmPage.ReloadAsync();
        Assert.Equal("a1", Assert.Single(rig.AlarmPage.History).Row.AlarmId);
        Assert.False(rig.AlarmPage.ShowingAllLevels);

        rig.AlarmPage.ShowingAllLevels = true;
        rig.AlarmPage.IsLastHour = true;
        await rig.AlarmPage.ReloadAsync();
        Assert.Equal(HistoryRange.LastHour, rig.AlarmPage.Range);
        Assert.Equal(2, rig.AlarmPage.History.Count);
    }

    [Fact]
    public async Task 알람_이력도_바뀐_줄만_고친다()
    {
        var rig = new Rig();
        rig.Source.Push(new AlarmsMessage([new ActiveAlarm("a1", "BIN_FULL", AlarmLevel.Alarm, DateTime.Now, "수거함 가득", "-", null, "-")]));
        await rig.AlarmPage.ReloadAsync();
        var first = rig.AlarmPage.History.Single();
        rig.Source.Push(new AlarmsMessage([
            new ActiveAlarm("a1", "BIN_FULL", AlarmLevel.Alarm, DateTime.Now, "수거함 가득", "-", null, "-"),
            new ActiveAlarm("w1", "SPC_ALARM", AlarmLevel.Warn, DateTime.Now.AddSeconds(5), "불량 연속", "-", null, "-")]));
        await rig.AlarmPage.ReloadAsync();
        Assert.Equal(2, rig.AlarmPage.History.Count);
        Assert.Same(first, rig.AlarmPage.History.Single(h => h.Row.AlarmId == "a1"));
    }

    // ---------- 4. 웨이퍼 맵 불량 위치 점 ----------
    [Theory]
    // 스티커 v0.2: 다이 8.5 mm, 중심 ±5.25 mm → 다이는 중심에서 1.0~9.5 mm
    [InlineData(0, 1, 5.25, 5.25, 50, 50)]      // D2 다이 한가운데
    [InlineData(0, 0, -9.5, 9.5, 0, 0)]         // D1 다이 왼쪽 위 모서리
    [InlineData(1, 1, 9.5, -9.5, 100, 100)]     // D3 다이 오른쪽 아래 모서리
    [InlineData(1, 0, -3.0, -9.0, 76, 94)]      // D4
    [InlineData(0, 1, -5.0, 3.0, 0, 76)]        // 다이 밖 값은 칸 끝으로
    [InlineData(0, 0, -12.5, 12.5, 0, 0)]       // 스티커 모서리(다이 밖)도 칸 끝
    public void 불량_위치_mm를_칸_안_좌표로(int row, int col, double x, double y, double ex, double ey)
    {
        var p = DieCell.ToCell(row, col, x, y)!.Value;
        Assert.Equal(ex, p.X, 0);
        Assert.Equal(ey, p.Y, 0);
    }

    [Fact]
    public void 불량_다이에만_점이_찍힌다()
    {
        var r = new InspectionRecord(7, DateTime.Now, InspectResult.Ng,
            [new("D1", DieState.Normal), new("D2", DieState.Open, 6.25, 6.25), new("D3", DieState.Normal), new("D4", DieState.Bridge)], 0, 100);
        var cells = DieCell.From(r);
        Assert.True(cells.Single(c => c.Name == "D2").HasDot);
        Assert.False(cells.Single(c => c.Name == "D1").HasDot);
        Assert.False(cells.Single(c => c.Name == "D4").HasDot);   // 위치 없으면 점 없음
    }

    [Fact]
    public void 가짜_라인의_불량_위치는_그_다이_칸_안에_있다()
    {
        var o = Pipe.Quiet();
        o.ProbOk = 0; o.ProbNg = 1;
        var src = new StubSource();
        var line = new FakeLine(o);
        var dies = new List<DieResult>();
        src.MessageReceivedHook(m => { if (m is EventMessage { Event.Inspection: { } i }) dies.AddRange(i.Dies.Where(d => d.State != DieState.Normal)); });
        Pipe.Run(line, src, 200);
        Assert.NotEmpty(dies);
        foreach (var d in dies)
        {
            var (sx, sy) = StickerGeometry.Sign(d.Name);
            Assert.True(Math.Sign(d.XMm!.Value) == sx && Math.Sign(d.YMm!.Value) == sy, $"{d.Name} ({d.XMm}, {d.YMm})");
            Assert.InRange(Math.Abs(d.XMm.Value), StickerGeometry.DieInnerMm, StickerGeometry.DieOuterMm);   // 다이 안 (1.0~9.5 mm)
            Assert.InRange(Math.Abs(d.YMm.Value), StickerGeometry.DieInnerMm, StickerGeometry.DieOuterMm);
        }
    }
}
