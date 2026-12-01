using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using Microsoft.Extensions.Options;
using WpfHmi.App.ViewModels;
using WpfHmi.Core.Mes;
using WpfHmi.Core.Mes.Http;
using WpfHmi.Core.Models;
using WpfHmi.Core.Options;
using WpfHmi.Core.Sources;

namespace WpfHmi.Tests;

/// <summary>
/// 가짜 MES 서버: 주소(경로+질의)마다 응답을 정해 둠. 응답 본문은 R6 MES 실제 응답(MesSamples, 11-18).
/// Down = MES 꺼짐(연결 거부), Slow = 시간 초과.
/// </summary>
internal sealed class StubMes : HttpMessageHandler
{
    public Dictionary<string, (HttpStatusCode Code, string Body)> Routes { get; } = [];
    public List<string> Asked { get; } = [];
    public bool Down { get; set; }
    public TimeSpan Slow { get; set; }

    /// <summary>주소 하나만 늦게 답하기 (늦은 응답 시험).</summary>
    public Dictionary<string, TimeSpan> Delays { get; } = [];

    public static string Sample(string file)
        => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "MesSamples", file), Encoding.UTF8);

    public StubMes On(string pathAndQuery, string file, HttpStatusCode code = HttpStatusCode.OK)
    {
        Routes[pathAndQuery] = (code, Sample(file));
        return this;
    }

    /// <summary>/api/kpi 응답 사본의 lot.status만 바꿔서 (사본은 DONE으로 저장돼 있음, 운전 KPI는 RUN일 때만 표시).</summary>
    public StubMes OnKpi(string file, string status = "RUN")
    {
        var body = Sample(file);
        if (!body.Contains("\"status\":\"DONE\"")) throw new InvalidOperationException($"{file}: lot.status DONE 없음");
        Routes["/api/kpi"] = (HttpStatusCode.OK, body.Replace("\"status\":\"DONE\"", $"\"status\":\"{status}\""));
        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var key = request.RequestUri!.PathAndQuery;
        Asked.Add(key);
        if (Down) throw new HttpRequestException("대상 컴퓨터에서 연결을 거부했으므로 연결하지 못했습니다.");
        if (Slow > TimeSpan.Zero) await Task.Delay(Slow, ct);
        if (Delays.TryGetValue(key, out var d)) await Task.Delay(d, ct);
        if (!Routes.TryGetValue(key, out var r) && !TryLotFilter(key, out r))
            return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
        return new HttpResponseMessage(r.Code) { Content = new StringContent(r.Body, Encoding.UTF8, "application/json") };
    }

    /// <summary>
    /// W7: /api/discs?…&amp;lot=N 따로 등록이 없으면 lot 없는 응답에서 lot_id=N만 남김 (MES Api.cs /api/discs의 lot 거르기와 같게).
    /// </summary>
    private bool TryLotFilter(string key, out (HttpStatusCode Code, string Body) r)
    {
        r = default;
        var m = System.Text.RegularExpressions.Regex.Match(key, @"&lot=(\d+)");
        if (!m.Success || !Routes.TryGetValue(key.Remove(m.Index, m.Length), out var all) || all.Code != HttpStatusCode.OK) return false;
        var lot = long.Parse(m.Groups[1].Value);
        var arr = System.Text.Json.Nodes.JsonNode.Parse(all.Body)!.AsArray();
        var kept = new System.Text.Json.Nodes.JsonArray(arr.Where(d => d?["lot_id"]?.GetValue<long>() == lot).Select(d => d!.DeepClone()).ToArray());
        r = (HttpStatusCode.OK, kept.ToJsonString());
        return true;
    }

    /// <summary>MES 가짜 라인 30장 기록 (11-18 이 PC).</summary>
    public static StubMes Standard() => new StubMes()
        .On("/api/health", "health.json")
        .On("/api/lots", "lots.json")
        .On("/api/discs?limit=200", "discs.json")
        .On("/api/discs?result=NG&limit=200", "discs_ng.json")
        .On("/api/alarms?limit=500", "alarms.json")
        .On("/api/discs/18", "disc_18.json")
        .On("/api/discs/28", "disc_28.json")
        .On("/api/discs/99", "disc_404.json", HttpStatusCode.NotFound);
}

public class MesHttpTests
{
    private static readonly DateTime Now = new(2026, 11, 18, 12, 0, 0);

    private static (HttpMesClient Client, MesStatus Status, StubMes Mes) Make(StubMes? mes = null, double timeoutSec = 3)
    {
        mes ??= StubMes.Standard();
        var status = new MesStatus(isHttp: true, "http://127.0.0.1:5000");
        var client = new HttpMesClient(Options.Create(new MesOptions { Mode = "http", TimeoutSec = timeoutSec }), status, handler: mes, clock: () => Now);
        return (client, status, mes);
    }

    // ---------- 시각 (MesMapper.Time 한 곳) ----------

    [Fact]
    public void 시각은_오프셋이_없으면_그대로_있으면_이_PC_시각으로()
    {
        Assert.Equal(new DateTime(2026, 11, 18, 11, 44, 8), MesMapper.Time("2026-11-18T11:44:08"));
        Assert.Equal(new DateTime(2026, 11, 18, 11, 44, 8, 189), MesMapper.Time("2026-11-18T11:44:08.189"));
        Assert.Equal(new DateTimeOffset(2026, 11, 18, 2, 44, 8, TimeSpan.Zero).LocalDateTime, MesMapper.Time("2026-11-18T02:44:08Z"));
        Assert.Equal(new DateTimeOffset(2026, 11, 18, 11, 44, 8, TimeSpan.FromHours(9)).LocalDateTime, MesMapper.Time("2026-11-18T11:44:08+09:00"));
        Assert.Null(MesMapper.Time(null));
        Assert.Null(MesMapper.Time("이상한 값"));
    }

    // ---------- ② 원판 ----------

    [Fact]
    public async Task 원판_목록은_통과마다_한_줄이고_로트_번호와_레시피를_채운다()
    {
        var (client, status, _) = Make();
        var list = await client.GetDiscsAsync(new DiscQuery());

        Assert.Equal(30, list.Count);
        Assert.Equal(30, list.Select(d => d.Id).Distinct().Count());            // 같은 번호 재투입도 줄이 따로
        Assert.Equal(2, list.Count(d => d.No == 28));
        var first = list[0];
        Assert.Equal(28, first.No);
        Assert.Equal(2, first.Pass);
        Assert.Equal("run-1118114244-030", first.Id);
        Assert.Equal(InspectResult.Ok, first.Result);
        Assert.Equal("반출됨 (P4 4번 칸)", first.Location);
        Assert.False(first.OnLine);
        Assert.Equal(new DateTime(2026, 11, 18, 11, 44, 12), first.Time);       // 검사 시각
        Assert.Equal("AUTO-261118-114245", first.Lot);
        Assert.Equal("STD v1", first.Recipe);
        Assert.Equal("검사 시각", client.DiscTimeLabel);
        Assert.True(status.IsOnline);
        Assert.Equal(Now, status.LastOkAt);
    }

    [Fact]
    public async Task NG_원판은_불량_다이를_화면_이름으로()
    {
        var (client, _, _) = Make();
        var d18 = (await client.GetDiscsAsync(new DiscQuery())).First(d => d.No == 18);
        Assert.Equal(InspectResult.Ng, d18.Result);
        Assert.Equal("D1 끊김, D2 브리지, D3 패드누락, D4 끊김", d18.DefectText);
        Assert.Equal([DieState.Open, DieState.Bridge, DieState.MissingPad, DieState.Open], d18.Inspection!.Dies.Select(x => x.State));
    }

    [Fact]
    public async Task NG만은_NG와_판정_불가를_합쳐_최근이_위()
    {
        var mes = StubMes.Standard();
        mes.Routes["/api/discs?result=UNKNOWN&limit=200"] = (HttpStatusCode.OK, """[{"id":99,"disc":26,"pass":3,"lot_id":1,"result":"UNKNOWN","unknown_reason":"번호 불일치","state":"IN_BIN","state_label":"수거함","on_hold":false,"inspected_at":"2026-11-18T11:50:00","finished_at":"2026-11-18T11:50:02","dies":[],"marks":[],"run_id":"run-x","bin_estimated":false}]""");
        var (client, _, _) = Make(mes);
        var list = await client.GetDiscsAsync(new DiscQuery(OnlyNg: true));

        Assert.Contains("/api/discs?result=NG&limit=200", mes.Asked);
        Assert.Contains("/api/discs?result=UNKNOWN&limit=200", mes.Asked);
        Assert.Equal("run-x", list[0].Id);
        Assert.Equal("번호 불일치", list[0].DefectText);
        Assert.All(list, d => Assert.NotEqual(InspectResult.Ok, d.Result));
    }

    [Fact]
    public async Task 번호로_찾으면_no로_묻는다()
    {
        var mes = StubMes.Standard().On("/api/discs?limit=200&no=18", "discs.json");
        var (client, _, _) = Make(mes);
        await client.GetDiscsAsync(new DiscQuery(No: 18));
        Assert.Contains("/api/discs?limit=200&no=18", mes.Asked);
    }

    [Fact]
    public async Task 원판_상세는_한_문장_답_이력_재투입_목록까지()
    {
        var (client, _, _) = Make();
        var d = (await client.GetDiscAsync(18))!;

        Assert.StartsWith("18번 원판 (2번째 통과)", d.Story);
        Assert.Equal(2, d.Pass);
        Assert.Equal("AUTO-261118-114245", d.Lot);
        Assert.Equal(20, d.Steps.Count);                                          // MES timeline 그대로 (일어난 것만)
        Assert.All(d.Steps, s => Assert.NotNull(s.Ts));
        Assert.Equal("검사", d.Steps[0].Stage);
        Assert.Contains("결과 NG", d.Steps[0].Text);
        Assert.Equal("점 찍음", d.Steps.First(s => s.Text.StartsWith("D1")).Stage);
        Assert.Equal(new DateTime(2026, 11, 18, 11, 44, 8, 189), d.Steps[0].Ts);
        Assert.Equal(["run-1118114244-029", "run-1118114244-015"], d.Passes!.Select(p => p.Key));
        Assert.Equal([2, 1], d.Passes!.Select(p => p.Pass));
    }

    [Fact]
    public async Task 예전_기록은_run_id를_cycleId로_묻는다()
    {
        // cycle_id가 없는 예전 기록(11-18 MES)은 run_id가 키 → MES는 cycleId 값이 run_id와 같아도 찾아 줌
        var mes = StubMes.Standard().On("/api/discs/18?cycleId=run-1118114244-015", "disc_18_pass1.json");
        var (client, _, _) = Make(mes);
        var d = (await client.GetDiscAsync(18, "run-1118114244-015"))!;
        Assert.Equal(1, d.Pass);
        Assert.Equal("run-1118114244-015", d.Id);
    }

    [Fact]
    public async Task 기록이_없는_번호는_null이고_연결은_정상()
    {
        var (client, status, _) = Make();
        Assert.Null(await client.GetDiscAsync(99));
        Assert.True(status.IsOnline);
    }

    // ---------- ③ 알람 이력 ----------

    [Fact]
    public async Task 알람_이력은_MES_이름과_확인한_사람을_쓰고_기간은_받아서_거른다()
    {
        var (client, _, _) = Make();
        var all = await client.GetAlarmsAsync(DateTime.MinValue);
        Assert.Equal(5, all.Count);
        var a = all[0];
        Assert.Equal("5", a.AlarmId);
        Assert.Equal("FEED_JAM", a.Code);
        Assert.Equal(AlarmLevel.Alarm, a.Level);
        Assert.Equal("공급 걸림", a.Title);
        Assert.Equal("가짜 작업자", a.Handler);
        Assert.Equal(new DateTime(2026, 11, 18, 11, 43, 59), a.ClearedAt);
        Assert.Equal(AlarmLevel.Warn, all.Single(x => x.AlarmId == "1").Level);

        var late = await client.GetAlarmsAsync(new DateTime(2026, 11, 18, 11, 43, 20));
        Assert.Equal(["5", "4"], late.Select(x => x.AlarmId));
    }

    // ---------- 실패·MES 꺼짐 ----------

    [Fact]
    public async Task MES가_꺼져_있으면_조회_실패와_MES_끊김()
    {
        var mes = StubMes.Standard();
        var (client, status, _) = Make(mes);
        await client.GetDiscsAsync(new DiscQuery());                             // 한 번 성공
        mes.Down = true;

        var ex = await Assert.ThrowsAsync<MesUnavailableException>(() => client.GetDiscsAsync(new DiscQuery()));
        Assert.False(ex.NotYet);
        Assert.False(status.Online);
        Assert.Equal($"MES 연결 안 됨 · 화면 값은 {Now:HH:mm:ss} 조회 (오래됨)", status.StaleText);

        mes.Down = false;
        await client.GetDiscsAsync(new DiscQuery());                             // 다시 켜지면 복구
        Assert.True(status.Online);
        Assert.Equal("", status.StaleText);
    }

    [Fact]
    public async Task 시간_안에_답이_없으면_실패()
    {
        var mes = StubMes.Standard();
        mes.Slow = TimeSpan.FromSeconds(3);
        var (client, status, _) = Make(mes, timeoutSec: 0.5);
        var ex = await Assert.ThrowsAsync<MesUnavailableException>(() => client.GetAlarmsAsync(DateTime.MinValue));
        Assert.Contains("0.5 s 안에 응답 없음", ex.Message);
        Assert.False(status.Online);
    }

    [Fact]
    public async Task 오류_응답과_깨진_JSON도_실패로()
    {
        var mes = StubMes.Standard();
        mes.Routes["/api/alarms?limit=500"] = (HttpStatusCode.InternalServerError, "{}");
        var (client, status, _) = Make(mes);
        await Assert.ThrowsAsync<MesUnavailableException>(() => client.GetAlarmsAsync(DateTime.MinValue));

        mes.Routes["/api/alarms?limit=500"] = (HttpStatusCode.OK, "[{깨짐");
        await Assert.ThrowsAsync<MesUnavailableException>(() => client.GetAlarmsAsync(DateTime.MinValue));
        Assert.False(status.Online);
    }

    [Fact]
    public async Task 레시피는_다음_단계라_NotYet()
    {
        var (client, status, _) = Make();
        Assert.True((await Assert.ThrowsAsync<MesUnavailableException>(() => client.GetRecipesAsync())).NotYet);
        Assert.Null(status.Online);                                              // MES 상태와 상관없음
    }

    // ---------- 상태 확인 (MES ●○, 새 기록) ----------

    [Fact]
    public async Task 받은_메시지_수가_늘면_새_기록_알림()
    {
        var mes = StubMes.Standard();
        var (client, status, _) = Make(mes);
        var changed = 0;
        client.Changed += () => changed++;

        await client.PollHealthAsync();                                          // 처음은 비교만
        Assert.Equal(0, changed);
        Assert.True(status.IsOnline);
        await client.PollHealthAsync();                                          // 그대로
        Assert.Equal(0, changed);

        mes.Routes["/api/health"] = (HttpStatusCode.OK, """{"mqtt":true,"db":true,"received":600,"time":"2026-11-18T11:45:00"}""");
        await client.PollHealthAsync();
        Assert.Equal(1, changed);

        mes.Routes["/api/health"] = (HttpStatusCode.OK, """{"mqtt":false,"db":true,"received":600}""");
        await client.PollHealthAsync();
        Assert.Equal("MES가 MQTT 브로커에 못 붙음", status.Warning);

        mes.Down = true;
        await client.PollHealthAsync();                                          // 예외 없이 상태만
        Assert.False(status.Online);
    }

    // ---------- 화면 ----------

    private static WaferViewModel Wafer(IMesClient mes) => new(mes, new Rig().Commands, new FakeDialog(true), new ImmediateDispatcher());

    [Fact]
    public async Task 웨이퍼_화면은_같은_번호도_따로_보이고_고르면_상세를_조회한다()
    {
        var (client, _, mes) = Make();
        var vm = Wafer(client);
        await vm.ReloadAsync();

        Assert.Equal(30, vm.Rows.Count);
        Assert.Equal("검사 시각", vm.TimeHeader);
        Assert.Equal(["28·2", "28"], vm.Rows.Where(r => r.No == 28).Select(r => r.NoText));

        vm.Selected = vm.Rows.First(r => r.No == 18);
        await Task.Delay(50);
        Assert.Contains("/api/discs/18?cycleId=run-1118114244-029", mes.Asked);
        mes.On("/api/discs/18?cycleId=run-1118114244-029", "disc_18.json");
        vm.Selected = vm.Rows.First(r => r.No == 28);
        vm.Selected = vm.Rows.First(r => r.No == 18);
        await Task.Delay(50);
        Assert.StartsWith("18번 원판", vm.Story);
        Assert.True(vm.HasPasses);
        Assert.Equal(20, vm.Steps.Count);
        Assert.Equal("원판 #18 · 로트 AUTO-261118-114245 (2번째 통과)", vm.DetailTitle);   // W7: 로트를 제목에
    }

    [Fact]
    public async Task 웨이퍼_화면은_MES가_꺼져도_목록을_그대로_두고_안내()
    {
        var (client, _, mes) = Make();
        var vm = Wafer(client);
        await vm.ReloadAsync();
        Assert.Equal("", vm.MesNote);

        mes.Down = true;
        await vm.ReloadAsync();
        Assert.Equal(30, vm.Rows.Count);                                         // 마지막 값 유지
        Assert.StartsWith("■ MES 조회 실패", vm.MesNote);
        Assert.Contains("오래됨", vm.MesNote);

        mes.Down = false;
        await vm.ReloadAsync();
        Assert.Equal("", vm.MesNote);
    }

    [Fact]
    public async Task 레시피_조회는_다음_단계_안내만()
    {
        var (client, status, _) = Make();
        var ex = await Assert.ThrowsAsync<MesUnavailableException>(() => client.GetRecipeFieldsAsync());
        Assert.Contains("8-3", ex.Message);
        Assert.Null(status.Online);
    }

    [Fact]
    public void 위쪽_띠_MES는_가짜면_연결_진짜는_상태를_따른다()
    {
        var rig = new Rig();
        Assert.Equal("●", rig.Shell().MesDot);                                   // 가짜 MES

        var status = new MesStatus(isHttp: true, "http://127.0.0.1:5000");
        var shell = new WpfHmi.App.Shell.ShellViewModel(rig.Store, rig.Commands, Options.Create(new LineOptions { Operator = "테스트" }),
            rig.Main, rig.Wafer, rig.AlarmPage, rig.Manual, rig.Stats, rig.Recipe, mesStatus: status);
        Assert.Equal("?", shell.MesDot);
        status.ReportOk(Now);
        Assert.Equal("●", shell.MesDot);
        Assert.True(shell.MesConnected);
        status.ReportFail();
        Assert.Equal("○", shell.MesDot);
        Assert.Contains("오래됨", shell.MesToolTip);
    }
}
