using WpfHmi.App.ViewModels;
using WpfHmi.Core.Models;

namespace WpfHmi.Tests;

/// <summary>
/// 12-05 시험 수정 (R7-21·R7-22·R7-24·R7-25): 밀대 후퇴 승인, 라인 전체 복구 확인, 알람 없는 빨간 칸 사유, 송신 직전 알람 번호 대조.
/// </summary>
public class R7RecoveryApprovalTests
{
    private const string RetractAlarm = """[{"alarmId":"al-r","code":"R4_UNHEALTHY","level":"ALARM","ts":"2026-12-05T05:00:00Z","title":"라인 운전 보류","detail":"R4","disc":null,"fix":"","acknowledged":true,"cycleId":"cy-9","clearBlockReasons":[{"code":"R2_PUSHER_RETRACT_REQUIRED","reason":"밀대 후퇴 승인 필요"}]}]""";
    private const string OtherAlarm = """[{"alarmId":"al-new","code":"R4_UNHEALTHY","level":"ALARM","ts":"2026-12-05T05:01:00Z","title":"라인 운전 보류","detail":"R4","disc":null,"fix":"","acknowledged":false,"cycleId":"cy-9"}]""";
    private const string PlainAlarm = """[{"alarmId":"al-1","code":"R1_FAULT","level":"ALARM","ts":"2026-12-05T05:00:00Z","title":"라인 운전 보류","detail":"x","disc":3,"fix":"","acknowledged":false,"cycleId":"cy-1"}]""";
    private const string Recovery = """{"run":"IDLE","mode":"AUTO","recipe":"STD","recipeVersion":1,"lot":"L-001","uptimeSec":12,"runHold":true,"runHoldReason":"재시작 전 미완료 2건","restartRecovery":{"id":"recovery-01","unfinishedCount":2}}""";
    private const string Recovery2 = """{"run":"IDLE","mode":"AUTO","recipe":"STD","recipeVersion":1,"lot":"L-001","uptimeSec":13,"runHold":true,"runHoldReason":"재시작 전 미완료 2건","restartRecovery":{"id":"recovery-02","unfinishedCount":2}}""";

    // ---------- R7-21 ----------
    [Fact]
    public void 후퇴_조건이_있을_때만_승인_버튼이_보이고_한_번만_보낸다()
    {
        var rig = new Rig();
        rig.Json("line/alarm", PlainAlarm);
        Assert.False(Assert.Single(rig.AlarmPage.Cards).HasPusherRetract);

        rig.Json("line/alarm", RetractAlarm);
        var card = Assert.Single(rig.AlarmPage.Cards);
        Assert.True(card.HasPusherRetract);
        card.PusherRetractCommand.Execute(null);
        Assert.Equal("밀대 후퇴 승인", rig.Dialog.LastTitle);
        var sent = Assert.Single(rig.Source.Sent, c => c.Cmd == Cmds.DiscRemoved);
        Assert.Equal(new Dictionary<string, string> { ["cycleId"] = "cy-9", ["alarmId"] = "al-r", ["allowPusherRetract"] = "true" }, sent.Args);
        Assert.False(card.PusherRetractCommand.CanExecute(null));          // 같은 알람·처리 건은 한 번

        rig.Source.Push(new AckMessage(new CommandAck(sent.CmdId, AckStatus.Err, "R2 출구를 비운 뒤 밀대 복귀를 요청하세요.")));
        Assert.True(card.PusherRetractCommand.CanExecute(null));           // 거부면 다시 승인 가능 (새 확인창·새 번호)
    }

    [Fact]
    public void 확인창_아니오면_후퇴를_보내지_않는다()
    {
        var rig = new Rig(dialogAnswer: false);
        rig.Json("line/alarm", RetractAlarm);
        Assert.Single(rig.AlarmPage.Cards).PusherRetractCommand.Execute(null);
        Assert.DoesNotContain(rig.Source.Sent, c => c.Cmd == Cmds.DiscRemoved);
    }

    // ---------- R7-25 ----------
    [Fact]
    public void 확인창이_열린_동안_알람이_바뀌면_원판_뺌을_보내지_않는다()
    {
        var rig = new Rig();
        rig.Json("line/alarm", PlainAlarm);
        var card = Assert.Single(rig.AlarmPage.Cards);
        rig.Dialog.During = () => rig.Json("line/alarm", OtherAlarm);
        card.DiscRemovedCommand.Execute(null);
        Assert.DoesNotContain(rig.Source.Sent, c => c.Cmd == Cmds.DiscRemoved);
        Assert.Equal(AlarmCardViewModel.AlarmChangedText, card.StaleText);
    }

    [Fact]
    public void 바뀐_알람_번호로는_확인을_보내지_않는다()
    {
        var rig = new Rig();
        rig.Json("line/alarm", PlainAlarm);
        var stale = Assert.Single(rig.AlarmPage.Cards);
        rig.Json("line/alarm", OtherAlarm);                                // 카드가 남아 있는 사이 R1 알람이 바뀜
        stale.AckCommand.Execute(null);
        Assert.DoesNotContain(rig.Source.Sent, c => c.Cmd == Cmds.AlarmAck && c.Args!["alarmId"] == "al-1");
    }

    [Fact]
    public void 원판_뺌에_승인한_알람_번호를_같이_보낸다()
    {
        var rig = new Rig();
        rig.Json("line/alarm", PlainAlarm);
        Assert.Single(rig.AlarmPage.Cards).DiscRemovedCommand.Execute(null);
        var sent = Assert.Single(rig.Source.Sent, c => c.Cmd == Cmds.DiscRemoved);
        Assert.Equal("al-1", sent.Args!["alarmId"]);
    }

    // ---------- R7-22 · R1-39 · 재시작 후퇴 ----------
    [Fact]
    public void 재시작_복구는_라인_전체_확인으로_묻는다()
    {
        var rig = new Rig(r1StateV2: true);
        rig.Json("line/state", Recovery);
        rig.Main.ConfirmRecoveryCommand.Execute(null);
        Assert.Equal(MainViewModel.RestartWholeLineTitle, rig.Dialog.LastTitle);
        Assert.Contains("한 장씩 지정할 수 없습니다", rig.Dialog.LastMessage);
    }

    [Fact]
    public void 확인창_사이_recoveryId가_바뀌면_보내지_않는다()
    {
        var rig = new Rig(r1StateV2: true);
        rig.Json("line/state", Recovery);
        rig.Dialog.During = () => rig.Json("line/state", Recovery2);
        rig.Main.ConfirmRecoveryCommand.Execute(null);
        Assert.DoesNotContain(rig.Source.Sent, c => c.Cmd == Cmds.ConfirmRestartRecovery);
        Assert.Equal(MainViewModel.RestartChangedText, rig.Main.ClampStatusText);
    }

    [Theory]
    [InlineData("밀대 복귀가 미확인입니다. 원판 제거와 손이 밀대 구역 밖인지 확인한 뒤 후퇴를 승인하세요.", "밀대 후퇴 승인", "allowPusherRetract")]
    [InlineData("CAM2 마킹 구역에 원판이 있고 NG 고정부가 닫혀 있거나 위치 미확인입니다. 고정부 먼저 열기를 승인하세요.", "고정부 먼저 열기", "openClamp")]
    public void R1_거부_사유에_따라_다음_복구_확인이_승인을_한_번_싣는다(string reason, string title, string arg)
    {
        var rig = new Rig(r1StateV2: true);
        rig.Json("line/state", Recovery);
        rig.Main.ConfirmRecoveryCommand.Execute(null);
        var first = rig.Source.Sent.Last();
        Assert.False(first.Args!.ContainsKey(arg));                        // 승인 없는 첫 요청
        rig.Source.Push(new AckMessage(new CommandAck(first.CmdId, AckStatus.Err, reason)));

        rig.Main.ConfirmRecoveryCommand.Execute(null);
        Assert.Equal(title, rig.Dialog.LastTitle);
        var second = rig.Source.Sent.Last();
        Assert.Equal("true", second.Args![arg]);
        Assert.Equal("recovery-01", second.Args["recoveryId"]);
        rig.Source.Push(new AckMessage(new CommandAck(second.CmdId, AckStatus.Done)));

        rig.Main.ConfirmRecoveryCommand.Execute(null);                     // 승인은 한 번만 쓴다
        Assert.False(rig.Source.Sent.Last().Args!.ContainsKey(arg));
    }

    // ---------- 보완: 승인 유지·재연결 재승인·확인창 중 갱신 ----------
    private const string FeedFault = """[{"alarmId":"al-f","code":"R2_FEED_FAULT","level":"ALARM","ts":"2026-12-05T05:00:00Z","title":"라인 운전 보류","detail":"EXIT_TIMEOUT","disc":null,"fix":"","acknowledged":false,"cycleId":"cy-f"}]""";

    [Fact]
    public void 후퇴_안내는_같은_recoveryId에_유지되고_다른_속성_갱신에_지워지지_않는다()
    {
        var rig = new Rig(r1StateV2: true);
        rig.Json("line/state", Recovery);
        rig.Main.ConfirmRecoveryCommand.Execute(null);
        var first = rig.Source.Sent.Last();
        rig.Source.Push(new AckMessage(new CommandAck(first.CmdId, AckStatus.Err, "밀대 복귀가 미확인입니다. … 후퇴를 승인하세요.")));
        rig.Json("line/state", Recovery.Replace("\"uptimeSec\":12", "\"uptimeSec\":99"));   // 다른 속성 갱신
        rig.Source.R1Link(false);
        rig.Source.R1Link(true);                                                              // 재연결 뒤에도 안내 유지
        rig.Json("line/state", Recovery);
        rig.Main.ConfirmRecoveryCommand.Execute(null);
        Assert.Equal("밀대 후퇴 승인", rig.Dialog.LastTitle);
        Assert.Equal("true", rig.Source.Sent.Last().Args!["allowPusherRetract"]);
    }

    [Fact]
    public void 복구_확인창_중_재연결되면_보내지_않는다()
    {
        var rig = new Rig(r1StateV2: true);
        rig.Json("line/state", Recovery);
        rig.Dialog.During = () => { rig.Source.R1Link(false); rig.Source.R1Link(true); rig.Json("line/state", Recovery); };
        rig.Main.ConfirmRecoveryCommand.Execute(null);
        Assert.DoesNotContain(rig.Source.Sent, c => c.Cmd == Cmds.ConfirmRestartRecovery);
        Assert.Equal(MainViewModel.RestartChangedText, rig.Main.ClampStatusText);
    }

    [Fact]
    public void 후퇴_확인창_중_재연결되면_보내지_않는다()
    {
        var rig = new Rig();
        rig.Json("line/alarm", RetractAlarm);
        var card = Assert.Single(rig.AlarmPage.Cards);
        rig.Dialog.During = () => { rig.Source.R1Link(false); rig.Source.R1Link(true); rig.Json("line/alarm", RetractAlarm); };
        card.PusherRetractCommand.Execute(null);
        Assert.DoesNotContain(rig.Source.Sent, c => c.Cmd == Cmds.DiscRemoved);
    }

    [Fact]
    public void 현장_조치_완료_확인창_중_카드가_바뀌면_확인도_보내지_않는다()
    {
        var rig = new Rig();
        rig.Json("line/alarm", FeedFault);
        var card = Assert.Single(rig.AlarmPage.Cards);
        rig.Dialog.During = () => rig.Json("line/alarm", FeedFault.Replace("al-f", "al-g"));
        card.FieldFixDoneCommand.Execute(null);
        Assert.Empty(rig.Source.Sent);
        Assert.Equal(AlarmCardViewModel.AlarmChangedText, card.StaleText);
    }

    [Fact]
    public void 현장_조치_완료는_ACK_뒤_재연결되면_원판_제거를_보내지_않는다()
    {
        var rig = new Rig();
        rig.Json("line/alarm", FeedFault);
        var card = Assert.Single(rig.AlarmPage.Cards);
        card.FieldFixDoneCommand.Execute(null);
        var ack = Assert.Single(rig.Source.Sent);
        rig.Source.R1Link(false);
        rig.Source.R1Link(true);
        rig.Json("line/alarm", FeedFault);
        rig.Source.Push(new AckMessage(new CommandAck(ack.CmdId, AckStatus.Done)));
        Assert.DoesNotContain(rig.Source.Sent, c => c.Cmd == Cmds.DiscRemoved);
    }

    // ---------- R7-24 ----------
    [Fact]
    public void 알람_없는_빨간_칸은_운전_보류_다음_거부_사유를_보인다()
    {
        Assert.Null(DisplayText.NoAlarmDownText(true, true, "x", "y"));
        Assert.Equal("알람 없음 · 운전 보류: R4 응답 없음", DisplayText.NoAlarmDownText(false, true, "R4 응답 없음", "운전 거부: z"));
        Assert.Equal("알람 없음 · 최근 운전 거부: 주 벨트를 정지하세요.", DisplayText.NoAlarmDownText(false, false, null, "운전 거부: 주 벨트를 정지하세요."));
        Assert.StartsWith("알람 없음 · 이 장비의", DisplayText.NoAlarmDownText(false, null, null, null));
    }

    [Fact]
    public void 흐름_띠_칸이_마지막_거부_사유를_바로_보인다()
    {
        var rig = new Rig();
        var shell = rig.Shell();
        var robot = shell.FlowNodes.First(n => n.Station.Key == "robot");
        rig.Source.Push(new EquipMessage(new EquipStatus("robot", EquipState.Down, "■ 응답 없음")));
        var run = rig.Commands.Send(Cmds.Run);
        rig.Source.Push(new AckMessage(new CommandAck(run.CmdId, AckStatus.Err, "R4 응답 없음 · 로봇·CAM3의 상태 응답을 확인하세요.")));
        Assert.Contains("R4 응답 없음", robot.TodoText);
        rig.Json("line/alarm", PlainAlarm);
        Assert.StartsWith("알람 화면에서", robot.TodoText);                // 알람이 있으면 기존 안내
    }
}
