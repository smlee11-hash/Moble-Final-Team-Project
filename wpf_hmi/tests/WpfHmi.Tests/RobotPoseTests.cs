using System.IO;
using System.Text.Json;
using WpfHmi.Core.Fake;
using WpfHmi.Core.Models;
using WpfHmi.Core.Options;

namespace WpfHmi.Tests;

/// <summary>
/// 수동 점검 로봇 [자세 이동] — R4 r1_session.py가 허용하는 자세 ID만 보낸다 (12-12 실물: 가상 이름은 "Unverified pose" 거부).
/// </summary>
public class RobotPoseTests
{
    private static readonly string[] R4Allowed =
    [
        "CENTER", "PICK_ABOVE", "NG_ABOVE",
        "A1_ABOVE", "A2_ABOVE", "A3_ABOVE", "A4_ABOVE",
        "B1_ABOVE", "B2_ABOVE", "B3_ABOVE", "B4_ABOVE",
    ];

    [Fact]
    public void 기본_자세_목록은_R4_허용_ID_11개와_순서까지_같다()
    {
        Assert.Equal(R4Allowed, RobotPoseNames.R4Ids);

        var json = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "appsettings.json"));
        using var doc = JsonDocument.Parse(json);
        var line = doc.RootElement.GetProperty("Line");
        var poses = line.GetProperty("RobotPoses").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Equal(R4Allowed, poses);
        var note = line.GetProperty("_RobotPoses설명").GetString()!;
        Assert.DoesNotContain("TODO", note);
        Assert.DoesNotContain("dev/", note);
    }

    [Theory]
    [InlineData("CENTER", "대기 자세")]
    [InlineData("PICK_ABOVE", "받침 위")]
    [InlineData("NG_ABOVE", "NG 벨트 위")]
    [InlineData("A1_ABOVE", "팔레트 A 1번 칸 위")]
    [InlineData("A4_ABOVE", "팔레트 A 4번 칸 위")]
    [InlineData("B1_ABOVE", "팔레트 B 1번 칸 위")]
    [InlineData("B4_ABOVE", "팔레트 B 4번 칸 위")]
    [InlineData("SOMETHING_NEW", "SOMETHING_NEW")]
    [InlineData("C1_ABOVE", "C1_ABOVE")]
    [InlineData("A5_ABOVE", "A5_ABOVE")]
    public void 자세_ID는_한글로_보이고_모르는_ID는_그대로(string id, string name)
        => Assert.Equal(name, RobotPoseNames.DisplayName(id));

    [Fact]
    public void 화면_목록은_한글_이름과_ID를_함께_갖고_movePose는_ID로_나간다()
    {
        var rig = new Rig();
        Assert.Equal(R4Allowed, rig.Manual.Poses.Select(p => p.Id));
        Assert.Equal("대기 자세", rig.Manual.Poses[0].Name);
        Assert.Equal("CENTER", rig.Manual.SelectedPose);

        rig.State(RunState.Idle, ControlMode.Manual);
        foreach (var name in new[] { "NG 벨트 위", "팔레트 B 4번 칸 위", "받침 위" })
        {
            var choice = rig.Manual.Poses.Single(p => p.Name == name);
            rig.Manual.SelectedPose = choice.Id;
            rig.Manual.MovePoseCommand.Execute(null);
            var args = rig.Source.Sent[^1].Args!;
            Assert.Equal("movePose", args["action"]);
            Assert.Equal(choice.Id, args["value"]);
            Assert.DoesNotContain(" ", args["value"]);
        }
    }

    [Fact]
    public void 가짜_라인은_기본값으로_R4_ID를_받고_옛_가상_이름은_거부한다()
    {
        var line = ManualLine();
        foreach (var id in R4Allowed)
            Assert.Equal(AckStatus.Done, Pose(line, id).Status);
        var old = Pose(line, "받침_위");
        Assert.Equal(AckStatus.Err, old.Status);
        Assert.Contains("모르는 자세", old.Reason);
    }

    [Fact]
    public void 가짜_라인_흐름_띠에는_자세가_한글로_보인다()
    {
        var line = ManualLine();
        var msgs = line.Handle(new LineCommand("POSE-1", DateTime.Now, "t", Cmds.Manual,
            new Dictionary<string, string> { ["device"] = "robot", ["action"] = "movePose", ["value"] = "PICK_ABOVE" })).ToList();
        msgs.AddRange(Run(line, 0.5));
        var robot = msgs.OfType<EquipMessage>().Select(m => m.Equip).Last(e => e.Key == "robot");
        Assert.Equal("받침 위", robot.Sub);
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
        var msgs = line.Handle(new LineCommand($"RP{++n}", DateTime.Now, "t", cmd, args.ToDictionary(a => a.Item1, a => a.Item2))).ToList();
        msgs.AddRange(Run(line, 0.5));
        return msgs.OfType<AckMessage>().Select(m => m.Ack).Last(a => a.Status != AckStatus.Ack);
    }

    private static CommandAck Pose(FakeLine line, string id)
        => Send(line, Cmds.Manual, ("device", "robot"), ("action", "movePose"), ("value", id));

    private static FakeLine ManualLine()
    {
        var o = Pipe.Quiet();   // RobotPoses를 따로 주지 않음 = 가짜 라인 기본값
        o.SpareStart = 0;
        var line = new FakeLine(o);
        Run(line, 3);
        Assert.Equal(AckStatus.Done, FakeLineTests.PauseUntilPaused(line).Final.Status);
        Assert.Equal(AckStatus.Done, Send(line, Cmds.SetMode, ("mode", "MANUAL")).Status);
        return line;
    }
}
