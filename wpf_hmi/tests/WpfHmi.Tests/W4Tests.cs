using WpfHmi.App.ViewModels;
using WpfHmi.Core.Fake;
using WpfHmi.Core.Mes;
using WpfHmi.Core.Models;
using WpfHmi.Core.Options;

namespace WpfHmi.Tests;

/// <summary>가짜 라인 메시지를 그대로 테스트 소스에 흘려 넣는 도우미 (화면이 받는 것과 같은 흐름).</summary>
internal static class Pipe
{
    public static FakeOptions Quiet(int seed = 42) => new()
    {
        Seed = seed,
        ProbStationDelay = 0, ProbStationFail = 0, ProbPickRetry = 0, ProbPickFail = 0,
        ProbIdMismatch = 0, ProbFeedJam = 0,
        MagazineCount = 100, BinMax = 100, SpareStart = 100,
    };

    public static void Run(FakeLine line, StubSource src, double seconds)
    {
        for (var t = 0.0; t < seconds; t += 0.1)
            foreach (var m in line.Step(0.1)) src.Push(m);
    }

    private static int n;
    public static void Send(FakeLine line, StubSource src, string cmd, params (string, string)[] args)
    {
        var c = new LineCommand($"P{++n}", DateTime.Now, "작업자A", cmd, args.ToDictionary(a => a.Item1, a => a.Item2));
        foreach (var m in line.Handle(c)) src.Push(m);
        Run(line, src, 0.5);
    }
}

public class FakeMesTests
{
    [Fact]
    public async Task 투입된_원판은_모두_기록되고_결과에_맞는_이력이_쌓인다()
    {
        var src = new StubSource();
        var mes = new FakeMesClient(src);
        var line = new FakeLine(Pipe.Quiet());
        Pipe.Run(line, src, 300);

        var all = await mes.GetDiscsAsync(new DiscQuery());
        Assert.Equal(line.Input, all.Count);
        Assert.True(all[0].No > all[^1].No, "최근이 위");

        var ok = all.First(d => d.Result == InspectResult.Ok && !d.OnLine);
        Assert.StartsWith("팔레트 ", ok.Location);
        Assert.Equal(["투입", "검사", "로봇", "반출"], ok.Steps.Select(s => s.Stage));
        Assert.All(ok.Steps.Take(3), s => Assert.NotNull(s.Ts));

        var ng = all.First(d => d.Result == InspectResult.Ng && !d.OnLine);
        Assert.Equal("수거함", ng.Location);
        Assert.Equal(["투입", "검사", "로봇", "마킹", "수거"], ng.Steps.Select(s => s.Stage));
        Assert.All(ng.Steps, s => Assert.NotNull(s.Ts));
        Assert.NotEqual("-", ng.DefectText);
    }

    [Fact]
    public async Task NG만과_번호로_거를_수_있다()
    {
        var src = new StubSource();
        var mes = new FakeMesClient(src);
        Pipe.Run(new FakeLine(Pipe.Quiet()), src, 200);

        var ngOnly = await mes.GetDiscsAsync(new DiscQuery(OnlyNg: true));
        Assert.NotEmpty(ngOnly);
        Assert.All(ngOnly, d => Assert.True(d.Result is InspectResult.Ng or InspectResult.Unknown));

        var one = await mes.GetDiscsAsync(new DiscQuery(No: 3));
        Assert.Equal(3, Assert.Single(one).No);
    }

    [Fact]
    public async Task 알람_이력에_발생_확인_해제와_처리자가_남는다()
    {
        var o = Pipe.Quiet();
        o.ProbOk = 0; o.ProbNg = 1; o.BinMax = 3;
        var src = new StubSource();
        var mes = new FakeMesClient(src);
        var line = new FakeLine(o);
        for (var i = 0; i < 4000 && !line.Alarms.Any(a => a.Code == "BIN_FULL"); i++)
            foreach (var m in line.Step(0.1)) src.Push(m);
        var id = line.Alarms.Single(a => a.Code == "BIN_FULL").AlarmId;

        var open = (await mes.GetAlarmsAsync(DateTime.MinValue)).Single(r => r.AlarmId == id);
        Assert.Equal("BIN_FULL", open.Code);
        Assert.Null(open.AckAt);
        Assert.Null(open.ClearedAt);

        Pipe.Send(line, src, Cmds.BinEmptied);
        Pipe.Send(line, src, Cmds.AlarmAck, ("alarmId", id));
        var done = (await mes.GetAlarmsAsync(DateTime.MinValue)).Single(r => r.AlarmId == id);
        Assert.NotNull(done.AckAt);
        Assert.NotNull(done.ClearedAt);
        Assert.Equal("작업자A", done.Handler);
    }

    [Fact]
    public async Task 원판_뺌은_이력에_제거로_남고_라인에서_빠진다()
    {
        var src = new StubSource();
        var mes = new FakeMesClient(src);
        var line = new FakeLine(Pipe.Quiet());
        Pipe.Run(line, src, 6);
        var onLine = line.Discs.First().No;
        Pipe.Send(line, src, Cmds.DiscRemoved, ("disc", onLine.ToString()));

        var d = (await mes.GetDiscAsync(onLine))!;
        Assert.False(d.OnLine);
        Assert.Equal("작업자 제거", d.Location);
        Assert.Equal("제거", d.Steps[^1].Stage);
        Assert.Contains("작업자A", d.Steps[^1].Text);
    }
}

public class WaferViewModelTests
{
    private static Rig Running(out FakeLine line)
    {
        var rig = new Rig();
        line = new FakeLine(Pipe.Quiet());
        Pipe.Run(line, rig.Source, 200);
        return rig;
    }

    [Fact]
    public async Task 화면을_열면_목록이_나오고_첫_원판이_골라진다()
    {
        var rig = Running(out _);
        rig.Wafer.IsSelected = true;
        await rig.Wafer.ReloadAsync();
        Assert.NotEmpty(rig.Wafer.Rows);
        Assert.Equal(rig.Wafer.Rows[0], rig.Wafer.Selected);
        Assert.StartsWith("원판 #", rig.Wafer.DetailTitle);
        Assert.NotEmpty(rig.Wafer.Steps);
    }

    [Fact]
    public async Task 번호로_찾고_NG만_거르기()
    {
        var rig = Running(out _);
        rig.Wafer.SearchText = "#03";
        await rig.Wafer.ReloadAsync();
        Assert.Equal(3, Assert.Single(rig.Wafer.Rows).No);

        rig.Wafer.SearchText = "";
        rig.Wafer.OnlyNg = true;
        await rig.Wafer.ReloadAsync();
        Assert.False(rig.Wafer.ShowingAll);
        Assert.All(rig.Wafer.Rows, r => Assert.NotEqual("OK", r.ResultText));

        rig.Wafer.SearchText = "abc";
        await rig.Wafer.ReloadAsync();
        Assert.Empty(rig.Wafer.Rows);
    }

    [Fact]
    public async Task 원판_뺌은_라인에_있는_원판만_확인_창_뒤에_보낸다()
    {
        var rig = Running(out var line);
        await rig.Wafer.ReloadAsync();

        rig.Wafer.Selected = rig.Wafer.Rows.First(r => !r.Record.OnLine);
        Assert.False(rig.Wafer.DiscRemovedCommand.CanExecute(null));

        var onLine = line.Discs.First().No;
        rig.Wafer.Selected = rig.Wafer.Rows.First(r => r.No == onLine);
        // W23: 가짜 라인이 운전 중이면 벨트·로봇이 돌아 꺼짐 → 작업자가 라인을 멈춘 상황(설비 정지)으로 맞춘 뒤 보냄
        foreach (var key in new[] { "robot", "mainbelt", "feeder", "auxbelt" })
            rig.Source.Push(new EquipMessage(new EquipStatus(key, EquipState.Idle, "정지")));
        Assert.True(rig.Wafer.DiscRemovedCommand.CanExecute(null));
        rig.Wafer.DiscRemovedCommand.Execute(null);
        Assert.Equal(1, rig.Dialog.Asked);
        var cmd = Assert.Single(rig.Source.Sent);
        Assert.Equal(Cmds.DiscRemoved, cmd.Cmd);
        Assert.Equal(onLine.ToString(), cmd.Args!["disc"]);
    }

    [Fact]
    public async Task 운전_화면의_원판_이력_보기는_이_화면에서_그_원판을_고른다()
    {
        var rig = Running(out _);
        var no = rig.Store.LastInspection!.Disc;
        rig.Wafer.OnlyNg = true;   // 거르기가 걸려 있어도 풀고 보여 줌
        await rig.Main.ShowHistoryCommand.ExecuteAsync(null);
        Assert.True(rig.Wafer.IsSelected);
        Assert.True(rig.Wafer.ShowingAll);
        Assert.Equal(no, rig.Wafer.Selected!.No);
    }
}

public class AlarmViewModelTests
{
    private static ActiveAlarm A(string id, string code, AlarmLevel level, int sec, int? disc = null)
        => new(id, code, level, DateTime.Today.AddHours(10).AddSeconds(sec), AlarmCatalog.Get(code).Title, "내용", disc, AlarmCatalog.Get(code).Fix);

    [Fact]
    public void 알람이_경고보다_위에_오고_카드에_조치_버튼이_맞게_붙는다()
    {
        var rig = new Rig();
        rig.Source.Push(new AlarmsMessage([
            A("w1", "STATION_DELAY", AlarmLevel.Warn, 30, 9),
            A("a1", "BIN_FULL", AlarmLevel.Alarm, 10),
            A("a2", "STATION_ARRIVE_FAIL", AlarmLevel.Alarm, 20, 9)]));
        var cards = rig.AlarmPage.Cards;
        Assert.Equal(["a2", "a1", "w1"], cards.Select(c => c.AlarmId));
        Assert.False(rig.AlarmPage.HasNoActive);

        var bin = cards.Single(c => c.AlarmId == "a1");
        Assert.True(bin.HasFixSignal);
        Assert.Equal("수거함 비움", bin.FixSignalLabel);
        Assert.False(bin.HasDiscRemoved);

        var arrive = cards.Single(c => c.AlarmId == "a2");
        Assert.True(arrive.HasDiscRemoved);
        Assert.Equal("#09 원판 뺌", arrive.DiscRemovedLabel);
        Assert.Equal("■ 알람", arrive.LevelText);
        Assert.Contains("원판 #09", arrive.Title);
    }

    [Fact]
    public void 확인은_ALARM_ACK를_보내고_거부되면_카드에_이유가_남는다()
    {
        var rig = new Rig();
        rig.Source.Push(new AlarmsMessage([A("a1", "BIN_FULL", AlarmLevel.Alarm, 10)]));
        var card = rig.AlarmPage.Cards.Single();
        card.AckCommand.Execute(null);
        var cmd = Assert.Single(rig.Source.Sent);
        Assert.Equal(Cmds.AlarmAck, cmd.Cmd);
        Assert.Equal("a1", cmd.Args!["alarmId"]);

        rig.Source.Push(new AckMessage(new CommandAck(cmd.CmdId, AckStatus.Err, "수거함이 아직 가득합니다")));
        // 목록이 다시 와도 같은 카드·같은 결과 줄
        rig.Source.Push(new AlarmsMessage([A("a1", "BIN_FULL", AlarmLevel.Alarm, 10), A("w1", "SPC_ALARM", AlarmLevel.Warn, 40)]));
        var again = rig.AlarmPage.Cards.Single(c => c.AlarmId == "a1");
        Assert.Same(card, again);
        Assert.True(again.Result!.Failed);
        Assert.Equal("알람 확인 · 거부: 수거함이 아직 가득합니다", again.Result.Text);

        rig.Source.Push(new AlarmsMessage([]));
        Assert.True(rig.AlarmPage.HasNoActive);
    }

    [Fact]
    public void 조치_신호와_원판_뺌_버튼은_해당_명령을_보낸다()
    {
        var rig = new Rig();
        rig.Source.Push(new AlarmsMessage([A("a1", "BIN_FULL", AlarmLevel.Alarm, 10), A("a2", "PICK_FAIL", AlarmLevel.Alarm, 20, 5)]));
        rig.AlarmPage.Cards.Single(c => c.AlarmId == "a1").FixSignalCommand.Execute(null);
        rig.AlarmPage.Cards.Single(c => c.AlarmId == "a2").DiscRemovedCommand.Execute(null);
        // W5: 조치 버튼을 누르면 확인(ALARM_ACK)도 같이 기록
        Assert.Equal([Cmds.BinEmptied, Cmds.AlarmAck, Cmds.DiscRemoved, Cmds.AlarmAck], rig.Source.Sent.Select(c => c.Cmd));
        Assert.Equal("5", rig.Source.Sent[2].Args!["disc"]);
        Assert.Equal(1, rig.Dialog.Asked);   // 원판 뺌만 확인 창
    }

    [Fact]
    public async Task 실제_흐름에서_확인_거부_후_비우고_확인하면_이력에_남는다()
    {
        var o = Pipe.Quiet();
        o.ProbOk = 0; o.ProbNg = 1; o.BinMax = 3;
        var rig = new Rig();
        var line = new FakeLine(o);
        for (var i = 0; i < 4000 && !line.Alarms.Any(a => a.Code == "BIN_FULL"); i++)
            foreach (var m in line.Step(0.1)) rig.Source.Push(m);

        // 화면의 [확인] → 가짜 라인으로 전달 → 거부
        var card = rig.AlarmPage.Cards.Single(c => c.Alarm.Code == "BIN_FULL");
        card.AckCommand.Execute(null);
        foreach (var m in line.Handle(rig.Source.Sent[^1])) rig.Source.Push(m);
        Pipe.Run(line, rig.Source, 0.5);
        Assert.True(card.Result!.Failed);
        Assert.Contains("수거함", card.Result.Reason);

        // [수거함 비움] (+ 확인 같이, W5) → 해제
        var before = rig.Source.Sent.Count;
        card.FixSignalCommand.Execute(null);
        Assert.Equal([Cmds.BinEmptied, Cmds.AlarmAck], rig.Source.Sent.Skip(before).Select(c => c.Cmd));
        foreach (var c in rig.Source.Sent.Skip(before).ToList())
            foreach (var m in line.Handle(c)) rig.Source.Push(m);
        Pipe.Run(line, rig.Source, 0.5);
        Assert.DoesNotContain(rig.AlarmPage.Cards, c => c.Alarm.Code == "BIN_FULL");

        rig.AlarmPage.IsSelected = true;
        await rig.AlarmPage.ReloadAsync();
        var row = rig.AlarmPage.History.First(h => h.Row.Code == "BIN_FULL");
        Assert.NotEqual("-", row.Ack);
        Assert.NotEqual("(걸려 있음)", row.Cleared);
        Assert.Equal("테스트", row.Handler);
    }
}
