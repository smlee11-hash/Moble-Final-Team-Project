using Microsoft.Extensions.Options;
using WpfHmi.App.ViewModels;
using WpfHmi.Core.Models;
using WpfHmi.Core.Options;
using WpfHmi.Core.Sources;
using WpfHmi.Core.Store;

namespace WpfHmi.Tests;

/// <summary>
/// #87 점검 1: R1 line/state runHold:true면 "지금 할 일"이 "운전 가능" 대신 보류 사유(노랑), [운전] 잠금 + 이유.
/// 본문은 11-30 실물 R1 로그(기획/받은자료/2026-11-30/r1-2026-11-30.log) 그대로.
/// </summary>
public class RunHoldTests
{
    /// <summary>2026-11-30T18:06:19.7987137+09:00 (로그 6425행) runHoldReason: 활성 로트 L-261128-183024 레시피 확인 중 · R2 미적용 · R3 미적용 · R5 미적용</summary>
    private const string At180619 = """{"run":"IDLE","mode":"AUTO","recipe":"TRIAL25","recipeVersion":1,"lot":"L-261128-183024","uptimeSec":201,"nextLot":null,"runHold":true,"runHoldReason":"활성 로트 L-261128-183024 레시피 확인 중 · R2 미적용 · R3 미적용 · R5 미적용","mesStorage":{"pendingCount":0,"conflictCount":0,"delayed":false,"capacityWarning":false,"feedHold":false},"drainCompleted":false,"startLotAllowed":false,"startLotBlockReason":"MES에서 다음 로트를 예약해 주세요."}""";

    /// <summary>2026-11-30T18:06:47.37619+09:00 (로그 6671행) runHoldReason: 활성 로트 L-261130-180641 레시피 확인 중 · R2 불일치 · R3 불일치 · R5 불일치</summary>
    private const string At180647 = """{"run":"IDLE","mode":"AUTO","recipe":"TRIAL25","recipeVersion":1,"lot":"L-261130-180641","uptimeSec":228,"nextLot":null,"runHold":true,"runHoldReason":"활성 로트 L-261130-180641 레시피 확인 중 · R2 불일치 · R3 불일치 · R5 불일치","mesStorage":{"pendingCount":0,"conflictCount":0,"delayed":false,"capacityWarning":false,"feedHold":false},"drainCompleted":false,"startLotAllowed":false,"startLotBlockReason":"MES에서 다음 로트를 예약해 주세요."}""";

    /// <summary>2026-11-30T18:14:43.8334183+09:00 (로그 10632행) runHoldReason: 활성 로트 L-261130-181102 레시피 확인 중 · R2 불일치 · R3 불일치 · R5 불일치 · CAM3 픽업 받침과 보조 벨트의 비움 신호를 확인하세요.</summary>
    private const string At181443 = """{"run":"IDLE","mode":"AUTO","recipe":"TRIAL25","recipeVersion":1,"lot":"L-261130-181102","uptimeSec":18,"nextLot":null,"runHold":true,"runHoldReason":"활성 로트 L-261130-181102 레시피 확인 중 · R2 불일치 · R3 불일치 · R5 불일치 · CAM3 픽업 받침과 보조 벨트의 비움 신호를 확인하세요.","mesStorage":{"pendingCount":0,"conflictCount":0,"delayed":false,"capacityWarning":false,"feedHold":false},"drainCompleted":false,"startLotAllowed":false,"startLotBlockReason":"MES에서 다음 로트를 예약해 주세요."}""";

    private sealed record Rig(StubSource Source, MainViewModel Main)
    {
        public void State(string json)
            => Source.Push(WpfHmi.Core.Sources.Mqtt.LineMapper.Map("line/state", System.Text.Encoding.UTF8.GetBytes(json))!);
    }

    private static Rig Make(bool v2 = true)
    {
        var src = new StubSource();
        var ui = new ImmediateDispatcher();
        var store = new LineStore(src, ui);
        src.R1Link();
        var opts = Options.Create(new LineOptions { Mode = "mqtt", Operator = "테스트", R1StateV2 = v2, StartLotEnabled = true });
        var cmds = new CommandService(src, store, ui, opts);
        var lot = new StartLotService(src, store, cmds, ui, opts);
        return new Rig(src, new MainViewModel(store, cmds, new FakeDialog(true), null, lot, opts));
    }

    [Theory]
    [InlineData(nameof(At180619), "레시피 확인 중 · R2 미적용")]
    [InlineData(nameof(At180647), "R2 불일치")]
    [InlineData(nameof(At181443), "CAM3 픽업 받침과 보조 벨트의 비움 신호")]
    public void 실물_보류_상태에서는_운전_가능이_아니라_보류_사유(string which, string part)
    {
        var json = which switch { nameof(At180619) => At180619, nameof(At180647) => At180647, _ => At181443 };
        var rig = Make();
        rig.State(json);
        Assert.DoesNotContain("운전 가능", rig.Main.NextActionText);
        Assert.StartsWith("운전 보류 · ", rig.Main.NextActionText);
        Assert.Contains(part, rig.Main.NextActionText);
        Assert.Equal(Tone.Warn, rig.Main.NextActionTone);
        Assert.False(rig.Main.StartRunCommand.CanExecute(null));          // [운전] 잠금
        Assert.StartsWith("[운전] 잠금 · 운전 보류 · ", rig.Main.RunBlockedText);
        Assert.Contains(part, rig.Main.RunBlockedText);
    }

    [Fact]
    public void 보류가_풀리면_운전_가능()
    {
        var rig = Make();
        rig.State(At181443);
        rig.State(At181443.Replace("\"runHold\":true", "\"runHold\":false"));
        Assert.StartsWith("운전 가능", rig.Main.NextActionText);
        Assert.True(rig.Main.StartRunCommand.CanExecute(null));
        Assert.Equal("", rig.Main.RunBlockedText);
    }

    [Fact]
    public void R1StateV2_꺼짐이면_지금_조건_그대로()
    {
        var rig = Make(v2: false);
        rig.State(At181443);
        Assert.True(rig.Main.StartRunCommand.CanExecute(null));
        Assert.Equal("", rig.Main.RunBlockedText);
    }

    [Fact]
    public void 사유에_보류가_있으면_보류를_두_번_쓰지_않는다()
    {
        // 18:06:47.26 실물: "새 로트의 장비 적용과 MES 활성화가 확인될 때까지 운전을 보류합니다. …"
        const string reason = "새 로트의 장비 적용과 MES 활성화가 확인될 때까지 운전을 보류합니다. MES 활성화 결과를 기다리고 있습니다.";
        Assert.Equal(reason, DisplayText.RunHoldText(reason));
        Assert.Equal("운전 보류 · R2 불일치", DisplayText.RunHoldText("R2 불일치"));
        Assert.Equal("운전 보류 · 사유 미확인", DisplayText.RunHoldText(null));
        Assert.Equal("착수 보류 · 다른 로트의 착수를 확인 중입니다.", DisplayText.StartLotBlocked("다른 로트의 착수를 확인 중입니다."));
        var s = new LineStateInfo(RunState.Idle, ControlMode.Auto, "R", 1, "L-1", 0, "L-2");
        var text = NextAction.Of(true, true, s, [], true, false, false, DisplayText.StartLotBlocked("다른 로트의 착수를 확인 중입니다."), false).Text;
        Assert.Equal("착수 보류 · 다른 로트의 착수를 확인 중입니다.", text);   // "착수 대기 · 착수 보류 · …" 아님
    }
}
