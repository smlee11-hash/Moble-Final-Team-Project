using WpfHmi.App.ViewModels;
using WpfHmi.Core.Mes;
using WpfHmi.Core.Models;
using WpfHmi.Core.Sources;

namespace WpfHmi.Tests;

/// <summary>W7 (11-30 4-2): 원판 번호가 로트마다 재사용 → 목록에 로트 열 + 로트 고르기(기본 현재 로트), 상세 제목에 로트·처리 번호.</summary>
public class DiscLotTests
{
    private static LotSummary Lot(string key, bool running) => new(key, key, "R v1", running, null, null, 0, 0);

    private static async Task<(ListMes Mes, WaferViewModel Wafer)> Open()
    {
        var mes = new ListMes(
            ListMes.Disc(13, onLine: true, cycleId: "1a2b3c4d5e6f-0013", lot: "L-NOW"),
            ListMes.Disc(13, onLine: false, cycleId: "9z8y7x6w5v-0013", lot: "L-OLD"),
            ListMes.Disc(12, onLine: false, lot: "L-OLD"));
        mes.Lots.AddRange([Lot("L-NOW", running: true), Lot("L-OLD", running: false)]);
        var rig = new Rig();
        var w = new WaferViewModel(mes, rig.Commands, rig.Dialog, new ImmediateDispatcher());
        w.IsSelected = true;
        await w.ReloadAsync();
        return (mes, w);
    }

    [Fact]
    public async Task 기본은_진행_중_로트만_보이고_로트_열이_있다()
    {
        var (mes, w) = await Open();
        Assert.Equal([WaferViewModel.AllLotsText, "L-NOW (진행 중)", "L-OLD"], w.Lots.Select(l => l.Text));
        Assert.Equal("L-NOW", w.SelectedLot!.Key);
        var row = Assert.Single(w.Rows);
        Assert.Equal("L-NOW", row.Lot);
        Assert.All(mes.Queries, q => Assert.Equal("L-NOW", q.Lot));
    }

    [Fact]
    public async Task 로트를_고르면_그_로트_원판만_전체면_모두()
    {
        var (_, w) = await Open();
        w.SelectedLot = w.Lots.Single(l => l.Key == "L-OLD");
        await w.ReloadAsync();
        Assert.Equal(["L-OLD", "L-OLD"], w.Rows.Select(r => r.Lot));

        w.SelectedLot = w.Lots[0];
        await w.ReloadAsync();
        Assert.Equal(3, w.Rows.Count);
        Assert.Equal(2, w.Rows.Count(r => r.No == 13));             // 같은 #13이 로트로 구분됨
    }

    [Fact]
    public async Task 직접_고른_로트는_다시_읽어도_유지()
    {
        var (mes, w) = await Open();
        w.SelectedLot = w.Lots.Single(l => l.Key == "L-OLD");
        mes.Lots.Insert(0, Lot("L-NEW", running: true));              // 새 로트 시작
        await w.ReloadAsync();
        Assert.Equal("L-OLD", w.SelectedLot!.Key);
    }

    // ---------- W19: MES 조회 실패 뒤 로트 선택 복원 ----------

    [Fact]
    public async Task W19_로트_목록_조회가_실패해도_고른_로트를_유지한다()
    {
        var (mes, w) = await Open();
        w.SelectedLot = w.Lots.Single(l => l.Key == "L-OLD");
        await w.ReloadAsync();
        mes.LotsDown = true;                                           // MES 끊김
        await w.ReloadAsync();
        Assert.Equal("L-OLD", w.SelectedLot!.Key);                     // 예전: "전체 로트"로 돌아감
        Assert.Equal(3, w.Lots.Count);
        mes.LotsDown = false;                                          // 다시 연결
        await w.ReloadAsync();
        Assert.Equal("L-OLD", w.SelectedLot!.Key);
        Assert.Equal(["L-OLD", "L-OLD"], w.Rows.Select(r => r.Lot));
    }

    [Fact]
    public async Task W19_목록에서_잠깐_빠졌던_로트도_다시_오면_복원한다()
    {
        var (mes, w) = await Open();
        w.SelectedLot = w.Lots.Single(l => l.Key == "L-OLD");
        await w.ReloadAsync();
        var old = mes.Lots.Single(l => l.Key == "L-OLD");
        mes.Lots.Remove(old);                                          // MES가 잠깐 이 로트를 안 줌
        await w.ReloadAsync();
        Assert.Null(w.SelectedLot!.Key);                               // 없는 동안은 전체 로트
        mes.Lots.Add(old);
        await w.ReloadAsync();
        Assert.Equal("L-OLD", w.SelectedLot!.Key);                     // 돌아오면 원래 선택
    }

    [Fact]
    public async Task W19_작업자가_전체_로트를_고르면_전체로_남는다()
    {
        var (mes, w) = await Open();
        w.SelectedLot = w.Lots[0];
        await w.ReloadAsync();
        mes.LotsDown = true;
        await w.ReloadAsync();
        mes.LotsDown = false;
        await w.ReloadAsync();
        Assert.Null(w.SelectedLot!.Key);
    }

    [Fact]
    public async Task W19_처음부터_MES가_안_되면_전체_로트로_시작한다()
    {
        var mes = new ListMes(ListMes.Disc(1, onLine: false, lot: "L-A")) { LotsDown = true };
        var rig = new Rig();
        var w = new WaferViewModel(mes, rig.Commands, rig.Dialog, new ImmediateDispatcher());
        await w.ReloadAsync();
        Assert.Null(w.SelectedLot!.Key);
        Assert.Single(w.Rows);
    }

    [Fact]
    public async Task 진행_중_로트가_없으면_전체()
    {
        var mes = new ListMes(ListMes.Disc(1, onLine: false, lot: "L-A"), ListMes.Disc(2, onLine: false, lot: "L-B"));
        mes.Lots.Add(Lot("L-A", running: false));
        var rig = new Rig();
        var w = new WaferViewModel(mes, rig.Commands, rig.Dialog, new ImmediateDispatcher());
        await w.ReloadAsync();
        Assert.Null(w.SelectedLot!.Key);
        Assert.Equal(2, w.Rows.Count);
    }

    [Fact]
    public void 상세_제목에_로트와_처리_번호_앞_8자리()
    {
        Assert.Equal("원판 #13 · 로트 L-NOW · 처리 1a2b3c4d",
            WaferViewModel.DetailTitleOf(ListMes.Disc(13, onLine: true, cycleId: "1a2b3c4d5e6f-0013", lot: "L-NOW")));
        Assert.Equal("원판 #12 · 로트 L-OLD", WaferViewModel.DetailTitleOf(ListMes.Disc(12, onLine: false, lot: "L-OLD")));
        Assert.Equal("원판 #12", WaferViewModel.DetailTitleOf(ListMes.Disc(12, onLine: false, lot: "-")));
    }

    [Fact]
    public async Task 진짜_MES에는_lot_조건으로_묻는다()
    {
        var mes = StubMes.Standard();
        mes.Routes["/api/discs?result=UNKNOWN&limit=200"] = (System.Net.HttpStatusCode.OK, "[]");
        var client = new WpfHmi.Core.Mes.Http.HttpMesClient(
            Microsoft.Extensions.Options.Options.Create(new WpfHmi.Core.Options.MesOptions { Mode = "http" }),
            new MesStatus(isHttp: true, "http://127.0.0.1:5000"), handler: mes);
        await client.GetDiscsAsync(new DiscQuery(Lot: "1"));
        await client.GetDiscsAsync(new DiscQuery(OnlyNg: true, Lot: "1"));
        Assert.Contains("/api/discs?limit=200&lot=1", mes.Asked);
        Assert.Contains("/api/discs?result=NG&limit=200&lot=1", mes.Asked);
    }
}
