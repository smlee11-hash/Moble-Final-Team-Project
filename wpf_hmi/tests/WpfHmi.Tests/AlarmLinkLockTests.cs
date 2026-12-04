using Microsoft.Extensions.Options;
using WpfHmi.App.ViewModels;
using WpfHmi.Core.Models;
using WpfHmi.Core.Options;
using WpfHmi.Core.Sources;
using WpfHmi.Core.Store;

namespace WpfHmi.Tests;

/// <summary>
/// R7-12: ① R1·MQTT 끊김 동안 알람 카드 버튼 잠금 ② 응답 없음·결과 미확인 뒤 늦게 온 DONE도 [확인]·[현장 조치 완료] 잠금에 반영.
/// 입력은 12-01 실물 line/alarm 원문 (Field1201).
/// </summary>
public class AlarmLinkLockTests
{
    private static AlarmCardViewModel Card(Rig rig, string json)
    {
        rig.Json("line/alarm", json);
        return Assert.Single(rig.AlarmPage.Cards);
    }

    // ---------- ① 끊김 잠금 ----------

    [Fact]
    public void R1이_끊기면_알람_카드_버튼을_잠그고_이유를_보인다()
    {
        var rig = new Rig();
        var card = Card(rig, Field1201.R4PickFailed02);
        Assert.True(card.AckCommand.CanExecute(null));
        Assert.True(card.DiscRemovedCommand.CanExecute(null));
        Assert.False(card.HasLinkLock);

        rig.Source.R1Link(false);                                          // R1 끊김 (LWT)
        Assert.False(card.AckCommand.CanExecute(null));
        Assert.False(card.DiscRemovedCommand.CanExecute(null));
        Assert.Equal(AlarmCardViewModel.LinkLockMessage, card.LinkLockText);
        card.AckCommand.Execute(null);
        Assert.DoesNotContain(rig.Source.Sent, c => c.Cmd == Cmds.AlarmAck);

        rig.Source.R1Link(true);                                           // R1 복귀 → 알람 목록을 다시 받아야 풀림
        Assert.False(card.AckCommand.CanExecute(null));
        rig.Json("line/alarm", Field1201.R4PickFailed02);
        card = Assert.Single(rig.AlarmPage.Cards);
        Assert.True(card.AckCommand.CanExecute(null));
        Assert.False(card.HasLinkLock);
    }

    [Fact]
    public void MQTT가_끊기면_현장_조치_완료와_조치_신호도_잠근다()
    {
        var rig = new Rig();
        var feed = Card(rig, Field1201.FeedFault);
        Assert.True(feed.FieldFixDoneCommand.CanExecute(null));
        rig.Source.SetConnection(ConnectionState.Disconnected);
        Assert.False(feed.FieldFixDoneCommand.CanExecute(null));

        var rig2 = new Rig();
        rig2.Source.Push(new AlarmsMessage([Rig.Alarm("A9", AlarmLevel.Alarm, "BIN_FULL", 1)]));
        var bin = Assert.Single(rig2.AlarmPage.Cards);
        Assert.True(bin.FixSignalCommand.CanExecute(null));
        rig2.Source.SetConnection(ConnectionState.Disconnected);
        Assert.False(bin.FixSignalCommand.CanExecute(null));
        bin.FixSignalCommand.Execute(null);
        Assert.Empty(rig2.Source.Sent);
    }

    // ---------- ② 늦은 DONE ----------

    private static (StubSource Src, AlarmViewModel Page) ShortAck()
    {
        var src = new StubSource();
        var ui = new ImmediateDispatcher();
        var store = new LineStore(src, ui);
        src.R1Link();
        var cmds = new CommandService(src, store, ui, Options.Create(
            new LineOptions { AckTimeoutSec = 0.1, DoneTimeoutSec = new() { ["Default"] = 60 }, Operator = "테스트" }));
        return (src, new AlarmViewModel(store, cmds, new FakeDialog(true), new ListMes(), ui));
    }

    private static void Alarm(StubSource src, string json)
        => src.Push(WpfHmi.Core.Sources.Mqtt.LineMapper.Map("line/alarm", System.Text.Encoding.UTF8.GetBytes(json))!);

    private static async Task Until(Func<bool> cond, double sec = 5)
    {
        var end = DateTime.UtcNow.AddSeconds(sec);
        while (!cond() && DateTime.UtcNow < end) await Task.Delay(20);
        Assert.True(cond(), "시간 안에 조건이 되지 않음");
    }

    [Fact]
    public async Task 확인이_응답_없음_뒤_DONE을_늦게_받으면_확인됨으로_잠기고_다시_보내지_않는다()
    {
        var (src, page) = ShortAck();
        Alarm(src, Field1201.R1Fault17);
        var card = Assert.Single(page.Cards);
        card.AckCommand.Execute(null);
        var ack = src.Sent.Single(c => c.Cmd == Cmds.AlarmAck);
        await Until(() => card.Result!.Status == "응답 없음");
        Assert.True(card.AckCommand.CanExecute(null));                     // 응답 없음이면 다시 보낼 수 있음 (기존)

        src.Push(new AckMessage(new CommandAck(ack.CmdId, AckStatus.Done)));   // 늦은 DONE
        Assert.True(card.AckDone);
        Assert.Equal(2, card.Stage);
        Assert.False(card.AckCommand.CanExecute(null));
        card.AckCommand.Execute(null);
        Assert.Single(src.Sent, c => c.Cmd == Cmds.AlarmAck);
    }

    [Fact]
    public async Task 현장_조치_완료의_원판_제거가_응답_없음_뒤_DONE을_늦게_받으면_잠긴다()
    {
        var (src, page) = ShortAck();
        Alarm(src, Field1201.FeedFault);
        var card = Assert.Single(page.Cards);
        card.FieldFixDoneCommand.Execute(null);
        var ack = src.Sent.Single(c => c.Cmd == Cmds.AlarmAck);
        src.Push(new AckMessage(new CommandAck(ack.CmdId, AckStatus.Done)));
        var remove = src.Sent.Single(c => c.Cmd == Cmds.DiscRemoved);
        Assert.Equal("496220EE58664A8B9DCDB11D887C37B8-2", remove.Args!["cycleId"]);
        await Until(() => card.Result!.Status == "응답 없음");
        Assert.False(card.FieldFixCompleted);
        Assert.True(card.FieldFixDoneCommand.CanExecute(null));

        src.Push(new ResultMessage(new CommandResult(remove.CmdId, true, AckStatus.Done)));   // 조회 답으로 늦은 DONE
        Assert.True(card.FieldFixCompleted);
        Assert.False(card.FieldFixDoneCommand.CanExecute(null));
        Assert.False(card.ShowResult);                                     // 거부 문구가 덮지 않게 결과 줄 고정
        card.FieldFixDoneCommand.Execute(null);
        Assert.Single(src.Sent, c => c.Cmd == Cmds.DiscRemoved);
    }

    // ---------- #106 Codex 점검 재현 ----------

    [Fact]
    public void 재접속_때_유지된_알람이_R1_연결_확인보다_먼저_오면_잠금을_유지한다()
    {
        var rig = new Rig();
        rig.Json("line/alarm", Field1201.R4PickFailed02);
        rig.Source.SetConnection(ConnectionState.Disconnected);
        rig.Source.SetConnection(ConnectionState.Connected);
        rig.Json("line/alarm", Field1201.R4PickFailed02);                  // retained line/alarm이 line/link보다 먼저
        var card = Assert.Single(rig.AlarmPage.Cards);
        Assert.False(card.AckCommand.CanExecute(null));                    // 예전: 잠깐 켜졌다가 connected:false에 다시 잠김
        Assert.False(card.DiscRemovedCommand.CanExecute(null));
        Assert.True(card.HasLinkLock);

        rig.Source.R1Link(true);                                           // R1 연결 확인 → 풀림
        Assert.True(card.AckCommand.CanExecute(null));
        Assert.True(card.DiscRemovedCommand.CanExecute(null));
        Assert.False(card.HasLinkLock);
    }

    [Fact]
    public void 처음_켰을_때도_R1_연결_확인_전에는_잠근다()
    {
        var rig = new Rig(r1Online: false);                                // line/link 아직 없음
        var card = Card(rig, Field1201.R1Fault17);
        Assert.False(card.AckCommand.CanExecute(null));
        rig.Source.R1Link(true);
        Assert.True(card.AckCommand.CanExecute(null));
    }

    [Fact]
    public void 현장_조치_완료의_확인_조회_답이_잠긴_동안_오면_원판_제거를_보내지_않는다()
    {
        // #106 Codex 재현: [현장 조치 완료] → ALARM_ACK 답 기다리는 중 끊김 → 재연결 → 새 알람보다 재연결 조회 답 DONE이 먼저 → 예전엔 DISC_REMOVED 1건 보냄
        var rig = new Rig();                                               // ACK 대기 60 s (답 기다리는 중에 끊김)
        var src = rig.Source;
        var page = rig.AlarmPage;
        Alarm(src, Field1201.FeedFault);
        var card = Assert.Single(page.Cards);
        card.FieldFixDoneCommand.Execute(null);
        var ack = src.Sent.Single(c => c.Cmd == Cmds.AlarmAck);
        src.SetConnection(ConnectionState.Disconnected);
        src.SetConnection(ConnectionState.Connected);
        Assert.True(card.HasLinkLock);
        src.Push(new ResultMessage(new CommandResult(ack.CmdId, true, AckStatus.Done)));   // 조회 답이 새 line/alarm보다 먼저
        Assert.DoesNotContain(src.Sent, c => c.Cmd == Cmds.DiscRemoved);
        Assert.True(card.AckDone);                                         // 확인됨은 기억 (다음엔 원판 제거만)

        src.R1Link(true);
        Alarm(src, Field1201.FeedFault);
        card = Assert.Single(page.Cards);
        Assert.True(card.FieldFixDoneCommand.CanExecute(null));
        card.FieldFixDoneCommand.Execute(null);
        Assert.Single(src.Sent, c => c.Cmd == Cmds.DiscRemoved);           // 풀린 뒤 누르면 원판 제거만
        Assert.Single(src.Sent, c => c.Cmd == Cmds.AlarmAck);
    }

    [Fact]
    public async Task 맵_탭이_같은_처리_건을_먼저_지웠으면_현장_조치_완료는_원판_제거를_다시_보내지_않는다()
    {
        // #106 Codex 점검(역방향 중복): 맵 탭 cycleId 제거 DONE 뒤 [현장 조치 완료] → 예전엔 ACK 뒤 DISC_REMOVED를 한 번 더 보냄
        var rig = new Rig();
        const string cycle = "496220EE58664A8B9DCDB11D887C37B8-2";
        var wafer = new WaferViewModel(new ListMes(ListMes.Disc(7, onLine: true, cycleId: cycle)), rig.Commands, rig.Dialog, new ImmediateDispatcher());
        wafer.IsSelected = true;
        await wafer.ReloadAsync();
        wafer.Selected = wafer.Rows.Single();
        wafer.DiscRemovedCommand.Execute(null);
        rig.Source.Push(new AckMessage(new CommandAck(rig.Source.Sent.Single(c => c.Cmd == Cmds.DiscRemoved).CmdId, AckStatus.Done)));

        var card = Card(rig, Field1201.FeedFault);
        card.FieldFixDoneCommand.Execute(null);
        var ack = rig.Source.Sent.Single(c => c.Cmd == Cmds.AlarmAck);
        rig.Source.Push(new AckMessage(new CommandAck(ack.CmdId, AckStatus.Done)));
        Assert.Single(rig.Source.Sent, c => c.Cmd == Cmds.DiscRemoved);     // 맵 탭이 보낸 1건뿐
        Assert.True(card.FieldFixCompleted);
        Assert.False(card.FieldFixDoneCommand.CanExecute(null));
    }
}
