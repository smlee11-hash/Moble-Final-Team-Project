using WpfHmi.App.ViewModels;
using WpfHmi.Core.Models;

namespace WpfHmi.Tests;

/// <summary>
/// H-018 버튼 소프트웨어 운전 정지 — R1 #147(2cc299c) 회신 docs/협의/2026-12-07_버튼_소프트웨어정지/회신_R1.md,
/// line_controller/Application/IntegratedSoftwareStop.cs. R7 회신 H-018-R7-1 그대로:
/// line/state.run:"ESTOP" + line/alarm code:"SOFTWARE_STOP"(alarmId, clearBlockReasons)로 ① 버튼 눌림 ② 정지 잠금 ③ 장치별 정지 미확인 구분.
/// [복구 확인] → 확인창(기본 [아니요]) → CONFIRM_SOFTWARE_STOP { alarmId } 한 번, 자동 재시도 없음. 해제 뒤 [운전]은 별도.
/// </summary>
public class SoftwareStopTests
{
    private const string EStopState = """{"run":"ESTOP","mode":"AUTO","recipe":"TRIAL25","recipeVersion":1,"lot":"L-261208-100000","uptimeSec":12}""";
    private const string IdleState = """{"run":"IDLE","mode":"AUTO","recipe":"TRIAL25","recipeVersion":1,"lot":"L-261208-100000","uptimeSec":12}""";

    // R1 SoftwareStopBlocks 문구 원문
    private const string Pressed = """{"code":"STOP_BUTTON_PRESSED","reason":"현장의 정지 버튼을 해제하세요."}""";
    private const string R2 = """{"code":"R2_STOP_UNCONFIRMED","reason":"R2 벨트·밀대·고정부 정지와 잠금을 확인하세요."}""";
    private const string R4 = """{"code":"R4_STOP_UNCONFIRMED","reason":"R4 로봇의 실제 정지와 잠금 응답을 확인하세요."}""";
    private const string R5 = """{"code":"R5_STOP_UNCONFIRMED","reason":"R5 플로터의 실제 정지와 잠금 응답을 확인하세요."}""";
    private const string ResetPending = """{"code":"STOP_RESET_PENDING","reason":"장치 잠금 해제와 정지 상태를 확인하고 있습니다."}""";

    private static string Stop(params string[] reasons)
    {
        var rs = reasons.Length == 0 ? "" : $$""","clearBlockReasons":[{{string.Join(",", reasons)}}]""";
        return $$"""[{"alarmId":"STOP1","code":"SOFTWARE_STOP","level":"ALARM","ts":"2026-12-08T10:00:00+09:00","title":"소프트웨어 운전 정지","detail":"정지 버튼 입력으로 운전을 잠갔습니다.","fix":"버튼을 해제하고 각 장치가 멈췄는지 확인한 뒤 [복구 확인]을 누르세요."{{rs}}}]""";
    }

    private static Rig Stopped(string alarms, bool answer = true, ControlMode mode = ControlMode.Auto)
    {
        var rig = new Rig(dialogAnswer: answer);
        rig.Json("line/state", mode == ControlMode.Manual ? EStopState.Replace("\"AUTO\"", "\"MANUAL\"") : EStopState);
        rig.Json("line/alarm", alarms);
        return rig;
    }

    private static IEnumerable<LineCommand> Confirms(Rig rig) => rig.Source.Sent.Where(c => c.Cmd == Cmds.ConfirmSoftwareStop);

    // ---------- 표시 ----------

    [Fact]
    public void 상단에_소프트웨어_정지이며_하드웨어_비상정지가_아니라고_보인다()
    {
        var rig = Stopped(Stop(Pressed));
        Assert.True(rig.Main.ShowSoftwareStop);
        Assert.Contains("소프트웨어 운전 정지 · 하드웨어 비상정지 아님", rig.Main.SoftwareStopHeader);
        Assert.Contains("AGV", rig.Main.SoftwareStopHeader);
        Assert.Contains("정지 대상 아님", rig.Main.SoftwareStopHeader);
    }

    [Fact]
    public void 버튼_눌림이면_1단계로_보인다()
    {
        var rig = Stopped(Stop(Pressed, R4));
        Assert.StartsWith("① 버튼 눌림", rig.Main.SoftwareStopStage);
    }

    [Fact]
    public void 버튼을_풀고_장치가_미확인이면_3단계로_장치를_적는다()
    {
        var rig = Stopped(Stop(R2, R4, R5));
        Assert.StartsWith("③ 장치별 정지 미확인", rig.Main.SoftwareStopStage);
        Assert.Contains("R2", rig.Main.SoftwareStopStage);
        Assert.Contains("R4", rig.Main.SoftwareStopStage);
        Assert.Contains("R5", rig.Main.SoftwareStopStage);
    }

    [Fact]
    public void 버튼을_풀고_장치가_모두_확인되면_2단계_정지_잠금이다()
    {
        var rig = Stopped(Stop());
        Assert.StartsWith("② 정지 잠금", rig.Main.SoftwareStopStage);
    }

    [Fact]
    public void 운전_상태_문구는_비상정지가_아니라_소프트웨어_운전_정지다()
    {
        Assert.Equal("■ 소프트웨어 운전 정지", DisplayText.Of(RunState.EStop));
    }

    [Fact]
    public void 알람이_없으면_정지_표시를_숨긴다()
    {
        var rig = new Rig();
        rig.Json("line/state", IdleState);
        rig.Json("line/alarm", "[]");
        Assert.False(rig.Main.ShowSoftwareStop);
        Assert.Equal("", rig.Main.SoftwareStopStage);
    }

    // ---------- 잠금 ----------

    [Fact]
    public void 잠금_중에는_운전이_잠기고_사유가_한_줄_보인다()
    {
        var rig = Stopped(Stop(Pressed));
        Assert.False(rig.Main.StartRunCommand.CanExecute(null));
        Assert.Contains("소프트웨어 운전 정지", rig.Main.RunBlockedText);
    }

    [Fact]
    public void 상태가_IDLE이어도_정지_알람이_남아_있으면_운전은_잠긴다()
    {
        var rig = new Rig();
        rig.Json("line/state", IdleState);
        rig.Json("line/alarm", Stop());
        Assert.False(rig.Main.StartRunCommand.CanExecute(null));
    }

    [Fact]
    public void 잠금_중에는_수동_구동_버튼이_잠기고_사유가_보인다()
    {
        var rig = Stopped(Stop(Pressed), mode: ControlMode.Manual);
        Assert.False(rig.Manual.DoCommand.CanExecute("feeder:push"));
        Assert.False(rig.Manual.BeltToggleCommand.CanExecute(null));
        rig.Manual.BeltSpeedInput = "25";
        Assert.False(rig.Manual.ApplySpeedCommand.CanExecute(null));
        Assert.False(rig.Manual.MovePoseCommand.CanExecute(null));
        Assert.Contains("소프트웨어 운전 정지", rig.Manual.ManualLockText);
    }

    // ---------- [복구 확인] ----------

    [Fact]
    public void 복구_확인은_확인창_뒤_CONFIRM_SOFTWARE_STOP을_한_번_보낸다()
    {
        var rig = Stopped(Stop());
        Assert.True(rig.Main.ShowRecoveryConfirm);
        rig.Main.ConfirmRecoveryCommand.Execute(null);
        Assert.Contains("버튼 해제", rig.Dialog.LastMessage);
        Assert.Contains("원판", rig.Dialog.LastMessage);
        Assert.Contains("손", rig.Dialog.LastMessage);
        var cmd = Assert.Single(Confirms(rig));
        Assert.Equal(new Dictionary<string, string> { ["alarmId"] = "STOP1" }, cmd.Args);
        Assert.False(rig.Main.ConfirmRecoveryCommand.CanExecute(null));   // 결과 대기 중 잠금
    }

    [Fact]
    public void 아니요면_보내지_않는다()
    {
        var rig = Stopped(Stop(), answer: false);
        rig.Main.ConfirmRecoveryCommand.Execute(null);
        Assert.Empty(Confirms(rig));
    }

    [Fact]
    public void 거부되면_사유를_그대로_보이고_자동으로_다시_보내지_않는다()
    {
        var rig = Stopped(Stop(R5));
        rig.Main.ConfirmRecoveryCommand.Execute(null);
        var cmd = Assert.Single(Confirms(rig));
        rig.Json("line/cmd/ack", $$"""{"cmdId":"{{cmd.CmdId}}","status":"ERR","reason":"R5 플로터의 실제 정지와 잠금 응답을 확인하세요."}""");
        Assert.Contains("R5 플로터의 실제 정지와 잠금 응답을 확인하세요.", rig.Main.ClampStatusText);
        Assert.Single(Confirms(rig));
        Assert.True(rig.Main.ConfirmRecoveryCommand.CanExecute(null));   // 작업자가 다시 누르면 새 확인창·새 번호
    }

    [Fact]
    public void 해제_확인_중이면_복구_확인이_잠긴다()
    {
        var rig = Stopped(Stop(ResetPending));
        Assert.False(rig.Main.ConfirmRecoveryCommand.CanExecute(null));
    }

    [Fact]
    public void 창이_열린_동안_정지_알람이_바뀌면_보내지_않는다()
    {
        var rig = Stopped(Stop());
        rig.Dialog.During = () => rig.Json("line/alarm", Stop(Pressed).Replace("STOP1", "STOP2"));
        rig.Main.ConfirmRecoveryCommand.Execute(null);
        Assert.Empty(Confirms(rig));
    }

    [Fact]
    public void 정지_알람은_고정부_알람보다_먼저_처리한다()
    {
        var rig = new Rig();
        rig.Json("line/state", EStopState);
        rig.Json("line/alarm", Stop()[..^1] + """,{"alarmId":"A-1","code":"AUX_CLAMP_UNCONFIRMED","level":"ALARM","ts":"2026-12-08T10:00:00+09:00","title":"NG 고정부 위치 확인 필요","detail":"","disc":7,"clearBlockReasons":[{"code":"AUX_CLAMP_OPEN_REQUIRED","reason":"막대 주변을 확인한 뒤 [복구 확인]에서 열기를 승인하세요."}]}]""");
        rig.Main.ConfirmRecoveryCommand.Execute(null);
        Assert.Single(Confirms(rig));
        Assert.DoesNotContain(rig.Source.Sent, c => c.Cmd == Cmds.ConfirmAuxClampOpen);
    }

    [Fact]
    public void 해제_완료_뒤_운전은_별도로_누른다()
    {
        var rig = Stopped(Stop());
        rig.Main.ConfirmRecoveryCommand.Execute(null);
        var cmd = Assert.Single(Confirms(rig));
        rig.Json("line/alarm", "[]");
        rig.Json("line/state", IdleState);
        rig.Json("line/cmd/ack", $$"""{"cmdId":"{{cmd.CmdId}}","status":"DONE"}""");
        Assert.DoesNotContain(rig.Source.Sent, c => c.Cmd == Cmds.Run);
        Assert.True(rig.Main.StartRunCommand.CanExecute(null));
    }

    // ---------- #154 Codex 점검 재현: 결과 조회 중 두 번째 해제 승인 ----------

    private sealed class NoSyncContext : IDisposable
    {
        private readonly SynchronizationContext? _saved = SynchronizationContext.Current;
        public NoSyncContext() => SynchronizationContext.SetSynchronizationContext(null);
        public void Dispose() => SynchronizationContext.SetSynchronizationContext(_saved);
    }

    /// <summary>가상 시각 0에 보내고 ACK까지 받음. 완료 대기 12 s(앱 설정값)·조회 대기 3 s는 clock.Advance로 넘김.</summary>
    private static (Rig Rig, LineCommand Cmd, StartLotTests.VirtualDelay Clock) SentAndAcked(Func<string, CommandResult?>? answer)
    {
        var clock = new StartLotTests.VirtualDelay();
        var rig = new Rig(commandOptions: new WpfHmi.Core.Options.LineOptions
        {
            AckTimeoutSec = 3, Operator = "테스트",
            DoneTimeoutSec = new() { ["Default"] = 60, [Cmds.ConfirmSoftwareStop] = 12 },
        }, delay: t => clock.Delay(t));
        rig.Json("line/state", EStopState);
        rig.Json("line/alarm", Stop());
        rig.Source.Answer = answer;
        rig.Main.ConfirmRecoveryCommand.Execute(null);
        var cmd = Assert.Single(Confirms(rig));
        rig.Source.Push(new AckMessage(new CommandAck(cmd.CmdId, AckStatus.Ack)));
        return (rig, cmd, clock);
    }

    [Fact]
    public void 재현_완료_대기_뒤_결과_조회_중에는_복구_확인이_잠긴다()
    {
        using var _ = new NoSyncContext();
        var (rig, cmd, clock) = SentAndAcked(null);   // 조회 답 없음 (아직)
        clock.Advance(12);
        Assert.Equal([cmd.CmdId], rig.Source.Queried);
        Assert.False(rig.Main.ConfirmRecoveryCommand.CanExecute(null));
        rig.Main.ConfirmRecoveryCommand.Execute(null);
        Assert.Single(Confirms(rig));
    }

    [Fact]
    public void 재현_조회_답이_ACK면_같은_알람에_두_번째_요청을_보내지_않는다()
    {
        using var _ = new NoSyncContext();
        var (rig, cmd, clock) = SentAndAcked(id => new CommandResult(id, true, AckStatus.Ack));
        clock.Advance(12);
        Assert.False(rig.Main.ConfirmRecoveryCommand.CanExecute(null));
        rig.Main.ConfirmRecoveryCommand.Execute(null);
        clock.Advance(30);
        Assert.False(rig.Main.ConfirmRecoveryCommand.CanExecute(null));
        Assert.Single(Confirms(rig));
        Assert.Equal(cmd.CmdId, Confirms(rig).Single().CmdId);
    }

    [Fact]
    public void 조회_답이_기록_없음이면_최신_알람으로_다시_판정한다()
    {
        using var _ = new NoSyncContext();
        var (rig, _, clock) = SentAndAcked(id => new CommandResult(id, false));
        clock.Advance(12);
        Assert.True(rig.Main.ConfirmRecoveryCommand.CanExecute(null));
        Assert.Contains("결과 미확인", rig.Main.ClampStatusText);
    }

    [Fact]
    public void 조회_응답이_없으면_최신_알람으로_다시_판정한다()
    {
        using var _ = new NoSyncContext();
        var (rig, _, clock) = SentAndAcked(null);
        clock.Advance(12 + 3);
        Assert.True(rig.Main.ConfirmRecoveryCommand.CanExecute(null));
    }

    [Fact]
    public void 조회_답이_ERR면_최신_알람으로_다시_판정한다()
    {
        using var _ = new NoSyncContext();
        var (rig, _, clock) = SentAndAcked(id => new CommandResult(id, true, AckStatus.Err, "R4 로봇의 실제 정지와 잠금 응답을 확인하세요."));
        clock.Advance(12);
        Assert.True(rig.Main.ConfirmRecoveryCommand.CanExecute(null));
        Assert.Contains("R4 로봇의 실제 정지와 잠금 응답을 확인하세요.", rig.Main.ClampStatusText);
    }

    // ---------- 정지 중 공급 원판 복구 알람 (R1 SOFTWARE_STOP_RECOVERY + cycleId) ----------

    private const string RecoveryCycle = "F00DF00DF00DF00DF00DF00DF00DF00D-3";

    private static string Recovery(string reasons = "") =>
        $$"""[{"alarmId":"REC-1","code":"SOFTWARE_STOP_RECOVERY","level":"ALARM","ts":"2026-12-08T10:01:00+09:00","title":"정지 뒤 현장 조치 필요","detail":"중단된 원판과 장비의 대기 상태를 확인하세요.","disc":12,"cycleId":"{{RecoveryCycle}}"{{reasons}}}]""";

    [Fact]
    public void 정지_뒤_복구_알람은_원판_뺌으로_cycleId를_보낸다()
    {
        var rig = new Rig();
        rig.Json("line/state", """{"run":"ALARM","mode":"AUTO","recipe":"TRIAL25","recipeVersion":1,"lot":"L-1","uptimeSec":1}""");
        rig.Json("line/alarm", Recovery());
        var card = Assert.Single(rig.AlarmPage.Cards);
        Assert.True(card.HasDiscRemoved);
        card.DiscRemovedCommand.Execute(null);
        var cmd = Assert.Single(rig.Source.Sent, c => c.Cmd == Cmds.DiscRemoved);
        Assert.Equal(RecoveryCycle, cmd.Args!["cycleId"]);
        Assert.Equal("REC-1", cmd.Args["alarmId"]);
    }

    [Fact]
    public void 정지_뒤_복구_알람에_후퇴_조건이_있으면_밀대_후퇴_승인을_보낸다()
    {
        var rig = new Rig();
        rig.Json("line/state", """{"run":"ALARM","mode":"AUTO","recipe":"TRIAL25","recipeVersion":1,"lot":"L-1","uptimeSec":1}""");
        rig.Json("line/alarm", Recovery(""","clearBlockReasons":[{"code":"R2_PUSHER_RETRACT_REQUIRED","reason":"밀대 주변을 확인하세요. 현장 조치에서 승인하면 밀대가 후퇴합니다."}]"""));
        var card = Assert.Single(rig.AlarmPage.Cards);
        Assert.True(card.HasPusherRetract);
        card.PusherRetractCommand.Execute(null);
        var cmd = Assert.Single(rig.Source.Sent, c => c.Cmd == Cmds.DiscRemoved);
        Assert.Equal(RecoveryCycle, cmd.Args!["cycleId"]);
        Assert.Equal("true", cmd.Args["allowPusherRetract"]);
    }
}
