using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WpfHmi.Core.Mes.Http;

/// <summary>
/// MES 레시피 행(MesRecipe) → 화면 레시피(RecipeInfo). 8-3, 보기 전용.
/// params 안 칸은 점 경로("inspect.open_px"). params 원문은 RecipeInfo.ParamsJson에 두어 칸에 없는 키도 보여 줌.
/// </summary>
public static class MesRecipeMapper
{
    public static RecipeInfo Recipe(MesRecipe r)
    {
        var p = Params(r.Params);
        var values = new Dictionary<string, string>
        {
            [RecipeFormat.BeltSpeed] = Num(r.BeltSpeedMmS),
            [RecipeFormat.IdealCycle] = Num(r.IdealCycleS),
        };
        foreach (var key in RecipeFormat.ParamKeys) values[key] = Text(Find(p, key));
        return new RecipeInfo(r.Name, r.Version, MesMapper.Time(r.CreatedAt) ?? DateTime.MinValue, "-", r.Note ?? "", values, p.ToJsonString());
    }

    /// <summary>마킹 방식 선택지: 지금 MES 레시피에 있는 값 (가나다 순, 빈 값 뺌).</summary>
    public static IReadOnlyList<string> Markings(IEnumerable<RecipeInfo> recipes)
        => recipes.Select(r => r.Values.GetValueOrDefault("marking", "")).Where(m => m.Length > 0)
            .Distinct().OrderBy(m => m, StringComparer.Ordinal).ToList();

    private static JsonObject Params(JsonElement? e)
        => e is { ValueKind: JsonValueKind.Object } o ? (JsonNode.Parse(o.GetRawText()) as JsonObject ?? []) : [];

    private static JsonNode? Find(JsonObject p, string path)
    {
        JsonNode? cur = p;
        foreach (var part in path.Split('.'))
            cur = cur is JsonObject o && o.TryGetPropertyValue(part, out var next) ? next : null;
        return cur;
    }

    private static string Text(JsonNode? n) => n switch
    {
        null => "",
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonValue v when v.TryGetValue<double>(out var d) => Num(d),
        _ => n.ToJsonString(),
    };

    private static string Num(double d) => d.ToString("0.###############", CultureInfo.InvariantCulture);
}
