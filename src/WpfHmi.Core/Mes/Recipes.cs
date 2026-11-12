using System.Text.Json;
using System.Text.Json.Serialization;

namespace WpfHmi.Core.Mes;

// 레시피 (GET /recipes, GET /recipes/{name}/{ver}, POST /recipes 제안). TODO(R6): 항목·형식 확정.

/// <summary>레시피 항목 하나의 정의 (화면 칸). Kind: "number" 또는 "choice".</summary>
public sealed record RecipeField(string Key, string Group, string Owner, string Label, string Unit, string Kind, IReadOnlyList<string>? Choices = null);

/// <summary>레시피 한 버전. 값은 문자열로 (숫자 형식 검사는 화면에서).</summary>
public sealed record RecipeInfo(string Name, int Version, DateTime CreatedAt, string Author, string Note, IReadOnlyDictionary<string, string> Values);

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
