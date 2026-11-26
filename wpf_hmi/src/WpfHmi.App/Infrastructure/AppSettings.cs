using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace WpfHmi.App.Infrastructure;

/// <summary>
/// 설정 파일 읽는 순서 (뒤가 앞을 덮음):
/// appsettings.json &lt; appsettings.{환경}.json &lt; appsettings.Local.json(이 PC 전용, git 제외) &lt; 명령줄.
/// 환경은 명령줄 <c>--environment=Field</c>로 고른다 (run_hmi_field.bat). 고르지 않으면 appsettings.json만 쓴다.
/// </summary>
public static class AppSettings
{
    /// <summary>현장 시험 설정(appsettings.Field.json)의 환경 이름.</summary>
    public const string FieldEnvironment = "Field";

    /// <summary>현장 설정 파일에 남겨 둔 자리표시. 이 값이 그대로 남아 있으면 시작하지 않는다.</summary>
    public const string Placeholder = "미정 / 담당 R6 확인";

    /// <summary>자리표시로 두는 키 (현장 브로커·MES 주소). Local.json이나 명령줄로 채운다.</summary>
    public static readonly string[] PlaceholderKeys = ["Line:BrokerHost", "Line:BrokerPort", "Mes:BaseUrl"];

    /// <summary>Local.json과 명령줄을 붙이고, 자리표시가 남았으면 무엇을 채워야 하는지 알려 주며 멈춘다.</summary>
    public static void Add(HostApplicationBuilder builder, string[] args)
    {
        builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: false);
        builder.Configuration.AddCommandLine(args);

        var left = Unfilled(builder.Configuration);
        if (left.Count > 0)
            throw new InvalidOperationException(
                $"현장 설정의 자리표시가 남아 있습니다: {string.Join(", ", left)}\n" +
                "appsettings.Local.json에 넣거나 명령줄로 넘기세요. 예: run_hmi_field.bat --Line:BrokerHost=주소 --Line:BrokerPort=1883 --Mes:BaseUrl=http://주소:5000");
    }

    public static IReadOnlyList<string> Unfilled(IConfiguration config)
        => PlaceholderKeys.Where(k => config[k] == Placeholder).ToList();
}
