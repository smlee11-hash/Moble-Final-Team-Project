using WpfHmi.App.ViewModels;
using WpfHmi.Core.Models;

namespace WpfHmi.Tests;

/// <summary>
/// ③ 알람 [현장 조치 완료] — R2 FEED 실패(R2_FEED_FAULT) 뒤 ALARM_ACK → DISC_REMOVED(cycleId).
/// R1 IntegratedOperatorService: 두 명령으로 미완료 건이 닫히고 장비가 준비되면 R1이 알람을 스스로 풂 (11-28 현장 시험).
/// </summary>
public class FieldFixDoneTests
{
    /// <summary>R1 원문 모양: 투입 출구 전이라 disc 없음, cycleId만 있음.</summary>
    private const string FeedFault = """[{"alarmId":"al-1","code":"R2_FEED_FAULT","level":"ALARM","ts":"2026-11-28T05:00:00Z","title":"라인 운전 보류","detail":"EXIT_TIMEOUT","disc":null,"fix":"장비 상태와 원판 위치를 확인하세요.","acknowledged":false,"cycleId":"cy-77","location":"투입·검사 구역 · 실제 위치 확인 필요"}]""";

    private static AlarmCardViewModel Card(Rig rig) => Assert.Single(rig.AlarmPage.Cards);

    [Fact]
    public void line_alarm의_cycleId를_읽는다()
    {
        var rig = new Rig();
        rig.Json("line/alarm", FeedFault);
        Assert.Equal("cy-77", Card(rig).Alarm.CycleId);
    }

    [Fact]
    public void FEED_실패_알람에만_버튼이_보인다()
    {
        var rig = new Rig();
        rig.Json("line/alarm", FeedFault);
        Assert.True(Card(rig).HasFieldFixDone);
        rig.Json("line/alarm", FeedFault.Replace("R2_FEED_FAULT", "BIN_FULL"));
        Assert.False(Card(rig).HasFieldFixDone);
    }

    [Fact]
    public void 확인창_아니오면_보내지_않는다()
    {
        var rig = new Rig(dialogAnswer: false);
        rig.Json("line/alarm", FeedFault);
        Card(rig).FieldFixDoneCommand.Execute(null);
        Assert.Equal(1, rig.Dialog.Asked);
        Assert.Empty(rig.Source.Sent);
    }

    [Fact]
    public void 알람_확인_DONE_뒤에_cycleId로_원판_제거를_보낸다()
    {
        var rig = new Rig();
        rig.Json("line/alarm", FeedFault);
        var card = Card(rig);
        card.FieldFixDoneCommand.Execute(null);

        var ack = Assert.Single(rig.Source.Sent);
        Assert.Equal(Cmds.AlarmAck, ack.Cmd);
        Assert.Equal("al-1", ack.Args!["alarmId"]);
        rig.Source.Push(new AckMessage(new CommandAck(ack.CmdId, AckStatus.Ack)));
        Assert.Single(rig.Source.Sent);                                   // DONE 전에는 다음 명령을 보내지 않음
        rig.Source.Push(new AckMessage(new CommandAck(ack.CmdId, AckStatus.Done)));

        var remove = rig.Source.Sent.Last();
        Assert.Equal(Cmds.DiscRemoved, remove.Cmd);
        Assert.Equal(new Dictionary<string, string> { ["cycleId"] = "cy-77" }, remove.Args);
        rig.Source.Push(new AckMessage(new CommandAck(remove.CmdId, AckStatus.Done)));
        Assert.Equal("현장 조치 완료 · 원판 제거 · 완료", card.Result!.Text);
        Assert.DoesNotContain(rig.Source.Sent, c => c.Cmd == Cmds.Run);  // 운전 시작은 따로
    }

    [Fact]
    public void 원판_제거_ERR면_reason을_그대로_보인다()
    {
        var rig = new Rig();
        rig.Json("line/alarm", FeedFault);
        var card = Card(rig);
        card.FieldFixDoneCommand.Execute(null);
        rig.Source.Push(new AckMessage(new CommandAck(rig.Source.Sent[0].CmdId, AckStatus.Done)));
        var remove = rig.Source.Sent.Last();
        rig.Source.Push(new AckMessage(new CommandAck(remove.CmdId, AckStatus.Err, "벨트·공급기 정지, 로봇 대기와 펜 대기 위치를 확인하세요.")));
        Assert.Equal("현장 조치 완료 · 원판 제거 · 거부: 벨트·공급기 정지, 로봇 대기와 펜 대기 위치를 확인하세요.", card.Result!.Text);
        Assert.Equal(Tone.Warn, card.Result.Tone);

        card.FieldFixDoneCommand.Execute(null);                           // 거부 뒤 다시 누를 수 있음
        Assert.Equal(Cmds.AlarmAck, rig.Source.Sent.Last().Cmd);
    }

    [Fact]
    public void 알람_확인_ERR면_멈추고_reason을_보인다()
    {
        var rig = new Rig();
        rig.Json("line/alarm", FeedFault);
        var card = Card(rig);
        card.FieldFixDoneCommand.Execute(null);
        rig.Source.Push(new AckMessage(new CommandAck(rig.Source.Sent[0].CmdId, AckStatus.Err, "현재 활성 알람의 번호를 확인하세요.")));
        Assert.Single(rig.Source.Sent);
        Assert.Equal("알람 확인 · 거부: 현재 활성 알람의 번호를 확인하세요.", card.Result!.Text);
    }
}
