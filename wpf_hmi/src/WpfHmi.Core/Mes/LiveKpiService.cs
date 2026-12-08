using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using WpfHmi.Core.Options;
using WpfHmi.Core.Sources;

namespace WpfHmi.Core.Mes;

/// <summary>
/// ① 운전 화면 KPI(수율·처리량·OEE)를 Mes:KpiPollSec(기본 5 s)마다 MES에서 조회 (R1-09: 로트 통계는 R6 MES HTTP).
/// 투입·OK·NG·판정 불가는 여기서 다루지 않는다 — MQTT line/counters 그대로.
/// - 실패·Mes:TimeoutSec 넘김·응답 없음 → Current = null ("미확인", 0 아님). UpdatedAt은 마지막 성공 시각 그대로.
/// - 로트가 바뀌면(<see cref="LotChanged"/>) 앞 로트 값을 바로 지우고 다시 조회. 그 전에 보낸 조회의 늦은 응답은 버린다.
/// - Changed는 UI 스레드(IUiDispatcher)에서.
/// </summary>
public sealed class LiveKpiService : IDisposable
{
    private readonly IMesClient _mes;
    private readonly IUiDispatcher _ui;
    private readonly MesOptions _o;
    private readonly Func<DateTime> _clock;
    private readonly object _gate = new();
    private CancellationTokenSource? _loop;
    private CancellationTokenSource _wake = new();
    private long _generation;

    private readonly ILogger _log;

    /// <param name="logger">R7-29 (12-07 V17): 대기 시간을 넘긴 조회의 늦은 실패를 한 줄 남김. 없으면 남기지 않음.</param>
    public LiveKpiService(IMesClient mes, IUiDispatcher ui, IOptions<MesOptions> options, Func<DateTime>? clock = null,
        ILogger<LiveKpiService>? logger = null)
    {
        _log = logger ?? NullLogger<LiveKpiService>.Instance;
        _mes = mes;
        _ui = ui;
        _o = options.Value;
        _clock = clock ?? (() => DateTime.Now);
        // W9 (#106 Codex 점검): MES 헬스 검사가 끊김을 확인하면 KPI 조회 실패를 기다리지 않고 바로 미확인 (마지막 갱신 시각은 그대로)
        if (mes is Http.HttpMesClient http)
            http.Status.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MesStatus.Online) && http.Status.Online == false) Forget();
            };
    }

    /// <summary>값만 미확인으로 (MES 끊김 확인). 다음 조회가 성공하면 다시 채움.</summary>
    private void Forget()
    {
        lock (_gate)
        {
            if (Current is null) return;
            Current = null;
        }
        _ui.Post(() => Changed?.Invoke());
    }

    /// <summary>마지막 조회 결과. null = 미확인 (아직 못 받음·실패·시간 초과·로트 바뀐 직후).</summary>
    public LiveKpi? Current { get; private set; }

    /// <summary>마지막으로 조회에 성공한 시각 (실패해도 그대로 둠). 한 번도 성공 못 했으면 null.</summary>
    public DateTime? UpdatedAt { get; private set; }

    /// <summary>Current·UpdatedAt이 바뀜 (UI 스레드).</summary>
    public event Action? Changed;

    /// <summary>조회 하나. 실패·시간 초과는 미확인으로. 루프와 테스트가 부른다.</summary>
    public async Task RefreshAsync()
    {
        long gen;
        lock (_gate) gen = _generation;
        LiveKpi? result;
        Task<LiveKpi>? query = null;
        try
        {
            var timeout = TimeSpan.FromSeconds(Math.Max(0.05, _o.TimeoutSec));
            query = _mes.GetLiveKpiAsync();
            result = await query.WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (Exception)
        {
            result = null;   // MES 꺼짐·오류 응답·깨진 JSON(MesUnavailableException)·시간 초과(TimeoutException) 모두 미확인
            if (query is { IsCompleted: false }) ObserveLate(query);
        }
        Apply(gen, result);
    }

    /// <summary>
    /// R7-29 (12-07 V17 "처리되지 않은 작업 오류 … 3 s 안에 응답 없음"): 대기 시간을 넘겨 버린 조회가 나중에 실패하면
    /// 그 예외를 여기서 관찰하고 로그 한 줄만 남긴다. 화면 값은 이미 미확인이므로 바꾸지 않는다.
    /// </summary>
    private void ObserveLate(Task<LiveKpi> query) =>
        _ = query.ContinueWith(t => _log.LogInformation("MES KPI 조회 늦은 실패(이미 미확인 처리): {Message}",
                t.Exception?.GetBaseException().Message),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    private void Apply(long gen, LiveKpi? result)
    {
        lock (_gate)
        {
            if (gen != _generation) return;   // 로트가 바뀐 뒤 도착한 앞 조회 응답은 버림
            Current = result;
            if (result is not null) UpdatedAt = _clock();
        }
        _ui.Post(() => Changed?.Invoke());
    }

    /// <summary>
    /// 라인 로트(line/state.lot)가 바뀜 → 앞 로트 값을 바로 미확인으로, 진행 중인 조회 응답은 버리고, 바로 다시 조회.
    /// </summary>
    public void LotChanged()
    {
        CancellationTokenSource wake;
        lock (_gate)
        {
            _generation++;
            Current = null;
            wake = _wake;
            _wake = new CancellationTokenSource();
        }
        _ui.Post(() => Changed?.Invoke());
        wake.Cancel();   // 루프가 돌고 있으면 기다리지 않고 바로 다음 조회 (루프가 토큰을 잡고 있을 수 있어 Dispose 안 함)
    }

    /// <summary>Mes:KpiPollSec마다 조회 시작 (앱 시작 때 한 번).</summary>
    public void Start()
    {
        if (_loop is not null) return;
        _loop = new CancellationTokenSource();
        var token = _loop.Token;
        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                CancellationToken wake;
                lock (_gate) wake = _wake.Token;   // 조회 전에 잡아 둠 → 조회 중 로트가 바뀌면 기다리지 않고 바로 다시
                await RefreshAsync().ConfigureAwait(false);
                using var both = CancellationTokenSource.CreateLinkedTokenSource(token, wake);
                try { await Task.Delay(TimeSpan.FromSeconds(Math.Max(0.2, _o.KpiPollSec)), both.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
        });
    }

    public void Dispose()
    {
        _loop?.Cancel();
        _loop?.Dispose();
    }
}
