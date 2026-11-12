using Microsoft.Extensions.Options;
using WpfHmi.Core.Models;
using WpfHmi.Core.Options;
using WpfHmi.Core.Sources;
using WpfHmi.Core.Store;

namespace WpfHmi.Tests;

/// <summary>보낸 명령을 기록만 하고 응답은 테스트가 직접 넣는 소스.</summary>
internal sealed class StubSource : ILineSource
{
    public List<LineCommand> Sent { get; } = [];
    public ConnectionState Connection => ConnectionState.Connected;
    public event Action<ConnectionState>? ConnectionChanged { add { } remove { } }
    public event Action<LineMessage>? MessageReceived;
    public event Action<Exception>? Error { add { } remove { } }
    public void Push(LineMessage m) => MessageReceived?.Invoke(m);
    public void MessageReceivedHook(Action<LineMessage> handler) => MessageReceived += handler;
    public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;
    public Task StopAsync() => Task.CompletedTask;
    public Task SendAsync(LineCommand command) { Sent.Add(command); return Task.CompletedTask; }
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
    private static (StubSource, CommandService) Make(double timeoutSec)
    {
        var src = new StubSource();
        var store = new LineStore(src, new ImmediateDispatcher());
        var svc = new CommandService(src, store, new ImmediateDispatcher(),
            Options.Create(new LineOptions { CmdTimeoutSec = timeoutSec, Operator = "테스트" }));
        return (src, svc);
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
    public async Task 응답이_없으면_응답_없음_경고()
    {
        var (_, svc) = Make(0.2);
        var sent = svc.Send(Cmds.Pause);
        await Task.Delay(600);
        Assert.True(sent.Failed);
        Assert.StartsWith("일시정지 · 응답 없음", sent.Text);
    }

    [Fact]
    public void 명령_번호는_겹치지_않는다()
    {
        var (src, svc) = Make(5);
        svc.Send(Cmds.Run); svc.Send(Cmds.Pause); svc.Send(Cmds.Run);
        Assert.Equal(3, src.Sent.Select(c => c.CmdId).Distinct().Count());
    }
}
