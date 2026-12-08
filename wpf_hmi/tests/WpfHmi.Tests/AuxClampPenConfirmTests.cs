using WpfHmi.App.ViewModels;
using WpfHmi.Core.Models;
using WpfHmi.Core.Sources;

namespace WpfHmi.Tests;

/// <summary>
/// R7-26 (R1-35): 작업자 펜 확인 경로. R1 line_controller/Application/IntegratedAuxClamp.cs —
/// R5가 준비되지 않아도 최신 STATE?의 activeCmdId:null 등 조건이면 AUX_CLAMP_PEN_CONFIRM_REQUIRED →
/// 작업자가 펜·막대 주변을 확인하고 CONFIRM_AUX_CLAMP_OPEN { alarmId, penParkConfirmed:"true" } →
/// 열린 뒤 AUX_CLAMP_REMOVAL_REQUIRED → [원판 뺌] (DISC_REMOVED { cycleId, alarmId }).
/// 자동 펜 확인 경로(OPEN_REQUIRED → 열림 → 조건 없음)는 기존 동작 그대로.
/// </summary>
public class AuxClampPenConfirmTests
{
    private const string Cycle = "C0FFEE00C0FFEE00C0FFEE00C0FFEE00-1";
    private const string AlarmState = """{"run":"ALARM","mode":"AUTO","recipe":"TRIAL25","recipeVersion":1,"lot":"L-261207-100000","uptimeSec":12}""";

    /// <summary>R1 ReadClampRecoveryBlock 문구 원문.</summary>
    private const string PenReason = "펜이 올라가 대기 중이고 막대 주변이 비었는지 현장에서 확인하세요.";
    private const string OpenReason = "막대 주변을 확인한 뒤 [복구 확인]에서 열기를 승인하세요.";
    private const string PendingReason = "고정부 열기 결과를 확인하고 있습니다.";
    private const string RemovalReason = "고정부 열림을 확인했습니다. 해당 원판을 꺼낸 뒤 [원판 뺌]을 누르세요.";

    private static string Clamp(string alarmId, string? code, string reason = "", string cycleId = Cycle)
    {
        var reasons = code is null ? "" : $$""","clearBlockReasons":[{"code":"{{code}}","reason":"{{reason}}"}]""";
        return $$"""[{"alarmId":"{{alarmId}}","code":"AUX_CLAMP_UNCONFIRMED","level":"ALARM","ts":"2026-12-07T10:00:00+09:00","title":"NG 고정부 위치 확인 필요","detail":"마킹 오류","disc":7,"acknowledged":true,"cycleId":"{{cycleId}}"{{reasons}}}]""";
    }

    private static string Pen(string id = "A-1") => Clamp(id, AuxClampCodes.PenConfirmRequired, PenReason);
    private static string OpenReq(string id = "A-1") => Clamp(id, AuxClampCodes.OpenRequired, OpenReason);
    private static string Pending(string id = "A-1") => Clamp(id, AuxClampCodes.RecoveryPending, PendingReason);
    private static string Removal(string id = "A-1") => Clamp(id, AuxClampCodes.RemovalRequired, RemovalReason);

    private static Rig Open(bool answer = true)
    {
        var rig = new Rig(dialogAnswer: answer);
        rig.Json("line/state", AlarmState);
        return rig;
    }

    private static IEnumerable<LineCommand> ClampCmds(Rig rig) => rig.Source.Sent.Where(c => c.Cmd == Cmds.ConfirmAuxClampOpen);
    private static IEnumerable<LineCommand> Removed(Rig rig) => rig.Source.Sent.Where(c => c.Cmd == Cmds.DiscRemoved);
    private static AlarmCardViewModel Card(Rig rig) => Assert.Single(rig.AlarmPage.Cards);

    // ---------- 재현 (수정 전 실패) ----------

    [Fact]
    public void 펜_확인_필요면_복구_확인이_켜진다()
    {
        var rig = Open();
        rig.Json("line/alarm", Pen());
        Assert.True(rig.Main.ConfirmRecoveryCommand.CanExecute(null));
    }

    [Fact]
    public void 펜_확인_필요면_원판_뺌은_잠긴다()
    {
        var rig = Open();
        rig.Json("line/alarm", Pen());
        Assert.False(Card(rig).DiscRemovedCommand.CanExecute(null));
    }

    // ---------- [복구 확인] · 확인창 ----------

    [Fact]
    public void 열기_조건_경로는_alarmId만_보낸다()
    {
        var rig = Open();
        rig.Json("line/alarm", OpenReq());
        rig.Main.ConfirmRecoveryCommand.Execute(null);
        var cmd = Assert.Single(ClampCmds(rig));
        Assert.Equal(new Dictionary<string, string> { ["alarmId"] = "A-1" }, cmd.Args);
        Assert.Equal(DisplayText.AuxClampConfirmMessage, rig.Dialog.LastMessage);
    }

    [Fact]
    public void 펜_확인_경로는_세_가지를_묻고_penParkConfirmed를_같이_보낸다()
    {
        var rig = Open();
        rig.Json("line/alarm", Pen());
        rig.Main.ConfirmRecoveryCommand.Execute(null);
        Assert.Equal(DisplayText.AuxClampPenConfirmTitle, rig.Dialog.LastTitle);
        var msg = rig.Dialog.LastMessage!;
        Assert.Contains("플로터가 멈췄고", msg);
        Assert.Contains("펜이 올라가 대기 위치", msg);
        Assert.Contains("손", msg);
        Assert.Contains("물건", msg);
        Assert.Contains("[예]를 누르면 고정부 막대가 바로 움직입니다", msg);
        var cmd = Assert.Single(ClampCmds(rig));
        Assert.Equal(new Dictionary<string, string> { ["alarmId"] = "A-1", ["penParkConfirmed"] = "true" }, cmd.Args);
    }

    [Fact]
    public void 펜_확인창에서_아니오면_보내지_않는다()
    {
        var rig = Open(answer: false);
        rig.Json("line/alarm", Pen());
        rig.Main.ConfirmRecoveryCommand.Execute(null);
        Assert.Equal(1, rig.Dialog.Asked);
        Assert.Empty(rig.Source.Sent);
        Assert.True(rig.Main.ConfirmRecoveryCommand.CanExecute(null));
    }

    [Fact]
    public void 펜_확인창이_열린_동안_같은_알람이_열기_조건으로_바뀌면_예를_버린다()
    {
        var rig = Open();
        rig.Json("line/alarm", Pen());
        rig.Dialog.During = () => rig.Json("line/alarm", OpenReq());
        rig.Main.ConfirmRecoveryCommand.Execute(null);
        Assert.Empty(ClampCmds(rig));
        Assert.Equal(DisplayText.AuxClampChangedText, rig.Main.ClampStatusText);

        rig.Dialog.During = null;                                       // 다시 누르면 지금 조건(열기 조건)대로 alarmId만
        rig.Main.ConfirmRecoveryCommand.Execute(null);
        Assert.Equal(new Dictionary<string, string> { ["alarmId"] = "A-1" }, Assert.Single(ClampCmds(rig)).Args);
    }

    [Fact]
    public void 펜_확인창이_열린_동안_R1이_끊기면_보내지_않는다()
    {
        var rig = Open();
        rig.Json("line/alarm", Pen());
        rig.Dialog.During = () => rig.Source.R1Link(false);
        rig.Main.ConfirmRecoveryCommand.Execute(null);
        Assert.Empty(ClampCmds(rig));
    }

    [Fact]
    public void DONE으로_끝난_알람은_다시_승인하지_않고_새_알람ID면_다시_승인한다()
    {
        var rig = Open();
        rig.Json("line/alarm", Pen());
        rig.Main.ConfirmRecoveryCommand.Execute(null);
        var first = Assert.Single(ClampCmds(rig));
        rig.Source.Push(new AckMessage(new CommandAck(first.CmdId, AckStatus.Done)));
        rig.Json("line/alarm", Pen());                                  // 같은 alarmId로 다시 와도
        Assert.False(rig.Main.ConfirmRecoveryCommand.CanExecute(null));

        rig.Json("line/alarm", Pen("A-2"));                             // R1: 이전 확인 만료 → 새 alarmId
        Assert.True(rig.Main.ConfirmRecoveryCommand.CanExecute(null));
        Assert.False(Card(rig).DiscRemovedCommand.CanExecute(null));
        rig.Main.ConfirmRecoveryCommand.Execute(null);
        var second = ClampCmds(rig).Last();
        Assert.Equal(new Dictionary<string, string> { ["alarmId"] = "A-2", ["penParkConfirmed"] = "true" }, second.Args);
    }

    // ---------- [원판 뺌] 잠금 ----------

    [Fact]
    public void 펜_확인_경로_열기_진행_중에는_원판_뺌이_잠긴다()
    {
        var rig = Open();
        rig.Json("line/alarm", Pen());
        rig.Main.ConfirmRecoveryCommand.Execute(null);
        var cmd = Assert.Single(ClampCmds(rig));
        Assert.False(Card(rig).DiscRemovedCommand.CanExecute(null));    // 승인 결과 대기 (알람은 아직 펜 확인)

        rig.Source.Push(new AckMessage(new CommandAck(cmd.CmdId, AckStatus.Ack)));
        rig.Json("line/alarm", Pending());                              // R1 여는 중
        Assert.False(Card(rig).DiscRemovedCommand.CanExecute(null));
        Assert.False(rig.Main.ConfirmRecoveryCommand.CanExecute(null));

        rig.Source.Push(new AckMessage(new CommandAck(cmd.CmdId, AckStatus.Done)));
        rig.Json("line/alarm", Clamp("A-1", null));                     // 조건 없음 → 그래도 제거 조건을 받기 전엔 잠금
        Assert.False(Card(rig).DiscRemovedCommand.CanExecute(null));

        rig.Json("line/alarm", Removal());
        Assert.True(Card(rig).DiscRemovedCommand.CanExecute(null));
    }

    [Fact]
    public void 제거_조건이면_복구_확인은_꺼지고_R1_안내_원문이_보이고_원판_뺌은_alarmId와_cycleId를_보낸다()
    {
        var rig = Open();
        rig.Json("line/alarm", Pen());
        rig.Json("line/alarm", Removal());
        Assert.True(rig.Main.ShowRecoveryConfirm);
        Assert.False(rig.Main.ConfirmRecoveryCommand.CanExecute(null));
        var card = Card(rig);
        Assert.Equal([RemovalReason], card.RemainingReasons);
        Assert.True(card.DiscRemovedCommand.CanExecute(null));

        card.DiscRemovedCommand.Execute(null);
        var sent = Assert.Single(Removed(rig));
        Assert.Equal(Cycle, sent.Args!["cycleId"]);
        Assert.Equal("A-1", sent.Args!["alarmId"]);
    }

    [Fact]
    public void 제거_조건을_처음부터_받아도_원판_뺌이_켜진다()
    {
        var rig = Open();
        rig.Json("line/alarm", Removal());
        Assert.True(Card(rig).DiscRemovedCommand.CanExecute(null));
    }

    [Theory]
    [InlineData("pen")]
    [InlineData("pending")]
    [InlineData("cycle")]
    [InlineData("link")]
    public void 제거_확인창이_열린_동안_조건이_바뀌면_보내지_않는다(string change)
    {
        var rig = Open();
        rig.Json("line/alarm", Pen());
        rig.Json("line/alarm", Removal());
        var card = Card(rig);
        rig.Dialog.During = change switch
        {
            "pen" => () => rig.Json("line/alarm", Pen()),
            "pending" => () => rig.Json("line/alarm", Pending()),
            "cycle" => () => rig.Json("line/alarm", Clamp("A-1", AuxClampCodes.RemovalRequired, RemovalReason, cycleId: "OTHER-2")),
            _ => () => { rig.Source.R1Link(false); rig.Source.R1Link(true); rig.Json("line/alarm", Removal()); },
        };
        card.DiscRemovedCommand.Execute(null);
        Assert.Empty(Removed(rig));
        Assert.Equal(AlarmCardViewModel.AlarmChangedText, card.StaleText);
    }

    [Fact]
    public void 자동_펜_확인_경로는_기존대로_열기_진행_중에도_원판_뺌이_켜져_있다()
    {
        var rig = Open();
        rig.Json("line/alarm", OpenReq());
        Assert.True(Card(rig).DiscRemovedCommand.CanExecute(null));
        rig.Main.ConfirmRecoveryCommand.Execute(null);
        var cmd = Assert.Single(ClampCmds(rig));
        rig.Json("line/alarm", Pending());
        Assert.True(Card(rig).DiscRemovedCommand.CanExecute(null));
        rig.Source.Push(new AckMessage(new CommandAck(cmd.CmdId, AckStatus.Done)));
        rig.Json("line/alarm", Clamp("A-1", null));
        Assert.True(Card(rig).DiscRemovedCommand.CanExecute(null));
        Card(rig).DiscRemovedCommand.Execute(null);
        Assert.Single(Removed(rig));
    }

    // ---------- #145 Codex 리뷰: 잠금 기준 = 작업자 펜 승인을 보낸 기록 ----------

    [Fact]
    public void A_펜_승인을_보낸_뒤_같은_알람이_열기_조건_진행_중으로_바뀌어도_제거_조건_전엔_잠금()
    {
        var rig = Open();
        rig.Json("line/alarm", Pen());
        rig.Main.ConfirmRecoveryCommand.Execute(null);
        Assert.Equal("true", Assert.Single(ClampCmds(rig)).Args!["penParkConfirmed"]);
        rig.Json("line/alarm", OpenReq());
        Assert.False(Card(rig).DiscRemovedCommand.CanExecute(null));
        rig.Json("line/alarm", Pending());
        Assert.False(Card(rig).DiscRemovedCommand.CanExecute(null));
        rig.Json("line/alarm", Removal());
        Assert.True(Card(rig).DiscRemovedCommand.CanExecute(null));
    }

    [Fact]
    public void B_열기_조건에서_연_제거_창이_열린_동안_펜_확인으로_바뀌면_보내지_않는다()
    {
        var rig = Open();
        rig.Json("line/alarm", OpenReq());
        var card = Card(rig);
        rig.Dialog.During = () => rig.Json("line/alarm", Pen());
        card.DiscRemovedCommand.Execute(null);
        Assert.Empty(Removed(rig));
        Assert.Equal(AlarmCardViewModel.AlarmChangedText, card.StaleText);
    }

    [Fact]
    public void C_펜_승인이_거부된_뒤_자동_경로로_다시_승인해_완료되면_풀린다()
    {
        var rig = Open();
        rig.Json("line/alarm", Pen());
        rig.Main.ConfirmRecoveryCommand.Execute(null);
        var pen = Assert.Single(ClampCmds(rig));
        rig.Source.Push(new AckMessage(new CommandAck(pen.CmdId, AckStatus.Err, "R2의 고정부 상태를 확인하지 못했습니다.")));
        rig.Json("line/alarm", OpenReq());
        Assert.True(Card(rig).DiscRemovedCommand.CanExecute(null));      // R7-31: 펜 승인은 ERR로 확정 → 펜 기록으로 잠그지 않음 (자동 경로 규칙)
        rig.Main.ConfirmRecoveryCommand.Execute(null);
        var auto = ClampCmds(rig).Last();
        Assert.Equal(new Dictionary<string, string> { ["alarmId"] = "A-1" }, auto.Args);
        rig.Json("line/alarm", Pending());
        rig.Source.Push(new AckMessage(new CommandAck(auto.CmdId, AckStatus.Done)));
        rig.Json("line/alarm", Clamp("A-1", null));
        Assert.True(Card(rig).DiscRemovedCommand.CanExecute(null));
    }

    [Fact]
    public void D_펜_승인_기록은_연결이_끊겼다_다시_붙으면_버린다()
    {
        var rig = Open();
        rig.Json("line/alarm", Pen());
        rig.Main.ConfirmRecoveryCommand.Execute(null);
        rig.Json("line/alarm", Pending());
        Assert.False(Card(rig).DiscRemovedCommand.CanExecute(null));
        rig.Source.R1Link(false);
        rig.Source.R1Link(true);
        rig.Json("line/alarm", Pending());
        Assert.True(Card(rig).DiscRemovedCommand.CanExecute(null));      // 기록 없음 → 기존(자동 경로) 규칙, R1이 다시 확인
    }

    [Fact]
    public void 펜_확인에서_자동_경로로_바뀌면_자동_경로_규칙을_따른다()
    {
        var rig = Open();
        rig.Json("line/alarm", Pen());
        Assert.False(Card(rig).DiscRemovedCommand.CanExecute(null));
        rig.Json("line/alarm", OpenReq());                               // R5 준비·펜 대기 확인 → 자동 경로
        Assert.True(Card(rig).DiscRemovedCommand.CanExecute(null));
        rig.Json("line/alarm", Pending());
        Assert.True(Card(rig).DiscRemovedCommand.CanExecute(null));
    }
}
