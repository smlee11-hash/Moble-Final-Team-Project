using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WpfHmi.App.Infrastructure;
using WpfHmi.App.Shell;
using WpfHmi.App.ViewModels;
using WpfHmi.Core.Camera;
using WpfHmi.Core.Fake;
using WpfHmi.Core.Mes;
using WpfHmi.Core.Mes.Http;
using WpfHmi.Core.Models;
using WpfHmi.Core.Options;
using WpfHmi.Core.Sources;
using WpfHmi.Core.Sources.Mqtt;
using WpfHmi.Core.Store;

namespace WpfHmi.App;

public partial class App : Application
{
    private IHost? _host;
    private ILogger _log = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
    private FileLoggerProvider? _fileLog;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 처리되지 않은 오류: 로그에 남기고, 화면 쪽 오류는 안내 후 계속 운전 화면 유지
        DispatcherUnhandledException += OnUiException;
        AppDomain.CurrentDomain.UnhandledException += (_, a) => _log.LogCritical(a.ExceptionObject as Exception, "처리되지 않은 오류 (백그라운드)");
        TaskScheduler.UnobservedTaskException += (_, a) => { _log.LogError(a.Exception, "처리되지 않은 작업 오류"); a.SetObserved(); };

        try
        {
            await StartAsync(e.Args);
        }
        catch (Exception ex)
        {
            _log.LogCritical(ex, "시작 실패");
            if (_fileLog is null)
            {
                // W14: 로그 준비 전 실패(설정 파일 오류 등) → 로그 폴더를 만들어 거기에 남기고 그 경로를 보임 (예전: "(로그 폴더 없음)")
                try
                {
                    _fileLog = FileLoggerProvider.ForStartupFailure(e.Args, AppContext.BaseDirectory);
                    _fileLog.CreateLogger("App").LogCritical(ex, "시작 실패");
                }
                catch (Exception logEx) when (logEx is IOException or UnauthorizedAccessException) { _fileLog = null; }
            }
            MessageBox.Show($"화면을 시작하지 못했습니다.\n\n{ex.Message}\n\n기록: {_fileLog?.CurrentPath ?? "(로그 폴더를 만들 수 없음)"}",
                "웨이퍼 검사 라인", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private async Task StartAsync(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory,
        });
        // 설정 우선순위: appsettings.json < appsettings.{환경}.json(--environment=Field = 현장) < appsettings.Local.json(이 PC 전용, git 제외) < 명령줄
        AppSettings.Add(builder, args);

        var logDir = builder.Configuration[$"{LogOptions.Section}:Dir"];
        _fileLog = new FileLoggerProvider(string.IsNullOrWhiteSpace(logDir) ? Path.Combine(AppContext.BaseDirectory, "logs") : logDir);
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(_fileLog);
        builder.Logging.AddDebug();

        var services = builder.Services;
        services.Configure<LineOptions>(builder.Configuration.GetSection(LineOptions.Section));
        services.Configure<FakeOptions>(builder.Configuration.GetSection(FakeOptions.Section));
        // 가짜 로봇이 받는 자세 목록 = 화면의 자세 목록 (Line:RobotPoses)
        services.PostConfigure<FakeOptions>(o => o.RobotPoses = builder.Configuration.GetSection("Line:RobotPoses").Get<string[]>() ?? [.. RobotPoseNames.R4Ids]);
        services.Configure<UiOptions>(builder.Configuration.GetSection(UiOptions.Section));
        services.Configure<DevOptions>(builder.Configuration.GetSection(DevOptions.Section));

        // 데이터 공급: 설정(Line:Mode)으로만 가짜/진짜 교체. 화면·ViewModel 코드는 하나.
        var isFake = !string.Equals(builder.Configuration["Line:Mode"], "mqtt", StringComparison.OrdinalIgnoreCase);
        if (isFake)
        {
            services.AddSingleton<FakeLineSource>();
            services.AddSingleton<ILineSource>(sp => sp.GetRequiredService<FakeLineSource>());
            services.AddSingleton<IFaultInjector>(sp => sp.GetRequiredService<FakeLineSource>());
        }
        else
        {
            services.AddSingleton<ILineSource, MqttLineSource>();
            services.AddSingleton<IFaultInjector, NoFaultInjector>();
        }
        // 지난 기록 조회: 설정(Mes:Mode)으로 가짜/진짜 교체 — 라인(Line:Mode)과 따로 고름 (W-8)
        //   fake: 가짜 MES (라인 메시지를 모아 둠 — 이번 실행 동안 받은 것) / http: R6 MES REST (Mes:BaseUrl)
        services.Configure<MesOptions>(builder.Configuration.GetSection(MesOptions.Section));
        var mesOptions = builder.Configuration.GetSection(MesOptions.Section).Get<MesOptions>() ?? new MesOptions();
        services.AddSingleton(new MesStatus(mesOptions.IsHttp, mesOptions.BaseUrl));
        if (mesOptions.IsHttp)
        {
            services.AddSingleton<HttpMesClient>();
            services.AddSingleton<IMesClient>(sp => sp.GetRequiredService<HttpMesClient>());
        }
        else
            services.AddSingleton<IMesClient>(sp =>
            {
                var file = Path.Combine(AppContext.BaseDirectory, sp.GetRequiredService<IOptions<FakeOptions>>().Value.RecipeFile);
                return new FakeMesClient(sp.GetRequiredService<ILineSource>(), File.Exists(file) ? RecipeFile.Load(file) : null);
            });

        services.AddSingleton<IUiDispatcher, WpfDispatcher>();
        services.AddSingleton<IDialogService, DialogService>();
        services.AddSingleton<LineStore>();
        // W25: 보낸 명령 기록 (WPF를 다시 켜도 결과를 못 받은 명령을 한 번 조회). 가짜 라인은 따로 (가짜 라인 번호를 R1에 묻지 않게)
        var journalDir = string.IsNullOrWhiteSpace(logDir) ? Path.Combine(AppContext.BaseDirectory, "logs") : logDir;
        var journalFile = string.Equals(builder.Configuration[$"{LineOptions.Section}:Mode"] ?? "fake", "fake", StringComparison.OrdinalIgnoreCase)
            ? "sent_commands_fake.json" : "sent_commands.json";
        services.AddSingleton<ICommandJournal>(new FileCommandJournal(Path.Combine(journalDir, journalFile)));
        services.AddSingleton<CommandService>();
        services.AddSingleton<StartLotService>();
        services.AddSingleton<LiveKpiService>();   // ① 운전 화면 수율·처리량·OEE (MES, Mes:KpiPollSec)

        // 운전·수동 점검 화면 카메라 영상 (Camera:Cam1Url·Cam2Url·Cam3Url, 비면 "영상 연결 전")
        services.Configure<CameraOptions>(builder.Configuration.GetSection(CameraOptions.Section));
        services.AddSingleton<CameraFeed>();
        // ② 웨이퍼 맵 CAM1 판정 사진 (H-023): Camera:Cam1PhotoDir, 비면 실행 폴더 위쪽의 captures\cam1-inspections
        services.AddSingleton<IInspectionPhotoLoader>(sp => new InspectionPhotoLoader(
            sp.GetRequiredService<IOptions<CameraOptions>>(), sp.GetRequiredService<ILogger<InspectionPhotoLoader>>()));
        services.AddSingleton<MainViewModel>();
        services.AddSingleton<WaferViewModel>();
        services.AddSingleton<AlarmViewModel>();
        services.AddSingleton<ManualViewModel>();
        services.AddSingleton<StatsViewModel>();
        services.AddSingleton<RecipeViewModel>();
        services.AddSingleton<ShellViewModel>();
        services.AddSingleton<ShellWindow>();

        _host = builder.Build();
        _log = _host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("App");
        await _host.StartAsync();

        var line = _host.Services.GetRequiredService<IOptions<LineOptions>>().Value;
        _log.LogInformation("시작: 모드 {Mode}, 작업자 {Operator}, 설정 {Env}, 착수 {StartLot}, R1StateV2 {V2}, 로그 {Log}",
            line.Mode, line.Operator, builder.Environment.EnvironmentName, line.StartLotOn, line.R1StateV2, _fileLog.CurrentPath);
        if (!line.IsFake)
            _log.LogInformation("MQTT 브로커 {Host}:{Port}, 실행 {RunId}", line.BrokerHost, line.BrokerPort, AppRun.Id);
        var mes = _host.Services.GetRequiredService<IOptions<MesOptions>>().Value;
        _log.LogInformation("MES: {Mode}{Url}", mes.IsHttp ? "http " : "가짜", mes.IsHttp ? mes.BaseUrl : "");

        var window = _host.Services.GetRequiredService<ShellWindow>();
        FitToScreen(window, _host.Services.GetRequiredService<IOptions<UiOptions>>().Value);
        AddFaultHotkeys(window, _host.Services.GetRequiredService<IFaultInjector>());
        if (_host.Services.GetRequiredService<IOptions<DevOptions>>().Value.AllowResend)
        {
            // 개발용: 같은 번호 다시 보내기 (R1 첫 시험 3번). 평소에는 꺼짐
            var commands = _host.Services.GetRequiredService<CommandService>();
            window.InputBindings.Add(new KeyBinding(new RelayCommand(() => commands.ResendLast()), Key.D, ModifierKeys.Control | ModifierKeys.Shift));
            _log.LogWarning("개발 기능 켜짐: Ctrl+Shift+D = 마지막 명령을 같은 번호로 다시 보내기");
        }
        MainWindow = window;
        window.Show();

        _ = _host.Services.GetRequiredService<LineStore>();   // 소스 구독을 먼저 걸고
        if (_host.Services.GetRequiredService<IMesClient>() is HttpMesClient http) http.Start();   // MES ●○ 확인 시작
        _host.Services.GetRequiredService<LiveKpiService>().Start();   // ① KPI 주기 조회 (가짜·진짜 MES 모두)
        var source = _host.Services.GetRequiredService<ILineSource>();
        source.Error += ex => _log.LogError(ex, "라인 데이터 소스 오류 — 연결 끊김으로 표시");
        await source.StartAsync();
    }

    /// <summary>화면이 기본 창보다 작으면(예: 1366×768) 최대화. 설정으로 늘 최대화도 가능.</summary>
    private static void FitToScreen(Window window, UiOptions ui)
    {
        var area = SystemParameters.WorkArea;
        if (ui.StartMaximized || area.Width < window.Width || area.Height < window.Height)
            window.WindowState = WindowState.Maximized;
    }

    private void OnUiException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _log.LogError(e.Exception, "화면 오류");
        e.Handled = true;   // 운전 화면은 계속 띄워 둔다 (라인은 라인 컨트롤러가 돌림)
        MessageBox.Show($"화면에서 예상하지 못한 오류가 났습니다. 화면은 계속 동작합니다.\n\n{e.Exception.Message}\n\n기록: {_fileLog?.CurrentPath}",
            "웨이퍼 검사 라인", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    /// <summary>개발용 오류 넣기: Ctrl+Shift+F1~F12 (가짜 라인에서만, 계획서 9-4).</summary>
    private static void AddFaultHotkeys(Window window, IFaultInjector injector)
    {
        // 진짜 라인(MQTT)에서는 개발용 단축키를 아예 걸지 않음 (오류 넣기·비상정지 흉내·대기 로트 넣기/빼기)
        if (injector is not FakeLineSource) return;
        var codes = injector.FaultCodes;
        for (var i = 0; i < codes.Count && i < 12; i++)
        {
            var code = codes[i];
            window.InputBindings.Add(new KeyBinding(new RelayCommand(() => injector.Inject(code)),
                Key.F1 + i, ModifierKeys.Control | ModifierKeys.Shift));
        }
        // 비상정지는 라인 옆 하드웨어 버튼 — 가짜 라인에서만 흉내: Ctrl+Shift+E 누름, Ctrl+Shift+R 해제
        window.InputBindings.Add(new KeyBinding(new RelayCommand(() => injector.Inject("ESTOP")), Key.E, ModifierKeys.Control | ModifierKeys.Shift));
        window.InputBindings.Add(new KeyBinding(new RelayCommand(() => injector.Inject("ESTOP_RELEASE")), Key.R, ModifierKeys.Control | ModifierKeys.Shift));
        // 대기 로트(MES 예약 흉내) — 가짜 라인에서만: Ctrl+Shift+L 넣기, Ctrl+Shift+K 빼기
        window.InputBindings.Add(new KeyBinding(new RelayCommand(() => injector.Inject(FakeLine.ReserveNextLot)), Key.L, ModifierKeys.Control | ModifierKeys.Shift));
        window.InputBindings.Add(new KeyBinding(new RelayCommand(() => injector.Inject(FakeLine.CancelNextLot)), Key.K, ModifierKeys.Control | ModifierKeys.Shift));
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        _log.LogInformation("종료");
        if (_host is not null)
        {
            await _host.Services.GetRequiredService<ILineSource>().StopAsync();
            await _host.StopAsync(TimeSpan.FromSeconds(2));
            _host.Dispose();
        }
        base.OnExit(e);
    }
}
