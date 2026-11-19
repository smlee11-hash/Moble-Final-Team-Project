using Microsoft.Extensions.Options;
using WpfHmi.Core.Models;
using WpfHmi.Core.Options;
using WpfHmi.Core.Sources;

namespace WpfHmi.Core.Fake;

/// <summary>FakeLine을 실제 시간으로 돌리는 ILineSource. 백그라운드에서 TickMs마다 한 걸음.</summary>
public sealed class FakeLineSource : ILineSource, IFaultInjector
{
    private readonly FakeOptions _options;
    private readonly object _gate = new();
    private FakeLine? _line;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public FakeLineSource(IOptions<FakeOptions> options) => _options = options.Value;

    public ConnectionState Connection { get; private set; } = ConnectionState.Disconnected;
    public event Action<ConnectionState>? ConnectionChanged;
    public event Action<LineMessage>? MessageReceived;
    public event Action<Exception>? Error;

    public IReadOnlyList<string> FaultCodes => FakeLine.InjectableFaults;

    public Task StartAsync(CancellationToken ct = default)
    {
        _line = new FakeLine(_options, clock: () => DateTime.Now);
        SetConnection(ConnectionState.Connected);
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => LoopAsync(_cts.Token));
        return Task.CompletedTask;
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        var tick = TimeSpan.FromMilliseconds(Math.Max(20, _options.TickMs));
        using var timer = new PeriodicTimer(tick);
        var dt = tick.TotalSeconds * _options.SpeedFactor;
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                IReadOnlyList<LineMessage> msgs;
                lock (_gate) msgs = _line!.Step(dt);
                Publish(msgs);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            // 가짜 라인이 멈추면 화면에 끊김(○)으로 보이고 로그에 남는다
            SetConnection(ConnectionState.Disconnected);
            Error?.Invoke(ex);
        }
    }

    public Task SendAsync(LineCommand command)
    {
        if (_line is null) return Task.CompletedTask;
        IReadOnlyList<LineMessage> msgs;
        lock (_gate) msgs = _line.Handle(command);
        Publish(msgs);
        return Task.CompletedTask;
    }

    public Task RequestResultAsync(string cmdId)
    {
        if (_line is null) return Task.CompletedTask;
        IReadOnlyList<LineMessage> msgs;
        lock (_gate) msgs = _line.QueryResult(cmdId);
        Publish(msgs);
        return Task.CompletedTask;
    }

    public Task RefreshStateAsync()
    {
        if (_line is null) return Task.CompletedTask;
        IReadOnlyList<LineMessage> msgs;
        lock (_gate) msgs = _line.RefreshState();
        Publish(msgs);
        return Task.CompletedTask;
    }

    public void Inject(string code)
    {
        if (_line is null) return;
        IReadOnlyList<LineMessage> msgs;
        lock (_gate) msgs = _line.Inject(code);
        Publish(msgs);
    }

    private void Publish(IReadOnlyList<LineMessage> msgs)
    {
        foreach (var m in msgs) MessageReceived?.Invoke(m);
    }

    private void SetConnection(ConnectionState s)
    {
        Connection = s;
        ConnectionChanged?.Invoke(s);
    }

    public async Task StopAsync()
    {
        if (_cts is null) return;   // 이미 멈춤 (종료 때 두 번 불려도 한 번만)
        var cts = _cts;
        _cts = null;
        cts.Cancel();
        if (_loop is not null) await _loop;
        cts.Dispose();
        SetConnection(ConnectionState.Disconnected);
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
