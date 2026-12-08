using Microsoft.Extensions.Options;
using WpfHmi.App.ViewModels;
using WpfHmi.Core.Models;
using WpfHmi.Core.Options;
using WpfHmi.Core.Sources;
using WpfHmi.Core.Store;

namespace WpfHmi.Tests;

/// <summary>
/// W2 (11-30 A10·1-2·1-4): 진행 중 로트 있음 + 다음 로트 없음은 "보류"가 아님, 운전 조작 맨 위 "지금 할 일" 한 줄,
/// [착수] 아래 "MES 예약 로트 … 를 장비에 적용".
/// </summary>
public class NextActionTests
{
    private sealed record Rig(StubSource Source, LineStore Store, MainViewModel Main)
    {
        public void Json(string topic, string json)
            => Source.Push(WpfHmi.Core.Sources.Mqtt.LineMapper.Map(topic, System.Text.Encoding.UTF8.GetBytes(json))!);
    }

    private static Rig Make(bool r1 = true)
    {
        var src = new StubSource();
        var ui = new ImmediateDispatcher();
        var store = new LineStore(src, ui);
        if (r1) src.R1Link();
        var opts = Options.Create(new LineOptions { Mode = "fake", Operator = "테스트", R1StateV2 = true });
        var cmds = new CommandService(src, store, ui, opts);
        var lot = new StartLotService(src, store, cmds, ui, opts);
        return new Rig(src, store, new MainViewModel(store, cmds, new FakeDialog(true), null, lot, opts));
    }

    private static string State(string run, string lot, string? next, bool allowed, string? reason = null, string extra = "")
        => $$"""{"run":"{{run}}","mode":"AUTO","recipe":"기본","recipeVersion":1,"lot":"{{lot}}","nextLot":{{(next is null ? "null" : $"\"{next}\"")}},"uptimeSec":0,"startLotAllowed":{{(allowed ? "true" : "false")}}{{(reason is null ? "" : $",\"startLotBlockReason\":\"{reason}\"")}}{{extra}}}""";

    // ---------- 보류 문구 구분 ----------

    [Fact]
    public void 진행_중_로트가_있고_다음_로트가_없으면_보류가_아니다()
    {
        var rig = Make();
        rig.Json("line/state", State("RUNNING", "L-261130-180738", null, false, "MES에서 다음 로트를 예약해 주세요."));
        Assert.Equal(DisplayText.LotInProgressNoNext, rig.Main.StartLotText);
        Assert.DoesNotContain("보류", rig.Main.StartLotText);
        Assert.Equal(Tone.Neutral, rig.Main.StartLotTone);
    }

    [Fact]
    public void 로트가_없으면_다음_로트_예약_필요_다음_로트가_있는데_막히면_그대로_보류()
    {
        var rig = Make();
        rig.Json("line/state", State("IDLE", "", null, false, "MES에서 다음 로트를 예약해 주세요."));
        Assert.Equal(DisplayText.NextLotNeeded, rig.Main.StartLotText);     // W20: 예전 "착수 보류 · MES에서 …"(노랑)
        Assert.Equal(Tone.Neutral, rig.Main.StartLotTone);

        rig.Json("line/state", State("IDLE", "L-1", "L-2", false, "기존 원판을 모두 처리하고 벨트가 멈춘 뒤 착수하세요."));
        Assert.StartsWith("착수 보류 · 기존 원판", rig.Main.StartLotText);
    }

    [Fact]
    public void 착수_아래_한_줄은_예약_로트를_장비에_적용()
    {
        var rig = Make();
        rig.Json("line/state", State("IDLE", "L-1", "L-261130-182628", true));
        Assert.Equal("MES 예약 로트 L-261130-182628 를 장비에 적용", rig.Main.StartLotHint);
        rig.Json("line/state", State("IDLE", "L-1", null, false));
        Assert.StartsWith("MES 예약 로트 없음", rig.Main.StartLotHint);
    }

    // ---------- 지금 할 일 ----------

    [Fact]
    public void R1_미연결이면_연결_확인()
    {
        var rig = Make(r1: false);
        Assert.StartsWith("라인 컨트롤러(R1) 연결 확인", rig.Main.NextActionText);
        Assert.Equal(Tone.Warn, rig.Main.NextActionTone);
    }

    [Fact]
    public void IDLE에_예약_로트가_있고_착수_가능하면_착수()
    {
        var rig = Make();
        rig.Json("line/state", State("IDLE", "L-1", "L-2", true));
        Assert.Equal("[착수]로 MES 예약 로트 L-2 적용", rig.Main.NextActionText);
    }

    [Fact]
    public void 운전_중이면_로트와_함께_운전_중()
    {
        var rig = Make();
        rig.Json("line/state", State("RUNNING", "L-1", null, false));
        Assert.Equal("운전 중 · 로트 L-1", rig.Main.NextActionText);
        Assert.Equal(Tone.Ok, rig.Main.NextActionTone);
    }

    [Fact]
    public void 알람이_오면_알람_처리가_먼저고_확인되면_원인_처리()
    {
        var rig = Make();
        rig.Json("line/state", State("RUNNING", "L-1", null, false));
        rig.Json("line/alarm", """[{"alarmId":"a1","code":"PICK_FAIL","level":"ALARM","ts":"2026-11-30T09:00:00+09:00","title":"집기 실패","detail":"","acknowledged":false}]""");
        Assert.StartsWith("알람 처리", rig.Main.NextActionText);
        Assert.Equal(Tone.Alarm, rig.Main.NextActionTone);
        rig.Json("line/alarm", """[{"alarmId":"a1","code":"PICK_FAIL","level":"ALARM","ts":"2026-11-30T09:00:00+09:00","title":"집기 실패","detail":"","acknowledged":true}]""");
        Assert.StartsWith("알람 원인 처리", rig.Main.NextActionText);
        rig.Json("line/alarm", "[]");
        Assert.Equal("운전 중 · 로트 L-1", rig.Main.NextActionText);
    }

    [Fact]
    public void 복구_확인_대기면_복구_확인()
    {
        var rig = Make();
        rig.Json("line/state", State("IDLE", "L-1", null, false, extra: ""","restartRecovery":{"id":"rec-1","unfinishedCount":2}"""));
        Assert.StartsWith("[복구 확인]", rig.Main.NextActionText);
    }

    [Theory]
    [InlineData(false, true, "MQTT 연결 확인")]
    [InlineData(true, null, "라인 컨트롤러(R1) 연결 확인")]
    public void 연결이_먼저(bool online, bool? r1, string start)
        => Assert.StartsWith(start, NextAction.Of(online, r1, null, [], false, false, false, "", false).Text);

    [Fact]
    public void 정지에_로트만_있고_운전_가능하면_운전_가능()
    {
        var s = new LineStateInfo(RunState.Idle, ControlMode.Auto, "R", 1, "L-1", 0);
        Assert.Equal("운전 가능 · [운전] (로트 L-1)", NextAction.Of(true, true, s, [], true, false, false, "", true).Text);
        Assert.Equal("MES 웹에서 다음 로트 예약", NextAction.Of(true, true, s with { Lot = null }, [], true, false, false, "", false).Text);
    }

    [Fact]
    public void 수동_모드와_비상정지()
    {
        var s = new LineStateInfo(RunState.Idle, ControlMode.Manual, "R", 1, "L-1", 0);
        Assert.StartsWith("수동 모드", NextAction.Of(true, true, s, [], true, false, false, "", false).Text);
        Assert.StartsWith("소프트웨어 운전 정지", NextAction.Of(true, true, s with { Run = RunState.EStop }, [], true, false, false, "", false).Text);
    }
}
