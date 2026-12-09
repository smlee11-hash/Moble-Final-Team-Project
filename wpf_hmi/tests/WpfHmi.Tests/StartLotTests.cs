using System.Text;
using Microsoft.Extensions.Options;
using WpfHmi.App.ViewModels;
using WpfHmi.Core.Fake;
using WpfHmi.Core.Models;
using WpfHmi.Core.Options;
using WpfHmi.Core.Sources;
using WpfHmi.Core.Sources.Mqtt;
using WpfHmi.Core.Store;

namespace WpfHmi.Tests;

/// <summary>
/// 로트 표시와 착수 (R1·R7 11-19, contracts/messages "로트 표시와 착수").
/// 시간은 줄여서 시험한다 (실제 설정: ACK 3 s, 착수 완료 ACK 뒤 30 s, 기본 완료 5 s).
/// </summary>
public class StartLotTests
{
    private sealed record Kit(StubSource Src, LineStore Store, CommandService Cmds, StartLotService Lot, MainViewModel Main)
    {
        public void State(RunState run, string? lot, string? next, ControlMode mode = ControlMode.Auto, int ver = 2)
            => Src.Push(new StateMessage(new LineStateInfo(run, mode, "STD", ver, lot, 0, next)));

        public void Ack(AckStatus s, string? reason = null) => Src.Push(new AckMessage(new CommandAck(Lot.CmdId!, s, reason)));

        public int StartLotSent => Src.Sent.Count(c => c.Cmd == Cmds_.StartLot);
        public bool RunEnabled => Main.StartRunCommand.CanExecute(null);
    }

    // Cmds 이름이 Kit 속성과 겹쳐서
    private static class Cmds_ { public const string StartLot = WpfHmi.Core.Models.Cmds.StartLot; }

    /// <summary>
    /// W22 (R7-13): 가상 시계. 착수 서비스의 대기를 실제 시간 대신 이것으로 — Advance로 시간을 넘기면 그때까지의 대기가 순서대로 끝남.
    /// </summary>
    internal sealed class VirtualDelay
    {
        private readonly List<(double Due, TaskCompletionSource Tcs)> _waits = [];
        public double Now { get; private set; }
        public Task Delay(TimeSpan t)
        {
            var tcs = new TaskCompletionSource();
            lock (_waits) _waits.Add((Now + t.TotalSeconds, tcs));
            return tcs.Task;
        }
        public void Advance(double toSec)
        {
            while (true)
            {
                (double Due, TaskCompletionSource Tcs) next;
                lock (_waits)
                {
                    var due = _waits.Where(w => w.Due <= toSec).OrderBy(w => w.Due).ToList();
                    if (due.Count == 0) break;
                    next = due[0];
                    _waits.Remove(next);
                }
                Now = next.Due;
                // xUnit의 동기화 컨텍스트가 있으면 이어지는 일이 스레드 풀로 미뤄짐 → 잠깐 비워 여기서 바로 실행 (순서 고정)
                var ctx = SynchronizationContext.Current;
                SynchronizationContext.SetSynchronizationContext(null);
                try { next.Tcs.SetResult(); }
                finally { SynchronizationContext.SetSynchronizationContext(ctx); }
            }
            Now = toSec;
        }
    }

    private static Kit Make(double ackSec = 60, double doneAfterAckSec = 60, double defaultDoneSec = 60, StubSource? src = null,
        VirtualDelay? clock = null, bool clockCommands = false)
    {
        src ??= new StubSource();
        var ui = new ImmediateDispatcher();
        var store = new LineStore(src, ui);
        src.R1Link();
        var opts = Options.Create(new LineOptions
        {
            AckTimeoutSec = ackSec, StartLotDoneAfterAckSec = doneAfterAckSec,
            DoneTimeoutSec = new() { ["Default"] = defaultDoneSec }, Operator = "테스트",
        });
        // 명령 대기도 가상 시계면: 이어지는 일이 xUnit 동기화 컨텍스트로 미뤄지지 않게 비움 (CommandService는 ConfigureAwait 없음)
        if (clockCommands && clock is not null) SynchronizationContext.SetSynchronizationContext(null);
        var cmds = new CommandService(src, store, ui, opts, delay: clockCommands && clock is not null ? clock.Delay : null);
        var lot = new StartLotService(src, store, cmds, ui, opts, delay: clock is null ? null : clock.Delay);
        var main = new MainViewModel(store, cmds, new FakeDialog(true), null, lot);
        return new Kit(src, store, cmds, lot, main);
    }

    private static async Task Until(Func<bool> cond, double sec = 5)
    {
        var end = DateTime.UtcNow.AddSeconds(sec);
        while (!cond() && DateTime.UtcNow < end) await Task.Delay(20);
        Assert.True(cond(), "시간 안에 조건이 되지 않음");
    }

    private static LineStateInfo MapState(string json)
        => Assert.IsType<StateMessage>(LineMapper.Map("line/state", Encoding.UTF8.GetBytes(json))).State;

    // ===================== 표시 =====================

    [Theory]
    [InlineData("""{"run":"IDLE","mode":"AUTO","recipe":"STD","recipeVersion":2,"lot":null,"nextLot":null,"uptimeSec":1}""")]
    [InlineData("""{"run":"IDLE","mode":"AUTO","recipe":"STD","recipeVersion":2,"uptimeSec":1}""")]
    [InlineData("""{"run":"IDLE","mode":"AUTO","recipe":"STD","recipeVersion":2,"lot":"","nextLot":"","uptimeSec":1}""")]
    public void 로트가_null_미포함_빈_문자열이면_로트_없음(string json)
    {
        var s = MapState(json);
        Assert.Null(s.Lot);
        Assert.Null(s.NextLot);
        Assert.Equal("로트 없음", DisplayText.LotText(s.Lot, s.NextLot));
    }

    [Fact]
    public void 현재_다음_로트_표시는_contracts_예제대로()
    {
        // contracts/messages r1-r7-mqtt-examples.json lotPending · lotActivated
        var pending = MapState("""{"run":"IDLE","mode":"AUTO","recipe":"STD","recipeVersion":2,"lot":"L-001","nextLot":"L-002","uptimeSec":225}""");
        Assert.Equal("현재 L-001 · 다음 L-002 (적용 대기)", DisplayText.LotText(pending.Lot, pending.NextLot));
        var active = MapState("""{"run":"IDLE","mode":"AUTO","recipe":"STD","recipeVersion":3,"lot":"L-002","nextLot":null,"uptimeSec":240}""");
        Assert.Equal("현재 L-002", DisplayText.LotText(active.Lot, active.NextLot));           // 다음 부분 숨김
        Assert.Equal(3, active.RecipeVersion);                                                // 레시피는 현재 로트 값 그대로
        Assert.Equal("로트 없음 · 다음 L-002 (적용 대기)", DisplayText.LotText(null, "L-002"));
    }

    [Fact]
    public void 위쪽_띠는_현재_다음_로트와_레시피()
    {
        var rig = new Rig();
        var shell = rig.Shell();
        rig.Source.Push(new StateMessage(new LineStateInfo(RunState.Idle, ControlMode.Auto, "STD", 2, "L-001", 0, "L-002")));
        Assert.Equal("현재 L-001 · 다음 L-002 (적용 대기)", shell.LotText);
        Assert.Equal("STD v2", shell.RecipeText);
        rig.Source.Push(new StateMessage(new LineStateInfo(RunState.Idle, ControlMode.Auto, "STD", 3, "", 0, null)));
        Assert.Equal("로트 없음", shell.LotText);
    }

    // ===================== [착수] 켜짐 =====================

    [Fact]
    public void 착수는_IDLE이고_대기_로트가_있을_때만()
    {
        var k = Make();
        k.State(RunState.Idle, "L-001", "L-002");
        Assert.True(k.Main.StartLotCommand.CanExecute(null));
        Assert.Equal("착수 · L-002", k.Main.StartLotButtonText);

        foreach (var run in new[] { RunState.Running, RunState.Paused, RunState.Draining, RunState.Alarm, RunState.EStop })
        {
            k.State(run, "L-001", "L-002");
            Assert.False(k.Main.StartLotCommand.CanExecute(null), run.ToString());
        }
        k.State(RunState.Idle, "L-001", null);
        Assert.False(k.Main.StartLotCommand.CanExecute(null));                           // 대기 로트 없음
        k.State(RunState.Idle, "L-001", "L-002", ControlMode.Manual);
        Assert.False(k.Main.StartLotCommand.CanExecute(null));                           // 수동 모드
        k.State(RunState.Idle, "L-001", "L-002");
        k.Src.SetConnection(ConnectionState.Disconnected);
        Assert.False(k.Main.StartLotCommand.CanExecute(null));                           // 연결 끊김
        k.Src.SetConnection(ConnectionState.Connected);

        k.Main.StartLotCommand.Execute(null);
        Assert.False(k.Main.StartLotCommand.CanExecute(null));                           // 처리 중 → 새 착수 안 됨
        var cmd = Assert.Single(k.Src.Sent);
        Assert.Equal("START_LOT", cmd.Cmd);
        Assert.Equal("L-002", cmd.Args!["lotNo"]);
        Assert.Matches(@"^W\d{8}T\d{6}-\w{4}-\d+$", cmd.CmdId);                        // 기존 WPF 번호 형식
    }

    // ===================== 착수 완료 =====================

    [Fact]
    public void DONE_먼저_state_나중이어도_착수_완료와_운전_켜짐()
    {
        var k = Make();
        k.State(RunState.Idle, "L-001", "L-002");
        Assert.True(k.RunEnabled);                                                       // 착수 전 평소 조건
        k.Lot.Start();
        Assert.False(k.RunEnabled);                                                      // 착수 보낸 뒤 잠금
        k.Ack(AckStatus.Ack);
        Assert.StartsWith("착수 확인 중", k.Main.StartLotText);
        k.Ack(AckStatus.Done);
        Assert.Equal(StartLotPhase.Acked, k.Lot.Phase);                                  // DONE만으로는 아직
        Assert.False(k.RunEnabled);
        k.State(RunState.Idle, "L-002", null);
        Assert.Equal(StartLotPhase.Completed, k.Lot.Phase);
        Assert.StartsWith("착수 완료", k.Main.StartLotText);
        Assert.True(k.RunEnabled);
    }

    [Fact]
    public void state_먼저_DONE_나중이어도_착수_완료와_운전_켜짐()
    {
        var k = Make();
        k.State(RunState.Idle, "L-001", "L-002");
        k.Lot.Start();
        k.Ack(AckStatus.Ack);
        k.State(RunState.Idle, "L-002", null);
        Assert.Equal(StartLotPhase.Acked, k.Lot.Phase);                                  // state만으로는 아직
        Assert.False(k.RunEnabled);
        k.Ack(AckStatus.Done);
        Assert.Equal(StartLotPhase.Completed, k.Lot.Phase);
        Assert.True(k.RunEnabled);
    }

    [Fact]
    public void 보내는_즉시_온_응답도_놓치지_않는다()
    {
        // 가짜 라인처럼 보내는 중에 ACK가 바로 오는 소스
        var src = new StubSource();
        src.OnSend = c => src.Push(new AckMessage(new CommandAck(c.CmdId, AckStatus.Ack)));
        var k = Make(src: src);
        k.State(RunState.Idle, "L-001", "L-002");
        k.Lot.Start();
        Assert.Equal(StartLotPhase.Acked, k.Lot.Phase);
        Assert.Equal("착수 · 착수 확인 중", k.Main.LastCommand!.Text);
    }

    [Fact]
    public void 거부면_사유를_보여_주고_운전_잠금_유지()
    {
        var k = Make();
        k.State(RunState.Idle, "L-001", "L-002");
        k.Lot.Start();
        k.Ack(AckStatus.Ack);
        k.Ack(AckStatus.Err, "착수할 대기 로트와 레시피를 확인할 수 없습니다.");
        Assert.Equal(StartLotPhase.Rejected, k.Lot.Phase);
        Assert.Equal("거부: 착수할 대기 로트와 레시피를 확인할 수 없습니다.", k.Main.StartLotText);
        Assert.Equal("착수 · 거부: 착수할 대기 로트와 레시피를 확인할 수 없습니다.", k.Main.LastCommand!.Text);
        Assert.False(k.RunEnabled);
        Assert.True(k.Main.StartLotCommand.CanExecute(null));                            // 끝난 것이 확인됨 → 대기 로트가 있으면 다시 착수 가능
        Assert.False(k.Main.ShowLockedNote);
    }

    // ===================== 응답을 놓쳤을 때 =====================

    [Fact]
    public async Task ACK가_없으면_조회하고_기록이_없으면_미확인_재전송_없음()
    {
        var k = Make(ackSec: 0.1);
        k.State(RunState.Idle, "L-001", "L-002");
        k.Src.Answer = id => new CommandResult(id, false);
        k.Lot.Start();
        await Until(() => k.Lot.Phase == StartLotPhase.Unconfirmed);
        Assert.Equal([k.Lot.CmdId!], k.Src.Queried);
        Assert.Equal(1, k.Src.Refreshed);                                                // line/state도 다시 받음
        Assert.StartsWith("착수 결과 미확인", k.Main.StartLotText);
        Assert.Equal(1, k.StartLotSent);                                                 // 재전송 0건
        Assert.False(k.RunEnabled);
        Assert.True(k.Main.ShowRecheck);
        Assert.False(k.Main.StartLotCommand.CanExecute(null));                           // 끝났는지 모름 → 새 착수 안 됨
    }

    [Fact]
    public void ACK_뒤_완료_대기_시간이_지나면_조회하고_기록이_없으면_미확인()
    {
        // ACK를 제때 받음 → 완료 대기는 보낸 시각이 아니라 ACK 시각부터
        // W22 (R7-13): 예전엔 실제 시간(Task.Delay 250·450 ms, 여유 0.15~0.2 s)이라 전체 시험 중 PC 부하로 가끔 실패 → 가상 시계
        var clock = new VirtualDelay();
        var k2 = Make(ackSec: 0.4, doneAfterAckSec: 0.6, clock: clock);
        k2.State(RunState.Idle, "L-001", "L-002");
        k2.Lot.Start();
        clock.Advance(0.25);
        k2.Ack(AckStatus.Ack);                                                           // 보낸 뒤 0.25 s에 ACK
        clock.Advance(0.7);                                                              // 보낸 뒤 0.7 s (> 0.6), ACK 뒤 0.45 s (< 0.6)
        Assert.Equal(StartLotPhase.Acked, k2.Lot.Phase);                                 // 아직 완료 대기
        Assert.Empty(k2.Src.Queried);
        k2.Src.Answer = id => new CommandResult(id, false);
        clock.Advance(0.86);                                                             // ACK 뒤 0.61 s → 조회
        Assert.Equal(StartLotPhase.Unconfirmed, k2.Lot.Phase);
        Assert.Single(k2.Src.Queried);
        Assert.Contains("기록 없음", k2.Main.StartLotText);
        Assert.Equal(1, k2.StartLotSent);
        Assert.False(k2.RunEnabled);
    }

    [Fact]
    public async Task 시간_초과_뒤_DONE만_오면_잠금_state도_오면_풀림()
    {
        var k = Make(ackSec: 0.1, doneAfterAckSec: 0.2);
        k.State(RunState.Idle, "L-001", "L-002");
        k.Lot.Start();
        k.Ack(AckStatus.Ack);
        await Until(() => k.Lot.Phase == StartLotPhase.Unconfirmed);                     // 조회 답 없음
        k.Ack(AckStatus.Done);                                                           // 늦은 DONE
        Assert.Equal(StartLotPhase.Unconfirmed, k.Lot.Phase);
        Assert.False(k.RunEnabled);
        k.State(RunState.Idle, "L-002", null);                                           // 로트 상태도 바뀜
        Assert.Equal(StartLotPhase.Completed, k.Lot.Phase);
        Assert.True(k.RunEnabled);
    }

    [Fact]
    public async Task 시간_초과_뒤_로트_상태만_바뀌면_잠금_DONE도_오면_풀림()
    {
        var k = Make(ackSec: 0.1, doneAfterAckSec: 0.2);
        k.State(RunState.Idle, "L-001", "L-002");
        k.Lot.Start();
        k.Ack(AckStatus.Ack);
        await Until(() => k.Lot.Phase == StartLotPhase.Unconfirmed);
        k.State(RunState.Idle, "L-002", null);
        Assert.Equal(StartLotPhase.Unconfirmed, k.Lot.Phase);
        Assert.False(k.RunEnabled);
        Assert.True(k.Main.ShowLockedNote);                                              // 대기 로트가 없어짐 → 다시 켜기 안내
        k.Src.Answer = id => new CommandResult(id, true, AckStatus.Done);                // [결과 다시 확인] → 조회 답 DONE
        k.Main.RecheckStartLotCommand.Execute(null);
        Assert.Equal(StartLotPhase.Completed, k.Lot.Phase);
        Assert.True(k.RunEnabled);
        Assert.False(k.Main.ShowLockedNote);
    }

    [Fact]
    public async Task 결과_다시_확인은_조회만_하고_착수를_다시_보내지_않는다()
    {
        var k = Make(ackSec: 0.1);
        k.State(RunState.Idle, "L-001", "L-002");
        k.Src.Answer = id => new CommandResult(id, false);
        k.Lot.Start();
        await Until(() => k.Lot.Phase == StartLotPhase.Unconfirmed);
        Assert.True(k.Main.RecheckStartLotCommand.CanExecute(null));
        k.Main.RecheckStartLotCommand.Execute(null);
        k.Main.RecheckStartLotCommand.Execute(null);
        Assert.Equal(3, k.Src.Queried.Count);                                            // 같은 번호로만
        Assert.All(k.Src.Queried, id => Assert.Equal(k.Lot.CmdId, id));
        Assert.Equal(3, k.Src.Refreshed);
        Assert.Equal(1, k.StartLotSent);                                                 // 재전송 0건
        Assert.False(k.RunEnabled);
    }

    [Fact]
    public void 착수에는_기존_명령_대기_시간이_조회나_결과_미확인을_띄우지_않는다()
    {
        // 가짜 라인 AckLate 모드: ACK를 (가짜 시각) 6 s 뒤에. 결과 조회는 기록(ACK)을 바로 답함.
        var o = Pipe.Quiet();
        o.StartLotMode = "AckLate";
        o.NextLot = "L-FAKE-02";
        var line = new FakeLine(o);
        var src = new StubSource();
        var gate = new object();
        void Push(IEnumerable<LineMessage> ms) { foreach (var m in ms) src.Push(m); }
        src.OnSend = c => { lock (gate) Push(line.Handle(c).ToList()); };
        src.Answer = id => { lock (gate) return line.QueryResult(id).OfType<ResultMessage>().Single().Result; };
        var clock = new VirtualDelay();                                                  // 착수·명령 대기 모두 가상 시계 (CI 부하와 상관없음)
        var k = Make(ackSec: 0.1, doneAfterAckSec: 30, defaultDoneSec: 0.3, src: src, clock: clock, clockCommands: true);
        k.State(RunState.Idle, "L-FAKE-01", "L-FAKE-02");

        var sent = k.Lot.Start()!;
        clock.Advance(0.8);                                                              // 기본 완료 대기(0.3 s)를 넘김
        Assert.Single(src.Queried);                                                      // 착수 쪽 ACK 대기 조회 1번뿐
        Assert.Equal(StartLotPhase.Acked, k.Lot.Phase);                                  // 조회 답(ACK) → 완료 대기 30 s
        Assert.NotEqual("결과 미확인", sent.Status);
        Assert.False(sent.Unconfirmed);
        Assert.Equal(1, k.StartLotSent);
    }

    [Fact]
    public void 거부_뒤_대기_로트가_없어지면_착수_꺼짐과_잠금_안내()
    {
        var k = Make();
        k.State(RunState.Idle, "L-001", "L-002");
        k.Lot.Start();
        k.Ack(AckStatus.Err, "착수할 대기 로트와 레시피를 확인할 수 없습니다.");
        k.State(RunState.Idle, "L-001", null);
        Assert.False(k.Main.StartLotCommand.CanExecute(null));
        Assert.True(k.Main.ShowLockedNote);
        Assert.Equal("착수 결과를 확인하지 못해 운전 시작이 잠겨 있습니다. 가짜 라인 시험 전용. 실제 연동 때 R1 복구 신호로 잠금 해제(후속).", k.Main.LockedNote);
        Assert.False(k.RunEnabled);
    }

    // ===================== 가짜 라인 전용 (PR #29 점검) =====================

    private static Kit MakeMode(string mode, bool? enabled = null)
    {
        var src = new StubSource();
        var ui = new ImmediateDispatcher();
        var store = new LineStore(src, ui);
        src.R1Link();
        var opts = Options.Create(new LineOptions { Mode = mode, StartLotEnabled = enabled, Operator = "테스트" });
        var cmds = new CommandService(src, store, ui, opts);
        var lot = new StartLotService(src, store, cmds, ui, opts);
        return new Kit(src, store, cmds, lot, new MainViewModel(store, cmds, new FakeDialog(true), null, lot));
    }

    [Fact]
    public void MQTT_모드면_착수_꺼짐_START_LOT_0건과_준비_전_표시()
    {
        var k = MakeMode("mqtt");
        k.State(RunState.Idle, "L-001", "L-002");                                       // 착수 조건은 다 맞아도
        Assert.False(k.Lot.Enabled);
        Assert.False(k.Main.StartLotCommand.CanExecute(null));
        Assert.False(k.Main.RecheckStartLotCommand.CanExecute(null));
        Assert.Equal("라인 컨트롤러 착수 기능 준비 전", k.Main.StartLotText);
        Assert.Null(k.Lot.Start());                                                      // 직접 불러도 안 보냄
        k.Lot.Recheck();
        k.Main.StartLotCommand.Execute(null);
        Assert.Equal(0, k.StartLotSent);
        Assert.Empty(k.Src.Queried);
        Assert.False(k.Lot.RunLocked);
        Assert.True(k.RunEnabled);                                                       // 평소 운전 조건은 그대로
        Assert.Equal("현재 L-001 · 다음 L-002 (적용 대기)", DisplayText.LotText("L-001", "L-002"));   // 표시는 그대로
    }

    [Fact]
    public void 가짜_라인은_기본으로_착수_켜짐_설정으로_끌_수_있음()
    {
        var fake = MakeMode("fake");
        fake.State(RunState.Idle, "L-001", "L-002");
        Assert.True(fake.Lot.Enabled);
        fake.Main.StartLotCommand.Execute(null);
        Assert.Equal(1, fake.StartLotSent);
        Assert.False(fake.RunEnabled);                                                   // 지금처럼 착수 완료 전 잠금

        var off = MakeMode("fake", enabled: false);
        off.State(RunState.Idle, "L-001", "L-002");
        Assert.False(off.Main.StartLotCommand.CanExecute(null));
        Assert.Equal(0, off.StartLotSent);
        Assert.True(new LineOptions { Mode = "mqtt", StartLotEnabled = true }.StartLotOn);   // 명시하면 MQTT도 켤 수 있음
    }

    // ===================== 비우기 표시 =====================

    [Fact]
    public void 비우기는_DRAIN_DONE과_IDLE이면_비우기_완료()
    {
        var rig = new Rig();
        var shell = rig.Shell();
        rig.State(RunState.Running);
        rig.State(RunState.Draining);
        Assert.Equal("비우는 중", shell.RunStateText);
        rig.Source.Push(new EventMessage(new LineEvent(1, DateTime.Now, "DRAIN_DONE")));
        rig.State(RunState.Idle);
        Assert.Equal("비우기 완료", shell.RunStateText);
        rig.State(RunState.Running);
        Assert.Equal("운전 중", shell.RunStateText);

        // 순서가 바뀌어도 (IDLE 먼저 → DRAIN_DONE)
        rig.State(RunState.Draining);
        rig.State(RunState.Idle);
        Assert.Equal("정지 가능", shell.RunStateText);
        rig.Source.Push(new EventMessage(new LineEvent(2, DateTime.Now, "DRAIN_DONE")));
        Assert.Equal("비우기 완료", shell.RunStateText);
    }

    [Fact]
    public void 일시정지로_DRAINING이면_일시정지_중_표시_유지()
    {
        Assert.Equal(DisplayText.PausingText, DisplayText.RunText(RunState.Draining, pauseInProgress: true));
        Assert.Equal("비우는 중", DisplayText.RunText(RunState.Draining, pauseInProgress: false));
        Assert.Equal(DisplayText.PausingText, DisplayText.RunText(RunState.Draining, pauseInProgress: true, drainFinished: true));
    }

    // ===================== 가짜 라인 =====================

    private static List<LineMessage> Step(FakeLine line, double sec)
    {
        var all = new List<LineMessage>();
        for (var t = 0.0; t < sec; t += 0.1) all.AddRange(line.Step(0.1));
        return all;
    }

    private static FakeLine IdleLine(FakeOptions? o = null)
    {
        var line = new FakeLine(o ?? Pipe.Quiet());
        Step(line, 3);                                                                   // 시작 준비 → 운전
        line.Handle(new LineCommand("D1", DateTime.Now, "t", Cmds.Drain));
        Step(line, 120);                                                                 // 비우기 → 정지 가능
        Assert.Equal(RunState.Idle, line.Run);
        return line;
    }

    [Fact]
    public void 가짜_라인_착수는_예약된_로트의_레시피_버전_그대로()
    {
        var line = IdleLine();
        line.Inject(FakeLine.ReserveNextLot);
        var next = line.NextLot!;
        Assert.Equal(("L-FAKE-02", "WAFER-8MM", 4), (next.Lot, next.Recipe, next.Version));

        var msgs = line.Handle(new LineCommand("S1", DateTime.Now, "t", Cmds.StartLot, new Dictionary<string, string> { ["lotNo"] = "L-FAKE-02" })).ToList();
        Assert.Equal(AckStatus.Ack, msgs.OfType<AckMessage>().Single().Ack.Status);
        Assert.Equal("L-FAKE-01", line.Lot);                                             // 바로 바꾸지 않음
        msgs = Step(line, 3);
        Assert.Equal("L-FAKE-02", line.Lot);
        Assert.Equal(4, line.RecipeVersion);                                             // 예약 값 그대로 (+1 아님)
        Assert.Null(line.NextLot);
        var st = msgs.OfType<StateMessage>().Last().State;
        Assert.Equal(("L-FAKE-02", (string?)null, 4), (st.Lot, st.NextLot, st.RecipeVersion));
        Assert.Equal(AckStatus.Done, msgs.OfType<AckMessage>().Single().Ack.Status);
        // state가 DONE보다 먼저 (기본 StateFirst)
        var firstState = msgs.FindIndex(m => m is StateMessage s && s.State.Lot == "L-FAKE-02");
        Assert.True(firstState < msgs.FindIndex(m => m is AckMessage));
    }

    [Fact]
    public void 가짜_라인_착수_거부_운전_중이거나_대상이_다르면()
    {
        var o = Pipe.Quiet();
        o.NextLot = "L-FAKE-02";
        var line = new FakeLine(o);
        Step(line, 3);                                                                   // 운전 중
        line.Handle(new LineCommand("S1", DateTime.Now, "t", Cmds.StartLot, new Dictionary<string, string> { ["lotNo"] = "L-FAKE-02" }));
        var err = Step(line, 1).OfType<AckMessage>().Single().Ack;
        Assert.Equal((AckStatus.Err, FakeLine.StartLotFailReason), (err.Status, err.Reason));

        var idle = IdleLine(o);
        idle.Handle(new LineCommand("S2", DateTime.Now, "t", Cmds.StartLot, new Dictionary<string, string> { ["lotNo"] = "L-OTHER" }));
        Assert.Equal(AckStatus.Err, Step(idle, 1).OfType<AckMessage>().Single().Ack.Status);
        Assert.Equal("L-FAKE-01", idle.Lot);
    }

    [Fact]
    public void 가짜_라인_DONE_먼저_모드와_응답_안_함_모드()
    {
        var o = Pipe.Quiet();
        o.NextLot = "L-FAKE-02";
        o.StartLotMode = "DoneFirst";
        var line = IdleLine(o);
        line.Handle(new LineCommand("S1", DateTime.Now, "t", Cmds.StartLot, new Dictionary<string, string> { ["lotNo"] = "L-FAKE-02" }));
        var msgs = Step(line, 4);
        var done = msgs.FindIndex(m => m is AckMessage { Ack.Status: AckStatus.Done });
        var state = msgs.FindIndex(m => m is StateMessage s && s.State.Lot == "L-FAKE-02");
        Assert.True(done >= 0 && state > done);

        o.StartLotMode = "NoReply";
        o.NextLot = "L-FAKE-03";
        var silent = IdleLine(o);
        Assert.Empty(silent.Handle(new LineCommand("S9", DateTime.Now, "t", Cmds.StartLot, new Dictionary<string, string> { ["lotNo"] = "L-FAKE-03" })).OfType<AckMessage>());
        Assert.Empty(Step(silent, 5).OfType<AckMessage>());
        Assert.False(silent.QueryResult("S9").OfType<ResultMessage>().Single().Result.Found);
    }

    [Fact]
    public void 가짜_라인_대기_로트_넣기_빼기는_state의_nextLot()
    {
        var line = IdleLine();
        var on = line.Inject(FakeLine.ReserveNextLot).OfType<StateMessage>().Last().State;
        Assert.Equal("L-FAKE-02", on.NextLot);
        var off = line.Inject(FakeLine.CancelNextLot).OfType<StateMessage>().Last().State;
        Assert.Null(off.NextLot);
    }
}
