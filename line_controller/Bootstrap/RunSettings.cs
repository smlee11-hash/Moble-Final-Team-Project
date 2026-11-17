namespace LineController;

internal sealed record RunSettings(string Host, int Port, bool UseTls, bool R2Ready, bool R2StartSucceeds)
{
    public static RunSettings Load()
    {
        string host = Environment.GetEnvironmentVariable("R1_MQTT_HOST")?.Trim() ?? "127.0.0.1";
        bool tls = ReadBool("R1_MQTT_TLS", false);
        string? port = Environment.GetEnvironmentVariable("R1_MQTT_PORT");
        int portNumber = tls ? 8883 : 1883;

        if (host.Length == 0)
            throw new ArgumentException("R1_MQTT_HOST에 브로커 주소를 입력하세요.");

        if (port is not null && (!int.TryParse(port, out portNumber) || portNumber is < 1 or > 65535))
            throw new ArgumentException("R1_MQTT_PORT는 1~65535 사이의 정수여야 합니다.");

        return new(host, portNumber, tls, ReadBool("R1_SIM_R2_READY", true),
            ReadBool("R1_SIM_R2_START_SUCCEEDS", true));
    }

    public static int ReadPositiveSetting(string setting, int fallback)
    {
        string? raw = Environment.GetEnvironmentVariable(setting);
        if (raw is null)
            return fallback;
        if (!int.TryParse(raw, out int value) || value <= 0)
            throw new ArgumentException($"{setting}은 양의 정수여야 합니다.");
        return value;
    }

    private static bool ReadBool(string name, bool defaultValue)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        if (value is null)
            return defaultValue;

        if (!bool.TryParse(value, out bool parsed))
            throw new ArgumentException($"{name}은 true 또는 false여야 합니다.");

        return parsed;
    }
}
