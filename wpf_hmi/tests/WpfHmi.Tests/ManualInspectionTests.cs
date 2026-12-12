using WpfHmi.App.ViewModels;
using WpfHmi.Core.Models;
using WpfHmi.Core.Sources;

namespace WpfHmi.Tests;

/// <summary>
/// ④ 수동 점검 — 팀장 결정(12-07) + R1 #147(2cc299c) 규격
/// (docs/협의/2026-11-24_수동점검/회신_R1_2026-12-07.md, line_controller/Application/IntegratedManualDevices.cs).
/// "고정부·보조 벨트" 카드 4버튼, 게이트·목적지 버튼 없음, 그리퍼·펜은 목표값(OPEN/CLOSED·UP/DOWN)을 명시.
/// 고정부 위치를 모르면 [고정부 닫기]는 확인창(기본 [아니요]). DONE.result의 clampState·pointVerified 표시.
/// </summary>
public class ManualInspectionTests
{
    private static Rig Manual(bool answer = true)
    {
        var rig = new Rig(dialogAnswer: answer);
        rig.State(RunState.Paused, ControlMode.Manual);
        return rig;
    }

    private static LineCommand Last(Rig rig) => rig.Source.Sent[^1];

    private static string Done(string cmdId, string result) => "{\"cmdId\":\"" + cmdId + "\",\"status\":\"DONE\",\"result\":" + result + "}";

    // ---------- 버튼 목록 ----------

    [Fact]
    public void 게이트와_보조_벨트_목적지_버튼은_목록에_없다()
    {
        Assert.DoesNotContain(ManualActions.All, a => a.Device == "gate");
        Assert.DoesNotContain(ManualActions.All, a => a.Device == "auxbelt" && a.Action is "toMark" or "toBin");
    }

    [Theory]
    [InlineData("clampOpen", "고정부 열기")]
    [InlineData("clampClose", "고정부 닫기")]
    [InlineData("run", "보조 벨트 운전")]
    [InlineData("stop", "보조 벨트 정지")]
    public void 고정부_보조_벨트_카드는_네_버튼이다(string action, string label)
    {
        Assert.Contains(ManualActions.All, a => a.Device == "auxbelt" && a.Action == action && a.Label == label);
        Assert.Equal(4, ManualActions.All.Count(a => a.Device == "auxbelt"));
    }

    [Fact]
    public void 명령_기록은_네_카드뿐이고_CAM1_시험과_AGV_기록이_없다()
    {
        var rig = Manual();
        Assert.Equal(["clamp", "feeder", "plotter", "robot"], rig.Manual.Logs.Keys.Order());
    }

    [Theory]
    [InlineData("auxbelt:clampOpen", "auxbelt", "clampOpen")]
    [InlineData("auxbelt:run", "auxbelt", "run")]
    [InlineData("auxbelt:stop", "auxbelt", "stop")]
    [InlineData("feeder:push", "feeder", "push")]
    [InlineData("feeder:retract", "feeder", "retract")]
    [InlineData("robot:home", "robot", "home")]
    [InlineData("plotter:home", "plotter", "home")]
    [InlineData("plotter:park", "plotter", "park")]
    [InlineData("plotter:testDot", "plotter", "testDot")]
    public void 값이_없는_동작은_device_action만_보낸다(string param, string device, string action)
    {
        var rig = Manual();
        rig.Manual.DoCommand.Execute(param);
        var cmd = Last(rig);
        Assert.Equal(Cmds.Manual, cmd.Cmd);
        Assert.Equal(new Dictionary<string, string> { ["device"] = device, ["action"] = action }, cmd.Args);
    }

    [Theory]
    [InlineData("robot:gripper:OPEN", "robot", "gripper", "OPEN")]
    [InlineData("robot:gripper:CLOSED", "robot", "gripper", "CLOSED")]
    [InlineData("plotter:pen:UP", "plotter", "pen", "UP")]
    [InlineData("plotter:pen:DOWN", "plotter", "pen", "DOWN")]
    public void 그리퍼와_펜은_목표값을_명시해_보낸다(string param, string device, string action, string value)
    {
        var rig = Manual();
        rig.Manual.DoCommand.Execute(param);
        var cmd = Last(rig);
        Assert.Equal(new Dictionary<string, string> { ["device"] = device, ["action"] = action, ["value"] = value }, cmd.Args);
    }

    [Fact]
    public void 고정부_명령_기록은_고정부_카드에_남는다()
    {
        var rig = Manual();
        rig.Manual.DoCommand.Execute("auxbelt:clampOpen");
        Assert.Single(rig.Manual.Logs["clamp"]);
        Assert.False(rig.Manual.Logs.ContainsKey("gate"));
    }

    // ---------- 고정부 위치 미확인 → [고정부 닫기] 확인창 ----------

    [Fact]
    public void 고정부_위치를_모르면_닫기는_확인창을_띄우고_아니요면_보내지_않는다()
    {
        var rig = Manual(answer: false);
        rig.Manual.DoCommand.Execute("auxbelt:clampClose");
        Assert.Equal(1, rig.Dialog.Asked);
        Assert.Contains("고정부 위치 미확인", rig.Dialog.LastMessage);
        Assert.Contains("막대 주변 확인 후 닫기", rig.Dialog.LastMessage);
        Assert.Empty(rig.Source.Sent);
    }

    [Fact]
    public void 고정부_위치를_모를_때_예를_누르면_닫기를_보낸다()
    {
        var rig = Manual(answer: true);
        rig.Manual.DoCommand.Execute("auxbelt:clampClose");
        Assert.Equal(new Dictionary<string, string> { ["device"] = "auxbelt", ["action"] = "clampClose" }, Last(rig).Args);
    }

    [Fact]
    public void 고정부_열기는_위치를_몰라도_확인창_없이_보낸다()
    {
        var rig = Manual(answer: false);
        rig.Manual.DoCommand.Execute("auxbelt:clampOpen");
        Assert.Equal(0, rig.Dialog.Asked);
        Assert.Single(rig.Source.Sent);
    }

    [Fact]
    public void 열기_완료로_위치를_알아도_닫기는_매번_확인창을_띄운다()
    {
        // #154 Codex 점검: 위치 추정으로 확인창을 생략하지 않음
        var rig = Manual(answer: false);
        rig.Json("line/alarm", "[]");
        rig.Manual.DoCommand.Execute("auxbelt:clampOpen");
        var open = Last(rig);
        rig.Json("line/cmd/ack", Done(open.CmdId, """{"clampState":"OPEN","clampBasis":"ESTIMATED"}"""));
        Assert.Contains("OPEN", rig.Manual.ClampText);
        rig.Manual.DoCommand.Execute("auxbelt:clampClose");
        Assert.Equal(1, rig.Dialog.Asked);
        Assert.Contains("막대 주변", rig.Dialog.LastMessage);
        Assert.Equal("clampOpen", Last(rig).Args!["action"]);   // [아니요] → 안 보냄
    }

    // ---------- #154 Codex 점검 재현 ----------

    [Fact]
    public void 재현A_재연결_뒤_이전_연결의_열기_DONE은_현재_위치로_쓰지_않는다()
    {
        var rig = Manual(answer: false);
        rig.Json("line/alarm", "[]");
        rig.Manual.DoCommand.Execute("auxbelt:clampOpen");
        var open = Last(rig);
        rig.Source.R1Link(false);
        rig.Source.R1Link();
        rig.Json("line/cmd/result", "{\"cmdId\":\"" + open.CmdId + "\",\"found\":true,\"status\":\"DONE\",\"result\":{\"clampState\":\"OPEN\",\"clampBasis\":\"ESTIMATED\"}}");
        Assert.Contains("OPEN", Assert.Single(rig.Manual.Logs["clamp"]).Text);   // 명령 이력에는 반영
        Assert.Contains("미확인", rig.Manual.ClampText);
        rig.Manual.DoCommand.Execute("auxbelt:clampClose");
        Assert.Equal(1, rig.Dialog.Asked);
        Assert.DoesNotContain(rig.Source.Sent, c => c.Args?["action"] == "clampClose");
    }

    [Fact]
    public void 재현B_닫기_확인창이_열린_동안_R1이_끊겼다_붙으면_보내지_않고_안내한다()
    {
        var rig = Manual(answer: true);
        rig.Dialog.During = () => { rig.Source.R1Link(false); rig.Source.R1Link(); };
        rig.Manual.DoCommand.Execute("auxbelt:clampClose");
        Assert.Empty(rig.Source.Sent);
        Assert.Contains("보내지 않음", rig.Manual.NoticeText);
    }

    [Fact]
    public void 닫기_확인창이_열린_동안_자동_모드로_바뀌면_보내지_않는다()
    {
        var rig = Manual(answer: true);
        rig.Dialog.During = () => rig.State(RunState.Paused, ControlMode.Auto);
        rig.Manual.DoCommand.Execute("auxbelt:clampClose");
        Assert.Empty(rig.Source.Sent);
        Assert.Contains("보내지 않음", rig.Manual.NoticeText);
    }

    [Fact]
    public void 닫기_확인창이_열린_동안_소프트웨어_정지가_걸리면_보내지_않는다()
    {
        var rig = Manual(answer: true);
        rig.Dialog.During = () => rig.State(RunState.EStop, ControlMode.Manual);
        rig.Manual.DoCommand.Execute("auxbelt:clampClose");
        Assert.Empty(rig.Source.Sent);
    }

    [Fact]
    public void 고정부_알람이_오면_위치는_다시_미확인이다()
    {
        var rig = Manual(answer: false);
        rig.Json("line/alarm", "[]");
        rig.Manual.DoCommand.Execute("auxbelt:clampOpen");
        rig.Json("line/cmd/ack", Done(Last(rig).CmdId, """{"clampState":"OPEN","clampBasis":"ESTIMATED"}"""));
        rig.Json("line/alarm", """[{"alarmId":"A-1","code":"AUX_CLAMP_UNCONFIRMED","level":"ALARM","ts":"2026-12-08T10:00:00+09:00","title":"NG 고정부 위치 확인 필요","detail":"","disc":7}]""");
        Assert.Contains("미확인", rig.Manual.ClampText);
        rig.Manual.DoCommand.Execute("auxbelt:clampClose");
        Assert.Equal(1, rig.Dialog.Asked);
    }

    [Fact]
    public void 연결이_끊기면_고정부_위치는_미확인이다()
    {
        var rig = Manual(answer: false);
        rig.Json("line/alarm", "[]");
        rig.Manual.DoCommand.Execute("auxbelt:clampClose");   // 미확인 → 아니요 → 안 보냄
        rig.Manual.DoCommand.Execute("auxbelt:clampOpen");
        rig.Json("line/cmd/ack", Done(Last(rig).CmdId, """{"clampState":"OPEN","clampBasis":"ESTIMATED"}"""));
        rig.Source.SetConnection(ConnectionState.Disconnected);
        Assert.Contains("미확인", rig.Manual.ClampText);
    }

    // ---------- DONE.result 표시 · ERR 사유 그대로 ----------

    [Theory]
    [InlineData("true", "점 확인됨")]
    [InlineData("false", "점 확인 실패")]
    [InlineData("null", "점 판정 불가")]
    public void 시험_점_결과_pointVerified를_기록에_보인다(string value, string text)
    {
        var rig = Manual();
        rig.Manual.DoCommand.Execute("plotter:testDot");
        rig.Json("line/cmd/ack", Done(Last(rig).CmdId, """{"pointVerified":""" + value + """}"""));
        Assert.Contains(text, Assert.Single(rig.Manual.Logs["plotter"]).Text);
    }

    [Fact]
    public void 주_벨트_속도_미지원_ERR은_사유를_그대로_보인다()
    {
        const string reason = "현재 R2 펌웨어는 주 벨트 수동 속도 변경을 지원하지 않습니다.";   // R1 #147 H-019 회신 원문
        var rig = Manual();
        rig.Manual.BeltSpeedInput = "25";
        rig.Manual.ApplySpeedCommand.Execute(null);
        rig.Json("line/cmd/ack", $$"""{"cmdId":"{{Last(rig).CmdId}}","status":"ERR","reason":"{{reason}}"}""");
        Assert.EndsWith(reason, Assert.Single(rig.Manual.Logs["feeder"]).Text);
    }

    [Fact]
    public void 결과_조회_답의_result도_반영한다()
    {
        var rig = Manual();
        rig.Manual.DoCommand.Execute("plotter:testDot");
        rig.Json("line/cmd/result", "{\"cmdId\":\"" + Last(rig).CmdId + "\",\"found\":true,\"status\":\"DONE\",\"result\":{\"pointVerified\":true}}");
        Assert.Contains("점 확인됨", Assert.Single(rig.Manual.Logs["plotter"]).Text);
    }
}
