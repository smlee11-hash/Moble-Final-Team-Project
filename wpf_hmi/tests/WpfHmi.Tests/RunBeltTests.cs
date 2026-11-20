using WpfHmi.Core.Models;

namespace WpfHmi.Tests;

/// <summary>운전 시작 버튼의 R1 연결 조건과 주 벨트 표시 (PR 점검 11-20 15:35).</summary>
public class RunBeltTests
{
    [Fact]
    public void 운전_시작은_R1이_연결일_때만_끊김_미확인_다시_붙음을_바로_반영()
    {
        var rig = new Rig(r1Online: false);
        var shell = rig.Shell();
        rig.State(RunState.Idle);
        Assert.Equal("?", shell.LineControllerDot);                                      // 아직 line/link 없음
        Assert.False(rig.Main.StartRunCommand.CanExecute(null));

        var changed = 0;
        rig.Main.StartRunCommand.CanExecuteChanged += (_, _) => changed++;
        rig.Source.R1Link(true);
        Assert.Equal("●", shell.LineControllerDot);
        Assert.True(rig.Main.StartRunCommand.CanExecute(null));
        Assert.True(changed > 0);                                                        // 버튼이 바로 다시 판정됨

        rig.Source.R1Link(false);                                                        // R1 LWT
        Assert.Equal("○", shell.LineControllerDot);
        Assert.False(rig.Main.StartRunCommand.CanExecute(null));

        rig.Source.R1Link(true);
        Assert.True(rig.Main.StartRunCommand.CanExecute(null));

        rig.Source.SetConnection(ConnectionState.Disconnected);                         // WPF의 MQTT 끊김 → R1 미확인
        Assert.Equal("?", shell.LineControllerDot);
        Assert.False(rig.Main.StartRunCommand.CanExecute(null));
        rig.Source.SetConnection(ConnectionState.Connected);
        Assert.False(rig.Main.StartRunCommand.CanExecute(null));                         // 다시 line/link를 받을 때까지 미확인
        rig.Source.R1Link(true);
        Assert.True(rig.Main.StartRunCommand.CanExecute(null));
    }

    [Fact]
    public void R1_연결과_상관없이_일시정지_비우기_조건은_그대로()
    {
        var rig = new Rig(r1Online: false);
        rig.State(RunState.Running);
        Assert.True(rig.Main.PauseCommand.CanExecute(null));
        Assert.True(rig.Main.DrainCommand.CanExecute(null));
    }

    [Theory]
    [InlineData(EquipState.Run, "운전 · 50 mm/s", "주 벨트 · 출력 켜짐")]
    [InlineData(EquipState.Idle, "정지", "주 벨트 · 출력 꺼짐")]
    [InlineData(EquipState.Warn, "속도 낮음", "주 벨트 · ▲ 경고 · 속도 낮음")]
    [InlineData(EquipState.Down, "모터 과부하", "주 벨트 · 모터 과부하")]
    [InlineData(EquipState.Down, "", "주 벨트 · 상태 미확인")]
    public void 주_벨트는_line_equip_mainbelt를_따른다(EquipState state, string sub, string expected)
    {
        var rig = new Rig();
        rig.State(RunState.Running);
        rig.Source.Push(new EquipMessage(new EquipStatus("mainbelt", state, sub)));
        Assert.Equal(expected, rig.Main.BeltText);
    }

    [Fact]
    public void 주_벨트는_아직_못_받았거나_연결이_끊기면_상태_미확인()
    {
        var rig = new Rig();
        rig.State(RunState.Running);                                                     // 라인은 운전 중이어도
        Assert.Equal("주 벨트 · 상태 미확인", rig.Main.BeltText);                        // 벨트 상태는 아직 없음

        rig.Source.Push(new EquipMessage(new EquipStatus("mainbelt", EquipState.Run, "운전")));
        Assert.Equal("주 벨트 · 출력 켜짐", rig.Main.BeltText);
        rig.Source.SetConnection(ConnectionState.Disconnected);
        Assert.Equal("주 벨트 · 상태 미확인", rig.Main.BeltText);                        // 끊김이 먼저
        rig.Source.SetConnection(ConnectionState.Connected);
        Assert.Equal("주 벨트 · 출력 켜짐", rig.Main.BeltText);
        rig.Source.Push(new EquipMessage(new EquipStatus("mainbelt", EquipState.Idle, "정지")));
        Assert.Equal("주 벨트 · 출력 꺼짐", rig.Main.BeltText);
    }
}
