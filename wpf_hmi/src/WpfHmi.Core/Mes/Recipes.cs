using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WpfHmi.Core.Mes;

// 레시피 (MES GET·POST /api/recipes, mes/src/WaferMes/Api.cs). 칸 정의는 RecipeFormat 한 곳.

/// <summary>
/// 레시피 항목 하나의 정의 (화면 칸). Kind: "number" 또는 "choice".
/// Min·Max·Integer = 숫자 범위 (null이면 검사 안 함), Optional = 빈 칸 허용 (빈 칸 = params에서 뺌).
/// </summary>
public sealed record RecipeField(string Key, string Group, string Owner, string Label, string Unit, string Kind, IReadOnlyList<string>? Choices = null,
    double? Min = null, double? Max = null, bool Integer = false, bool Optional = false)
{
    /// <summary>값 검사: 맞으면 null, 아니면 사유 (예: "벨트 속도: 10~60 정수").</summary>
    public string? Check(string? value)
    {
        var v = (value ?? "").Trim();
        if (v.Length == 0) return Optional ? null : $"{Label}: 값 필요";
        if (Kind == "choice") return null;
        if (!double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var x) || double.IsNaN(x) || double.IsInfinity(x))
            return $"{Label}: 숫자가 아님";
        var bad = (Integer && x != Math.Floor(x)) || (Min is double lo && x < lo) || (Max is double hi && x > hi);
        if (!bad) return null;
        var range = (Min, Max) switch
        {
            (double lo2, double hi2) => $"{Num(lo2)}~{Num(hi2)}",
            (double lo2, null) => $"{Num(lo2)} 이상",
            (null, double hi2) => $"{Num(hi2)} 이하",
            _ => "",
        };
        return $"{Label}: {range}{(Integer ? (range.Length > 0 ? " 정수" : "정수") : "")}{(Unit.Length > 0 ? $" {Unit}" : "")}".TrimEnd();
    }

    private static string Num(double x) => x.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// 레시피 한 버전. 값은 문자열로 (검사는 <see cref="RecipeField.Check"/>).
/// ParamsJson = MES params 원문 (진짜 MES만) — 저장할 때 모르는 키를 그대로 두려고 보관.
/// </summary>
public sealed record RecipeInfo(string Name, int Version, DateTime CreatedAt, string Author, string Note, IReadOnlyDictionary<string, string> Values,
    string? ParamsJson = null);

/// <summary>
/// MES 레시피 행 ↔ 화면 칸 (8-3). 근거: mes/src/WaferMes/Api.cs /api/recipes, mes/README "CIRCLE 레시피 등록", Data/Db.cs 기본 레시피.
/// 칸 키: belt_speed_mm_s·ideal_cycle_s는 행의 열, 나머지는 params 안 경로 ("inspect.open_px" = params.inspect.open_px).
/// 벨트 속도 10~60 mm/s 정수 = R2 펌웨어 범위. 나머지 범위는 미정 (음수만 막음).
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
        new(BeltSpeed, "이송", "R2", "벨트 속도", "mm/s", "number", Min: 10, Max: 60, Integer: true),
        new(IdealCycle, "OEE", "R6 MES", "이상 사이클", "s", "number", Min: 0),
        new("inspect.min_defect_mm2", "검사", "R3", "최소 불량 면적", "mm²", "number", Min: 0, Optional: true),
        new("inspect.open_px", "검사", "R3", "open_px", "px", "number", Min: 0, Integer: true, Optional: true),
        new("marking", "마킹", "R5", "마킹 방식", "", "choice", markings, Optional: true),
        new("spc_n", "SPC", "R6 MES", "SPC n", "장", "number", Min: 1, Integer: true, Optional: true),
    ];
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
        [JsonPropertyName("min")] public double? Min { get; set; }
        [JsonPropertyName("max")] public double? Max { get; set; }
        [JsonPropertyName("integer")] public bool Integer { get; set; }
        [JsonPropertyName("optional")] public bool Optional { get; set; }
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
        => Fields.Select(f => new RecipeField(f.Key, f.Group, f.Owner, f.Label, f.Unit, f.Kind, f.Choices, f.Min, f.Max, f.Integer, f.Optional)).ToList();

    public IEnumerable<RecipeInfo> ToRecipes()
        => Recipes.Select(r => new RecipeInfo(r.Name, r.Version, r.CreatedAt, r.Author, r.Note, r.Values));
}
