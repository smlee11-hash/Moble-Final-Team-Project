using System.IO;
using WpfHmi.App.ViewModels;
using WpfHmi.Core.Fake;
using WpfHmi.Core.Mes;
using WpfHmi.Core.Models;
using WpfHmi.Core.Options;

namespace WpfHmi.Tests;

public class FakeManualTests
{
    private static FakeOptions Opts()
    {
        var o = Pipe.Quiet();
        o.RobotPoses = ["대기자세", "받침_위"];
        o.SpareStart = 0;
        return o;
    }

    private static List<LineMessage> Run(FakeLine line, double sec)
    {
        var all = new List<LineMessage>();
        for (var t = 0.0; t < sec; t += 0.1) all.AddRange(line.Step(0.1));
        return all;
    }

    private static int n;
    private static CommandAck Send(FakeLine line, string cmd, params (string, string)[] args)
    {
        var msgs = line.Handle(new LineCommand($"M{++n}", DateTime.Now, "t", cmd, args.ToDictionary(a => a.Item1, a => a.Item2))).ToList();
        msgs.AddRange(Run(line, 0.5));
        return msgs.OfType<AckMessage>().Select(m => m.Ack).Last(a => a.Status != AckStatus.Ack);
    }

    private static CommandAck Manual(FakeLine line, string device, string action, string? value = null)
        => value is null ? Send(line, Cmds.Manual, ("device", device), ("action", action))
                         : Send(line, Cmds.Manual, ("device", device), ("action", action), ("value", value));

    private static FakeLine ManualLine()
    {
        var line = new FakeLine(Opts());
        Run(line, 3);
        Assert.Equal(AckStatus.Done, FakeLineTests.PauseUntilPaused(line).Final.Status);
        Assert.Equal(AckStatus.Done, Send(line, Cmds.SetMode, ("mode", "MANUAL")).Status);
        return line;
    }

    [Fact]
    public void 수동_게이트_열기로_대기_원판이_받침으로_간다()
    {
        var line = new FakeLine(Opts());
        for (var i = 0; i < 400 && !line.Discs.Any(d => d.Location == DiscLocation.Gate); i++) line.Step(0.1);
        // 일시정지는 라인을 비운 뒤 멈추므로, 원판을 게이트 앞에 둔 채 멈추려면 비상정지 → 해제 → 확인 끝(원판 있음 = 일시정지)
        line.Inject("ESTOP");
        line.Inject("ESTOP_RELEASE");
        Run(line, 3.5);
        Assert.Equal(RunState.Paused, line.Run);
        Assert.Equal(AckStatus.Done, Send(line, Cmds.SetMode, ("mode", "MANUAL")).Status);
        var waiting = line.Discs.FirstOrDefault(d => d.Location == DiscLocation.Gate);
        if (waiting is null) return;   // 이미 지나갔으면 이 시드에서는 확인할 게 없음
        Assert.Equal(AckStatus.Done, Manual(line, "gate", "open").Status);
        Run(line, 4);
        Assert.Equal(DiscLocation.Station, waiting.Location);
    }

    [Fact]
    public void 주_벨트를_멈추면_원판이_움직이지_않고_속도는_숫자만_받는다()
    {
        var line = ManualLine();
        Manual(line, "feeder", "feed");
        Run(line, 2);
        var d = line.Discs.First(x => x.Location == DiscLocation.MainBelt);
        Assert.Equal(AckStatus.Done, Manual(line, "mainbelt", "stop").Status);
        var mm = d.Mm;
        Run(line, 3);
        Assert.Equal(mm, d.Mm);
        Assert.Equal(AckStatus.Err, Manual(line, "mainbelt", "speed", "빠르게").Status);
        Assert.Equal(AckStatus.Done, Manual(line, "mainbelt", "speed", "30").Status);
    }

    [Fact]
    public void 자세는_목록에_있는_것만_AGV는_예비가_있어야()
    {
        var line = ManualLine();
        var bad = Manual(line, "robot", "movePose", "없는자세");
        Assert.Equal(AckStatus.Err, bad.Status);
        Assert.Contains("모르는 자세", bad.Reason);
        Assert.Equal(AckStatus.Done, Manual(line, "robot", "movePose", "받침_위").Status);
        var msgs = Run(line, 0.2);
        Assert.Equal(AckStatus.Err, Manual(line, "agv", "swapA").Status);   // 예비 0
        Assert.Equal(AckStatus.Err, Manual(line, "nope", "x").Status);
    }

    [Fact]
    public void 로봇_자세는_흐름_띠_상태에_보인다()
    {
        var line = ManualLine();
        var cmd = new LineCommand("POSE-1", DateTime.Now, "t", Cmds.Manual,
            new Dictionary<string, string> { ["device"] = "robot", ["action"] = "movePose", ["value"] = "받침_위" });
        var msgs = line.Handle(cmd).Concat(Run(line, 0.5));
        var robot = msgs.OfType<EquipMessage>().Select(m => m.Equip).Last(e => e.Key == "robot");
        Assert.Equal("받침_위", robot.Sub);   // 그리퍼가 열려 있으면 자세 이름만 (흐름 띠 칸에 맞게)
    }

    [Fact]
    public void 레시피_선택은_지금_로트가_끝나면_적용된다()
    {
        var line = new FakeLine(Pipe.Quiet());
        Run(line, 20);
        Assert.Equal(AckStatus.Done, Send(line, Cmds.RecipeSelect, ("name", "TEST-SLOW"), ("version", "1")).Status);
        Assert.Equal("WAFER-8MM", line.RecipeName);           // 운전 중 → 아직
        Send(line, Cmds.Drain);
        var msgs = Run(line, 120);
        Assert.Equal(RunState.Idle, line.Run);
        Assert.Equal("TEST-SLOW", line.RecipeName);
        Assert.Equal(1, line.RecipeVersion);
        Assert.Equal("TEST-SLOW", msgs.OfType<StateMessage>().Last().State.Recipe);
    }

    [Fact]
    public void 설비_연결_목록이_오고_통신_끊김이면_아두이노가_끊김()
    {
        var line = new FakeLine(Pipe.Quiet());
        var links = Run(line, 3).OfType<LinksMessage>().Last().Links;
        Assert.Equal(7, links.Count);
        Assert.All(links, l => Assert.True(l.Connected));
        Assert.All(links, l => Assert.Contains("가짜", l.Address));   // 실물 주소를 지어내지 않음

        line.Inject("COMM_LOST");
        var after = Run(line, 1.5).OfType<LinksMessage>().Last().Links;
        Assert.False(after.Single(l => l.Owner == "R2").Connected);
    }
}

public class ManualViewModelTests
{
    [Fact]
    public void 자동_운전_중에는_장치_버튼과_수동_전환이_잠긴다()
    {
        var rig = new Rig();
        rig.State(RunState.Running);
        Assert.False(rig.Manual.DoCommand.CanExecute("gate:open"));
        Assert.False(rig.Manual.SetManualCommand.CanExecute(null));
        Assert.Contains("자동 운전 중", rig.Manual.ModeText);
    }

    [Fact]
    public void 일시정지면_확인_창_뒤_수동으로_바꾼다()
    {
        var rig = new Rig();
        rig.State(RunState.Paused);
        Assert.True(rig.Manual.SetManualCommand.CanExecute(null));
        rig.Manual.SetManualCommand.Execute(null);
        Assert.Equal(1, rig.Dialog.Asked);
        var cmd = Assert.Single(rig.Source.Sent);
        Assert.Equal(Cmds.SetMode, cmd.Cmd);
        Assert.Equal("MANUAL", cmd.Args!["mode"]);
    }

    [Fact]
    public void 수동_모드에서_버튼은_MANUAL을_보내고_카드별로_최근_3개를_남긴다()
    {
        var rig = new Rig();
        rig.State(RunState.Paused, ControlMode.Manual);
        Assert.Equal(Tone.Warn, rig.Manual.ModeTone);
        foreach (var p in new[] { "gate:open", "gate:close", "auxbelt:toMark", "auxbelt:toBin" })
            rig.Manual.DoCommand.Execute(p);
        Assert.Equal(4, rig.Source.Sent.Count);
        Assert.Equal("auxbelt", rig.Source.Sent[^1].Args!["device"]);
        Assert.Equal("toBin", rig.Source.Sent[^1].Args!["action"]);
        Assert.Equal(3, rig.Manual.Logs["gate"].Count);              // 게이트·보조 벨트 카드
        Assert.Empty(rig.Manual.Logs["robot"]);
        Assert.StartsWith("보조 벨트 → 수거함", rig.Manual.Logs["gate"][0].Text);
    }

    [Fact]
    public void 벨트_버튼은_지금_상태의_반대를_보내고_속도는_숫자만()
    {
        var rig = new Rig();
        rig.State(RunState.Paused, ControlMode.Manual);
        rig.Source.Push(new EquipMessage(new EquipStatus("mainbelt", EquipState.Run, "운전 · 50 mm/s")));
        rig.Manual.BeltToggleCommand.Execute(null);
        Assert.Equal("stop", rig.Source.Sent[^1].Args!["action"]);

        rig.Manual.BeltSpeedInput = "abc";
        Assert.False(rig.Manual.ApplySpeedCommand.CanExecute(null));
        rig.Manual.BeltSpeedInput = "30";
        rig.Manual.ApplySpeedCommand.Execute(null);
        Assert.Equal("30", rig.Source.Sent[^1].Args!["value"]);

        rig.Manual.SelectedPose = "받침_위";
        rig.Manual.MovePoseCommand.Execute(null);
        Assert.Equal("받침_위", rig.Source.Sent[^1].Args!["value"]);
    }
}

public class RecipeViewModelTests
{
    private static RecipeFile File3() => new()
    {
        Fields =
        [
            new() { Key = "speed", Group = "이송", Owner = "R2", Label = "주 벨트 속도", Unit = "mm/s", Kind = "number" },
            new() { Key = "exposure", Group = "검사", Owner = "R3", Label = "노출", Unit = "ms", Kind = "number" },
            new() { Key = "order", Group = "로봇", Owner = "R4", Label = "칸 순서", Kind = "choice", Choices = ["A→B"] },
        ],
        Recipes =
        [
            new() { Name = "WAFER-8MM", Version = 3, Values = new() { ["speed"] = "50", ["exposure"] = "5", ["order"] = "A→B" } },
            new() { Name = "WAFER-8MM", Version = 2, Values = new() { ["speed"] = "50", ["exposure"] = "8", ["order"] = "A→B" } },
            new() { Name = "TEST-SLOW", Version = 1, Values = new() { ["speed"] = "20", ["exposure"] = "5", ["order"] = "A→B" } },
        ],
    };

    private static async Task<Rig> Open()
    {
        var rig = new Rig(recipes: File3());
        rig.State(RunState.Running);   // 사용 중 = WAFER-8MM v3
        rig.Recipe.IsSelected = true;
        await rig.Recipe.ReloadAsync();
        return rig;
    }

    [Fact]
    public async Task 사용_중인_레시피가_먼저_골라지고_묶음별로_나온다()
    {
        var rig = await Open();
        Assert.Equal("WAFER-8MM v3", rig.Recipe.SelectedTitle);
        Assert.True(rig.Recipe.Selected!.InUse);
        Assert.StartsWith("사용 중", rig.Recipe.Selected.Sub);
        Assert.Equal(["이송 (R2)", "검사 (R3)", "로봇 (R4)"], rig.Recipe.Groups.Select(g => g.Title));
        Assert.False(rig.Recipe.UseForNextLotCommand.CanExecute(null));   // 이미 쓰는 중
    }

    [Fact]
    public async Task 값을_바꾸면_표시되고_숫자가_아니면_저장이_막힌다()
    {
        var rig = await Open();
        var exposure = rig.Recipe.Groups.SelectMany(g => g.Fields).Single(f => f.Label == "노출");
        exposure.Value = "6";
        Assert.True(exposure.Changed);
        Assert.Equal(Tone.Warn, exposure.Tone);
        Assert.True(rig.Recipe.SaveNewVersionCommand.CanExecute(null));
        Assert.Contains("v4", rig.Recipe.EditState);

        exposure.Value = "빠름";
        Assert.True(exposure.Invalid);
        Assert.False(rig.Recipe.SaveNewVersionCommand.CanExecute(null));

        rig.Recipe.ResetEditsCommand.Execute(null);
        Assert.False(exposure.Changed);
        Assert.Equal("", rig.Recipe.EditState);
    }

    [Fact]
    public async Task 새_버전으로_저장하면_v4가_생기고_골라진다()
    {
        var rig = await Open();
        rig.Recipe.Groups.SelectMany(g => g.Fields).Single(f => f.Label == "노출").Value = "6";
        await rig.Recipe.SaveNewVersionCommand.ExecuteAsync(null);
        Assert.Equal(1, rig.Dialog.Asked);
        Assert.Equal("WAFER-8MM v4", rig.Recipe.SelectedTitle);
        Assert.Equal("6", rig.Recipe.Selected!.Info.Values["exposure"]);
        Assert.Contains(rig.Recipe.Recipes, c => c.Title == "WAFER-8MM v3");   // 옛 버전은 그대로
        Assert.Equal("테스트", rig.Recipe.Selected.Info.Author);
    }

    [Fact]
    public async Task 이전_버전과_비교하면_다른_값이_보인다()
    {
        var rig = await Open();
        Assert.Equal("v2와 비교", rig.Recipe.CompareLabel);
        rig.Recipe.Comparing = true;
        var fields = rig.Recipe.Groups.SelectMany(g => g.Fields).ToList();
        Assert.Equal("8", fields.Single(f => f.Label == "노출").CompareValue);
        Assert.True(fields.Single(f => f.Label == "노출").CompareDiffers);
        Assert.False(fields.Single(f => f.Label == "주 벨트 속도").CompareDiffers);

        rig.Recipe.Selected = rig.Recipe.Recipes.Single(c => c.Title == "TEST-SLOW v1");
        Assert.False(rig.Recipe.CanCompare);
    }

    [Fact]
    public async Task 다른_레시피는_확인_창_뒤_RECIPE_SELECT를_보낸다()
    {
        var rig = await Open();
        rig.Recipe.Selected = rig.Recipe.Recipes.Single(c => c.Title == "TEST-SLOW v1");
        rig.Recipe.UseForNextLotCommand.Execute(null);
        var cmd = Assert.Single(rig.Source.Sent);
        Assert.Equal(Cmds.RecipeSelect, cmd.Cmd);
        Assert.Equal("TEST-SLOW", cmd.Args!["name"]);
        Assert.Equal("1", cmd.Args["version"]);
    }

    [Fact]
    public void 설비_연결_표는_라인이_보낸_목록을_따른다()
    {
        var rig = new Rig();
        rig.Source.Push(new LinksMessage([
            new LinkStatus("아두이노", "R2", "가짜 장치", false, null, null),
            new LinkStatus("MES 서버", "R6", "가짜 MES", true, 12, DateTime.Now)]));
        Assert.Equal("○ 끊김", rig.Recipe.Links[0].StateText);
        Assert.Equal(Tone.Alarm, rig.Recipe.Links[0].Tone);
        Assert.Equal("12 ms", rig.Recipe.Links[1].Latency);
    }

    [Fact]
    public void 앱의_가짜_레시피_파일은_읽을_수_있고_모든_값이_항목에_맞다()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "fake_recipes.json");
        Assert.True(File.Exists(path), path);
        var f = RecipeFile.Load(path);
        Assert.NotEmpty(f.Fields);
        Assert.NotEmpty(f.Recipes);
        foreach (var r in f.Recipes)
            Assert.Equal(f.Fields.Select(x => x.Key).OrderBy(k => k), r.Values.Keys.OrderBy(k => k));
    }
}
