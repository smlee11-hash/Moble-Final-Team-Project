using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace WpfHmi.Core.Mes;

// 레시피 (MES GET·POST /api/recipes, mes/src/WaferMes/Api.cs). 칸 정의는 RecipeFormat 한 곳.

/// <summary>레시피 항목 하나의 정의 (화면 칸, 읽기 전용). Kind: "number" 또는 "choice".</summary>
public sealed record RecipeField(string Key, string Group, string Owner, string Label, string Unit, string Kind, IReadOnlyList<string>? Choices = null);

/// <summary>
/// 레시피 한 버전 (보기 전용). 값은 문자열로.
/// ParamsJson = MES params 원문 (진짜 MES만) — 칸에 없는 키도 보여 주려고 보관.
/// </summary>
public sealed record RecipeInfo(string Name, int Version, DateTime CreatedAt, string Author, string Note, IReadOnlyDictionary<string, string> Values,
    string? ParamsJson = null);

/// <summary>
/// MES 레시피 행 → 화면 칸 (8-3, 보기 전용). 근거: mes/src/WaferMes/Api.cs /api/recipes, mes/README "CIRCLE 레시피 등록", Data/Db.cs 기본 레시피.
/// 칸 키: belt_speed_mm_s·ideal_cycle_s는 행의 열, 나머지는 params 안 경로 ("inspect.open_px" = params.inspect.open_px).
/// 레시피 수정·새 버전은 MES 웹 「로트 · 레시피」 (11-18·12-09 결정) — WPF는 보기·비교만.
/// </summary>
public static class RecipeFormat
{
    public const string BeltSpeed = "belt_speed_mm_s";
    public const string IdealCycle = "ideal_cycle_s";

    /// <summary>params 안 칸 (점으로 경로).</summary>
    public static readonly string[] ParamKeys = ["inspect.min_defect_mm2", "inspect.open_px", "marking", "spc_n"];

    /// <summary>화면 칸. markings = 마킹 방식 선택지 (지금 MES 레시피에 있는 값).</summary>
    public static IReadOnlyList<RecipeField> Fields(IReadOnlyList<string> markings) =>
    [
        new(BeltSpeed, "이송", "R2", "벨트 속도", "mm/s", "number"),
        new(IdealCycle, "OEE", "R6 MES", "이상 사이클", "s", "number"),
        new("inspect.min_defect_mm2", "검사", "R3", "최소 불량 면적", "mm²", "number"),
        new("inspect.open_px", "검사", "R3", "open_px", "px", "number"),
        new("marking", "마킹", "R5", "마킹 방식", "", "choice", markings),
        new("spc_n", "SPC", "R6 MES", "SPC n", "장", "number"),
    ];

    /// <summary>칸에 없는 params 값 ("inspect.blur = 3 · agv.dock = A"). 없으면 "".</summary>
    public static string Extras(string? paramsJson)
    {
        if (string.IsNullOrWhiteSpace(paramsJson) || JsonNode.Parse(paramsJson) is not JsonObject root) return "";
        var found = new List<string>();
        void Walk(JsonObject o, string prefix)
        {
            foreach (var (k, v) in o)
            {
                var path = prefix.Length == 0 ? k : $"{prefix}.{k}";
                if (v is JsonObject child) Walk(child, path);
                else if (!ParamKeys.Contains(path)) found.Add($"{path} = {(v is JsonValue jv && jv.TryGetValue<string>(out var t) ? t : v?.ToJsonString() ?? "null")}");
            }
        }
        Walk(root, "");
        return string.Join(" · ", found);
    }
}

/// <summary>레시피 파일 (가짜 MES용 fake_recipes.json).</summary>
public sealed class RecipeFile
{
    [JsonPropertyName("fields")] public List<FieldDto> Fields { get; set; } = [];
    [JsonPropertyName("recipes")] public List<RecipeDto> Recipes { get; set; } = [];

    public sealed class FieldDto
    {
        [JsonPropertyName("key")] public string Key { get; set; } = "";
        [JsonPropertyName("group")] public string Group { get; set; } = "";
        [JsonPropertyName("owner")] public string Owner { get; set; } = "";
        [JsonPropertyName("label")] public string Label { get; set; } = "";
        [JsonPropertyName("unit")] public string Unit { get; set; } = "";
        [JsonPropertyName("kind")] public string Kind { get; set; } = "number";
        [JsonPropertyName("choices")] public List<string>? Choices { get; set; }
    }

    public sealed class RecipeDto
    {
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("version")] public int Version { get; set; }
        [JsonPropertyName("createdAt")] public DateTime CreatedAt { get; set; }
        [JsonPropertyName("author")] public string Author { get; set; } = "-";
        [JsonPropertyName("note")] public string Note { get; set; } = "";
        [JsonPropertyName("values")] public Dictionary<string, string> Values { get; set; } = [];
    }

    public static RecipeFile Load(string path)
        => JsonSerializer.Deserialize<RecipeFile>(File.ReadAllText(path)) ?? new RecipeFile();

    public IReadOnlyList<RecipeField> ToFields()
        => Fields.Select(f => new RecipeField(f.Key, f.Group, f.Owner, f.Label, f.Unit, f.Kind, f.Choices)).ToList();

    public IEnumerable<RecipeInfo> ToRecipes()
        => Recipes.Select(r => new RecipeInfo(r.Name, r.Version, r.CreatedAt, r.Author, r.Note, r.Values));
}
