using WpfHmi.Core.Models;

namespace WpfHmi.Core.Sources;

/// <summary>
/// 라인 데이터 공급 하나. 가짜(FakeLineSource) ↔ 진짜(MqttLineSource, W-7)를 설정(Line:Mode)으로만 바꾼다.
/// 이벤트는 백그라운드 스레드에서 올라온다 → 화면 반영은 LineStore가 UI 스레드로 넘겨서 한다.
/// </summary>
public interface ILineSource : IAsyncDisposable
{
    ConnectionState Connection { get; }
    event Action<ConnectionState>? ConnectionChanged;
    event Action<LineMessage>? MessageReceived;

    /// <summary>소스 안에서 난 오류 (백그라운드). 화면은 로그를 남기고 연결 끊김으로 표시.</summary>
    event Action<Exception>? Error;

    Task StartAsync(CancellationToken ct = default);
    Task StopAsync();

    /// <summary>명령 보내기. 결과는 MessageReceived의 AckMessage로 온다.</summary>
    Task SendAsync(LineCommand command);

    /// <summary>
    /// 놓친 결과 조회 (line/cmd/result/get). 답은 MessageReceived의 ResultMessage로 온다.
    /// 명령을 다시 보내는 것이 아니다 — R1은 기록만 읽어 답한다 (7-5).
    /// </summary>
    Task RequestResultAsync(string cmdId);

    /// <summary>
    /// line/state 다시 받기 (착수 결과 확인 때). MQTT는 line/state를 다시 구독해 유지 발행된 최신 값을 받고,
    /// 가짜 라인은 지금 상태를 바로 보낸다. 답은 MessageReceived의 StateMessage로 온다.
    /// </summary>
    Task RefreshStateAsync() => Task.CompletedTask;
}

/// <summary>개발용 오류 넣기 (가짜 라인에서만). 신호표 8-7절 오류를 바로 일으킨다.</summary>
public interface IFaultInjector
{
    IReadOnlyList<string> FaultCodes { get; }
    void Inject(string code);
}

/// <summary>진짜 라인(MQTT)에서는 오류 넣기를 하지 않음 — 단축키를 눌러도 아무 일 없음.</summary>
public sealed class NoFaultInjector : IFaultInjector
{
    public IReadOnlyList<string> FaultCodes { get; } = [];
    public void Inject(string code) { }
}

/// <summary>UI 스레드로 넘기기. App은 WPF Dispatcher, 테스트는 바로 실행.</summary>
public interface IUiDispatcher
{
    void Post(Action action);
}

public sealed class ImmediateDispatcher : IUiDispatcher
{
    public void Post(Action action) => action();
}
