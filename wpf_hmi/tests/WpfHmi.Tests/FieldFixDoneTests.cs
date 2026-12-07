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
        Assert.Equal(new Dictionary<string, string> { ["cycleId"] = "cy-77", ["alarmId"] = "al-1" }, remove.Args);   // R7-25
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

        Assert.False(card.FieldFixCompleted);
        card.FieldFixDoneCommand.Execute(null);                           // 거부 뒤 다시 누를 수 있음 — 알람은 이미 확인됨 → 원판 제거만
        Assert.Equal(Cmds.DiscRemoved, rig.Source.Sent.Last().Cmd);
        Assert.Single(rig.Source.Sent, c => c.Cmd == Cmds.AlarmAck);
    }

    [Fact]
    public void 둘_다_DONE이면_잠그고_결과를_고정하고_다시_보내지_않는다()
    {
        var rig = new Rig();
        rig.Json("line/alarm", FeedFault);
        var card = Card(rig);
        card.FieldFixDoneCommand.Execute(null);
        rig.Source.Push(new AckMessage(new CommandAck(rig.Source.Sent[0].CmdId, AckStatus.Done)));
        rig.Source.Push(new AckMessage(new CommandAck(rig.Source.Sent[1].CmdId, AckStatus.Done)));

        Assert.True(card.FieldFixCompleted);
        Assert.False(card.ShowResult);                                    // 일반 결과 줄 대신 고정 문구
        Assert.Equal("원판 제거 확인됨 · 알람은 R1이 남은 조건을 확인하면 자동 해제", AlarmCardViewModel.FieldFixDoneText);
        Assert.False(card.FieldFixDoneCommand.CanExecute(null));
        Assert.False(card.AckCommand.CanExecute(null));
        Assert.Equal("확인됨 · 원인 처리 대기", card.AckButtonText);

        card.FieldFixDoneCommand.Execute(null);                           // 눌러도(직접 불러도) 보내지 않음
        card.AckCommand.Execute(null);
        Assert.Equal(2, rig.Source.Sent.Count);
        Assert.Equal(1, rig.Dialog.Asked);

        rig.Json("line/alarm", FeedFault.Replace("\"acknowledged\":false", "\"acknowledged\":true"));   // 알람 남아 있음 (R1 조건 미충족)
        Assert.True(Card(rig).FieldFixCompleted);
        Assert.Equal(2, rig.Source.Sent.Count);
    }

    [Fact]
    public void 확인_대기_중_중복_전송하지_않는다()
    {
        var rig = new Rig();
        rig.Json("line/alarm", FeedFault);
        var card = Card(rig);
        card.FieldFixDoneCommand.Execute(null);
        card.FieldFixDoneCommand.Execute(null);
        card.AckCommand.Execute(null);
        Assert.Single(rig.Source.Sent);
        Assert.Equal(1, rig.Dialog.Asked);
    }

    [Theory]
    [InlineData(EquipState.Down, "■ 공급 오류", true)]
    [InlineData(EquipState.Idle, "공급 대기", false)]
    [InlineData(EquipState.Down, "■ 매거진 비어 있음", false)]
    public void 공급_오류가_남아_있으면_잠금_안내를_보인다(EquipState state, string sub, bool shown)
    {
        var rig = new Rig();
        rig.Json("line/alarm", FeedFault);
        Assert.False(Card(rig).ShowFeedLockNote);                         // 공급 칸 받기 전
        rig.Source.Push(new EquipMessage(new EquipStatus("feeder", state, sub)));
        Assert.Equal(shown, Card(rig).ShowFeedLockNote);
        Assert.Contains("H-007", AlarmCardViewModel.FeedLockNote);
    }

    [Fact]
    public void 다른_알람에는_공급_잠금_안내가_없다()
    {
        var rig = new Rig();
        rig.Source.Push(new EquipMessage(new EquipStatus("feeder", EquipState.Down, "■ 공급 오류")));
        rig.Json("line/alarm", FeedFault.Replace("R2_FEED_FAULT", "BIN_FULL"));
        Assert.False(Card(rig).ShowFeedLockNote);
    }

    [Fact]
    public void 알람_확인은_대기_중_한_번만_DONE_뒤_확인됨으로_잠긴다()
    {
        var rig = new Rig();
        rig.Json("line/alarm", FeedFault.Replace("R2_FEED_FAULT", "BIN_FULL"));
        var card = Card(rig);
        Assert.Equal("확인", card.AckButtonText);
        card.AckCommand.Execute(null);
        Assert.Equal("확인 보내는 중", card.AckButtonText);
        Assert.False(card.AckCommand.CanExecute(null));
        card.AckCommand.Execute(null);
        Assert.Single(rig.Source.Sent);
        rig.Source.Push(new AckMessage(new CommandAck(rig.Source.Sent[0].CmdId, AckStatus.Done)));
        Assert.Equal("확인됨 · 원인 처리 대기", card.AckButtonText);
        Assert.False(card.AckCommand.CanExecute(null));
    }

    [Fact]
    public void 알람_확인_ERR면_다시_누를_수_있다()
    {
        var rig = new Rig();
        rig.Json("line/alarm", FeedFault.Replace("R2_FEED_FAULT", "BIN_FULL"));
        var card = Card(rig);
        card.AckCommand.Execute(null);
        rig.Source.Push(new AckMessage(new CommandAck(rig.Source.Sent[0].CmdId, AckStatus.Err, "현재 활성 알람의 번호를 확인하세요.")));
        Assert.True(card.AckCommand.CanExecute(null));
        Assert.Equal("알람 확인 · 거부: 현재 활성 알람의 번호를 확인하세요.", card.Result!.Text);
    }

    [Fact]
    public void R1이_acknowledged로_보내면_확인됨()
    {
        var rig = new Rig();
        rig.Json("line/alarm", FeedFault.Replace("\"acknowledged\":false", "\"acknowledged\":true"));
        Assert.False(Card(rig).AckCommand.CanExecute(null));
        Assert.Equal("확인됨 · 원인 처리 대기", Card(rig).AckButtonText);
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
