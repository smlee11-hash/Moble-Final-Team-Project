using WpfHmi.App.ViewModels;
using WpfHmi.Core.Models;

namespace WpfHmi.Tests;

/// <summary>
/// W5 (11-28 A7·2-1): [확인]을 9~12번 반복 — 눌러도 변화가 없어 보임.
/// 카드 3단계(① 새 알람 → ② 확인됨 · 시각 · 원인 남음 · 할 일 → ③ 해제), ALARM_ACK DONE = 성공 표시,
/// 조치 버튼을 누르면 확인도 같이, R1 clearBlockReasons가 있으면 "남은 조건" 목록.
/// </summary>
public class AlarmStageTests
{
    /// <summary>R1 11-30 실물 모양 (contracts r1-r7-mqtt-examples.json과 같은 필드).</summary>
    private const string WithReasons = """[{"alarmId":"al-9","code":"PICK_FAIL","level":"ALARM","ts":"2026-11-30T09:00:00+09:00","title":"집기 실패","detail":"","disc":13,"fix":"받침의 원판을 빼세요","acknowledged":false,"clearBlockReasons":[{"code":"ALARM_ACK_REQUIRED","reason":"알람을 확인하세요."},{"code":"UNFINISHED_WAFER","reason":"미완료 원판의 위치와 제거 여부를 확인하세요."},{"code":"ROBOT_NOT_AT_STANDBY","reason":"로봇이 대기 자세인지 확인하세요."}]}]""";

    private static AlarmCardViewModel Card(Rig rig) => Assert.Single(rig.AlarmPage.Cards);

    [Fact]
    public void clearBlockReasons를_읽어_남은_조건으로_보인다()
    {
        var rig = new Rig();
        rig.Json("line/alarm", WithReasons);
        var card = Card(rig);
        Assert.Equal(3, card.Alarm.ClearBlockReasons!.Count);
        Assert.Equal("UNFINISHED_WAFER", card.Alarm.ClearBlockReasons[1].Code);
        Assert.True(card.HasRemaining);
        Assert.Equal(["알람을 확인하세요.", "미완료 원판의 위치와 제거 여부를 확인하세요.", "로봇이 대기 자세인지 확인하세요."], card.RemainingReasons);
    }

    [Fact]
    public void 필드가_없으면_남은_조건은_숨김()
    {
        var rig = new Rig();
        rig.Json("line/alarm", """[{"alarmId":"1","code":"PICK_FAIL","level":"ALARM","ts":"2026-11-30T09:00:00+09:00","title":"집기 실패","detail":""}]""");
        Assert.False(Card(rig).HasRemaining);
        Assert.Null(Card(rig).Alarm.ClearBlockReasons);
    }

    [Fact]
    public void 확인_전은_1단계_DONE이면_2단계_시각과_할_일()
    {
        var rig = new Rig();
        rig.Json("line/alarm", WithReasons);
        var card = Card(rig);
        Assert.Equal(1, card.Stage);
        Assert.StartsWith("① 새 알람 · 미확인", card.StageText);

        card.AckCommand.Execute(null);
        Assert.StartsWith("① 새 알람 · 확인 보내는 중", card.StageText);
        var ack = Assert.Single(rig.Source.Sent);
        rig.Source.Push(new AckMessage(new CommandAck(ack.CmdId, AckStatus.Done)));

        Assert.Equal(2, card.Stage);
        Assert.Matches(@"^② 확인됨 \d\d:\d\d:\d\d · 원인 남음 — 할 일: 받침의 원판을 빼세요", card.StageText);
        Assert.Equal(Tone.Ok, card.StageTone);                         // DONE = 성공 표시
        Assert.Equal(Tone.Ok, card.Result!.Tone);
        Assert.DoesNotContain("알람을 확인하세요.", card.RemainingReasons);  // 확인 조건은 바로 빠짐
        Assert.Equal(2, card.RemainingReasons.Count);
    }

    [Fact]
    public void 카드가_다시_만들어져도_확인_시각이_남는다()
    {
        var rig = new Rig();
        rig.Json("line/alarm", WithReasons);
        Card(rig).AckCommand.Execute(null);
        rig.Source.Push(new AckMessage(new CommandAck(rig.Source.Sent[0].CmdId, AckStatus.Done)));
        rig.Json("line/alarm", "[]");
        rig.Json("line/alarm", WithReasons);                           // 같은 알람이 다시 옴 → 새 카드
        Assert.Matches(@"^② 확인됨 \d\d:\d\d:\d\d", Card(rig).StageText);
    }

    [Fact]
    public void R1이_확인됨으로_보내면_시각_없이_2단계()
    {
        var rig = new Rig();
        rig.Json("line/alarm", WithReasons.Replace("\"acknowledged\":false", "\"acknowledged\":true"));
        Assert.Equal(2, Card(rig).Stage);
        Assert.StartsWith("② 확인됨 · 원인 남음", Card(rig).StageText);
    }

    [Fact]
    public void 해제되면_카드가_사라진다()
    {
        var rig = new Rig();
        rig.Json("line/alarm", WithReasons);
        rig.Json("line/alarm", "[]");
        Assert.Empty(rig.AlarmPage.Cards);
    }

    [Fact]
    public void 조치_버튼을_누르면_확인도_같이_보내고_결과_줄은_조치_결과()
    {
        var rig = new Rig();
        rig.Json("line/alarm", WithReasons.Replace("\"code\":\"PICK_FAIL\"", "\"code\":\"STATION_ARRIVE_FAIL\""));
        var card = Card(rig);
        Assert.True(card.HasDiscRemoved);
        card.DiscRemovedCommand.Execute(null);
        Assert.Equal([Cmds.DiscRemoved, Cmds.AlarmAck], rig.Source.Sent.Select(c => c.Cmd));
        Assert.Equal(Cmds.DiscRemoved, card.Result!.Cmd);
        Assert.False(card.AckCommand.CanExecute(null));                // 확인 보내는 중 → [확인] 잠금
    }

    [Fact]
    public void alarmId가_비면_ALARM_ACK를_보내지_않는다()
    {
        // #87 점검: 빈 번호로 확인을 보내면 R1이 어느 알람인지 알 수 없음 → [확인]·조치 버튼·현장 조치 완료 모두 확인은 건너뜀
        var rig = new Rig();
        rig.Json("line/alarm", WithReasons.Replace("\"alarmId\":\"al-9\"", "\"alarmId\":\"\"").Replace("\"code\":\"PICK_FAIL\"", "\"code\":\"STATION_ARRIVE_FAIL\""));
        var card = Card(rig);
        Assert.False(card.AckCommand.CanExecute(null));
        card.AckCommand.Execute(null);
        card.DiscRemovedCommand.Execute(null);
        Assert.Equal([Cmds.DiscRemoved], rig.Source.Sent.Select(c => c.Cmd));
        Assert.DoesNotContain(rig.Source.Sent, c => c.Cmd == Cmds.AlarmAck);
    }

    [Fact]
    public void 이미_확인됐으면_조치_버튼은_확인을_또_보내지_않는다()
    {
        var rig = new Rig();
        rig.Json("line/alarm", WithReasons.Replace("\"code\":\"PICK_FAIL\"", "\"code\":\"STATION_ARRIVE_FAIL\"").Replace("\"acknowledged\":false", "\"acknowledged\":true"));
        Card(rig).DiscRemovedCommand.Execute(null);
        Assert.Equal([Cmds.DiscRemoved], rig.Source.Sent.Select(c => c.Cmd));
    }
}
