using Microsoft.Extensions.Options;
using WpfHmi.Core.Models;
using WpfHmi.Core.Options;
using WpfHmi.Core.Sources;
using WpfHmi.Core.Store;

namespace WpfHmi.Tests;

/// <summary>보낸 명령을 기록만 하고 응답은 테스트가 직접 넣는 소스.</summary>
internal sealed class StubSource : ILineSource
{
    public StubSource(ConnectionState initial = ConnectionState.Connected) => Connection = initial;

    public List<LineCommand> Sent { get; } = [];

    /// <summary>결과 조회로 물은 번호 (7-5).</summary>
    public List<string> Queried { get; } = [];

    /// <summary>결과 조회에 바로 답하기 (없으면 답 안 함 = 조회 응답 없음).</summary>
    public Func<string, CommandResult?>? Answer { get; set; }

    public ConnectionState Connection { get; private set; }
    public event Action<ConnectionState>? ConnectionChanged;
    public void SetConnection(ConnectionState c) { Connection = c; ConnectionChanged?.Invoke(c); }
    public Task RequestResultAsync(string cmdId)
    {
        Queried.Add(cmdId);
        if (Answer?.Invoke(cmdId) is { } r) Push(new ResultMessage(r));
        return Task.CompletedTask;
    }
    public event Action<LineMessage>? MessageReceived;
    public event Action<Exception>? Error { add { } remove { } }
    public void Push(LineMessage m) => MessageReceived?.Invoke(m);

    /// <summary>R1 line/link (owner R1 줄). 운전 시작 버튼은 R1이 연결(●)일 때만 켜짐.</summary>
    public void R1Link(bool? connected = true)
        => Push(new LinksMessage([new LinkStatus("라인 컨트롤러 (C#)", "R1", "-", connected, null, DateTime.Now)]));
    public void MessageReceivedHook(Action<LineMessage> handler) => MessageReceived += handler;
    public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;
    public Task StopAsync() => Task.CompletedTask;
    public Task SendAsync(LineCommand command) { Sent.Add(command); OnSend?.Invoke(command); return Task.CompletedTask; }

    /// <summary>보낸 명령을 받아 응답을 넣을 곳 (예: 가짜 라인에 넘기기).</summary>
    public Action<LineCommand>? OnSend { get; set; }

    /// <summary>line/state 다시 받기 요청 수 (착수 결과 확인).</summary>
    public int Refreshed { get; private set; }
    public Action? OnRefresh { get; set; }
    public Task RefreshStateAsync() { Refreshed++; OnRefresh?.Invoke(); return Task.CompletedTask; }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public class StoreTests
{
    private static ActiveAlarm Alarm(string id, AlarmLevel level, int sec)
        => new(id, "X", level, DateTime.Today.AddSeconds(sec), "제목", "내용", null, "조치");

    [Fact]
    public void 알람_목록이_오면_개수와_요약_한_건이_바뀐다()
    {
        var src = new StubSource();
        var store = new LineStore(src, new ImmediateDispatcher());

        src.Push(new AlarmsMessage([Alarm("w1", AlarmLevel.Warn, 10), Alarm("a1", AlarmLevel.Alarm, 5), Alarm("w2", AlarmLevel.Warn, 20)]));

        Assert.Equal(1, store.AlarmCount);
        Assert.Equal(2, store.WarnCount);
        Assert.Equal("a1", store.TopAlarm!.AlarmId);          // 알람이 경고보다 먼저
        Assert.Equal("w2", store.ActiveAlarms[0].AlarmId);    // 목록은 최근이 위

        src.Push(new AlarmsMessage([]));
        Assert.Null(store.TopAlarm);
        Assert.Empty(store.ActiveAlarms);
    }

    [Fact]
    public void 이벤트는_최근이_위이고_최대_개수를_넘지_않는다()
    {
        var src = new StubSource();
        var store = new LineStore(src, new ImmediateDispatcher());
        for (var i = 1; i <= LineStore.MaxEvents + 30; i++)
            src.Push(new EventMessage(new LineEvent(i, DateTime.Now, "DISC_FED", i)));
        Assert.Equal(LineStore.MaxEvents, store.Events.Count);
        Assert.Equal(LineStore.MaxEvents + 30, store.Events[0].Id);
    }

    [Fact]
    public void 검사_이벤트는_최근_검사와_최근_NG를_바꾼다()
    {
        var src = new StubSource();
        var store = new LineStore(src, new ImmediateDispatcher());
        var ng = new InspectionRecord(7, DateTime.Now, InspectResult.Ng,
            [new("D1", DieState.Normal), new("D2", DieState.Open), new("D3", DieState.Normal), new("D4", DieState.Normal)], 3, 110);
        var ok = ng with { Disc = 8, Result = InspectResult.Ok, Dies = ng.Dies.Select(d => d with { State = DieState.Normal }).ToList() };
        src.Push(new EventMessage(new LineEvent(1, DateTime.Now, "INSPECTED", 7, ng)));
        src.Push(new EventMessage(new LineEvent(2, DateTime.Now, "INSPECTED", 8, ok)));
        Assert.Equal(8, store.LastInspection!.Disc);
        Assert.Equal(7, store.LastNg!.Disc);
        Assert.Equal("#07 NG · D2 끊김", store.Events[1].Text);
    }

    [Fact]
    public void 설비_상태는_흐름_띠_칸에_바로_반영된다()
    {
        var src = new StubSource();
        var store = new LineStore(src, new ImmediateDispatcher());
        src.Push(new EquipMessage(new EquipStatus("bin", EquipState.Down, "■ 가득 16 / 16")));
        Assert.Equal("■ 가득 16 / 16", store.Equip["bin"].Status);
        Assert.Equal(Tone.Alarm, store.Equip["bin"].Tone);
    }
}

public class CommandServiceTests
{
    /// <param name="clock">대기 시간을 가상 시계로 (Advance로만 흐름 — CI 부하·벽시계와 상관없음). 없으면 실제 시간.</param>
    private static (StubSource, CommandService) Make(double ackSec, double doneSec = 5, StartLotTests.VirtualDelay? clock = null)
    {
        // 가상 시계: 대기 뒤 이어지는 일이 xUnit 동기화 컨텍스트로 미뤄지지 않게 비움 → Advance 안에서 바로 실행 (순서 고정)
        if (clock is not null) SynchronizationContext.SetSynchronizationContext(null);
        var src = new StubSource();
        var store = new LineStore(src, new ImmediateDispatcher());
        var svc = new CommandService(src, store, new ImmediateDispatcher(), Options.Create(new LineOptions
        {
            AckTimeoutSec = ackSec, DoneTimeoutSec = new() { ["Default"] = doneSec }, Operator = "테스트",
        }), delay: clock is null ? null : clock.Delay);
        return (src, svc);
    }

    [Fact]
    public void 명령_번호는_날짜_시각_실행별_4자_순번이고_시각은_시간대를_담는다()
    {
        var (src, svc) = Make(5);
        svc.Send(Cmds.Run);
        var cmd = Assert.Single(src.Sent);
        Assert.Matches(@"^W\d{8}T\d{6}-[0-9a-f]{4}-1$", cmd.CmdId);           // 예: W20261117T090000-a1b2-1
        Assert.Contains($"-{svc.RunId}-", cmd.CmdId);
        Assert.Equal(DateTimeOffset.Now.Offset, cmd.Ts.Offset);                 // +09:00 보존
    }

    [Fact]
    public void 받음_뒤_완료가_늦으면_조회하고_답이_없으면_결과_미확인_늦게_온_완료는_반영한다()
    {
        var clock = new StartLotTests.VirtualDelay();
        var (src, svc) = Make(0.1, 0.3, clock);
        var sent = svc.Send(Cmds.Run);
        src.Push(new AckMessage(new CommandAck(sent.CmdId, AckStatus.Ack)));
        clock.Advance(0.29);
        Assert.Empty(src.Queried);                                             // 완료 대기 0.3 s 전에는 조회 안 함
        clock.Advance(0.7);                                                    // 0.3 s 완료 대기 → 조회 → 0.1 s 조회 대기
        Assert.Equal([sent.CmdId], src.Queried);                               // 시간 초과 조회 1번
        Assert.True(sent.Unconfirmed);
        Assert.False(sent.Failed);
        Assert.True(sent.IsFinal);                                             // 버튼 잠금은 풀림
        Assert.Equal(Tone.Warn, sent.Tone);
        Assert.StartsWith("운전 · 결과 미확인: 0.3 s 안에 완료가 오지 않음 · 조회 응답 없음 · 지금 라인:", sent.Text);

        src.Push(new AckMessage(new CommandAck(sent.CmdId, AckStatus.Done)));
        Assert.True(sent.Done);
        Assert.False(sent.Unconfirmed);
        Assert.Equal("운전 · 완료", sent.Text);
    }

    [Fact]
    public void 응답_없음_뒤에_늦게_온_받음과_완료도_반영한다()
    {
        var clock = new StartLotTests.VirtualDelay();
        var (src, svc) = Make(0.1, 5, clock);
        var sent = svc.Send(Cmds.Run);
        clock.Advance(0.4);
        Assert.True(sent.Failed);
        src.Push(new AckMessage(new CommandAck(sent.CmdId, AckStatus.Ack)));
        Assert.False(sent.Failed);
        Assert.Equal("운전 · 받음", sent.Text);
        src.Push(new AckMessage(new CommandAck(sent.CmdId, AckStatus.Done)));
        Assert.True(sent.Done);
    }

    [Fact]
    public void 일시정지는_완료가_올_때까지_진행_중으로_표시된다()
    {
        var (src, svc) = Make(5);
        var sent = svc.Send(Cmds.Pause);
        Assert.True(svc.PauseInProgress);
        src.Push(new AckMessage(new CommandAck(sent.CmdId, AckStatus.Ack)));
        Assert.True(svc.PauseInProgress);
        Assert.Equal("일시정지 · 받음 · 현재 원판 처리 후 정지", sent.Text);
        src.Push(new AckMessage(new CommandAck(sent.CmdId, AckStatus.Done)));
        Assert.False(svc.PauseInProgress);

        var refused = svc.Send(Cmds.Pause);
        src.Push(new AckMessage(new CommandAck(refused.CmdId, AckStatus.Err, "운전 중이 아닙니다")));
        Assert.False(svc.PauseInProgress);
    }

    [Fact]
    public void 개발용_다시_보내기는_같은_번호와_같은_본문이고_결과를_따로_보여_준다()
    {
        var (src, svc) = Make(5);
        Assert.Null(svc.ResendLast());                                          // 보낸 것이 없으면 아무것도 안 함
        var first = svc.Send(Cmds.Run);
        src.Push(new AckMessage(new CommandAck(first.CmdId, AckStatus.Done)));

        var again = svc.ResendLast()!;
        Assert.Equal(2, src.Sent.Count);
        Assert.Same(src.Sent[0], src.Sent[1]);                                  // 번호·시각·본문 모두 같음
        Assert.Equal(first.CmdId, again.CmdId);
        Assert.Same(again, svc.Last);
        src.Push(new AckMessage(new CommandAck(first.CmdId, AckStatus.Done)));  // R1: 기존 결과를 다시 보냄
        Assert.Equal("운전 (같은 번호 다시) · 완료", again.Text);
        Assert.True(first.Done);
    }

    [Fact]
    public void 완료_대기_시간은_명령별이고_없으면_기본값()
    {
        var o = new LineOptions();
        Assert.Equal(60, o.DoneTimeoutFor(Cmds.Pause));                         // R1 11-17 ②
        Assert.Equal(5, o.DoneTimeoutFor(Cmds.Run));                            // R1·R7 11-17
        Assert.Equal(5, o.DoneTimeoutFor(Cmds.Drain));
        Assert.Equal(5, o.DoneTimeoutFor(Cmds.MagRefilled));
        Assert.Equal(3, o.AckTimeoutSec);
    }

    [Fact]
    public void 번호를_붙여_보내고_응답으로_완료가_된다()
    {
        var (src, svc) = Make(5);
        var sent = svc.Send(Cmds.Run);
        var cmd = Assert.Single(src.Sent);
        Assert.Equal(sent.CmdId, cmd.CmdId);
        Assert.Equal("테스트", cmd.User);

        src.Push(new AckMessage(new CommandAck(cmd.CmdId, AckStatus.Ack)));
        Assert.Equal("운전 · 받음", sent.Text);
        src.Push(new AckMessage(new CommandAck(cmd.CmdId, AckStatus.Done)));
        Assert.True(sent.Done);
        Assert.Equal("운전 · 완료", sent.Text);
    }

    [Fact]
    public void 거부되면_이유를_보여_준다()
    {
        var (src, svc) = Make(5);
        var sent = svc.Send(Cmds.Run);
        src.Push(new AckMessage(new CommandAck(sent.CmdId, AckStatus.Err, "알람을 먼저 확인하세요")));
        Assert.True(sent.Failed);
        Assert.Equal("운전 · 거부: 알람을 먼저 확인하세요", sent.Text);
    }

    [Fact]
    public void 응답이_없으면_응답_없음_경고()
    {
        var clock = new StartLotTests.VirtualDelay();
        var (_, svc) = Make(0.2, clock: clock);
        var sent = svc.Send(Cmds.Pause);
        clock.Advance(0.19);
        Assert.False(sent.Failed);                                              // 0.2 s 전에는 아직 기다림
        clock.Advance(0.6);
        Assert.True(sent.Failed);
        Assert.StartsWith("일시정지 · 응답 없음", sent.Text);
        Assert.False(svc.PauseInProgress);
    }

    [Fact]
    public void 명령_번호는_겹치지_않는다()
    {
        var (src, svc) = Make(5);
        svc.Send(Cmds.Run); svc.Send(Cmds.Pause); svc.Send(Cmds.Run);
        Assert.Equal(3, src.Sent.Select(c => c.CmdId).Distinct().Count());
    }
}
