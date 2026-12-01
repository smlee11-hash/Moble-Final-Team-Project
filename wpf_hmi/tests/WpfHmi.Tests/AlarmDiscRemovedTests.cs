using WpfHmi.Core.Store;
using WpfHmi.App.ViewModels;
using WpfHmi.Core.Models;
using WpfHmi.Core.Sources;

namespace WpfHmi.Tests;

/// <summary>
/// 12-01 실물 R1 로그(기획/받은자료/2026-12-01, R1이 보낸 line/alarm·line/equip·거부 문구) 원문 — 시험 입력.
/// 시각은 R1 로그(R2 자리 PC) 기준. 실제 IP·포트는 없음.
/// </summary>
internal static class Field1201
{
    /// <summary>오전 #15: A1 가장자리 → R4_UNHEALTHY (11:20:58).</summary>
    public const string R4Unhealthy15 = """[{"alarmId": "FE5DD71481FA4DF98D7195BDA3D62DCE", "code": "R4_UNHEALTHY", "level": "ALARM", "ts": "2026-12-01T02:20:58.7566303+00:00", "title": "라인 운전 보류", "detail": "R4 로봇 또는 CAM3 상태가 정상으로 확인되지 않았습니다.", "disc": 15, "fix": "장비 상태와 원판 위치를 확인하세요.", "acknowledged": false, "cycleId": "74FC59742BFF4333BD49CDB937FEE2CA-1", "location": "로봇 이송 경로"}]""";

    /// <summary>오후 #17: 보조 벨트 CAM2 도착 없음 → R1_FAULT (16:34:13).</summary>
    public const string R1Fault17 = """[{"alarmId": "8E919239B8914399B83CB065A3EE927C", "code": "R1_FAULT", "level": "ALARM", "ts": "2026-12-01T07:34:13.4964891+00:00", "title": "라인 운전 보류", "detail": "현재 원판의 처리 결과를 제한 시간 안에 확인하지 못했습니다.", "disc": 17, "fix": "장비 상태와 원판 위치를 확인하세요.", "acknowledged": false, "cycleId": "7ECAEC8F301D43319F78E1BBAF38F1ED-2", "location": "보조 벨트 경로"}]""";

    /// <summary>오후 #02: 집기 직전 번호 재확인 실패 → R4_PICK_FAILED (18:12:41). 이 건은 재시작 없이 [원판 뺌] DONE.</summary>
    public const string R4PickFailed02 = """[{"alarmId": "75C3E19C3C5C4D8582AB3CFCF8854D6F", "code": "R4_PICK_FAILED", "level": "ALARM", "ts": "2026-12-01T09:12:41.5691711+00:00", "title": "라인 운전 보류", "detail": "R4 이송 실패 · Fresh, matching numbered wafer required at pickup.", "disc": 2, "fix": "장비 상태와 원판 위치를 확인하세요.", "acknowledged": false, "cycleId": "65B62C0224A3419B9D7E05DF94766A1C-1", "location": "로봇 이송 경로"}]""";

    /// <summary>오후 #19: R4 상태 응답 없음 → COMM_LOST (16:41:30).</summary>
    public const string CommLost19 = """[{"alarmId": "BCDC19F7E0274D94B2DBDA47271B43A2", "code": "COMM_LOST", "level": "ALARM", "ts": "2026-12-01T07:41:30.9763238+00:00", "title": "라인 운전 보류", "detail": "R4 로봇·CAM3의 최신 상태 응답을 받지 못했습니다.", "disc": 19, "fix": "장비 상태와 원판 위치를 확인하세요.", "acknowledged": false, "cycleId": "724AC6DDEE1C4D67BFA6A996850A3C8E-3", "location": "보조 벨트 경로"}]""";

    /// <summary>오전 공급 실패 (11:30:24) — 원판 번호 없음, cycleId만.</summary>
    public const string FeedFault = """[{"alarmId": "3E1D6FA30E55462FA1C5208B35A7BA45", "code": "R2_FEED_FAULT", "level": "ALARM", "ts": "2026-12-01T02:30:24.93085+00:00", "title": "라인 운전 보류", "detail": "R2 FEED 실패 · EXIT_TIMEOUT · 496220EE58664A8B9DCDB11D887C37B8-2-feed", "fix": "장비 상태와 원판 위치를 확인하세요.", "acknowledged": false, "cycleId": "496220EE58664A8B9DCDB11D887C37B8-2", "location": "투입·검사 구역 · 실제 위치 확인 필요"}]""";

    public const string Cycle02 = "65B62C0224A3419B9D7E05DF94766A1C-1";

    // 거부 문구 원문 (line/cmd/ack reason)
    public const string RejectStop = "벨트·공급기 정지, 로봇 대기와 펜 대기 위치를 확인하세요.";   // 11:22:17 #15
    public const string RejectTransfer = "이송 결과와 그리퍼·원판 위치를 먼저 확인하세요.";          // 11:25~11:27 #15, 16:35 #17
    public const string RejectNotOne = "한 건으로 확인할 수 없습니다";                              // 11-28: 지운 뒤 또 누름
}

/// <summary>W24·W18 (R7-15·R7-14): 알람 카드 [원판 뺌] — R1 실제 알람에서도 보임, cycleId 우선, DONE 뒤 잠금·맵 탭과 공유.</summary>
public class AlarmDiscRemovedTests
{
    private static AlarmCardViewModel Card(Rig rig, string alarmJson)
    {
        rig.Json("line/alarm", alarmJson);
        return Assert.Single(rig.AlarmPage.Cards);
    }

    [Theory]
    [InlineData(Field1201.R4Unhealthy15, "#15 원판 뺌")]
    [InlineData(Field1201.R1Fault17, "#17 원판 뺌")]
    [InlineData(Field1201.R4PickFailed02, "#02 원판 뺌")]
    [InlineData(Field1201.CommLost19, "#19 원판 뺌")]
    public void R1_실제_알람에서_원판_뺌이_보인다(string json, string label)
    {
        var card = Card(new Rig(), json);
        Assert.True(card.HasDiscRemoved);
        Assert.Equal(label, card.DiscRemovedLabel);
        Assert.True(card.DiscRemovedCommand.CanExecute(null));
    }

    [Fact]
    public void 공급_실패는_현장_조치_완료만_보이고_원판_뺌은_없다()
    {
        var card = Card(new Rig(), Field1201.FeedFault);
        Assert.False(card.HasDiscRemoved);
        Assert.True(card.HasFieldFixDone);
    }

    [Fact]
    public void 원판이_걸린_경고는_원판_뺌을_보이지_않는다()
    {
        var rig = new Rig();
        rig.Source.Push(new AlarmsMessage([Rig.Alarm("W1", AlarmLevel.Warn, "ID_MISMATCH", 1, disc: 7)]));
        Assert.False(Assert.Single(rig.AlarmPage.Cards).HasDiscRemoved);
    }

    [Fact]
    public void 화면설계용_받침_도착_실패도_그대로_보이고_cycleId가_없으면_원판_번호로_보낸다()
    {
        var rig = new Rig();
        rig.Source.Push(new AlarmsMessage([Rig.Alarm("A1", AlarmLevel.Alarm, "STATION_ARRIVE_FAIL", 1, disc: 9)]));
        var card = Assert.Single(rig.AlarmPage.Cards);
        Assert.True(card.HasDiscRemoved);
        card.DiscRemovedCommand.Execute(null);
        var sent = rig.Source.Sent.First(c => c.Cmd == Cmds.DiscRemoved);
        Assert.Equal("9", sent.Args!["disc"]);
        Assert.False(sent.Args.ContainsKey("cycleId"));
    }

    [Fact]
    public void cycleId가_있으면_cycleId만_보내고_알람_확인도_같이_보낸다()
    {
        var rig = new Rig();
        var card = Card(rig, Field1201.R4PickFailed02);
        card.DiscRemovedCommand.Execute(null);
        Assert.Equal(1, rig.Dialog.Asked);
        var remove = Assert.Single(rig.Source.Sent, c => c.Cmd == Cmds.DiscRemoved);
        Assert.Equal(Field1201.Cycle02, remove.Args!["cycleId"]);
        Assert.False(remove.Args.ContainsKey("disc"));
        Assert.Single(rig.Source.Sent, c => c.Cmd == Cmds.AlarmAck);
    }

    [Fact]
    public void 확인창에서_아니오면_보내지_않는다()
    {
        var rig = new Rig(dialogAnswer: false);
        Card(rig, Field1201.R1Fault17).DiscRemovedCommand.Execute(null);
        Assert.Empty(rig.Source.Sent);
    }

    [Fact]
    public void DONE_뒤에는_제거_확인됨으로_고정되고_다시_누를_수_없다()
    {
        var rig = new Rig();
        var card = Card(rig, Field1201.R4PickFailed02);
        card.DiscRemovedCommand.Execute(null);
        var remove = rig.Source.Sent.Single(c => c.Cmd == Cmds.DiscRemoved);
        Assert.False(card.DiscRemovedCommand.CanExecute(null));          // 보내는 중

        rig.Source.Push(new AckMessage(new CommandAck(remove.CmdId, AckStatus.Done)));   // 18:14:08 DONE
        Assert.True(card.DiscRemovedDone);
        Assert.False(card.ShowResult);                                   // 결과 줄 대신 "제거 확인됨"
        Assert.False(card.DiscRemovedCommand.CanExecute(null));
        card.DiscRemovedCommand.Execute(null);
        Assert.Single(rig.Source.Sent, c => c.Cmd == Cmds.DiscRemoved);

        rig.Json("line/alarm", Field1201.R4PickFailed02);                // 알람이 다시 와도(카드 갱신) 잠금 유지
        Assert.True(Assert.Single(rig.AlarmPage.Cards).DiscRemovedDone);
    }

    [Theory]
    [InlineData(Field1201.RejectStop)]
    [InlineData(Field1201.RejectTransfer)]
    public void 거부면_R1_문구를_그대로_보이고_다시_보낼_수_있다(string reason)
    {
        var rig = new Rig();
        var card = Card(rig, Field1201.R4Unhealthy15);
        card.DiscRemovedCommand.Execute(null);
        var remove = rig.Source.Sent.Single(c => c.Cmd == Cmds.DiscRemoved);
        rig.Source.Push(new AckMessage(new CommandAck(remove.CmdId, AckStatus.Err, reason)));
        Assert.False(card.DiscRemovedDone);
        Assert.True(card.ShowResult);
        Assert.Contains(reason, card.Result!.Text);
        Assert.True(card.DiscRemovedCommand.CanExecute(null));
    }

    [Fact]
    public async Task 알람_카드에서_DONE이면_맵_탭의_같은_처리_건도_잠긴다()
    {
        var rig = new Rig();
        var wafer = new WaferViewModel(new ListMes(ListMes.Disc(2, onLine: true, cycleId: Field1201.Cycle02)), rig.Commands, rig.Dialog, new ImmediateDispatcher());
        wafer.IsSelected = true;
        await wafer.ReloadAsync();
        wafer.Selected = wafer.Rows.Single();
        Assert.True(wafer.DiscRemovedCommand.CanExecute(null));

        var card = Card(rig, Field1201.R4PickFailed02);
        card.DiscRemovedCommand.Execute(null);
        Assert.False(wafer.DiscRemovedCommand.CanExecute(null));         // 알람 카드가 보내는 중 → 맵 탭도 잠금
        var remove = rig.Source.Sent.Single(c => c.Cmd == Cmds.DiscRemoved);
        rig.Source.Push(new AckMessage(new CommandAck(remove.CmdId, AckStatus.Done)));
        Assert.True(wafer.SelectedRemoved);
        Assert.False(wafer.DiscRemovedCommand.CanExecute(null));
    }

    [Fact]
    public async Task 맵_탭에서_DONE이면_알람_카드도_잠긴다()
    {
        var rig = new Rig();
        var card = Card(rig, Field1201.R4PickFailed02);
        var wafer = new WaferViewModel(new ListMes(ListMes.Disc(2, onLine: true, cycleId: Field1201.Cycle02)), rig.Commands, rig.Dialog, new ImmediateDispatcher());
        wafer.IsSelected = true;
        await wafer.ReloadAsync();
        wafer.Selected = wafer.Rows.Single();
        wafer.DiscRemovedCommand.Execute(null);
        var remove = rig.Source.Sent.Single(c => c.Cmd == Cmds.DiscRemoved);
        Assert.False(card.DiscRemovedCommand.CanExecute(null));
        rig.Source.Push(new AckMessage(new CommandAck(remove.CmdId, AckStatus.Done)));
        Assert.True(card.DiscRemovedDone);
        Assert.False(card.DiscRemovedCommand.CanExecute(null));
    }

    /// <summary>ACK 대기 시간을 짧게 둔 화면 묶음 (응답 없음 → 늦은 DONE 재현용).</summary>
    private static (StubSource Src, WpfHmi.Core.Store.LineStore Store, WpfHmi.Core.Store.CommandService Cmds, AlarmViewModel Page) ShortAck()
    {
        var src = new StubSource();
        var ui = new ImmediateDispatcher();
        var store = new WpfHmi.Core.Store.LineStore(src, ui);
        src.R1Link();
        var cmds = new WpfHmi.Core.Store.CommandService(src, store, ui, Microsoft.Extensions.Options.Options.Create(
            new WpfHmi.Core.Options.LineOptions { AckTimeoutSec = 0.1, DoneTimeoutSec = new() { ["Default"] = 60 }, Operator = "테스트" }));
        var page = new AlarmViewModel(store, cmds, new FakeDialog(true), new ListMes(), ui);
        return (src, store, cmds, page);
    }

    private static async Task Until(Func<bool> cond, double sec = 5)
    {
        var end = DateTime.UtcNow.AddSeconds(sec);
        while (!cond() && DateTime.UtcNow < end) await Task.Delay(20);
        Assert.True(cond(), "시간 안에 조건이 되지 않음");
    }

    [Fact]
    public async Task 응답_없음_뒤에_같은_번호의_DONE이_늦게_와도_잠긴다()
    {
        // #101 Codex 점검: ACK 대기 초과로 "응답 없음"이 먼저 끝나면 늦은 DONE이 결과 줄만 바꾸고 버튼은 다시 눌렸음
        var (src, _, cmds, page) = ShortAck();
        src.Push(WpfHmi.Core.Sources.Mqtt.LineMapper.Map("line/alarm", System.Text.Encoding.UTF8.GetBytes(Field1201.R4PickFailed02))!);
        var card = Assert.Single(page.Cards);
        card.DiscRemovedCommand.Execute(null);
        var remove = src.Sent.Single(c => c.Cmd == Cmds.DiscRemoved);
        await Until(() => card.Result!.Status == "응답 없음");
        Assert.True(card.DiscRemovedCommand.CanExecute(null));          // 응답 없음이면 다시 보낼 수 있음 (기존 그대로)

        src.Push(new AckMessage(new CommandAck(remove.CmdId, AckStatus.Done)));   // 늦은 DONE
        Assert.True(card.Result!.Done);
        Assert.True(card.DiscRemovedDone);
        Assert.False(card.DiscRemovedCommand.CanExecute(null));
        Assert.True(cmds.DiscRemovals.IsRemoved(WpfHmi.Core.Store.DiscRemovals.Key(Field1201.Cycle02, "-")));
    }

    [Fact]
    public async Task 결과_조회_답으로_늦게_DONE을_받아도_맵_탭까지_잠긴다()
    {
        var (src, _, cmds, page) = ShortAck();
        var wafer = new WaferViewModel(new ListMes(ListMes.Disc(2, onLine: true, cycleId: Field1201.Cycle02)), cmds, new FakeDialog(true), new ImmediateDispatcher());
        wafer.IsSelected = true;
        await wafer.ReloadAsync();
        wafer.Selected = wafer.Rows.Single();
        wafer.DiscRemovedCommand.Execute(null);
        var remove = src.Sent.Single(c => c.Cmd == Cmds.DiscRemoved);
        await Until(() => wafer.LastCommand!.Status == "응답 없음");
        Assert.True(wafer.DiscRemovedCommand.CanExecute(null));

        src.Push(new ResultMessage(new CommandResult(remove.CmdId, true, AckStatus.Done)));   // 조회 답 DONE
        Assert.True(wafer.SelectedRemoved);
        Assert.False(wafer.DiscRemovedCommand.CanExecute(null));
        src.Push(WpfHmi.Core.Sources.Mqtt.LineMapper.Map("line/alarm", System.Text.Encoding.UTF8.GetBytes(Field1201.R4PickFailed02))!);
        Assert.True(Assert.Single(page.Cards).DiscRemovedDone);           // 같은 cycleId 알람 카드도 잠김
    }

    [Fact]
    public async Task cycleId가_다른_원판은_따로다()
    {
        var rig = new Rig();
        var card = Card(rig, Field1201.R4PickFailed02);
        var wafer = new WaferViewModel(new ListMes(ListMes.Disc(2, onLine: true, cycleId: "다른-처리-건")), rig.Commands, rig.Dialog, new ImmediateDispatcher());
        wafer.IsSelected = true;
        await wafer.ReloadAsync();
        wafer.Selected = wafer.Rows.Single();
        card.DiscRemovedCommand.Execute(null);
        rig.Source.Push(new AckMessage(new CommandAck(rig.Source.Sent.Single(c => c.Cmd == Cmds.DiscRemoved).CmdId, AckStatus.Done)));
        Assert.False(wafer.SelectedRemoved);                             // 번호(#02)가 같아도 처리 건이 다르면 잠그지 않음
        Assert.True(wafer.DiscRemovedCommand.CanExecute(null));
    }
}
