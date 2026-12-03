using WpfHmi.App.ViewModels;
using WpfHmi.Core.Models;
using WpfHmi.Core.Sources;
using WpfHmi.Core.Store;

namespace WpfHmi.Tests;

/// <summary>
/// W23 (R7-17): [원판 뺌](맵 탭·알람 카드)을 누를 수 없는 상태면 꺼짐 + 이유 한 줄.
/// 입력은 12-01 실물 R1 로그의 line/equip 원문 — 거부 문구가 나오던 그 시각의 값.
/// </summary>
public class DiscRemoveGateTests
{
    // 12-01 R1이 보낸 line/equip 원문
    private const string RobotDown = """{"state": "DOWN", "sub": "■ R4 로봇 또는 CAM3 상태가 정상으로 확인되지 않았습니다."}""";   // 11:20:58~ #15
    private const string RobotTransfer = """{"state": "RUN", "sub": "이송 작업 중"}""";                                          // 18:12:41 #02 PICK_OK 직후
    private const string RobotStandby = """{"state": "IDLE", "sub": "이송 대기"}""";                                             // 11:25:03 #15 · 16:33:30 #17 · 18:12:42 #02
    private const string BeltOn = """{"state": "RUN", "sub": "펄스 출력 켜짐"}""";                                               // 16:33:28 보조 벨트
    private const string BeltOff = """{"state": "IDLE", "sub": "펄스 출력 꺼짐"}""";                                             // 16:34:13 · 18:12:41
    private const string FeederPush = """{"state": "RUN", "sub": "밀대 출력 켜짐"}""";                                           // 18:14:49

    private static AlarmCardViewModel Card(Rig rig, string alarmJson)
    {
        rig.Json("line/alarm", alarmJson);
        return Assert.Single(rig.AlarmPage.Cards);
    }

    private static void Equip(Rig rig, string key, string json) => rig.Json("line/equip/" + key, json);

    [Fact]
    public void 오전_15_로봇_DOWN이면_꺼지고_로봇_대기가_아니라는_이유를_보인다()
    {
        // 11:22:17 [원판 뺌] → R1 거부 "벨트·공급기 정지, 로봇 대기와 펜 대기 위치를 확인하세요."
        var rig = new Rig();
        Equip(rig, "robot", RobotDown);
        Equip(rig, "mainbelt", BeltOff);
        var card = Card(rig, Field1201.R4Unhealthy15);
        Assert.True(card.HasDiscRemoved);
        Assert.False(card.DiscRemovedCommand.CanExecute(null));
        Assert.Equal("지금 누를 수 없음: 로봇이 대기 상태가 아님 (R4 로봇 또는 CAM3 상태가 정상으로 확인되지 않았습니다.) — 로봇을 대기 자세로 돌린 뒤",
            card.DiscRemovedBlockedText);
        card.DiscRemovedCommand.Execute(null);
        Assert.DoesNotContain(rig.Source.Sent, c => c.Cmd == Cmds.DiscRemoved);

        Equip(rig, "robot", RobotStandby);                                 // 11:25:03 R4 대기 복귀 → 다시 켜짐
        Assert.True(card.DiscRemovedCommand.CanExecute(null));
        Assert.False(card.HasDiscRemovedBlocked);
    }

    [Fact]
    public void 오전_15_로봇이_대기면_켜지고_R1의_이송_결과_거부는_그대로_보인다()
    {
        // 11:25:15 로봇 "이송 대기"·벨트 꺼짐 → WPF는 막을 근거가 없음 → 보내고 R1 거부 문구를 그대로
        var rig = new Rig();
        Equip(rig, "robot", RobotStandby);
        Equip(rig, "mainbelt", BeltOff);
        var card = Card(rig, Field1201.R4Unhealthy15);
        Assert.True(card.DiscRemovedCommand.CanExecute(null));
        card.DiscRemovedCommand.Execute(null);
        var sent = rig.Source.Sent.Single(c => c.Cmd == Cmds.DiscRemoved);
        rig.Source.Push(new AckMessage(new CommandAck(sent.CmdId, AckStatus.Err, Field1201.RejectTransfer)));
        Assert.Contains(Field1201.RejectTransfer, card.Result!.Text);
    }

    [Fact]
    public void 오후_17_보조_벨트가_도는_동안은_꺼지고_멈추면_켜진다()
    {
        var rig = new Rig();
        Equip(rig, "robot", RobotStandby);
        Equip(rig, "auxbelt", BeltOn);                                     // 16:33:28 AUX_RUN
        var card = Card(rig, Field1201.R1Fault17);
        Assert.False(card.DiscRemovedCommand.CanExecute(null));
        Assert.Equal("지금 누를 수 없음: 보조 벨트 동작 중 — 멈춘 뒤", card.DiscRemovedBlockedText);

        Equip(rig, "auxbelt", BeltOff);                                    // 16:34:13 알람과 함께 정지
        Assert.True(card.DiscRemovedCommand.CanExecute(null));             // 16:35:33 실물은 R1이 "이송 결과…"로 거부 (R1 판정)
    }

    [Fact]
    public void 오후_02_이송_작업_중이면_꺼지고_결과가_온_뒤_대기면_DONE까지_간다()
    {
        var rig = new Rig();
        Equip(rig, "robot", RobotTransfer);                                // 18:12:41 PICK_OK 보낸 직후
        Equip(rig, "mainbelt", BeltOff);
        var card = Card(rig, Field1201.R4PickFailed02);
        Assert.False(card.DiscRemovedCommand.CanExecute(null));
        Assert.Equal("지금 누를 수 없음: 로봇 이송 중 (이송 작업 중) — 이송 결과를 기다리는 중", card.DiscRemovedBlockedText);

        Equip(rig, "robot", RobotStandby);                                 // 18:12:42 집기 실패 결과 뒤 대기
        Assert.True(card.DiscRemovedCommand.CanExecute(null));
        card.DiscRemovedCommand.Execute(null);                             // 18:14:08
        var sent = rig.Source.Sent.Single(c => c.Cmd == Cmds.DiscRemoved);
        rig.Source.Push(new AckMessage(new CommandAck(sent.CmdId, AckStatus.Done)));
        Assert.True(card.DiscRemovedDone);
        Assert.False(card.HasDiscRemovedBlocked);                          // 끝난 뒤에는 이유 줄 대신 "제거 확인됨"만
    }

    [Fact]
    public void 공급기_밀대나_주_벨트가_돌면_꺼진다()
    {
        var rig = new Rig();
        Equip(rig, "robot", RobotStandby);
        Equip(rig, "mainbelt", BeltOn);
        Equip(rig, "feeder", FeederPush);
        var card = Card(rig, Field1201.R1Fault17);
        Assert.Equal("지금 누를 수 없음: 주 벨트·공급기 동작 중 — 멈춘 뒤", card.DiscRemovedBlockedText);
        Assert.False(card.DiscRemovedCommand.CanExecute(null));
    }

    [Fact]
    public void 한_건으로_확인할_수_없다는_거부가_나던_재전송은_DONE_잠금으로_막힌다()
    {
        // 11-28: 이미 지운 원판을 또 눌러 "한 건으로 확인할 수 없습니다"가 성공을 덮음 → DONE 뒤 잠금(W1·W18)
        var rig = new Rig();
        Equip(rig, "robot", RobotStandby);
        var card = Card(rig, Field1201.R4PickFailed02);
        card.DiscRemovedCommand.Execute(null);
        rig.Source.Push(new AckMessage(new CommandAck(rig.Source.Sent.Single(c => c.Cmd == Cmds.DiscRemoved).CmdId, AckStatus.Done)));
        Assert.False(card.DiscRemovedCommand.CanExecute(null));
        card.DiscRemovedCommand.Execute(null);
        Assert.Single(rig.Source.Sent, c => c.Cmd == Cmds.DiscRemoved);
    }

    [Fact]
    public void 상태를_아직_못_받았으면_막지_않는다()
    {
        var rig = new Rig();                                               // line/equip 한 번도 안 옴 = 상태 미확인
        var card = Card(rig, Field1201.R1Fault17);
        Assert.True(card.DiscRemovedCommand.CanExecute(null));
        Assert.False(card.HasDiscRemovedBlocked);
    }

    [Fact]
    public void R1이_끊기거나_MQTT가_끊기면_예전_로봇_상태로_막지_않는다()
    {
        var rig = new Rig();
        Equip(rig, "robot", RobotDown);
        var card = Card(rig, Field1201.R4Unhealthy15);
        Assert.False(card.DiscRemovedCommand.CanExecute(null));
        rig.Source.R1Link(false);
        Assert.Null(DiscRemovals.BlockReasonOf(rig.Store));                // 예전 로봇 DOWN으로는 막지 않음 (W23)
        Assert.False(card.HasDiscRemovedBlocked);
        Assert.True(card.HasLinkLock);                                     // 대신 R1 끊김 잠금 (R7-12)

        var rig2 = new Rig();
        Equip(rig2, "robot", RobotDown);
        rig2.Source.SetConnection(ConnectionState.Disconnected);
        Assert.Null(DiscRemovals.BlockReasonOf(rig2.Store));
    }

    [Fact]
    public async Task 맵_탭도_같은_기준으로_꺼지고_이유를_보인다()
    {
        var rig = new Rig();
        var wafer = new WaferViewModel(new ListMes(ListMes.Disc(15, onLine: true, cycleId: "74FC59742BFF4333BD49CDB937FEE2CA-1")),
            rig.Commands, rig.Dialog, new ImmediateDispatcher());
        wafer.IsSelected = true;
        await wafer.ReloadAsync();
        wafer.Selected = wafer.Rows.Single();
        Assert.True(wafer.DiscRemovedCommand.CanExecute(null));

        Equip(rig, "robot", RobotDown);                                    // 11:20:58
        Assert.False(wafer.DiscRemovedCommand.CanExecute(null));
        Assert.StartsWith(WaferViewModel.BlockedPrefix + "로봇이 대기 상태가 아님", wafer.RemoveBlockedText);

        Equip(rig, "robot", RobotStandby);
        Assert.True(wafer.DiscRemovedCommand.CanExecute(null));
        Assert.False(wafer.HasRemoveBlocked);
    }

    [Fact]
    public void 가짜_라인도_받침_도착_실패_알람이면_주_벨트가_멈춰_원판_뺌을_보낼_수_있다()
    {
        // 가짜 라인은 예전에 알람 중에도 주 벨트를 "운전"으로 보내 W23 잠금이 풀리지 않았음 → 실물 R1처럼 알람이면 주 벨트 정지
        var rig = new Rig();
        var line = new WpfHmi.Core.Fake.FakeLine(Pipe.Quiet());
        Pipe.Run(line, rig.Source, 30);
        Assert.Equal(EquipState.Run, rig.Store.Equip["mainbelt"].State);   // 운전 중
        foreach (var m in line.Inject("STATION_ARRIVE_FAIL")) rig.Source.Push(m);
        var t = 0.0;
        while (!rig.AlarmPage.Cards.Any(c => c.Alarm.Code == "STATION_ARRIVE_FAIL") && t < 60) { Pipe.Run(line, rig.Source, 1); t++; }
        Pipe.Run(line, rig.Source, 15);                                    // 로봇·보조 벨트의 진행 중 작업이 끝날 때까지
        var card = rig.AlarmPage.Cards.Single(c => c.Alarm.Code == "STATION_ARRIVE_FAIL");
        Assert.Equal(EquipState.Idle, rig.Store.Equip["mainbelt"].State);
        Assert.True(card.HasDiscRemoved);
        Assert.True(card.DiscRemovedCommand.CanExecute(null), card.DiscRemovedBlockedText);
    }

    [Fact]
    public async Task 끝난_원판에는_로봇_잠금_대신_끝난_원판_이유를_보인다()
    {
        var rig = new Rig();
        Equip(rig, "robot", RobotDown);
        var wafer = new WaferViewModel(new ListMes(ListMes.Disc(3, onLine: false)), rig.Commands, rig.Dialog, new ImmediateDispatcher());
        wafer.IsSelected = true;
        await wafer.ReloadAsync();
        wafer.Selected = wafer.Rows.Single();
        Assert.False(wafer.DiscRemovedCommand.CanExecute(null));
        // W12 뒤: 로봇 잠금 이유(W23)는 안 보이고, 끝난 원판이라는 이유만
        Assert.Equal(WaferViewModel.BlockedPrefix + WaferViewModel.FinishedDiscText, wafer.RemoveBlockedText);
    }
}
