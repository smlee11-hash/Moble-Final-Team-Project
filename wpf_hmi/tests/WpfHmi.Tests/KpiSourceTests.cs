using System.Net;
using Microsoft.Extensions.Options;
using WpfHmi.App.Infrastructure;
using WpfHmi.App.ViewModels;
using WpfHmi.Core.Mes;
using WpfHmi.Core.Mes.Http;
using WpfHmi.Core.Models;
using WpfHmi.Core.Options;
using WpfHmi.Core.Sources;
using WpfHmi.Core.Store;

namespace WpfHmi.Tests;

/// <summary>
/// W8: OEE·수율은 MES /api/kpi 한 곳만, 값 없으면 0 %가 아니라 "— 데이터 없음". 운전 탭과 통계 탭이 같은 값.
/// 입력은 12-01 실물 mes/kpi 응답(MesSamples/kpi_1201_run.json, 11:20:55 녹화 원문).
/// </summary>
public class KpiSourceTests : KpiFieldBase
{
    [Fact]
    public async Task W8_운전_탭과_통계_탭의_OEE가_같은_MES_값이다()
    {
        var mes = RealRun();
        var client = Http(mes);
        var svc = new LiveKpiService(client, new ImmediateDispatcher(),
            Options.Create(new MesOptions { TimeoutSec = 3, KpiPollSec = 5 }), () => Now);
        var (src, main) = MainVm(svc);
        State(src, RunState.Alarm, Lot1201);
        await svc.RefreshAsync();

        var stats = new StatsViewModel(client, Options.Create(new UiOptions()));
        await stats.ReloadAsync();
        Assert.Equal(Tiles(main)["OEE"], stats.OeeText);                   // 둘 다 18
        Assert.Equal("%", stats.OeeUnit);
        Assert.Equal(["88 %", "20 %", "100 %"], stats.OeeParts.Select(p => p.ValueText));
        Assert.All(mes.Asked.Where(a => a.Contains("kpi")), a => Assert.StartsWith("/api/kpi", a));   // 출처는 /api/kpi 한 곳
    }

    [Fact]
    public async Task W8_MES가_OEE를_안_주면_0이_아니라_데이터_없음()
    {
        var mes = new StubMes().On("/api/holds", "holds.json").On("/api/lots", "lots.json");
        mes.Routes["/api/kpi"] = (HttpStatusCode.OK,
            """{"lot":{"id":16,"lot_no":"L-261201-111340","status":"RUN","planned_qty":20,"recipe":"TRIAL25 v1","started_at":"2026-12-01T11:13:40","elapsed_s":1},"counts":{"fed":0,"inspected":0,"ok":0,"ng":0,"unknown":0},"yield":null,"uph":null,"generated_at":"2026-12-01T11:13:41"}""");
        var client = Http(mes);
        var k = await client.GetKpiAsync();
        Assert.Equal((null, null, null, null), (k.OeePct, k.AvailPct, k.PerfPct, k.QualPct));

        var stats = new StatsViewModel(client, Options.Create(new UiOptions()));
        await stats.ReloadAsync();
        Assert.Equal(StatsViewModel.NoDataMark, stats.OeeText);
        Assert.Equal(StatsViewModel.NoDataText, stats.OeeUnit);
        Assert.All(stats.OeeParts, p => Assert.Equal("— 데이터 없음", p.ValueText));
        Assert.True(stats.HasEquipNote);                                   // 설비 시간도 기록 없음

        var live = await client.GetLiveKpiAsync();
        Assert.Null(live.OeePct);                                          // 운전 탭도 "미확인" (0 아님)
    }

    [Fact]
    public async Task W8_가짜_MES도_운전_탭과_통계_탭이_같은_출처이고_지표가_없으면_데이터_없음()
    {
        var src = new StubSource();
        var fake = new FakeMesClient(src);
        src.Push(new StateMessage(new LineStateInfo(RunState.Running, ControlMode.Auto, "WAFER-8MM", 3, "L-FAKE-01", 10)));
        var report = await fake.GetKpiAsync();
        Assert.Null(report.OeePct);                                        // 가짜 라인 지표를 아직 못 받음 → 0 아님

        src.Push(new CountersMessage(new LineCounters(5, 4, 1, 0, 80, 3, 71, 92, 81, 95)));
        report = await fake.GetKpiAsync();
        var live = await fake.GetLiveKpiAsync();
        Assert.Equal(71, report.OeePct);
        Assert.Equal(report.OeePct, live.OeePct);
    }
}
