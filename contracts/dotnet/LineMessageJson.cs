using System.Text.Json;
using System.Text.Json.Serialization;

namespace Moble.LineContracts;

public static class LineMessageJson
{
    public static JsonSerializerOptions Options { get; } = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        // WPF v0.2의 상태 문자열을 따른다. 예를 들어 C#의 EStop은 JSON에서 ESTOP이 된다.
        var names = new UppercaseNames();
        options.Converters.Add(new JsonStringEnumConverter<AckStatus>(names, allowIntegerValues: false));
        options.Converters.Add(new JsonStringEnumConverter<RunState>(names, allowIntegerValues: false));
        options.Converters.Add(new JsonStringEnumConverter<ControlMode>(names, allowIntegerValues: false));
        options.Converters.Add(new JsonStringEnumConverter<EquipmentState>(names, allowIntegerValues: false));
        options.Converters.Add(new JsonStringEnumConverter<AlarmLevel>(names, allowIntegerValues: false));
        options.Converters.Add(new JsonStringEnumConverter<DiscLocation>(JsonNamingPolicy.SnakeCaseUpper, allowIntegerValues: false));
        options.Converters.Add(new JsonStringEnumConverter<DiscResult>(names, allowIntegerValues: false));
        options.Converters.Add(new JsonStringEnumConverter<LineDockPalletState>(names, allowIntegerValues: false));
        options.Converters.Add(new JsonStringEnumConverter<LinePalletSlotState>(names, allowIntegerValues: false));
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }

    private sealed class UppercaseNames : JsonNamingPolicy
    {
        public override string ConvertName(string name) => name.ToUpperInvariant();
    }
}
