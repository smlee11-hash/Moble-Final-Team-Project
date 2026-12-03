using Microsoft.Extensions.Options;
using WpfHmi.App.ViewModels;
using WpfHmi.Core.Mes;
using WpfHmi.Core.Mes.Http;
using WpfHmi.Core.Models;
using WpfHmi.Core.Options;
using WpfHmi.Core.Sources;
using WpfHmi.Core.Store;

namespace WpfHmi.Tests;

/// <summary>
/// W9: 로트 RUN 중인데 "진행 중 로트 없음" — 12-01 실물 mes/kpi 응답(MesSamples/kpi_1201_run.json, 11:20:55 녹화 원문)과
/// line/state(run ALARM·IDLE, lot 유지)로 재현. MES 응답은 같은 로트를 RUN으로 줬고, WPF가 운전 상태(RUN 계열)만 허용한 것이 원인.
/// </summary>
public class KpiLotMatchTests : KpiFieldBase
{
    [Theory]
    [InlineData(RunState.Alarm)]     // 12-01 11:20:55 — R4_UNHEALTHY 알람 중, MES 로트 RUN
    [InlineData(RunState.Idle)]      // 12-01 11:28:19 — R1 재시작 뒤 대기, lot 유지
    [InlineData(RunState.Running)]
    public async Task W9_실물_로트가_RUN이면_알람_대기_중에도_진행_중_로트_없음이_아니다(RunState run)
    {
        var svc = new LiveKpiService(Http(RealRun()), new ImmediateDispatcher(),
            Options.Create(new MesOptions { TimeoutSec = 3, KpiPollSec = 5 }), () => Now);
        var (src, main) = Main(svc);
        State(src, run, Lot1201);
        await svc.RefreshAsync();
        Assert.DoesNotContain("진행 중 로트 없음", main.KpiNote);
        Assert.Contains(Lot1201, main.KpiNote);
        Assert.Equal("18", Tiles(main)["OEE"]);                            // oee 0.1762 → 18 %
        Assert.Equal("100.0", Tiles(main)["수율"]);
    }

    [Fact]
    public async Task W9_라인_로트가_비면_진행_중_로트_없음()
    {
        var svc = new LiveKpiService(Http(RealRun()), new ImmediateDispatcher(),
            Options.Create(new MesOptions { TimeoutSec = 3, KpiPollSec = 5 }), () => Now);
        var (src, main) = Main(svc);
        State(src, RunState.Idle, "");                                     // 12-01 11:15:08 — 착수 전 lot ""
        await svc.RefreshAsync();
        Assert.Contains("진행 중 로트 없음", main.KpiNote);
    }

}

/// <summary>KPI 시험 공용: 12-01 실물 응답 MES·운전 화면 묶음.</summary>
public abstract class KpiFieldBase
{
    private protected static readonly DateTime Now = new(2026, 12, 1, 11, 21, 0);
    private protected const string Lot1201 = "L-261201-111340";

    private protected static HttpMesClient Http(StubMes mes)
        => new(Options.Create(new MesOptions { Mode = "http", TimeoutSec = 3 }), new MesStatus(isHttp: true, "http://127.0.0.1:5000"),
            handler: mes, clock: () => Now);

    private protected static StubMes RealRun() => new StubMes().On("/api/kpi", "kpi_1201_run.json").On("/api/holds", "holds.json").On("/api/lots", "lots.json");

    private protected static (StubSource Src, MainViewModel Main) Main(LiveKpiService kpi)
    {
        var src = new StubSource();
        var ui = new ImmediateDispatcher();
        var store = new LineStore(src, ui);
        src.R1Link();
        var cmds = new CommandService(src, store, ui, Options.Create(new LineOptions { Operator = "테스트" }));
        return (src, new MainViewModel(store, cmds, new FakeDialog(true), liveKpi: kpi));
    }

    private protected static void State(StubSource src, RunState run, string? lot)
        => src.Push(new StateMessage(new LineStateInfo(run, ControlMode.Auto, "TRIAL25", 1, lot, 60)));

    private protected static Dictionary<string, string> Tiles(MainViewModel m) => m.Kpis.ToDictionary(k => k.Label, k => k.Value);
}
