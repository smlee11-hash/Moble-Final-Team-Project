using System.IO;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using WpfHmi.App.Infrastructure;
using WpfHmi.Core.Mes;
using WpfHmi.Core.Options;

namespace WpfHmi.Tests;

/// <summary>
/// 현장 시험 설정 appsettings.Field.json (11-28 실물 1장 준비). 실제 설정 파일을 임시 폴더에 복사해
/// 앱과 같은 방법(Host 환경 + AppSettings.Add)으로 읽는다. 이 PC의 appsettings.Local.json은 쓰지 않는다.
/// </summary>
public sealed class FieldSettingsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("wpfhmi-settings-").FullName;

    public FieldSettingsTests()
    {
        var app = AppDir();
        foreach (var f in new[] { "appsettings.json", "appsettings.Field.json" })
            File.Copy(Path.Combine(app, f), Path.Combine(_dir, f));
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private static string AppDir()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "WpfHmi.sln")))
                return Path.Combine(d.FullName, "src", "WpfHmi.App");
        throw new DirectoryNotFoundException("WpfHmi.sln을 찾지 못했습니다");
    }

    private IConfiguration Load(params string[] args)
    {
        var b = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = args, ContentRootPath = _dir });
        AppSettings.Add(b, args);
        return b.Configuration;
    }

    private static readonly string[] Filled =
        ["--environment=Field", "--Line:BrokerHost=10.0.0.5", "--Line:BrokerPort=1884", "--Mes:BaseUrl=http://10.0.0.6:5000"];

    [Fact]
    public void 기본_실행은_현장_설정을_안_쓴다()
    {
        var c = Load();
        var line = c.GetSection("Line").Get<LineOptions>()!;
        Assert.True(line.IsFake);
        Assert.False(line.R1StateV2);
        Assert.Null(line.StartLotEnabled);
        Assert.False(c.GetSection("Mes").Get<MesOptions>()!.IsHttp);
        Assert.Equal(10, line.MainBeltSpeedMin);
        Assert.Equal(60, line.MainBeltSpeedMax);
    }

    [Fact]
    public void Field_환경이면_MQTT_MES_http_착수_R1StateV2가_켜진다()
    {
        var c = Load(Filled);
        var line = c.GetSection("Line").Get<LineOptions>()!;
        Assert.Equal("mqtt", line.Mode);
        Assert.True(line.StartLotOn);
        Assert.True(line.R1StateV2);
        Assert.Equal(("10.0.0.5", 1884), (line.BrokerHost, line.BrokerPort));   // 주소는 명령줄(또는 Local.json)이 덮음
        var mes = c.GetSection("Mes").Get<MesOptions>()!;
        Assert.True(mes.IsHttp);
        Assert.Equal("http://10.0.0.6:5000", mes.BaseUrl);
        Assert.Equal(3, line.AckTimeoutSec);                                     // 나머지는 appsettings.json 그대로
        Assert.Equal(60, line.MainBeltSpeedMax);
    }

    [Fact]
    public void 주소_자리표시가_남으면_무엇을_채울지_알리고_시작하지_않는다()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Load("--environment=Field", "--Line:BrokerHost=10.0.0.5"));
        var listed = ex.Message.Split('\n')[0];                                   // 첫 줄 = 남은 키, 둘째 줄 = 채우는 법
        Assert.Equal("현장 설정의 자리표시가 남아 있습니다: Line:BrokerPort, Mes:BaseUrl", listed);
        Assert.Contains("appsettings.Local.json", ex.Message);
    }

    [Fact]
    public void Local_json이_현장_자리표시를_덮는다()
    {
        File.WriteAllText(Path.Combine(_dir, "appsettings.Local.json"),
            """{ "Line": { "BrokerHost": "10.0.0.7", "BrokerPort": 1883 }, "Mes": { "BaseUrl": "http://10.0.0.7:5000" } }""");
        var c = Load("--environment=Field");
        Assert.Equal("10.0.0.7", c["Line:BrokerHost"]);
        Assert.Equal("mqtt", c["Line:Mode"]);
        Assert.Empty(AppSettings.Unfilled(c));
    }
}
