using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WpfHmi.Core.Mes.Http;

/// <summary>
/// MES 레시피 행(MesRecipe) ↔ 화면 레시피(RecipeInfo)·저장 본문. 8-3.
/// params 안 칸은 점 경로("inspect.open_px"). 저장할 때는 고친 버전의 params 전체를 복사해 아는 칸만 바꾼다 → 모르는 키 보존.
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

    /// <summary>
    /// 저장 본문 (MES Api.cs RecipeReq, 이름은 ASP.NET 기본 camelCase): name·beltSpeedMmS·idealCycleS·params(전체)·note.
    /// baseParams = 고친 버전의 params 원문. 빈 칸 = params에서 뺌 (없던 칸이면 그대로 없음).
    /// </summary>
    public static JsonObject SaveBody(string name, IReadOnlyDictionary<string, string> values, IReadOnlyList<RecipeField> fields,
        string? baseParams, string note)
    {
        var p = Params(baseParams);
        foreach (var f in fields.Where(f => RecipeFormat.ParamKeys.Contains(f.Key)))
        {
            if (!values.TryGetValue(f.Key, out var raw)) continue;
            var v = raw.Trim();
            Set(p, f.Key, v.Length == 0 ? null : f.Kind == "choice" ? JsonValue.Create(v) : Number(v, f.Integer));
        }
        return new JsonObject
        {
            ["name"] = name,
            ["beltSpeedMmS"] = Number(values[RecipeFormat.BeltSpeed].Trim(), integer: true),
            ["idealCycleS"] = Number(values[RecipeFormat.IdealCycle].Trim(), integer: false),
            ["params"] = p,
            ["note"] = note,
        };
    }

    private static JsonObject Params(JsonElement? e)
        => e is { ValueKind: JsonValueKind.Object } o ? (JsonNode.Parse(o.GetRawText()) as JsonObject ?? []) : [];

    private static JsonObject Params(string? json)
        => string.IsNullOrWhiteSpace(json) ? [] : JsonNode.Parse(json) as JsonObject ?? [];

    private static JsonNode? Find(JsonObject p, string path)
    {
        JsonNode? cur = p;
        foreach (var part in path.Split('.'))
            cur = cur is JsonObject o && o.TryGetPropertyValue(part, out var next) ? next : null;
        return cur;
    }

    private static void Set(JsonObject p, string path, JsonNode? value)
    {
        var parts = path.Split('.');
        var cur = p;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            if (cur[parts[i]] is JsonObject child) { cur = child; continue; }
            if (value is null) return;                       // 지울 값인데 상위가 없음 → 할 일 없음
            child = [];
            cur[parts[i]] = child;
            cur = child;
        }
        if (value is null) cur.Remove(parts[^1]);
        else cur[parts[^1]] = value;
    }

    private static string Text(JsonNode? n) => n switch
    {
        null => "",
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonValue v when v.TryGetValue<double>(out var d) => Num(d),
        _ => n.ToJsonString(),
    };

    private static JsonNode Number(string v, bool integer)
    {
        var d = double.Parse(v, NumberStyles.Float, CultureInfo.InvariantCulture);
        return integer || d == Math.Floor(d) && Math.Abs(d) < 1e15 ? JsonValue.Create((long)d) : JsonValue.Create(d);
    }

    private static string Num(double d) => d.ToString("0.###############", CultureInfo.InvariantCulture);
}
