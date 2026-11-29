using System.Text.Json;
using WpfHmi.Core.Models;
using WpfHmi.Core.Sources.Mqtt;

namespace WpfHmi.Tests;

/// <summary>
/// [복구 확인] (contracts/messages/README.md: restartRecovery가 있으면 CONFIRM_RESTART_RECOVERY + args.recoveryId).
/// 11-28 현장 시험 중 R1 "재시작 전 미완료 1건 · [복구 확인]을 누르세요" 운전 보류 대응.
/// </summary>
public class RecoveryConfirmTests
{
    private const string Recovery = """{"run":"IDLE","mode":"AUTO","recipe":"STD","recipeVersion":1,"lot":"L-001","uptimeSec":12,"nextLot":null,"runHold":true,"runHoldReason":"재시작 전 미완료 1건 · 원판의 위치를 현장에서 확인한 뒤 [복구 확인]을 누르세요.","drainCompleted":false,"restartRecovery":{"id":"recovery-01","unfinishedCount":1}}""";
    private const string Cleared = """{"run":"IDLE","mode":"AUTO","recipe":"STD","recipeVersion":1,"lot":"L-001","uptimeSec":13,"runHold":false,"restartRecovery":null}""";

    [Fact]
    public void restartRecovery가_있을_때만_버튼이_보인다()
    {
        var rig = new Rig(r1StateV2: true);
        Assert.False(rig.Main.ShowRecoveryConfirm);                     // 상태 받기 전
        rig.Json("line/state", Recovery);
        Assert.True(rig.Main.ShowRecoveryConfirm);
        Assert.True(rig.Main.ConfirmRecoveryCommand.CanExecute(null));
        rig.Json("line/state", Cleared);
        Assert.False(rig.Main.ShowRecoveryConfirm);
        Assert.False(rig.Main.ConfirmRecoveryCommand.CanExecute(null));
    }

    [Fact]
    public void R1StateV2가_꺼져_있거나_R1이_끊기면_숨김()
    {
        var off = new Rig(r1StateV2: false);
        off.Json("line/state", Recovery);
        Assert.False(off.Main.ShowRecoveryConfirm);

        var rig = new Rig(r1StateV2: true);
        rig.Json("line/state", Recovery);
        rig.Source.R1Link(false);
        Assert.False(rig.Main.ShowRecoveryConfirm);
    }

    [Fact]
    public void 확인창_아니오면_보내지_않는다()
    {
        var rig = new Rig(dialogAnswer: false, r1StateV2: true);
        rig.Json("line/state", Recovery);
        rig.Main.ConfirmRecoveryCommand.Execute(null);
        Assert.Equal(1, rig.Dialog.Asked);
        Assert.DoesNotContain(rig.Source.Sent, c => c.Cmd == Cmds.ConfirmRestartRecovery);
    }

    [Fact]
    public void 예면_받은_id를_recoveryId_문자열로_보낸다()
    {
        var rig = new Rig(r1StateV2: true);
        rig.Json("line/state", Recovery);
        rig.Main.ConfirmRecoveryCommand.Execute(null);

        var cmd = Assert.Single(rig.Source.Sent, c => c.Cmd == Cmds.ConfirmRestartRecovery);
        using var doc = JsonDocument.Parse(LineMapper.ToPayload(cmd));
        var root = doc.RootElement;
        Assert.Equal(cmd.CmdId, root.GetProperty("cmdId").GetString());
        Assert.False(string.IsNullOrEmpty(root.GetProperty("ts").GetString()));
        Assert.Equal("테스트", root.GetProperty("user").GetString());
        Assert.Equal("CONFIRM_RESTART_RECOVERY", root.GetProperty("cmd").GetString());
        var args = root.GetProperty("args");
        Assert.Equal(JsonValueKind.String, args.GetProperty("recoveryId").ValueKind);
        Assert.Equal("recovery-01", args.GetProperty("recoveryId").GetString());
        Assert.Single(args.EnumerateObject());
        Assert.False(rig.Main.ConfirmRecoveryCommand.CanExecute(null));    // 결과 기다리는 동안 두 번 누름 막음
    }

    [Fact]
    public void 결과_기다리는_중_다시_눌러도_한_번만_보낸다()
    {
        var rig = new Rig(r1StateV2: true);
        rig.Json("line/state", Recovery);
        rig.Main.ConfirmRecoveryCommand.Execute(null);
        rig.Main.ConfirmRecoveryCommand.Execute(null);
        rig.Main.ConfirmRecoveryCommand.Execute(null);
        Assert.Single(rig.Source.Sent, c => c.Cmd == Cmds.ConfirmRestartRecovery);
        Assert.Equal(1, rig.Dialog.Asked);                                  // 확인창도 한 번만
    }

    [Fact]
    public void ERR면_reason을_그대로_보이고_이벤트에_남긴다()
    {
        var rig = new Rig(r1StateV2: true);
        rig.Json("line/state", Recovery);
        rig.Main.ConfirmRecoveryCommand.Execute(null);
        var cmd = rig.Source.Sent.Last();

        rig.Source.Push(new AckMessage(new CommandAck(cmd.CmdId, AckStatus.Ack)));
        rig.Source.Push(new AckMessage(new CommandAck(cmd.CmdId, AckStatus.Err, "recoveryId가 현재 복구 건과 다릅니다")));

        Assert.Equal("복구 확인 · 거부: recoveryId가 현재 복구 건과 다릅니다", rig.Main.LastCommand!.Text);
        Assert.Contains(rig.Store.Events, e => e.Text.Contains("recoveryId가 현재 복구 건과 다릅니다") && e.Tone == Tone.Warn);
        Assert.Contains(rig.Store.Events, e => e.Text.StartsWith("복구 확인 보냄"));
        Assert.True(rig.Main.ConfirmRecoveryCommand.CanExecute(null));     // 거부 뒤 다시 누를 수 있음
    }

    [Fact]
    public void DONE이면_완료로_보이고_이벤트에_남긴다()
    {
        var rig = new Rig(r1StateV2: true);
        rig.Json("line/state", Recovery);
        rig.Main.ConfirmRecoveryCommand.Execute(null);
        var cmd = rig.Source.Sent.Last();
        rig.Source.Push(new AckMessage(new CommandAck(cmd.CmdId, AckStatus.Done)));
        Assert.Equal("복구 확인 · 완료", rig.Main.LastCommand!.Text);
        Assert.Contains(rig.Store.Events, e => e.Text.StartsWith("복구 확인 · 완료"));
        Assert.DoesNotContain(rig.Source.Sent, c => c.Cmd == Cmds.Run);   // 운전 시작은 따로 RUN
    }
}
