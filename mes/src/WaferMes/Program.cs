// Wafer Line MES — 2팀 최종 프로젝트 R6 (MES 서버 · DB · 웹)
// 실행: dotnet run --project src/WaferMes   (또는 Visual Studio에서 F5)
// 설정: src/WaferMes/appsettings.json 의 "Mes" 구역
using WaferMes;
using WaferMes.Data;
using WaferMes.Services;

var builder = WebApplication.CreateBuilder(args);
var opt = builder.Configuration.GetSection("Mes").Get<MesOptions>() ?? new MesOptions();

// sql/schema_mysql.sql 만들기: dotnet run --project src/WaferMes -- --print-schema mysql
if (args.Length >= 2 && args[0] == "--print-schema")
{
    Console.Write(new Db(new DatabaseOptions { Provider = args[1] }).SchemaSql());
    return;
}

var db = new Db(opt.Database);
try
{
    db.Init(opt, () => DateTime.Now);
}
catch (Exception ex)
{
    Console.ForegroundColor = ConsoleColor.Red;
    Console.WriteLine($"\n  DB 연결 실패 ({db.Describe}): {ex.Message}");
    Console.ResetColor();
    Console.WriteLine(db.IsMySql
        ? "  → MySQL이 켜져 있는지, sql/create_db.sql 로 mes 계정을 만들었는지 확인하세요.\n  → 연습만 하려면 appsettings.json 의 \"Provider\": \"sqlite\" 로 바꾸세요.\n"
        : "  → mes_dev.db 파일을 다른 프로그램이 쓰고 있지 않은지 확인하세요.\n");
    return;
}

builder.Services.AddSingleton(opt);
builder.Services.AddSingleton(db);
builder.Services.AddSingleton<LiveHub>();
builder.Services.AddSingleton<MqttOutbox>();
builder.Services.AddSingleton<IMqttOut>(sp => sp.GetRequiredService<MqttOutbox>());
builder.Services.AddSingleton<MesService>();
if (opt.Mqtt.Enabled) builder.Services.AddHostedService<MqttWorker>();
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

var app = builder.Build();
app.UseStaticFiles(new StaticFileOptions   // wwwroot/static/* (css, js, chart, three)
{
    // 주소에 ?v=버전 이 붙은 파일은 브라우저가 30일 저장 → 탭 이동이 빠름 (파일을 고치면 html의 v 값을 바꿀 것)
    OnPrepareResponse = c => c.Context.Response.Headers.CacheControl =
        c.Context.Request.Query.ContainsKey("v") ? "public, max-age=2592000, immutable" : "no-cache",
});
Api.Map(app);

app.Lifetime.ApplicationStarted.Register(() =>
{
    var urls = string.Join(", ", app.Urls);
    Console.WriteLine($"\n  MES 웹: http://127.0.0.1:{new Uri(app.Urls.First().Replace("0.0.0.0", "localhost").Replace("[::]", "localhost")).Port}");
    Console.WriteLine($"  DB: {db.Describe} · MQTT: {(opt.Mqtt.Enabled ? $"{opt.Mqtt.Host}:{opt.Mqtt.Port}" : "끔")} · 듣는 주소: {urls}\n");
});

app.Run();
