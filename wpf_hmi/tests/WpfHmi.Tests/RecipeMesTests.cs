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
/// 가짜 MES 레시피 (GET /api/recipes, MES Api.cs 응답 모양). Down = 연결 거부. WPF는 읽기만 (12-09 결정: 수정·새 버전은 MES 웹).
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

    public bool Down { get; set; }
    public List<string> Methods { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Methods.Add(request.Method.Method);
        if (Down) throw new HttpRequestException("대상 컴퓨터에서 연결을 거부했으므로 연결하지 못했습니다.");
        if (request.RequestUri!.AbsolutePath != "/api/recipes" || request.Method != HttpMethod.Get)
            return Task.FromResult(Json(HttpStatusCode.NotFound, "{}"));
        return Task.FromResult(Json(HttpStatusCode.OK, Rows.ToJsonString()));
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string body)
        => new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}

/// <summary>W-8 8-3: ⑥ 레시피 보기 전용 (진짜 MES GET /api/recipes). 레시피 행 = name·version·belt_speed_mm_s·ideal_cycle_s·params·note·created_at.</summary>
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
        Assert.Equal(["R2", "R6 MES", "R3", "R3", "R5", "R6 MES"], fields.Select(f => f.Owner));   // 값별 담당
        Assert.Equal("mm/s", fields[0].Unit);
        var marking = fields.Single(f => f.Key == "marking");
        Assert.Equal("choice", marking.Kind);
        Assert.Equal(["CIRCLE", "DOT"], marking.Choices);
    }

    [Fact]
    public void 칸에_없는_params_키도_보인다()
    {
        Assert.Equal("inspect.blur = 3", RecipeFormat.Extras("""{"inspect":{"min_defect_mm2":0.12,"open_px":7,"blur":3},"marking":"DOT","spc_n":3}"""));
        Assert.Equal("agv.dock = A", RecipeFormat.Extras("""{"inspect":{},"marking":"CIRCLE","agv":{"dock":"A"}}"""));
        Assert.Equal("", RecipeFormat.Extras("""{"inspect":{},"marking":"CIRCLE"}"""));
        Assert.Equal("", RecipeFormat.Extras(null));
    }

    [Fact]
    public async Task MES가_꺼지면_조회_실패()
    {
        var (client, status, mes) = Make();
        mes.Down = true;
        await Assert.ThrowsAsync<MesUnavailableException>(() => client.GetRecipesAsync());
        Assert.False(status.Online);
    }

    [Fact]
    public void 가짜_레시피_파일도_MES와_같은_칸()
    {
        var f = RecipeFile.Load(Path.Combine(AppContext.BaseDirectory, "fake_recipes.json")).ToFields();
        var real = RecipeFormat.Fields(["CIRCLE", "DOT"]);
        Assert.Equal(real.Select(x => (x.Key, x.Group, x.Owner, x.Label, x.Unit, x.Kind)),
            f.Select(x => (x.Key, x.Group, x.Owner, x.Label, x.Unit, x.Kind)));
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
    public async Task 화면은_사용_중_버전을_고르고_값과_params를_보인다()
    {
        var (rig, mes) = await Screen();
        Assert.Equal("DEFAULT v2", rig.Recipe.SelectedTitle);                   // R1 line/state recipe·recipeVersion
        Assert.True(rig.Recipe.Selected!.InUse);
        Assert.StartsWith("사용 중", rig.Recipe.Selected.Sub);
        Assert.Equal(["이송 (R2)", "OEE (R6 MES)", "검사 (R3)", "마킹 (R5)", "SPC (R6 MES)"], rig.Recipe.Groups.Select(g => g.Title));
        var values = rig.Recipe.Groups.SelectMany(g => g.Fields).ToDictionary(f => f.Field.Key, f => f.Value);
        Assert.Equal("32", values[RecipeFormat.BeltSpeed]);
        Assert.Equal("0.12", values["inspect.min_defect_mm2"]);
        Assert.Equal("DOT", values["marking"]);
        Assert.Equal("inspect.blur = 3", rig.Recipe.ExtraParams);
        Assert.All(mes.Methods, m => Assert.Equal("GET", m));                   // MES에 쓰지 않음
    }

    [Fact]
    public async Task 화면_이전_버전과_비교()
    {
        var (rig, _) = await Screen();
        Assert.Equal("v1와 비교", rig.Recipe.CompareLabel);
        rig.Recipe.Comparing = true;
        var belt = rig.Recipe.Groups.SelectMany(g => g.Fields).Single(f => f.Field.Key == RecipeFormat.BeltSpeed);
        Assert.Equal("50", belt.CompareValue);
        Assert.True(belt.CompareDiffers);
        Assert.False(rig.Recipe.Groups.SelectMany(g => g.Fields).Single(f => f.Field.Key == "spc_n").CompareDiffers);
    }

    [Fact]
    public async Task 화면은_MES가_꺼져도_목록을_두고_안내()
    {
        var (rig, mes) = await Screen();
        mes.Down = true;
        await rig.Recipe.ReloadAsync();
        Assert.Equal(3, rig.Recipe.Recipes.Count);                               // 마지막 값 유지
        Assert.StartsWith("■ MES 조회 실패", rig.Recipe.MesNote);
        mes.Down = false;
        await rig.Recipe.ReloadAsync();
        Assert.Equal("", rig.Recipe.MesNote);
    }
}
