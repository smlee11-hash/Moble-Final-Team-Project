using Microsoft.Extensions.Options;
using WpfHmi.App.ViewModels;
using WpfHmi.Core.Fake;
using WpfHmi.Core.Models;
using WpfHmi.Core.Options;
using WpfHmi.Core.Sources;
using WpfHmi.Core.Store;

namespace WpfHmi.Tests;

/// <summary>
/// B단계 일부: Line:R1StateV2 켬일 때만 [착수]를 R1 line/state의 startLotAllowed로 판단 (R1-03, PR #54 contracts).
/// 근거: contracts/messages/README.md "로트 표시와 착수" 절의 startLotAllowed·startLotBlockReason (PR #54)
/// — false면 사유 표시, 필드가 없거나 R1 연결·최신 상태를 확인하기 어려우면 착수 가능 여부 미확인(잠금).
/// [운전 시작] 잠금·[복구 확인]은 이번 범위가 아님.
/// </summary>
public class StartLotGateTests
{
    private const string Idle = """{"run":"IDLE","mode":"AUTO","recipe":"기본","recipeVersion":1,"lot":"L-001","nextLot":"L-002","uptimeSec":0""";
    private static readonly string Missing = Idle + "}";
    private static readonly string Allowed = Idle + ""","startLotAllowed":true}""";
    private static readonly string Blocked = Idle + ""","startLotAllowed":false,"startLotBlockReason":"이전 레시피를 복구하는 중입니다."}""";
    private static readonly string BlockedNoReason = Idle + ""","startLotAllowed":false}""";

    private sealed record Rig(StubSource Source, LineStore Store, StartLotService Lot, MainViewModel Main)
    {
        public void State(string json)
            => Source.Push(WpfHmi.Core.Sources.Mqtt.LineMapper.Map("line/state", System.Text.Encoding.UTF8.GetBytes(json))!);
        public bool CanStart => Main.StartLotCommand.CanExecute(null);
    }

    private static Rig Make(bool v2)
    {
        var src = new StubSource();
        var ui = new ImmediateDispatcher();
        var store = new LineStore(src, ui);
        src.R1Link();
        var opts = Options.Create(new LineOptions { Mode = "fake", Operator = "테스트", R1StateV2 = v2 });
        var cmds = new CommandService(src, store, ui, opts);
        var lot = new StartLotService(src, store, cmds, ui, opts);
        var main = new MainViewModel(store, cmds, new FakeDialog(true), null, lot, opts);
        return new Rig(src, store, lot, main);
    }

    [Fact]
    public void 스위치_꺼짐이면_startLotAllowed와_상관없이_지금_조건_그대로()
    {
        var rig = Make(v2: false);
        foreach (var json in new[] { Missing, Allowed, Blocked, BlockedNoReason })
        {
            rig.State(json);
            Assert.True(rig.CanStart);                                                    // IDLE + 대기 로트 → 지금처럼 열림
            Assert.Equal("", rig.Main.StartLotText);                                      // 막은 이유 줄 없음
        }
    }

    [Fact]
    public void 스위치_켬이면_startLotAllowed_true일_때만_열린다()
    {
        var rig = Make(v2: true);

        rig.State(Missing);                                                               // 필드 누락 = 잠금
        Assert.False(rig.CanStart);
        Assert.Equal(DisplayText.StartLotGateUnknown, rig.Main.StartLotText);
        Assert.Equal(Tone.Neutral, rig.Main.StartLotTone);

        rig.State(Blocked);                                                               // false = 사유 표시
        Assert.False(rig.CanStart);
        Assert.Equal("착수 보류 · 이전 레시피를 복구하는 중입니다.", rig.Main.StartLotText);
        Assert.Equal(Tone.Warn, rig.Main.StartLotTone);

        rig.State(BlockedNoReason);
        Assert.Equal("착수 보류 · 사유 미확인", rig.Main.StartLotText);

        rig.State(Allowed);                                                               // true = 열림, 줄 없음
        Assert.True(rig.CanStart);
        Assert.Equal("", rig.Main.StartLotText);
    }

    [Fact]
    public void 스위치_켬에서도_다른_조건은_그대로_본다()
    {
        var rig = Make(v2: true);
        rig.State(Allowed.Replace("\"run\":\"IDLE\"", "\"run\":\"RUNNING\""));            // 운전 중이면 허용이어도 닫힘
        Assert.False(rig.CanStart);
        rig.State(Allowed.Replace("\"nextLot\":\"L-002\"", "\"nextLot\":null"));          // 대기 로트 없음
        Assert.False(rig.CanStart);
        rig.State(Allowed);
        Assert.True(rig.CanStart);
    }

    [Fact]
    public void R1_끊김과_MQTT_끊김이면_잠기고_새_상태를_받아야_열린다()
    {
        var rig = Make(v2: true);
        rig.State(Allowed);
        Assert.True(rig.CanStart);

        rig.Source.R1Link(false);                                                         // R1 끊김 (LWT)
        Assert.False(rig.CanStart);
        Assert.Equal(DisplayText.StartLotGateUnknown, rig.Main.StartLotText);
        rig.State(Allowed);                                                               // R1 끊김 중 받은 상태는 받음으로 치지 않음
        Assert.False(rig.CanStart);
        rig.Source.R1Link(true);                                                          // 복귀만으로는 안 열림
        Assert.False(rig.CanStart);
        rig.State(Allowed);                                                               // 복귀 뒤 새 상태
        Assert.True(rig.CanStart);

        rig.Source.SetConnection(ConnectionState.Disconnected);                           // WPF MQTT 끊김
        Assert.False(rig.CanStart);
        rig.Source.SetConnection(ConnectionState.Connected);
        rig.Source.R1Link(true);
        Assert.False(rig.CanStart);                                                       // 재접속 뒤 최신 상태 전
        Assert.Equal(DisplayText.StartLotGateUnknown, rig.Main.StartLotText);
        rig.State(Allowed);                                                               // 유지 메시지 다시 받음
        Assert.True(rig.CanStart);
    }

    [Fact]
    public void 보낸_착수의_진행_문구가_막은_이유보다_먼저_보인다()
    {
        var rig = Make(v2: true);
        rig.State(Allowed);
        rig.Main.StartLotCommand.Execute(null);
        Assert.Equal(StartLotPhase.Sent, rig.Lot.Phase);
        Assert.StartsWith(DisplayText.StartLotChecking, rig.Main.StartLotText);
        rig.State(Blocked);                                                               // R1이 착수 처리 중 false를 보내도
        Assert.StartsWith(DisplayText.StartLotChecking, rig.Main.StartLotText);           // 진행 중 문구 유지
        Assert.False(rig.CanStart);
    }

    // ===================== 가짜 라인 시험 선택 R1StartLot =====================

    private static List<LineMessage> Step(FakeLine line, double sec)
    {
        var all = new List<LineMessage>();
        for (var t = 0.0; t < sec; t += 0.1) all.AddRange(line.Step(0.1));
        return all;
    }

    [Fact]
    public void 가짜_라인_기본은_startLotAllowed를_안_보낸다()
    {
        var msgs = Step(new FakeLine(Pipe.Quiet()), 3);
        Assert.All(msgs.OfType<StateMessage>(), m => Assert.Null(m.Extras));
    }

    [Fact]
    public void 가짜_라인_auto는_IDLE과_대기_로트로_허용을_정한다()
    {
        var o = Pipe.Quiet();
        o.R1StartLot = "auto";
        var line = new FakeLine(o);
        var running = Step(line, 3).OfType<StateMessage>().Last().Extras!;
        Assert.False(running.StartLotAllowed);                                            // 운전 중
        Assert.Contains("IDLE", running.StartLotBlockReason);

        line.Handle(new LineCommand("D1", DateTime.Now, "t", Cmds.Drain));
        Step(line, 120);
        Assert.Equal(RunState.Idle, line.Run);
        if (line.NextLot is not null) line.Inject(FakeLine.CancelNextLot);
        var noNext = Step(line, 1).OfType<StateMessage>().Last().Extras!;
        Assert.False(noNext.StartLotAllowed);                                             // 대기 로트 없음
        Assert.Contains("대기 로트", noNext.StartLotBlockReason);

        line.Inject(FakeLine.ReserveNextLot);
        var ready = Step(line, 1).OfType<StateMessage>().Last().Extras!;
        Assert.True(ready.StartLotAllowed);
        Assert.Null(ready.StartLotBlockReason);
    }

    [Theory]
    [InlineData("block", false, true)]
    [InlineData("block-noreason", false, false)]
    public void 가짜_라인_block은_false를_보낸다(string mode, bool allowed, bool hasReason)
    {
        var o = Pipe.Quiet();
        o.R1StartLot = mode;
        var x = Step(new FakeLine(o), 3).OfType<StateMessage>().Last().Extras!;
        Assert.Equal(allowed, x.StartLotAllowed);
        Assert.Equal(hasReason, x.StartLotBlockReason is not null);
    }

    [Fact]
    public void MQTT_매퍼가_startLotAllowed와_사유를_읽는다()
    {
        var m = (StateMessage)WpfHmi.Core.Sources.Mqtt.LineMapper.Map("line/state", System.Text.Encoding.UTF8.GetBytes(Blocked))!;
        Assert.Equal((false, "이전 레시피를 복구하는 중입니다."), (m.Extras!.StartLotAllowed, m.Extras.StartLotBlockReason));
        var none = (StateMessage)WpfHmi.Core.Sources.Mqtt.LineMapper.Map("line/state", System.Text.Encoding.UTF8.GetBytes(Missing))!;
        Assert.Null(none.Extras!.StartLotAllowed);
    }
}
