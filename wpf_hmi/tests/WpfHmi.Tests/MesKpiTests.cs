using System.Net;
using Microsoft.Extensions.Options;
using WpfHmi.App.Infrastructure;
using WpfHmi.App.ViewModels;
using WpfHmi.Core.Mes;
using WpfHmi.Core.Mes.Http;
using WpfHmi.Core.Models;
using WpfHmi.Core.Options;

namespace WpfHmi.Tests;

/// <summary>
/// W-8 8-2: ⑤ 통계·OEE를 R6 MES /api/kpi로. 응답은 MES 실제 응답 (11-18 이 PC):
/// 로트 1(AUTO, 30장, 끝남) · 로트 2(15장, 끝남) · 로트 3(진행 중, 0장). holds는 MES 기본 설정(자동 보류 끔)이라 빈 배열.
/// </summary>
public class MesKpiTests
{
    private static readonly DateTime Now = new(2026, 11, 18, 14, 0, 0);

    /// <summary>MES KpiCalc.Compute가 로트가 하나도 없을 때 돌려주는 모양 (mes/src/WaferMes/Services/KpiCalc.cs).</summary>
    private const string NoLotKpi = """{"lot":null,"counts":{},"oee":{},"generated_at":"2026-11-18T14:00:00"}""";

    private static StubMes Lots3() => new StubMes()
        .On("/api/lots", "lots3.json")
        .On("/api/kpi", "kpi_run_empty.json")
        .On("/api/kpi?lot=2", "kpi_lot2.json")
        .On("/api/holds", "holds.json");

    private static (HttpMesClient Client, MesStatus Status) Make(StubMes mes)
    {
        var status = new MesStatus(isHttp: true, "http://127.0.0.1:5000");
        return (new HttpMesClient(Options.Create(new MesOptions { Mode = "http" }), status, handler: mes, clock: () => Now), status);
    }

    private static StatsViewModel Vm(IMesClient mes) => new(mes, Options.Create(new UiOptions()));

    [Fact]
    public async Task 로트_목록은_MES_순서_그대로_진행_중이_표시된다()
    {
        var (client, _) = Make(Lots3());
        var lots = await client.GetLotsAsync();
        Assert.Equal(["3", "2", "1"], lots.Select(l => l.Key));
        Assert.True(lots[0].Running);
        var l2 = lots[1];
        Assert.Equal(("L-261118-135637", "STD v1", false, 15, 8), (l2.LotNo, l2.Recipe, l2.Running, l2.Inspected, l2.Ok));
        Assert.Equal(new DateTime(2026, 11, 18, 13, 56, 37), l2.StartedAt);
        Assert.Equal(new DateTime(2026, 11, 18, 13, 57, 50), l2.EndedAt);
    }

    [Fact]
    public async Task 지난_로트_KPI는_MES_계산값_그대로()
    {
        var mes = Lots3();
        var (client, _) = Make(mes);
        var k = await client.GetKpiAsync("2");
        Assert.Contains("/api/kpi?lot=2", mes.Asked);

        Assert.Equal("L-261118-135637", k.Lot!.LotNo);
        Assert.Equal(new DateTime(2026, 11, 18, 13, 57, 50), k.Lot.EndedAt);         // /api/lots에서
        Assert.Equal((15, 8, 7, 0), (k.Inspected, k.Ok, k.Ng, k.Unknown));
        Assert.Equal((31.2, 58.5, 100.0, 53.3), (k.OeePct, k.AvailPct, k.PerfPct, k.QualPct));
        Assert.Equal([(DieState.Open, 5), (DieState.Bridge, 3), (DieState.MissingPad, 3)], k.Defects.Select(d => (d.Kind, d.Count)));
        Assert.Equal([3, 4, 3, 1], new[] { "D1", "D2", "D3", "D4" }.Select(d => k.DefectsByDie[d]));

        // 구간 수율: 1분 칸 (13:56 OK 6·NG 5, 13:57 OK 2·NG 2)
        Assert.Equal(60, k.BucketSec);
        Assert.Equal([(11, 54.5), (4, 50.0)], k.YieldBuckets.Select(b => (b.Inspected, b.YieldPct)));

        // 설비 시간: 로트 전체 73 s, MES 대시보드 순서. 정비(SCHEDULED_DOWN)는 대기 쪽
        Assert.True(k.EquipWholeLot);
        Assert.Equal(73, k.EquipWindowSec);
        Assert.Equal(["line", "feeder", "inspect", "robot", "marking", "agv", "gate"], k.EquipTimes.Select(e => e.Key));
        var line = k.EquipTimes[0];
        Assert.Equal(("라인", 43.0, 27.0, 3.0), (line.Name, line.RunSec, line.IdleSec, line.DownSec));
        var robot = k.EquipTimes.Single(e => e.Key == "robot");
        Assert.Equal((45.0, 28.0, 0.0), (robot.RunSec, robot.IdleSec, robot.DownSec));

        var x = k.Extra!;
        Assert.Equal((0.5333, 737.7, 3.0, 2.3), (x.YieldRate, x.Uph, x.TaktSec, x.LeadSec));
        Assert.Equal((2, 3.0, 1.5, 35.0, 1), (x.Stops, x.DowntimeSec, x.MttrSec, x.MtbfSec, x.SpcWarns));
        Assert.Equal((11, 0.909, 1.07), (x.MarkVerified, x.MarkInsideRate, x.MarkMeanErrMm));
        Assert.Equal((4.05, 7.9), (x.NotchMeanDeg, x.NotchMaxDeg));
        Assert.Equal(12, x.IdealCycleSec);
        Assert.Empty(k.Spc);
    }

    [Fact]
    public async Task 이번_로트는_lot_없이_조회하고_원판_0장이면_칸이_비어_있다()
    {
        var mes = Lots3();
        var (client, _) = Make(mes);
        var k = await client.GetKpiAsync();
        Assert.Contains("/api/kpi", mes.Asked);
        Assert.True(k.Lot!.Running);
        Assert.Equal("L-261118-135803", k.Lot.LotNo);
        Assert.Equal(0, k.Inspected);
        Assert.Empty(k.YieldBuckets);                                    // OK·NG·UNKNOWN 모두 0인 칸은 뺌
        Assert.Null(k.Extra!.Uph);
        Assert.Null(k.Extra.MarkInsideRate);
    }

    [Fact]
    public async Task 로트가_없으면_Lot이_null()
    {
        var mes = new StubMes();
        mes.Routes["/api/kpi"] = (HttpStatusCode.OK, NoLotKpi);
        var (client, _) = Make(mes);
        var k = await client.GetKpiAsync();
        Assert.Null(k.Lot);
        Assert.Equal(0, k.Inspected);
        Assert.DoesNotContain("/api/holds", mes.Asked);

        var vm = Vm(client);
        await vm.ReloadAsync();
        Assert.Equal("로트 없음 — 로트는 MES 웹에서 만듭니다", vm.LotText);
    }

    [Fact]
    public void SPC_보류는_그_로트_기간_것만()
    {
        // holds 모양은 MES Api.cs /api/holds (실제 응답은 자동 보류가 꺼져 있어 비어 있음 → 여기서 만든 값)
        var k = StubMes.Sample("kpi_lot2.json");
        var kpi = System.Text.Json.JsonSerializer.Deserialize<MesKpi>(k, MesMapper.Json)!;
        MesHold[] holds =
        [
            new(2, "SPC_SAME_DIE", "D2", "D2 3연속 NG", "2026-11-18T13:57:10", "2026-11-18T13:57:40", 9),
            new(1, "SPC_SAME_DIE", "D1", "D1 3연속 NG", "2026-11-18T11:43:00", null, 4),     // 로트 1 기간
        ];
        var r = MesMapper.Kpi(kpi, holds, null);
        var s = Assert.Single(r.Spc);
        Assert.Equal(new DateTime(2026, 11, 18, 13, 57, 10), s.At);
        Assert.Equal("D2 D2 3연속 NG", s.Text);
        Assert.Equal(30, s.DurationSec);
    }

    [Fact]
    public async Task 통계_화면은_MES_웹_대시보드와_같은_글로_보인다()
    {
        var (client, _) = Make(Lots3());
        var vm = Vm(client);

        vm.IsPastLot = true;
        await vm.ReloadAsync(reloadLots: true);
        Assert.Equal(["2", "1"], vm.PastLots.Select(c => c.Lot.Key));          // 진행 중(3)은 뺌
        Assert.Equal("2", vm.SelectedPastLot!.Lot.Key);                         // 가장 최근 지난 로트
        Assert.Equal("로트 L-261118-135637 · STD v1 · 끝남 (11-18 13:56~13:57)", vm.LotText);
        Assert.Equal("31", vm.OeeText);
        Assert.Equal("판정 15장 · OK 8 · NG 7 · 판정 불가 0", vm.CountText);

        var m = vm.Metrics.ToDictionary(x => x.Label);
        Assert.Equal("53.3 %", m["수율"].Value);
        Assert.Equal(("738", "택트 3.0 s · 리드 2.3 s"), (m["UPH"].Value, m["UPH"].Sub));
        Assert.Equal(("2회", "정지 시간 3초"), (m["정지"].Value, m["정지"].Sub));
        Assert.Equal("2초", m["MTTR"].Value);                                   // 1.5 s → MES 웹도 반올림 2초
        Assert.Equal("35초", m["MTBF"].Value);
        Assert.Equal(("91 %", "확인 11점 · 평균 오차 1.07 mm"), (m["마킹 점 다이 안"].Value, m["마킹 점 다이 안"].Sub));
        Assert.Equal(4.05.ToString("0.0") + "°", m["노치 평균 오차"].Value);
        Assert.Equal("최대 7.9°", m["노치 평균 오차"].Sub);

        Assert.Equal("구간별 수율 (1분 간격)", vm.YieldTitle);
        Assert.Equal("설비 상태 시간 (로트 전체 1분 13초)", vm.EquipTitle);
        Assert.Equal("59 %", vm.EquipRows[0].RunPctText);                      // 라인 43/73 = MES 웹 "59% 가동"
        Assert.StartsWith("SPC 경고 1회", vm.SpcRule);
        Assert.StartsWith("MES 계산 · 가용률 기준: 라인 상태(E10) − ■알람 · 이상 사이클 12 s", vm.OeeNote);

        vm.IsCurrentLot = true;
        await vm.ReloadAsync();
        Assert.Equal("로트 L-261118-135803 · STD v1 · 진행 중 (13:58~)", vm.LotText);
        Assert.Equal("–", vm.Metrics.Single(x => x.Label == "수율").Value);
        Assert.StartsWith("아직 판정한 원판 없음", vm.YieldNote);
    }

    [Fact]
    public async Task MES가_꺼지면_마지막_값을_그대로_두고_오래됨()
    {
        var mes = Lots3();
        var (client, status) = Make(mes);
        var vm = Vm(client);
        await vm.ReloadAsync();
        var before = vm.LotText;

        mes.Down = true;
        await vm.ReloadAsync();
        Assert.Equal(before, vm.LotText);
        Assert.Contains("오래됨", vm.MesNote);
        Assert.False(status.Online);

        mes.Down = false;
        await vm.ReloadAsync();
        Assert.Equal("", vm.MesNote);
    }
}
