using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using WpfHmi.Core.Mes;
using WpfHmi.Core.Mes.Http;
using WpfHmi.Core.Models;
using WpfHmi.Core.Options;

namespace WpfHmi.Tests;

/// <summary>
/// 가짜 MES 레시피 (GET·POST /api/recipes). MES Api.cs와 같게: 같은 이름이면 버전 +1, params가 없으면 이전 버전 params 복사(R6 #151).
/// Reject = 400 {ok:false,msg}, Down = 연결 거부, Slow = 시간 초과.
/// </summary>
internal sealed class RecipeStubMes : HttpMessageHandler
{
    public JsonArray Rows { get; } = JsonNode.Parse("""
        [
          {"id":3,"name":"CIRCLE","version":1,"belt_speed_mm_s":32,"ideal_cycle_s":12,
           "params":{"inspect":{},"marking":"CIRCLE","agv":{"dock":"A"}},"note":"원 마킹","created_at":"2026-12-08T10:00:00"},
          {"id":2,"name":"DEFAULT","version":2,"belt_speed_mm_s":32,"ideal_cycle_s":12,
           "params":{"inspect":{"min_defect_mm2":0.12,"open_px":7,"blur":3},"marking":"DOT","spc_n":3},"note":"첫 실물 착수 시험 (벨트 32 mm/s)","created_at":"2026-12-01T09:00:00"},
          {"id":1,"name":"DEFAULT","version":1,"belt_speed_mm_s":50,"ideal_cycle_s":12,
           "params":{"inspect":{"min_defect_mm2":0.12,"open_px":7},"marking":"DOT","spc_n":3},"note":"기본 레시피","created_at":"2026-11-18T09:00:00"}
        ]
        """)!.AsArray();

    public List<string> Posts { get; } = [];
    public string? Reject { get; set; }
    public bool Down { get; set; }
    public TimeSpan Slow { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (Down) throw new HttpRequestException("대상 컴퓨터에서 연결을 거부했으므로 연결하지 못했습니다.");
        if (Slow > TimeSpan.Zero) await Task.Delay(Slow, ct);
        var path = request.RequestUri!.AbsolutePath;
        if (path != "/api/recipes") return Json(HttpStatusCode.NotFound, "{}");
        if (request.Method == HttpMethod.Get) return Json(HttpStatusCode.OK, Rows.ToJsonString());

        var body = await request.Content!.ReadAsStringAsync(ct);
        Posts.Add(body);
        if (Reject is not null) return Json(HttpStatusCode.BadRequest, $$"""{"ok":false,"msg":"{{Reject}}"}""");
        var b = JsonNode.Parse(body)!.AsObject();
        var name = (string)b["name"]!;
        var v = Rows.Where(r => (string)r!["name"]! == name).Select(r => (int)r!["version"]!).DefaultIfEmpty(0).Max() + 1;
        var prev = Rows.FirstOrDefault(r => (string)r!["name"]! == name)?["params"]?.DeepClone();
        var row = new JsonObject
        {
            ["id"] = Rows.Count + 1, ["name"] = name, ["version"] = v,
            ["belt_speed_mm_s"] = b["beltSpeedMmS"]?.DeepClone() ?? 50, ["ideal_cycle_s"] = b["idealCycleS"]?.DeepClone() ?? 12,
            ["params"] = b["params"]?.DeepClone() ?? prev ?? new JsonObject(), ["note"] = b["note"]?.DeepClone(), ["created_at"] = "2026-12-09T11:00:00",
        };
        Rows.Insert(0, row);
        return Json(HttpStatusCode.OK, $$"""{"ok":true,"id":{{row["id"]}},"version":{{v}}}""");
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string body)
        => new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}

/// <summary>W-8 8-3: ⑥ 레시피를 진짜 MES(/api/recipes)로. 레시피 행 = name·version·belt_speed_mm_s·ideal_cycle_s·params·note·created_at.</summary>
public class RecipeMesTests
{
    private static (HttpMesClient Client, MesStatus Status, RecipeStubMes Mes) Make(double timeoutSec = 3)
    {
        var mes = new RecipeStubMes();
        var status = new MesStatus(isHttp: true, "http://127.0.0.1:5000");
        var client = new HttpMesClient(Options.Create(new MesOptions { Mode = "http", TimeoutSec = timeoutSec }), status, handler: mes,
            clock: () => new DateTime(2026, 12, 9, 12, 0, 0));
        return (client, status, mes);
    }

    private static Dictionary<string, string> Values(RecipeInfo r) => new(r.Values);

    [Fact]
    public async Task 목록은_MES_행을_칸_값으로_바꾼다()
    {
        var (client, status, _) = Make();
        var list = await client.GetRecipesAsync();
        Assert.Equal(["CIRCLE v1", "DEFAULT v2", "DEFAULT v1"], list.Select(r => $"{r.Name} v{r.Version}"));
        var d = list[1];
        Assert.Equal("32", d.Values[RecipeFormat.BeltSpeed]);
        Assert.Equal("12", d.Values[RecipeFormat.IdealCycle]);
        Assert.Equal("0.12", d.Values["inspect.min_defect_mm2"]);
        Assert.Equal("7", d.Values["inspect.open_px"]);
        Assert.Equal("DOT", d.Values["marking"]);
        Assert.Equal("3", d.Values["spc_n"]);
        Assert.Equal("첫 실물 착수 시험 (벨트 32 mm/s)", d.Note);
        Assert.Equal(new DateTime(2026, 12, 1, 9, 0, 0), d.CreatedAt);
        Assert.Equal("", list[0].Values["inspect.min_defect_mm2"]);           // 빈 inspect = CAM1 시작 설정 사용 → 빈 칸
        Assert.True(status.Online);
    }

    [Fact]
    public async Task 칸은_MES_형식이고_마킹_선택지는_MES에_있는_값()
    {
        var (client, _, _) = Make();
        var fields = await client.GetRecipeFieldsAsync();
        Assert.Equal([RecipeFormat.BeltSpeed, RecipeFormat.IdealCycle, "inspect.min_defect_mm2", "inspect.open_px", "marking", "spc_n"],
            fields.Select(f => f.Key));
        var belt = fields[0];
        Assert.Equal(("mm/s", 10.0, 60.0, true), (belt.Unit, belt.Min, belt.Max, belt.Integer));
        var marking = fields.Single(f => f.Key == "marking");
        Assert.Equal("choice", marking.Kind);
        Assert.Equal(["CIRCLE", "DOT"], marking.Choices);
    }

    [Theory]
    [InlineData("9", false)]
    [InlineData("61", false)]
    [InlineData("32.5", false)]
    [InlineData("빠름", false)]
    [InlineData("", false)]
    [InlineData("10", true)]
    [InlineData("60", true)]
    public void 벨트_속도는_10에서_60_정수만(string value, bool ok)
    {
        var belt = RecipeFormat.Fields(["DOT"]).Single(f => f.Key == RecipeFormat.BeltSpeed);
        Assert.Equal(ok, belt.Check(value) is null);
    }

    [Fact]
    public async Task 범위_밖_속도는_MES에_보내지_않고_거부()
    {
        var (client, status, mes) = Make();
        var d2 = (await client.GetRecipesAsync())[1];
        var v = Values(d2);
        v[RecipeFormat.BeltSpeed] = "80";
        var ex = await Assert.ThrowsAsync<MesUnavailableException>(() => client.SaveRecipeAsync("DEFAULT", v, "테스트", "변경", 2));
        Assert.Contains("벨트 속도", ex.Message);
        Assert.Contains("10~60", ex.Message);
        Assert.Empty(mes.Posts);
        Assert.True(status.Online);                                              // MES 탓이 아님
    }

    [Fact]
    public async Task 저장_본문은_MES_규격이고_params의_모르는_키를_보존()
    {
        var (client, _, mes) = Make();
        var d2 = (await client.GetRecipesAsync())[1];
        var v = Values(d2);
        v[RecipeFormat.BeltSpeed] = "40";
        v["inspect.open_px"] = "9";
        v["marking"] = "CIRCLE";
        var saved = await client.SaveRecipeAsync("DEFAULT", v, "테스트", "v2에서 3개 변경", 2);

        var body = JsonNode.Parse(Assert.Single(mes.Posts))!.AsObject();
        Assert.Equal(["name", "beltSpeedMmS", "idealCycleS", "params", "note"], body.Select(p => p.Key));
        Assert.Equal("DEFAULT", (string)body["name"]!);
        Assert.Equal(40, (int)body["beltSpeedMmS"]!);
        Assert.Equal(12, (double)body["idealCycleS"]!);
        Assert.Equal("""{"inspect":{"min_defect_mm2":0.12,"open_px":9,"blur":3},"marking":"CIRCLE","spc_n":3}""", body["params"]!.ToJsonString());
        Assert.Contains("v2에서 3개 변경", (string)body["note"]!);
        Assert.Contains("테스트", (string)body["note"]!);                       // MES엔 작성자 칸이 없음 → 메모에

        Assert.Equal(("DEFAULT", 3), (saved.Name, saved.Version));               // 저장 뒤 목록 다시 읽음
        Assert.Equal("40", saved.Values[RecipeFormat.BeltSpeed]);
        Assert.Equal("CIRCLE", saved.Values["marking"]);
    }

    [Fact]
    public async Task 빈_칸은_params에서_빼고_다른_키는_그대로()
    {
        var (client, _, mes) = Make();
        var circle = (await client.GetRecipesAsync())[0];
        var v = Values(circle);
        v[RecipeFormat.BeltSpeed] = "30";
        await client.SaveRecipeAsync("CIRCLE", v, "-", "속도", 1);
        var p = JsonNode.Parse(Assert.Single(mes.Posts))!["params"]!.ToJsonString();
        Assert.Equal("""{"inspect":{},"marking":"CIRCLE","agv":{"dock":"A"}}""", p);
    }

    [Fact]
    public async Task 옛_버전을_고쳐_저장하면_그_버전의_params에서_시작()
    {
        var (client, _, mes) = Make();
        var d1 = (await client.GetRecipesAsync())[2];
        var v = Values(d1);
        v["spc_n"] = "5";
        await client.SaveRecipeAsync("DEFAULT", v, "-", "", 1);
        var p = JsonNode.Parse(Assert.Single(mes.Posts))!["params"]!.ToJsonString();
        Assert.Equal("""{"inspect":{"min_defect_mm2":0.12,"open_px":7},"marking":"DOT","spc_n":5}""", p);   // v2의 blur 안 섞임
    }

    [Fact]
    public async Task MES가_거부하면_사유를_담고_MES_연결은_그대로()
    {
        var (client, status, mes) = Make();
        var v = Values((await client.GetRecipesAsync())[1]);
        v["spc_n"] = "4";
        mes.Reject = "이름 필요";
        var ex = await Assert.ThrowsAsync<MesUnavailableException>(() => client.SaveRecipeAsync("DEFAULT", v, "-", "", 2));
        Assert.Contains("이름 필요", ex.Message);
        Assert.Contains("거부", ex.Message);
        Assert.True(status.Online);
    }

    [Fact]
    public async Task MES가_답이_없으면_응답_없음()
    {
        var (client, status, mes) = Make(timeoutSec: 0.5);
        var v = Values((await client.GetRecipesAsync())[1]);
        v["spc_n"] = "4";
        mes.Slow = TimeSpan.FromSeconds(3);
        var ex = await Assert.ThrowsAsync<MesUnavailableException>(() => client.SaveRecipeAsync("DEFAULT", v, "-", "", 2));
        Assert.Contains("응답 없음", ex.Message);
        Assert.False(status.Online);
    }

    [Fact]
    public void 가짜_레시피_파일도_MES와_같은_칸()
    {
        var f = RecipeFile.Load(Path.Combine(AppContext.BaseDirectory, "fake_recipes.json")).ToFields();
        var real = RecipeFormat.Fields(["CIRCLE", "DOT"]);
        Assert.Equal(real.Select(x => (x.Key, x.Label, x.Unit, x.Min, x.Max, x.Integer, x.Optional)),
            f.Select(x => (x.Key, x.Label, x.Unit, x.Min, x.Max, x.Integer, x.Optional)));
    }

    // ---------- ⑥ 화면 ----------

    private static async Task<(Rig Rig, RecipeStubMes Mes)> Screen()
    {
        var (client, _, mes) = Make();
        var rig = new Rig(mes: client);
        rig.Source.Push(new StateMessage(new LineStateInfo(RunState.Running, ControlMode.Auto, "DEFAULT", 2, "L-1", 0)));
        rig.Recipe.IsSelected = true;
        await rig.Recipe.ReloadAsync();
        return (rig, mes);
    }

    [Fact]
    public async Task 화면은_사용_중_버전을_고르고_범위_밖이면_저장_막힘()
    {
        var (rig, _) = await Screen();
        Assert.Equal("DEFAULT v2", rig.Recipe.SelectedTitle);                   // R1 line/state recipe·recipeVersion
        Assert.True(rig.Recipe.Selected!.InUse);
        var belt = rig.Recipe.Groups.SelectMany(g => g.Fields).Single(f => f.Field.Key == RecipeFormat.BeltSpeed);
        belt.Value = "70";
        Assert.True(belt.Invalid);
        Assert.False(rig.Recipe.SaveNewVersionCommand.CanExecute(null));
        Assert.Contains("10~60", rig.Recipe.EditState);
        belt.Value = "45";
        Assert.True(rig.Recipe.SaveNewVersionCommand.CanExecute(null));
    }

    [Fact]
    public async Task 화면_저장_성공하면_새_버전이_골라진다()
    {
        var (rig, mes) = await Screen();
        rig.Recipe.Groups.SelectMany(g => g.Fields).Single(f => f.Field.Key == "spc_n").Value = "5";
        await rig.Recipe.SaveNewVersionCommand.ExecuteAsync(null);
        Assert.Single(mes.Posts);
        Assert.Equal("DEFAULT v3", rig.Recipe.SelectedTitle);
        Assert.Contains("저장됨", rig.Recipe.SaveResult);
    }

    [Fact]
    public async Task 화면_저장이_거부되면_사유를_보이고_고친_값은_유지()
    {
        var (rig, mes) = await Screen();
        var spc = rig.Recipe.Groups.SelectMany(g => g.Fields).Single(f => f.Field.Key == "spc_n");
        spc.Value = "5";
        mes.Reject = "DB 잠김";
        await rig.Recipe.SaveNewVersionCommand.ExecuteAsync(null);
        Assert.Contains("DB 잠김", rig.Recipe.SaveResult);
        Assert.Equal("DEFAULT v2", rig.Recipe.SelectedTitle);
        Assert.Equal("5", spc.Value);
        Assert.True(spc.Changed);

        mes.Reject = null;
        mes.Down = true;
        await rig.Recipe.SaveNewVersionCommand.ExecuteAsync(null);
        Assert.Contains("저장 못 함", rig.Recipe.SaveResult);
        Assert.Equal("5", spc.Value);
    }
}
