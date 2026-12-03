using WpfHmi.App.ViewModels;
using WpfHmi.Core.Mes;
using WpfHmi.Core.Models;
using WpfHmi.Core.Sources;
using WpfHmi.Core.Store;

namespace WpfHmi.Tests;

/// <summary>
/// W21 (#87 점검): 맵 탭 "전체 로트" 보기에서 지난 로트의 미완료 원판에도 [원판 뺌]이 켜짐 → R1이 지금 추적 중인 원판만.
/// 12-01 실물: 11:06 R1이 11-30 로트 L-261130-182628의 #5를 아직 들고 있었고(MES in_line), 11:20에는 새 로트의 #15만 추적.
/// </summary>
public class DiscTrackedTests
{
    private const string Lot1130 = "L-261130-182628";
    private const string Lot1201 = "L-261201-111340";
    private const string Cycle15 = "74FC59742BFF4333BD49CDB937FEE2CA-1";

    private static async Task<(Rig Rig, WaferViewModel Wafer)> Open(params DiscRecord[] discs)
    {
        var rig = new Rig();
        var w = new WaferViewModel(new ListMes(discs), rig.Commands, rig.Dialog, new ImmediateDispatcher());
        w.IsSelected = true;
        await w.ReloadAsync();
        w.SelectedLot = w.Lots[0];                                         // 전체 로트
        await w.ReloadAsync();
        return (rig, w);
    }

    private static void Line(Rig rig, string lot, string discsJson)
    {
        rig.Source.Push(new StateMessage(new LineStateInfo(RunState.Alarm, ControlMode.Auto, "TRIAL25", 1, lot, 60)));
        rig.Json("line/discs", discsJson);
    }

    private static DiscRecord Old5() => ListMes.Disc(5, onLine: true, cycleId: "9B3C0A6D99DC4AF1AB1E08F7AEBD83FE-1", lot: Lot1130);
    private static DiscRecord New15() => ListMes.Disc(15, onLine: true, cycleId: Cycle15, lot: Lot1201);

    [Fact]
    public async Task 지난_로트의_미완료_원판은_R1이_추적하지_않으면_꺼지고_이유를_보인다()
    {
        var (rig, w) = await Open(Old5(), New15());
        Line(rig, Lot1201, """[{"disc": 15, "location": "ROBOT", "pos": 0, "result": "OK"}]""");   // 12-01 11:20:33

        w.Selected = w.Rows.Single(r => r.No == 5);
        Assert.False(w.DiscRemovedCommand.CanExecute(null));
        Assert.Equal(WaferViewModel.BlockedPrefix + DiscRemovals.NotTrackedText, w.RemoveBlockedText);

        w.Selected = w.Rows.Single(r => r.No == 15);
        Assert.True(w.DiscRemovedCommand.CanExecute(null));
    }

    [Fact]
    public async Task 번호가_같아도_로트가_다르면_추적_중이_아니다()
    {
        var (rig, w) = await Open(ListMes.Disc(15, onLine: true, cycleId: "old-15", lot: Lot1130), New15());
        Line(rig, Lot1201, """[{"disc": 15, "location": "STATION", "pos": 0, "result": "OK"}]""");
        w.Selected = w.Rows.Single(r => r.Lot == Lot1130);
        Assert.False(w.DiscRemovedCommand.CanExecute(null));
        w.Selected = w.Rows.Single(r => r.Lot == Lot1201);
        Assert.True(w.DiscRemovedCommand.CanExecute(null));
    }

    [Fact]
    public async Task 걸린_알람의_cycleId와_같으면_line_discs에_없어도_추적_중이다()
    {
        var (rig, w) = await Open(New15());
        Line(rig, Lot1201, "[]");                                          // R1이 원판 목록에서 뺐지만
        rig.Json("line/alarm", Field1201.R4Unhealthy15);                    // #15 알람은 걸려 있음
        w.Selected = w.Rows.Single();
        Assert.True(w.DiscRemovedCommand.CanExecute(null));
    }

    [Fact]
    public async Task 추적_정보를_모르면_막지_않는다()
    {
        var (rig, w) = await Open(Old5());
        w.Selected = w.Rows.Single();
        Assert.True(w.DiscRemovedCommand.CanExecute(null));               // line/discs·line/state 아직 없음

        Line(rig, Lot1201, "[]");
        Assert.False(w.DiscRemovedCommand.CanExecute(null));
        rig.Source.R1Link(false);                                          // R1 끊김 → 모름
        Assert.True(w.DiscRemovedCommand.CanExecute(null));
    }

    [Fact]
    public void 규칙()
    {
        var src = new StubSource();
        var store = new LineStore(src, new ImmediateDispatcher());
        src.R1Link();
        Assert.Null(DiscRemovals.TrackedByR1Of(store, 15, Lot1201, Cycle15));          // 아무것도 못 받음
        src.Push(new StateMessage(new LineStateInfo(RunState.Running, ControlMode.Auto, "R", 1, Lot1201, 0)));
        src.Push(new DiscsMessage([new DiscPosition(15, DiscLocation.MainBelt, 0.5, InspectResult.Ok)]));
        Assert.True(DiscRemovals.TrackedByR1Of(store, 15, Lot1201, Cycle15));
        Assert.True(DiscRemovals.TrackedByR1Of(store, 15, "-", null));                 // 로트 모름이면 번호만
        Assert.False(DiscRemovals.TrackedByR1Of(store, 15, Lot1130, "old"));
        Assert.False(DiscRemovals.TrackedByR1Of(store, 16, Lot1201, null));
    }
}
