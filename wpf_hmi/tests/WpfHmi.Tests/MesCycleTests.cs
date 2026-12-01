using System.Net;
using Microsoft.Extensions.Options;
using WpfHmi.App.ViewModels;
using WpfHmi.Core.Fake;
using WpfHmi.Core.Mes;
using WpfHmi.Core.Mes.Http;
using WpfHmi.Core.Models;
using WpfHmi.Core.Options;
using WpfHmi.Core.Sources;

namespace WpfHmi.Tests;

/// <summary>
/// 원판 상세를 처리 건(cycle_id)별로 열기 (PR 점검 11-20 15:35).
/// 시험 응답: 한 운전(run_id 같음)에서 5번 원판을 두 번 넣음 — cycle_id·결과·이벤트가 다름 (MesSamples/discs_cycle·disc_5_c1·disc_5_c2, 시험용으로 만든 값).
/// 두 번째 cycle_id에는 '/'와 '#'을 넣어 URL 인코딩도 확인.
/// </summary>
public class MesCycleTests
{
    private const string C1 = "c-005-1";
    private const string C2 = "c-005-2/run#1";
    private const string C2Url = "c-005-2%2Frun%231";

    private static StubMes Cycle() => new StubMes()
        .On("/api/health", "health.json")
        .On("/api/lots", "lots.json")
        .On("/api/discs?limit=200", "discs_cycle.json")
        .On("/api/discs/5", "disc_5_c2.json")
        .On($"/api/discs/5?cycleId={C1}", "disc_5_c1.json")
        .On($"/api/discs/5?cycleId={C2Url}", "disc_5_c2.json")
        .On("/api/discs/5?cycleId=c-999", "disc_5_cycle_404.json", HttpStatusCode.NotFound);

    private static HttpMesClient Client(StubMes mes)
        => new(Options.Create(new MesOptions { Mode = "http" }), new MesStatus(isHttp: true, "http://127.0.0.1:5000"), handler: mes,
            clock: () => new DateTime(2026, 11, 20, 15, 0, 0));

    private static WaferViewModel Wafer(IMesClient mes) => new(mes, new Rig().Commands, new FakeDialog(true), new ImmediateDispatcher());

    private static async Task Until(Func<bool> cond, double sec = 3)
    {
        var end = DateTime.UtcNow.AddSeconds(sec);
        while (!cond() && DateTime.UtcNow < end) await Task.Delay(20);
        Assert.True(cond(), "시간 안에 조건이 되지 않음");
    }

    [Fact]
    public async Task 같은_운전_같은_번호_두_건은_cycle_id로_따로_열린다()
    {
        var mes = Cycle();
        var client = Client(mes);
        var rows = await client.GetDiscsAsync(new DiscQuery());
        Assert.Equal([C2, C1], rows.Select(r => r.Id));                                   // run_id는 같아도 키가 다름
        Assert.All(rows, r => Assert.Equal(5, r.No));

        var second = (await client.GetDiscAsync(5, C2))!;
        Assert.Contains($"/api/discs/5?cycleId={C2Url}", mes.Asked);                      // 인코딩
        Assert.Equal((InspectResult.Ng, 2), (second.Result, second.Pass));
        Assert.Equal(["검사", "NG 수거함"], second.Steps.Select(s => s.Stage));
        Assert.Equal([C2, C1], second.Passes!.Select(p => p.Key));

        var first = (await client.GetDiscAsync(5, C1))!;
        Assert.Equal((InspectResult.Ok, 1), (first.Result, first.Pass));
        Assert.Equal(["검사", "팔레트 적재", "반출"], first.Steps.Select(s => s.Stage));
        Assert.Equal(C1, first.Id);
    }

    [Fact]
    public async Task 번호만으로는_최신_처리_건()
    {
        var mes = Cycle();
        var latest = (await Client(mes).GetDiscAsync(5))!;
        Assert.Contains("/api/discs/5", mes.Asked);
        Assert.Equal(C2, latest.Id);
        Assert.Equal(InspectResult.Ng, latest.Result);
    }

    [Fact]
    public void 키_종류별_상세_질의()
    {
        Assert.Equal("", HttpMesClient.DetailQuery(null));
        Assert.Equal($"?cycleId={C2Url}", HttpMesClient.DetailQuery(C2));
        Assert.Equal("?cycleId=run-1118114244-015", HttpMesClient.DetailQuery("run-1118114244-015"));   // 예전 기록
        Assert.Equal("?pass_id=29", HttpMesClient.DetailQuery("id-29"));                                 // cycle·run id 없는 기록
        Assert.Equal("c-1", MesMapper.Key("c-1", "run-1", 3));
        Assert.Equal("run-1", MesMapper.Key(null, "run-1", 3));
        Assert.Equal("id-3", MesMapper.Key("", null, 3));
    }

    [Fact]
    public async Task 없는_처리_건은_null()
    {
        var mes = Cycle();
        var client = Client(mes);
        Assert.Null(await client.GetDiscAsync(5, "c-999"));
        Assert.Contains("/api/discs/5?cycleId=c-999", mes.Asked);
    }

    [Fact]
    public async Task 목록과_지난_투입_이력에서_고른_건의_결과와_이벤트가_열린다()
    {
        var mes = Cycle();
        var vm = Wafer(Client(mes));
        await vm.ReloadAsync();
        Assert.Equal(["05·2", "05"], vm.Rows.Select(r => r.NoText));

        // 목록: 1번째 처리 건
        vm.Selected = vm.Rows.Single(r => r.Id == C1);
        await Until(() => vm.Story.StartsWith("5번 원판 (1번째 처리)"));
        Assert.Contains($"/api/discs/5?cycleId={C1}", mes.Asked);
        Assert.Equal("OK", vm.DetailResult);
        Assert.Equal(["검사", "팔레트 적재", "반출"], vm.Steps.Select(s => s.Stage));
        Assert.True(vm.HasPasses);
        Assert.Equal(C1, vm.Passes.Single(p => p.IsCurrent).Key);

        // 목록: 2번째 처리 건
        vm.Selected = vm.Rows.Single(r => r.Id == C2);
        await Until(() => vm.Story.StartsWith("5번 원판 (2번째 처리)"));
        Assert.Equal("NG", vm.DetailResult);
        Assert.Equal(["검사", "NG 수거함"], vm.Steps.Select(s => s.Stage));

        // 지난 투입 이력: 1번째를 누름 (목록 선택은 그대로)
        await vm.ShowPassCommand.ExecuteAsync(vm.Passes.Single(p => p.Key == C1));
        Assert.StartsWith("5번 원판 (1번째 처리)", vm.Story);
        Assert.Equal(["검사", "팔레트 적재", "반출"], vm.Steps.Select(s => s.Stage));
        Assert.Equal(C2, vm.Selected!.Id);
        // 다시 2번째
        await vm.ShowPassCommand.ExecuteAsync(vm.Passes.Single(p => p.Key == C2));
        Assert.Equal("NG", vm.DetailResult);
        Assert.False(vm.HasDetailNote);
    }

    [Fact]
    public async Task 지정한_처리_건이_없으면_해당_처리_이력을_찾을_수_없음()
    {
        var mes = Cycle();
        var vm = Wafer(Client(mes));
        await vm.ReloadAsync();
        vm.Selected = vm.Rows.Single(r => r.Id == C2);
        await Until(() => vm.Story.Length > 0);

        await vm.ShowPassCommand.ExecuteAsync(new PassRow("c-999", "없는 건", false));
        Assert.True(vm.HasDetailNote);
        Assert.Equal("해당 처리 이력을 찾을 수 없음", vm.DetailNote);
        // 다른 건으로 오해하지 않게 이전 상세는 비움
        Assert.Equal("", vm.DetailResult);
        Assert.Equal("", vm.Story);
        Assert.Empty(vm.Steps);
        Assert.Equal("", vm.InspectInfo);
        Assert.Equal("원판 #05", vm.DetailTitle);
        Assert.Equal([C2, C1], vm.Passes.Select(p => p.Key));                              // 다른 건은 다시 고를 수 있게 남김
        Assert.DoesNotContain(vm.Passes, p => p.IsCurrent);
        Assert.Equal("", vm.MesNote);                                                       // MES 연결 문제가 아님

        await vm.ShowPassCommand.ExecuteAsync(vm.Passes.Single(p => p.Key == C1));         // 다른 건을 고르면 안내가 사라짐
        Assert.False(vm.HasDetailNote);
        Assert.Equal("OK", vm.DetailResult);
    }

    [Fact]
    public async Task 지난_투입_이력_조회_중_다른_원판을_고르면_늦은_404가_새_상세를_지우지_않는다()
    {
        var mes = Cycle()
            .On("/api/discs?limit=200", "discs_cycle_more.json")
            .On("/api/discs/7?cycleId=c-007-1", "disc_7.json");
        mes.Delays["/api/discs/5?cycleId=c-999"] = TimeSpan.FromMilliseconds(400);   // 이전 요청의 404가 늦게 옴
        var vm = Wafer(Client(mes));
        await vm.ReloadAsync();
        vm.Selected = vm.Rows.Single(r => r.Id == C2);
        await Until(() => vm.Story.StartsWith("5번 원판 (2번째 처리)"));

        var late = vm.ShowPassCommand.ExecuteAsync(new PassRow("c-999", "없는 건", false));   // 아직 답 없음
        vm.Selected = vm.Rows.Single(r => r.No == 7);                                         // 그사이 다른 원판
        await Until(() => vm.Story.StartsWith("7번 원판"));
        await late;                                                                           // 늦은 404 도착
        await Task.Delay(50);
        Assert.StartsWith("7번 원판", vm.Story);                                              // 새 상세 그대로
        Assert.Equal("OK", vm.DetailResult);
        Assert.False(vm.HasDetailNote);                                                       // "찾을 수 없음"이 뜨지 않음
        Assert.Equal("원판 #07 · 로트 L-261120-140000 · 처리 c-007-1", vm.DetailTitle);   // W7: 로트·처리 번호
    }

    [Fact]
    public async Task 지난_투입_이력의_늦은_정상_응답도_다른_원판_상세를_덮지_않는다()
    {
        var mes = Cycle()
            .On("/api/discs?limit=200", "discs_cycle_more.json")
            .On("/api/discs/7?cycleId=c-007-1", "disc_7.json");
        mes.Delays[$"/api/discs/5?cycleId={C1}"] = TimeSpan.FromMilliseconds(400);
        var vm = Wafer(Client(mes));
        await vm.ReloadAsync();
        vm.Selected = vm.Rows.Single(r => r.Id == C2);
        await Until(() => vm.Story.StartsWith("5번 원판 (2번째 처리)"));

        var late = vm.ShowPassCommand.ExecuteAsync(vm.Passes.Single(p => p.Key == C1));
        vm.Selected = vm.Rows.Single(r => r.No == 7);
        await Until(() => vm.Story.StartsWith("7번 원판"));
        await late;
        Assert.StartsWith("7번 원판", vm.Story);                                              // 5번 1번째 건으로 덮이지 않음
        Assert.Equal(["검사", "팔레트 적재"], vm.Steps.Select(s => s.Stage));
    }

    [Fact]
    public async Task 예전_기록_pass_id는_MES가_그_건을_줄_때만_연다()
    {
        // MES Api.cs: ?pass_id= 지원. 단 없는 id면 404 대신 최신 건을 돌려줌 → WPF는 id가 다르면 못 찾음으로
        var mes = Cycle()
            .On("/api/discs/5?pass_id=41", "disc_5_c1.json")
            .On("/api/discs/5?pass_id=77", "disc_5_c2.json");                             // MES가 최신 건(id 52)으로 대신 답한 경우
        var client = Client(mes);
        var hit = await client.GetDiscAsync(5, "id-41");
        Assert.NotNull(hit);
        Assert.Equal(InspectResult.Ok, hit!.Result);
        Assert.Null(await client.GetDiscAsync(5, "id-77"));
        Assert.Contains("/api/discs/5?pass_id=77", mes.Asked);
    }

    [Fact]
    public async Task 가짜_MES는_번호_키_그대로_호환()
    {
        var src = new StubSource();
        var fake = new FakeMesClient(src);
        var o = Pipe.Quiet();
        Pipe.Run(new FakeLine(o), src, 60);
        var rows = await fake.GetDiscsAsync(new DiscQuery());
        Assert.NotEmpty(rows);
        var r = rows[0];
        Assert.Equal(r.No.ToString(), r.Id);
        Assert.Equal(r.No, (await fake.GetDiscAsync(r.No, r.Id))!.No);
        Assert.Equal(r.No, (await fake.GetDiscAsync(r.No))!.No);
    }
}
