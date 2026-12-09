using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using WpfHmi.Core.Sources;

namespace WpfHmi.Core.Camera;

/// <summary>영상 칸 상태. Off = 연결 안 함(다른 화면·창 내림), NotConfigured = 주소 없음.</summary>
public enum CameraLinkState { Off, NotConfigured, Connecting, Live, Stale }

/// <summary>
/// ① 운전 화면 카메라 영상 받기 (MJPEG over HTTP). 한 번에 카메라 하나만 연결 (<see cref="Show"/>).
/// - HttpClient 스트림 + 경계 해석(<see cref="MjpegParser"/>), 받은 장면은 최신 1장만 보관 → UI 스레드에는 한 번에 하나만 넘김
/// - Camera:StaleSec(3 s) 새 장면이 없으면 "영상 끊김 · 마지막 hh:mm:ss", 연결 끊고 Camera:ReconnectSec(5 s) 뒤 다시 연결
/// - 주소가 비면 연결하지 않음 ("영상 연결 전")
/// </summary>
public sealed class CameraFeed : IDisposable
{
    private readonly CameraOptions _o;
    private readonly IUiDispatcher _ui;
    private readonly ILogger _log;
    private readonly Func<DateTime> _clock;
    private readonly HttpClient _http;
    private readonly object _gate = new();
    private CancellationTokenSource? _run;
    private int _gen;
    private byte[]? _pending;
    private bool _posted;
    private CameraLinkState _state = CameraLinkState.Off;
    private DateTime? _lastFrameAt;
    private byte[]? _latest;

    public CameraFeed(IOptions<CameraOptions> options, IUiDispatcher ui, ILogger<CameraFeed>? logger = null,
        HttpMessageHandler? handler = null, Func<DateTime>? clock = null)
    {
        _o = options.Value;
        _ui = ui;
        _log = logger ?? NullLogger<CameraFeed>.Instance;
        _clock = clock ?? (() => DateTime.Now);
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = Timeout.InfiniteTimeSpan;    // 끝없는 응답 — 끊김은 StaleSec 감시로
    }

    /// <summary>연결 중인 카메라 ("CAM1"…, 없으면 null).</summary>
    public string? Current { get; private set; }

    public CameraLinkState State { get { lock (_gate) return _state; } }
    public DateTime? LastFrameAt { get { lock (_gate) return _lastFrameAt; } }

    /// <summary>화면에 보일 최신 JPEG (UI 스레드에서 바뀜). 카메라를 바꾸면 null.</summary>
    public byte[]? Latest { get { lock (_gate) return _latest; } }

    public string StatusText
    {
        get
        {
            lock (_gate)
                return _state switch
                {
                    CameraLinkState.Live => "● 영상 수신",
                    CameraLinkState.Connecting => "연결 중…",
                    CameraLinkState.Stale => _lastFrameAt is DateTime t ? $"영상 끊김 · 마지막 {t:HH:mm:ss}" : "영상 끊김 · 받은 장면 없음",
                    CameraLinkState.NotConfigured => "영상 연결 전",
                    _ => "",
                };
        }
    }

    /// <summary>상태가 바뀜 (UI 스레드).</summary>
    public event Action? Changed;

    /// <summary>새 장면을 <see cref="Latest"/>에 넣음 (UI 스레드, 밀린 장면은 건너뛰고 최신 1장만).</summary>
    public event Action? FrameShown;

    /// <summary>카메라 하나만 연결 (나머지는 끊음). null = 모두 끊음 (다른 화면·창 내림).</summary>
    public void Show(string? cam)
    {
        CancellationTokenSource? old;
        int gen;
        string url;
        lock (_gate)
        {
            var running = _run is not null || _state == CameraLinkState.NotConfigured;
            if (cam == Current && (cam is null || running)) return;
            old = _run;
            _run = null;
            gen = ++_gen;
            Current = cam;
            _latest = null;
            _pending = null;
            _lastFrameAt = null;
            url = _o.UrlFor(cam).Trim();
            _state = cam is null ? CameraLinkState.Off : url.Length == 0 ? CameraLinkState.NotConfigured : CameraLinkState.Connecting;
            if (_state == CameraLinkState.Connecting) _run = new CancellationTokenSource();
        }
        old?.Cancel();
        old?.Dispose();
        _ui.Post(() => Changed?.Invoke());
        if (cam is not null && url.Length > 0)
        {
            var token = _run!.Token;
            _ = Task.Run(() => RunAsync(cam, url, gen, token));
        }
    }

    private async Task RunAsync(string cam, string url, int gen, CancellationToken ct)
    {
        var failLogged = false;
        while (!ct.IsCancellationRequested)
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var tick = new Tick();
            var watch = Watch(tick, attempt);
            string? why = null;
            try
            {
                using var res = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, attempt.Token);
                if (!res.IsSuccessStatusCode) throw new HttpRequestException($"응답 {(int)res.StatusCode}");
                var type = res.Content.Headers.TryGetValues("Content-Type", out var v) ? string.Join(";", v) : null;
                var boundary = MjpegParser.Boundary(type) ?? throw new HttpRequestException($"MJPEG가 아님 ({type ?? "형식 없음"})");
                await using var stream = await res.Content.ReadAsStreamAsync(attempt.Token);
                await foreach (var frame in MjpegParser.ReadFramesAsync(stream, boundary, attempt.Token))
                {
                    tick.Touch();
                    if (failLogged) { _log.LogInformation("{Cam} 영상 다시 받음", cam); failLogged = false; }
                    OnFrame(gen, frame);
                }
                why = "영상 흐름이 끝남";
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                why = $"{_o.StaleSec:0.#} s 동안 새 장면 없음";
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or ObjectDisposedException)
            {
                why = ex.Message;
            }
            finally
            {
                attempt.Cancel();
                await watch;
            }
            if (ct.IsCancellationRequested) return;
            if (!failLogged)
            {
                _log.LogWarning("{Cam} 영상 끊김 {Url}: {Why} — {Sec} s 뒤 다시 연결", cam, url, why, _o.ReconnectSec);
                failLogged = true;
            }
            SetState(gen, CameraLinkState.Stale);
            try { await Task.Delay(TimeSpan.FromSeconds(Math.Max(0.05, _o.ReconnectSec)), ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>StaleSec 넘게 새 장면이 없으면 이번 연결을 끊음 (헤더도 안 오는 경우 포함).</summary>
    private async Task Watch(Tick tick, CancellationTokenSource attempt)
    {
        var limit = TimeSpan.FromSeconds(Math.Max(0.05, _o.StaleSec));
        var step = TimeSpan.FromMilliseconds(Math.Clamp(limit.TotalMilliseconds / 4, 20, 250));
        try
        {
            while (!attempt.IsCancellationRequested)
            {
                await Task.Delay(step, attempt.Token);
                if (tick.Elapsed > limit)
                {
                    attempt.Cancel();
                    return;
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>마지막 장면 시각 (단조 시계, 받는 쪽·감시 쪽 스레드가 같이 봄).</summary>
    private sealed class Tick
    {
        private long _at = Stopwatch.GetTimestamp();
        public void Touch() => Interlocked.Exchange(ref _at, Stopwatch.GetTimestamp());
        public TimeSpan Elapsed => Stopwatch.GetElapsedTime(Interlocked.Read(ref _at));
    }

    private void OnFrame(int gen, byte[] frame)
    {
        bool post, changed;
        lock (_gate)
        {
            if (gen != _gen) return;
            _pending = frame;
            _lastFrameAt = _clock();
            changed = _state != CameraLinkState.Live;
            _state = CameraLinkState.Live;
            post = !_posted;
            _posted = true;
        }
        if (changed) _ui.Post(() => Changed?.Invoke());
        if (!post) return;
        _ui.Post(() =>
        {
            lock (_gate)
            {
                _posted = false;
                if (gen != _gen || _pending is null) return;
                _latest = _pending;
                _pending = null;
            }
            FrameShown?.Invoke();
        });
    }

    private void SetState(int gen, CameraLinkState state)
    {
        lock (_gate)
        {
            if (gen != _gen || _state == state) return;
            _state = state;
        }
        _ui.Post(() => Changed?.Invoke());
    }

    public void Dispose()
    {
        CancellationTokenSource? run;
        lock (_gate) { run = _run; _run = null; _gen++; }
        run?.Cancel();
        _http.Dispose();
    }
}
