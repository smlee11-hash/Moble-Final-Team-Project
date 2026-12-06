using WpfHmi.Core.Models;

namespace WpfHmi.Tests;

/// <summary>
/// W3 (11-30 A4·1-1·2-4): 공정 칸 툴팁 + 누르면 아래 상세(전체 문구·마지막 갱신·할 일).
/// W4 (11-30 A11 · R7-06): 라인 컨트롤러 ●가 아니면 공정 칸·현재 로트·알람을 "R1 미연결 · 이전 기록"으로 흐리게.
/// </summary>
public class FlowDetailTests
{
    private const string LongStatus = "R4 로봇 집기 2회 실패 · 받침 원판 확인 필요 (그리퍼 열림 확인)";

    [Fact]
    public void 칸을_누르면_상세가_열리고_다시_누르면_닫힌다()
    {
        var rig = new Rig();
        var shell = rig.Shell();
        var robot = shell.FlowNodes.First(n => n.Station.Key == "robot");
        rig.Source.Push(new EquipMessage(new EquipStatus("robot", EquipState.Down, LongStatus)));

        shell.ToggleFlowNodeCommand.Execute(robot);
        Assert.Same(robot, shell.SelectedFlowNode);
        Assert.True(shell.HasFlowDetail);
        Assert.True(robot.IsOpen);
        Assert.Equal(LongStatus, robot.FullStatus);                         // 잘리지 않은 전체 문구
        Assert.StartsWith("마지막 갱신 ", robot.UpdatedText);
        Assert.StartsWith("알람 없음", robot.TodoText);                      // R7-24: 알람이 없으면 실제 사유
        Assert.Contains(LongStatus, robot.ToolTipText);                     // 마우스만 올려도 전체 문구

        var other = shell.FlowNodes.First(n => n.Station.Key == "feeder");
        shell.ToggleFlowNodeCommand.Execute(other);                         // 다른 칸 → 바뀜
        Assert.False(robot.IsOpen);
        Assert.Same(other, shell.SelectedFlowNode);

        shell.ToggleFlowNodeCommand.Execute(other);                         // 같은 칸 다시 → 닫힘
        Assert.Null(shell.SelectedFlowNode);
        Assert.False(shell.HasFlowDetail);
    }

    [Fact]
    public void 상세는_받은_값이_바뀌면_바로_갱신된다()
    {
        var rig = new Rig();
        var shell = rig.Shell();
        var robot = shell.FlowNodes.First(n => n.Station.Key == "robot");
        Assert.Equal("받은 기록 없음", robot.UpdatedText);
        var changed = new List<string?>();
        robot.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        rig.Source.Push(new EquipMessage(new EquipStatus("robot", EquipState.Warn, "느림")));
        Assert.Contains(nameof(robot.FullStatus), changed);
        Assert.Contains(nameof(robot.UpdatedText), changed);
        Assert.StartsWith("경고 내용 확인", robot.TodoText);
    }

    [Fact]
    public void R1이_끊기면_상세는_이전_기록_시각과_연결_확인()
    {
        var rig = new Rig();
        var shell = rig.Shell();
        var robot = shell.FlowNodes.First(n => n.Station.Key == "robot");
        rig.Source.Push(new EquipMessage(new EquipStatus("robot", EquipState.Run, "대기")));
        rig.Source.R1Link(false);
        Assert.Contains("지금은 미확인", robot.UpdatedText);
        Assert.StartsWith("R1 연결", robot.TodoText);
    }

    // ---------- W4 ----------

    [Fact]
    public void R1이_연결되기_전에는_이전_기록으로_흐리고_연결되면_정상()
    {
        var rig = new Rig(r1Online: false);
        var shell = rig.Shell();
        rig.State(RunState.Idle);                                           // 유지 발행된 예전 로트 (11-28)
        Assert.True(shell.R1Offline);
        Assert.True(shell.OfflineOpacity < 1);
        Assert.True(rig.AlarmPage.R1Offline);
        Assert.True(rig.AlarmPage.CardsOpacity < 1);
        Assert.True(rig.AlarmPage.CardsOpacity >= 0.7);                    // #87 점검: 알람 제목·내용은 읽혀야 함
        Assert.True(shell.AlarmOfflineOpacity >= 0.7 && shell.AlarmOfflineOpacity < 1);

        rig.Source.R1Link(true);
        Assert.False(shell.R1Offline);
        Assert.Equal(1.0, shell.OfflineOpacity);
        Assert.False(rig.AlarmPage.R1Offline);
        Assert.Equal(1.0, rig.AlarmPage.CardsOpacity);
        Assert.Equal(1.0, shell.AlarmOfflineOpacity);

        rig.Source.R1Link(false);                                           // 다시 끊김 ○
        Assert.True(shell.R1Offline);
        Assert.True(rig.AlarmPage.R1Offline);
    }

    [Fact]
    public void WPF_MQTT가_끊겨도_이전_기록()
    {
        var rig = new Rig();
        var shell = rig.Shell();
        Assert.False(shell.R1Offline);
        rig.Source.SetConnection(ConnectionState.Disconnected);
        Assert.True(shell.R1Offline);
    }
}
