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
        rig.Source.Push(new EquipMessage(new EquipStatus("mainbelt", EquipState.Idle, "정지")));
        Assert.Equal("주 벨트 · 출력 꺼짐", rig.Main.BeltText);
    }

    [Fact]
    public void R1만_끊겨도_주_벨트는_상태_미확인_다시_받기_전까지_유지()
    {
        var rig = new Rig();
        rig.State(RunState.Running);
        rig.Source.Push(new EquipMessage(new EquipStatus("mainbelt", EquipState.Run, "운전")));
        Assert.Equal("주 벨트 · 출력 켜짐", rig.Main.BeltText);

        rig.Source.R1Link(false);                                                        // R1만 끊김 (LWT), WPF의 MQTT는 연결
        Assert.Equal(ConnectionState.Connected, rig.Store.Connection);
        Assert.Equal("주 벨트 · 상태 미확인", rig.Main.BeltText);

        rig.Source.R1Link(true);                                                         // R1 다시 붙음
        Assert.Equal("주 벨트 · 상태 미확인", rig.Main.BeltText);                        // mainbelt를 다시 받기 전까지
        rig.Source.Push(new EquipMessage(new EquipStatus("mainbelt", EquipState.Run, "운전")));
        Assert.Equal("주 벨트 · 출력 켜짐", rig.Main.BeltText);

        rig.Source.R1Link(null);                                                         // R1 줄이 "알 수 없음"이 됨
        Assert.Equal("주 벨트 · 상태 미확인", rig.Main.BeltText);
    }

    [Fact]
    public void MQTT_재접속_뒤에도_주_벨트를_다시_받기_전까지_상태_미확인()
    {
        var rig = new Rig();
        rig.State(RunState.Running);
        rig.Source.Push(new EquipMessage(new EquipStatus("mainbelt", EquipState.Run, "운전")));
        Assert.Equal("주 벨트 · 출력 켜짐", rig.Main.BeltText);

        rig.Source.SetConnection(ConnectionState.Disconnected);
        Assert.Equal("주 벨트 · 상태 미확인", rig.Main.BeltText);                        // 끊김이 먼저
        rig.Source.SetConnection(ConnectionState.Connected);
        Assert.Equal("주 벨트 · 상태 미확인", rig.Main.BeltText);                        // 다시 붙어도 아직
        rig.Source.R1Link(true);                                                         // 유지 발행된 line/link 먼저 옴
        Assert.Equal("주 벨트 · 상태 미확인", rig.Main.BeltText);                        // mainbelt는 아직
        rig.Source.Push(new EquipMessage(new EquipStatus("mainbelt", EquipState.Idle, "정지")));
        Assert.Equal("주 벨트 · 출력 꺼짐", rig.Main.BeltText);
    }

    [Fact]
    public void R7_04_R1_끊긴_동안_받은_예전_벨트_값은_복귀_뒤에도_표시하지_않음()
    {
        var rig = new Rig();
        rig.State(RunState.Running);
        rig.Source.Push(new EquipMessage(new EquipStatus("mainbelt", EquipState.Run, "운전")));
        Assert.Equal("주 벨트 · 출력 켜짐", rig.Main.BeltText);

        rig.Source.R1Link(false);                                                        // R1 끊김 (LWT)
        rig.Source.Push(new EquipMessage(new EquipStatus("mainbelt", EquipState.Run, "운전")));   // 예전 값 도착
        Assert.Equal("주 벨트 · 상태 미확인", rig.Main.BeltText);

        rig.Source.R1Link(true);                                                         // R1 복귀, 새 equip은 아직
        Assert.Equal("주 벨트 · 상태 미확인", rig.Main.BeltText);
        rig.Source.Push(new EquipMessage(new EquipStatus("mainbelt", EquipState.Idle, "정지")));
        Assert.Equal("주 벨트 · 출력 꺼짐", rig.Main.BeltText);
    }

    [Fact]
    public void R1_끊긴_동안_받은_설비_Down은_흐름_띠_색을_바꾸지_않음()
    {
        var rig = new Rig();
        rig.Source.Push(new EquipMessage(new EquipStatus("gate", EquipState.Idle, "대기")));
        var gate = rig.Store.Equip["gate"];
        Assert.True(gate.Received);

        rig.Source.R1Link(false);
        rig.Source.Push(new EquipMessage(new EquipStatus("gate", EquipState.Down, "서보 오류")));
        Assert.Equal(EquipState.Idle, gate.State);                                       // 빨간 칸 안 생김
        Assert.Equal(Tone.Neutral, gate.Tone);
        Assert.Equal("대기", gate.Status);
        Assert.False(gate.Received);
    }

    [Fact]
    public void R1_모름일_때_받은_벨트_값은_반영_뒤에_끊김이_오면_지움()
    {
        var rig = new Rig(r1Online: false);                                              // line/link 아직 없음 (null)
        rig.State(RunState.Running);
        Assert.Null(rig.Store.LineControllerOnline);
        rig.Source.Push(new EquipMessage(new EquipStatus("mainbelt", EquipState.Run, "운전")));   // 유지 발행 equip이 link보다 먼저
        Assert.True(rig.Store.Equip["mainbelt"].Received);

        rig.Source.R1Link(true);
        Assert.Equal("주 벨트 · 출력 켜짐", rig.Main.BeltText);

        rig.Source.R1Link(false);
        Assert.Equal("주 벨트 · 상태 미확인", rig.Main.BeltText);
    }
}
