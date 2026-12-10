using System.Diagnostics;
using Microsoft.Extensions.Options;
using WpfHmi.App.ViewModels;
using WpfHmi.Core.Fake;
using WpfHmi.Core.Mes;
using WpfHmi.Core.Mes.Http;
using WpfHmi.Core.Models;
using WpfHmi.Core.Options;
using WpfHmi.Core.Sources;
using WpfHmi.Core.Store;

namespace WpfHmi.Tests;

/// <summary>
/// ① 운전 화면 로트 누계와 수율·처리량·OEE를 같은 MES HTTP 응답에서 표시.
/// MES 응답은 실제 응답 사본 (MesSamples, 11-18): kpi.json = 로트 1 (수율 0.5333, uph 1221.9, OEE 0.506).
/// </summary>
public class LiveKpiTests
{
    private static readonly DateTime Now = new(2026, 11, 25, 10, 0, 0);
    private const string U = DisplayText.UnknownText;

    private static HttpMesClient Http(StubMes mes, double timeoutSec = 3)
        => new(Options.Create(new MesOptions { Mode = "http", TimeoutSec = timeoutSec }),
            new MesStatus(isHttp: true, "http://127.0.0.1:5000"), handler: mes, clock: () => Now);

    private static LiveKpiService Service(IMesClient mes, double timeoutSec = 3, double pollSec = 5, Func<DateTime>? clock = null)
        => new(mes, new ImmediateDispatcher(),
            Options.Create(new MesOptions { TimeoutSec = timeoutSec, KpiPollSec = pollSec }), clock ?? (() => Now));

    private sealed class Kit
    {
        public StubSource Source { get; } = new();
        public LineStore Store { get; }
        public MainViewModel Main { get; }

        public Kit(LiveKpiService kpi)
        {
            var ui = new ImmediateDispatcher();
            Store = new LineStore(Source, ui);
            Source.R1Link();
            var cmds = new CommandService(Source, Store, ui, Options.Create(new LineOptions { Operator = "테스트" }));
            Main = new MainViewModel(Store, cmds, new FakeDialog(true), liveKpi: kpi);
            Lot(SampleLot);   // 기본: 라인이 kpi.json과 같은 로트로 운전 중
        }

        public Dictionary<string, string> Tiles => Main.Kpis.ToDictionary(k => k.Label, k => k.Value);
        public void Lot(string? lot, RunState run = RunState.Running)
            => Source.Push(new StateMessage(new LineStateInfo(run, ControlMode.Auto, "STD", 1, lot, 60)));
        public (string, string, string) Three => (Tiles["수율"], Tiles["처리량"], Tiles["OEE"]);
        public (string, string, string, string) Counts => (Tiles["투입"], Tiles["OK"], Tiles["NG"], Tiles["판정 불가"]);
    }

    private const string SampleLot = "AUTO-261118-114245";   // MesSamples/kpi.json의 lot_no (status DONE)

    // ===================== MES 응답 → 값 =====================

    [Fact]
    public async Task 정상_값은_kpi_한_번만_조회해_퍼센트와_장_분으로()
    {
        var stub = new StubMes().OnKpi("kpi.json");
        var svc = Service(Http(stub));
        await svc.RefreshAsync();

        Assert.Equal(new LiveKpi("1", "AUTO-261118-114245", 53.3, 20.4, 50.6, "RUN", new(30, 16, 11, 3)), svc.Current);
        Assert.Equal(Now, svc.UpdatedAt);
        Assert.Equal(["/api/kpi"], stub.Asked);                                                // 보류·로트 목록은 안 부름
    }

    [Fact]
    public void MES가_값을_안_주면_0이_아니라_null()
    {
        var k = MesMapper.LiveKpi(new MesKpi { Lot = new MesKpiLot(3, "L-3", "RUN", 10, "STD v1", null, 2) });
        Assert.Equal(new LiveKpi("3", "L-3", null, null, null, "RUN"), k);
        Assert.Equal(new LiveKpi(null, null, null, null, null), MesMapper.LiveKpi(new MesKpi()));   // 진행 중 로트 없음
        Assert.Null(MesMapper.LiveKpi(new MesKpi
        {
            Lot = new MesKpiLot(3, "L-3", "RUN", 10, "STD v1", null, 2),
            Counts = new MesKpiCounts { Ok = 1 }
        }).Counts);
    }

    [Fact]
    public async Task 화면_칸에_MES_값과_마지막_갱신_시각()
    {
        var svc = Service(Http(new StubMes().OnKpi("kpi.json")));
        var kit = new Kit(svc);
        Assert.Equal((U, U, U), (kit.Tiles["수율"], kit.Tiles["처리량"], kit.Tiles["OEE"]));      // 아직 못 받음
        Assert.Contains("갱신 기록 없음", kit.Main.KpiNote);

        await svc.RefreshAsync();
        Assert.Equal(("53.3", "20.4", "51"), (kit.Tiles["수율"], kit.Tiles["처리량"], kit.Tiles["OEE"]));
        Assert.Equal("수율·처리량·OEE (MES, 로트 AUTO-261118-114245) · 마지막 갱신 10:00:00", kit.Main.KpiNote);
        Assert.Equal(Tone.Neutral, kit.Main.KpiNoteTone);
        Assert.Equal("%", kit.Main.Kpis.Single(k => k.Label == "수율").ShownUnit);
    }

    [Fact]
    public async Task 같은_로트_재시작과_새_회차에도_MES_누계를_유지하고_중복_합산하지_않는다()
    {
        var mes = new StubMes();
        SetLotCounts(mes, 2, 1, 1);
        var svc = Service(Http(mes));
        var kit = new Kit(svc);
        kit.Source.Push(new CountersMessage(new LineCounters(2, 1, 1, 0, 77.5, 2.7, 71)));
        await svc.RefreshAsync();
        Assert.Equal(("2", "1", "1", "0"), kit.Counts);
        Assert.Equal(Tone.Alarm, kit.Main.Kpis.Single(k => k.Label == "NG").Tone);

        kit.Source.R1Link(false);
        kit.Lot(null, RunState.Booting);
        Assert.Equal((U, U, U, U), kit.Counts);
        kit.Source.R1Link();
        kit.Lot(SampleLot, RunState.Idle);
        kit.Source.Push(new CountersMessage(new LineCounters(0, 0, 0, 0)));
        Assert.Equal(("2", "1", "1", "0"), kit.Counts);
        Assert.Contains("오래됨", kit.Main.LotCountsNote);

        kit.Lot(SampleLot);
        kit.Source.Push(new CountersMessage(new LineCounters(1, 1, 0, 0)));
        SetLotCounts(mes, 3, 2, 1);
        await svc.RefreshAsync();
        Assert.Equal(("3", "2", "1", "0"), kit.Counts);
        Assert.DoesNotContain("오래됨", kit.Main.LotCountsNote);
        await svc.RefreshAsync();
        Assert.Equal(("3", "2", "1", "0"), kit.Counts);
        Assert.Equal(("66.7", "2.0", "50"), kit.Three);
        Assert.All(mes.Asked, path => Assert.Equal("/api/kpi", path));
    }

    [Fact]
    public async Task MES_지연은_첫_누계가_미확인이고_같은_로트_마지막_누계는_오래됨()
    {
        var mes = new StubMes { Slow = TimeSpan.FromSeconds(5) }.OnKpi("kpi.json");
        var now = Now;
        var svc = Service(Http(mes, timeoutSec: 0.2), timeoutSec: 1, clock: () => now);
        var kit = new Kit(svc);
        Assert.Equal((U, U, U, U), kit.Counts);
        await svc.RefreshAsync();
        Assert.Equal((U, U, U, U), kit.Counts);
        Assert.Contains("미확인", kit.Main.LotCountsNote);

        mes.Slow = TimeSpan.Zero;
        await svc.RefreshAsync();
        Assert.Equal(("30", "16", "11", "3"), kit.Counts);
        mes.Slow = TimeSpan.FromSeconds(5);
        now = Now.AddSeconds(8);
        await svc.RefreshAsync();
        Assert.Equal(("30", "16", "11", "3"), kit.Counts);
        Assert.Contains("오래됨 · 마지막 갱신 10:00:00", kit.Main.LotCountsNote);
        Assert.Equal(Tone.Warn, kit.Main.LotCountsNoteTone);
        Assert.Equal((U, U, U), kit.Three);
    }

    private static void SetLotCounts(StubMes mes, int fed, int ok, int ng)
        => mes.Routes["/api/kpi"] = (System.Net.HttpStatusCode.OK, $$"""
            {"lot":{"id":1,"lot_no":"{{SampleLot}}","status":"RUN"},
             "counts":{"fed":{{fed}},"inspected":{{ok + ng}},"ok":{{ok}},"ng":{{ng}},"unknown":0},
             "yield":0.667,"uph":120,"oee":{"oee":0.5}
            }
            """);

    // ===================== 실패 → 미확인 =====================

    [Fact]
    public async Task MES_끊김이면_미확인이고_마지막_갱신_시각은_남는다()
    {
        var stub = new StubMes().OnKpi("kpi.json");
        var t = Now;
        var svc = Service(Http(stub), clock: () => t);
        var kit = new Kit(svc);
        await svc.RefreshAsync();

        stub.Down = true;
        t = Now.AddSeconds(5);
        await svc.RefreshAsync();
        Assert.Null(svc.Current);
        Assert.Equal(Now, svc.UpdatedAt);                                                         // 성공한 시각 그대로
        Assert.Equal((U, U, U), (kit.Tiles["수율"], kit.Tiles["처리량"], kit.Tiles["OEE"]));    // 0 아님
        Assert.Equal("", kit.Main.Kpis.Single(k => k.Label == "수율").ShownUnit);               // "미확인 %" 아님
        Assert.Equal("수율·처리량·OEE (MES): 미확인 · 마지막 갱신 10:00:00", kit.Main.KpiNote);
        Assert.Equal(Tone.Warn, kit.Main.KpiNoteTone);

        stub.Down = false;                                                                        // 다시 붙으면 값
        await svc.RefreshAsync();
        Assert.Equal("53.3", kit.Tiles["수율"]);
        Assert.Equal(Now.AddSeconds(5), svc.UpdatedAt);
    }

    [Fact]
    public async Task 오류_응답과_깨진_JSON도_미확인()
    {
        var stub = new StubMes().OnKpi("kpi.json");
        var svc = Service(Http(stub));
        await svc.RefreshAsync();
        stub.Routes["/api/kpi"] = (System.Net.HttpStatusCode.InternalServerError, "{}");
        await svc.RefreshAsync();
        Assert.Null(svc.Current);

        stub.Routes["/api/kpi"] = (System.Net.HttpStatusCode.OK, "{\"lot\":");
        await svc.RefreshAsync();
        Assert.Null(svc.Current);
    }

    [Fact]
    public async Task 느린_응답은_시간_제한에서_끊고_미확인()
    {
        var stub = new StubMes { Slow = TimeSpan.FromSeconds(5) }.OnKpi("kpi.json");
        var svc = Service(Http(stub, timeoutSec: 3), timeoutSec: 0.2);   // 서비스 쪽 제한 0.2 s (HttpClient 3 s보다 먼저)
        var watch = Stopwatch.StartNew();
        await svc.RefreshAsync();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"{watch.Elapsed}");
        Assert.Null(svc.Current);
        Assert.Null(svc.UpdatedAt);
    }

    [Fact]
    public async Task 진행_중_로트가_없으면_미확인과_로트_없음_문구()
    {
        var stub = new StubMes();
        stub.Routes["/api/kpi"] = (System.Net.HttpStatusCode.OK, """{"lot":null,"counts":{},"oee":{}}""");
        var svc = Service(Http(stub));
        var kit = new Kit(svc);
        await svc.RefreshAsync();
        Assert.Equal((U, U, U), (kit.Tiles["수율"], kit.Tiles["처리량"], kit.Tiles["OEE"]));
        Assert.Equal("수율·처리량·OEE (MES): 진행 중 로트 없음 · 마지막 갱신 10:00:00", kit.Main.KpiNote);
    }

    [Fact]
    public void MES_조회가_없으면_세_칸은_미확인()
    {
        Assert.Equal(("수율·처리량·OEE: MES 조회 없음", Tone.Neutral), MainViewModel.KpiNoteText(false, null, null));
    }

    // ===================== 라인 로트와 대조 (#58 점검: 종료 로트 KPI가 다시 뜨던 문제) =====================

    [Fact]
    public async Task 로트가_끝나_라인_로트가_없으면_MES가_돌려준_종료_로트_KPI는_다시_뜨지_않는다()
    {
        var stub = new StubMes().OnKpi("kpi.json");          // 실제 MES: 진행 중 로트가 없으면 마지막 로트(DONE)를 돌려줌
        var svc = Service(Http(stub));
        var kit = new Kit(svc);
        await svc.RefreshAsync();
        Assert.Equal(("53.3", "20.4", "51"), kit.Three);

        kit.Lot(null, RunState.Idle);                                   // R1이 로트를 비움
        Assert.Equal((U, U, U), kit.Three);
        await svc.RefreshAsync();                                       // 다음 조회도 같은 DONE 로트
        Assert.Equal((U, U, U), kit.Three);                             // 예전에는 53.3·20.4·51로 돌아왔음
        Assert.Equal("수율·처리량·OEE (MES): 진행 중 로트 없음 · 마지막 갱신 10:00:00", kit.Main.KpiNote);
        Assert.Equal(Tone.Neutral, kit.Main.KpiNoteTone);
    }

    [Fact]
    public async Task 같은_로트면_알람_대기_중에도_값을_보이고_켜지는_중에만_미확인()
    {
        // W9 (12-01 실물): R1은 ALARM·IDLE 중에도 line/state.lot을 유지하고 MES도 같은 로트를 RUN으로 줌 → 값 표시
        var svc = Service(Http(new StubMes().OnKpi("kpi.json")));
        var kit = new Kit(svc);
        await svc.RefreshAsync();

        foreach (var run in new[] { RunState.Running, RunState.Paused, RunState.Draining, RunState.Idle, RunState.Alarm, RunState.EStop })
        {
            kit.Lot(SampleLot, run);                                    // 로트 이름은 그대로, 상태만 바뀜 → 바로 다시 판단
            Assert.Equal(("53.3", "20.4", "51"), kit.Three);
        }
        kit.Lot(SampleLot, RunState.Booting);
        Assert.Equal((U, U, U), kit.Three);
        Assert.Contains("진행 중 로트 없음", kit.Main.KpiNote);
    }

    [Fact]
    public async Task MES_응답_로트가_라인_로트와_다르면_미확인과_두_로트_표시()
    {
        var stub = new StubMes().OnKpi("kpi.json");
        var svc = Service(Http(stub));
        var kit = new Kit(svc);
        kit.Lot("L-NEW");                                               // 라인은 새 로트, MES는 아직 앞 로트를 돌려줌
        await svc.RefreshAsync();
        Assert.Equal((U, U, U), kit.Three);
        Assert.Equal($"수율·처리량·OEE (MES): 미확인 · MES 로트 {SampleLot} ≠ 라인 로트 L-NEW · 마지막 갱신 10:00:00", kit.Main.KpiNote);
        Assert.Equal(Tone.Warn, kit.Main.KpiNoteTone);
    }

    [Theory]
    [InlineData("DONE", "MES 로트 종료")]
    [InlineData("PENDING", "MES 로트 대기")]
    public async Task 라인이_같은_로트로_운전_중이어도_MES_로트가_RUN이_아니면_미확인과_사유(string status, string reason)
    {
        var stub = new StubMes().OnKpi("kpi.json");
        var svc = Service(Http(stub));
        var kit = new Kit(svc);                                         // R1: 같은 로트 번호로 RUNNING
        await svc.RefreshAsync();
        Assert.Equal(("53.3", "20.4", "51"), kit.Three);

        stub.OnKpi("kpi.json", status);                                 // MES 웹이 로트를 먼저 종료(DONE)·대기(PENDING)
        await svc.RefreshAsync();
        Assert.Equal((U, U, U), kit.Three);                             // 예전에는 53.3·20.4·51이 남았음
        Assert.Equal($"수율·처리량·OEE (MES): 미확인 · {reason} · 마지막 갱신 10:00:00", kit.Main.KpiNote);
        Assert.Equal(Tone.Warn, kit.Main.KpiNoteTone);
    }

    [Fact]
    public async Task MES_로트가_RUN이면_숫자_표시()
    {
        var svc = Service(Http(new StubMes().OnKpi("kpi.json", "RUN")));
        var kit = new Kit(svc);
        await svc.RefreshAsync();
        Assert.Equal(("53.3", "20.4", "51"), kit.Three);
        Assert.Equal($"수율·처리량·OEE (MES, 로트 {SampleLot}) · 마지막 갱신 10:00:00", kit.Main.KpiNote);
    }

    [Fact]
    public async Task 저장된_실제_응답_사본_DONE_그대로면_미확인()
    {
        var svc = Service(Http(new StubMes().On("/api/kpi", "kpi.json")));   // 사본 원본 = DONE
        var kit = new Kit(svc);
        await svc.RefreshAsync();
        Assert.Equal("DONE", svc.Current!.LotStatus);
        Assert.Equal((U, U, U), kit.Three);
    }

    [Fact]
    public void 대조_규칙()
    {
        var k = new LiveKpi("1", "L-1", 90, 3, 80, "RUN");
        Assert.Equal(LiveKpiMatch.Shown, LiveKpi.Match(k, RunState.Running, " L-1 "));
        Assert.Equal(LiveKpiMatch.OtherLot, LiveKpi.Match(k, RunState.Running, "L-2"));
        Assert.Equal(LiveKpiMatch.NoLineLot, LiveKpi.Match(k, RunState.Running, null));
        Assert.Equal(LiveKpiMatch.NoLineLot, LiveKpi.Match(k, null, "L-1"));                       // line/state 아직 못 받음
        Assert.Equal(LiveKpiMatch.NoLineLot, LiveKpi.Match(new LiveKpi(null, null, null, null, null), RunState.Running, "L-1"));
        Assert.Equal(LiveKpiMatch.NotReceived, LiveKpi.Match(null, RunState.Running, "L-1"));
        Assert.Equal(LiveKpiMatch.MesLotDone, LiveKpi.Match(k with { LotStatus = "DONE" }, RunState.Running, "L-1"));
        Assert.Equal(LiveKpiMatch.MesLotPending, LiveKpi.Match(k with { LotStatus = "pending" }, RunState.Running, "L-1"));
        Assert.Equal(LiveKpiMatch.MesLotUnknown, LiveKpi.Match(k with { LotStatus = null }, RunState.Running, "L-1"));
    }

    // ===================== 로트 바뀜 =====================

    [Fact]
    public async Task 로트가_바뀌면_앞_로트_값을_바로_지우고_새_로트_값으로()
    {
        var stub = new StubMes().OnKpi("kpi.json");
        var svc = Service(Http(stub));
        var kit = new Kit(svc);
        kit.Lot("AUTO-261118-114245");
        await svc.RefreshAsync();
        Assert.Equal("53.3", kit.Tiles["수율"]);

        kit.Lot("L-261118-135637");                                                               // R1이 다음 로트로
        Assert.Equal((U, U, U), (kit.Tiles["수율"], kit.Tiles["처리량"], kit.Tiles["OEE"]));    // 앞 로트 값이 남지 않음

        stub.OnKpi("kpi_lot2.json");
        await svc.RefreshAsync();
        Assert.Equal(("53.3", "12.3", "31"), (kit.Tiles["수율"], kit.Tiles["처리량"], kit.Tiles["OEE"]));
        Assert.Contains("로트 L-261118-135637", kit.Main.KpiNote);

        kit.Lot("L-261118-135637");                                                               // 같은 로트 다시 → 지우지 않음
        Assert.Equal("53.3", kit.Tiles["수율"]);
        kit.Lot(null);                                                                            // 로트 없음도 바뀜
        Assert.Equal(U, kit.Tiles["수율"]);
    }

    [Fact]
    public async Task 로트가_바뀌기_전에_보낸_조회의_늦은_응답은_버린다()
    {
        var mes = new GateMes();
        var svc = Service(mes);
        var kit = new Kit(svc);
        kit.Lot("L-1");

        var first = svc.RefreshAsync();
        var previous = new LiveKpi("1", "L-1", 90, 3, 80, "RUN", new(5, 4, 1, 0));
        mes.Reply(previous);
        await first;
        Assert.Equal(("5", "4", "1", "0"), kit.Counts);

        var old = svc.RefreshAsync();
        kit.Lot("L-2");
        Assert.Equal((U, U, U, U), kit.Counts);
        mes.Reply(previous);
        await old;
        Assert.Null(svc.Current);
        Assert.Equal(U, kit.Tiles["수율"]);
        Assert.Equal((U, U, U, U), kit.Counts);

        var stillPrevious = svc.RefreshAsync();             // 새 조회에도 MES가 앞 로트를 주는 경우
        mes.Reply(previous);
        await stillPrevious;
        Assert.Equal((U, U, U, U), kit.Counts);

        var next = svc.RefreshAsync();
        mes.Reply(new LiveKpi("2", "L-2", 70, 2, 60, "RUN", new(1, 0, 0, 1)));
        await next;
        Assert.Equal("70.0", kit.Tiles["수율"]);
        Assert.Equal(("1", "0", "0", "1"), kit.Counts);
    }

    // ===================== 주기 =====================

    [Fact]
    public async Task 설정한_주기마다_다시_조회한다()
    {
        var stub = new StubMes().OnKpi("kpi.json");
        using var svc = Service(Http(stub), pollSec: 0.2);
        svc.Start();
        var until = DateTime.UtcNow.AddSeconds(5);
        while (stub.Asked.Count < 3 && DateTime.UtcNow < until) await Task.Delay(50);
        Assert.True(stub.Asked.Count >= 3, $"{stub.Asked.Count}회");
        Assert.Equal(5, new MesOptions().KpiPollSec);                                            // 기본 5 s
    }

    // ===================== 가짜 라인 + 가짜 MES =====================

    [Fact]
    public async Task 가짜_라인과_가짜_MES로_로트_누계와_KPI가_채워진다()
    {
        var src = new StubSource();
        var mes = new FakeMesClient(src);
        Assert.Equal(new LiveKpi(null, null, null, null, null), await mes.GetLiveKpiAsync());    // 로트 전

        var o = Pipe.Quiet();
        o.ProbOk = 0.5; o.ProbNg = 0.4;
        Pipe.Run(new FakeLine(o), src, 300);
        var k = await mes.GetLiveKpiAsync();
        var report = await mes.GetKpiAsync();
        Assert.NotNull(k.LotKey);
        Assert.NotNull(k.Counts);
        Assert.Equal((report.Ok, report.Ng, report.Unknown), (k.Counts.Ok, k.Counts.Ng, k.Counts.Unknown));
        Assert.True(k.Counts.Fed >= report.Inspected);
        Assert.Equal(Math.Round(100.0 * report.Ok / report.Inspected, 1), k.YieldPct);            // ⑤ 통계와 같은 로트·같은 수
        Assert.NotNull(k.ThroughputPerMin);
        Assert.NotNull(k.OeePct);
    }

    /// <summary>응답 시점을 테스트가 정하는 MES (늦은 응답 시험). 운전 KPI만 씀.</summary>
    private sealed class GateMes : IMesClient
    {
        private TaskCompletionSource<LiveKpi> _next = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<LiveKpi> GetLiveKpiAsync() => _next.Task;

        public void Reply(LiveKpi k)
        {
            var now = _next;
            _next = new(TaskCreationOptions.RunContinuationsAsynchronously);
            now.SetResult(k);
        }

        public Task<IReadOnlyList<DiscRecord>> GetDiscsAsync(DiscQuery query) => throw new NotSupportedException();
        public Task<DiscRecord?> GetDiscAsync(int no, string? key = null) => throw new NotSupportedException();
        public Task<IReadOnlyList<AlarmHistoryRow>> GetAlarmsAsync(DateTime from) => throw new NotSupportedException();
        public Task<IReadOnlyList<RecipeField>> GetRecipeFieldsAsync() => throw new NotSupportedException();
        public Task<IReadOnlyList<RecipeInfo>> GetRecipesAsync() => throw new NotSupportedException();
        public Task<IReadOnlyList<LotSummary>> GetLotsAsync() => throw new NotSupportedException();
        public Task<KpiReport> GetKpiAsync(string? lotKey = null) => throw new NotSupportedException();
        public event Action? Changed { add { } remove { } }
    }
}
