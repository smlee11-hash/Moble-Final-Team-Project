using WpfHmi.Core.Fake;
using WpfHmi.Core.Models;
using WpfHmi.Core.Options;
using WpfHmi.Core.Store;

namespace WpfHmi.Tests;

/// <summary>
/// 오류 넣기 12종 + 비상정지: 알람 → (원인 남으면 확인 거부) → 원인 해소 → 확인 → 운전 재개 → 다음 원판 정상 처리.
/// 신호표 v0.3 8절 공통 규칙.
/// </summary>
public class FaultRecoveryTests
{
    private static FakeOptions Quiet(double probOk = 0.7, double probNg = 0.22) => new()
    {
        Seed = 3, ProbOk = probOk, ProbNg = probNg,
        ProbStationDelay = 0, ProbStationFail = 0, ProbPickRetry = 0, ProbPickFail = 0, ProbIdMismatch = 0, ProbFeedJam = 0,
        MagazineCount = 200, BinMax = 200, SpareStart = 200,
    };

    private sealed class Line(FakeOptions o)
    {
        public FakeLine L { get; } = new(o);
        public List<LineEvent> Events { get; } = [];
        private int _n;

        public void Run(double sec)
        {
            for (var t = 0.0; t < sec; t += 0.1)
                Events.AddRange(L.Step(0.1).OfType<EventMessage>().Select(m => m.Event));
        }

        /// <summary>조건이 될 때까지 (최대 sec초).</summary>
        public bool RunUntil(Func<bool> cond, double sec = 300)
        {
            for (var t = 0.0; t < sec && !cond(); t += 0.1)
                Events.AddRange(L.Step(0.1).OfType<EventMessage>().Select(m => m.Event));
            return cond();
        }

        public CommandAck Send(string cmd, params (string, string)[] args)
        {
            var msgs = L.Handle(new LineCommand($"F{++_n}", DateTime.Now, "작업자", cmd, args.ToDictionary(a => a.Item1, a => a.Item2))).ToList();
            for (var t = 0.0; t < 0.5; t += 0.1) msgs.AddRange(L.Step(0.1));
            Events.AddRange(msgs.OfType<EventMessage>().Select(m => m.Event));
            return msgs.OfType<AckMessage>().Select(m => m.Ack).Last(a => a.Status != AckStatus.Ack);
        }

        public ActiveAlarm? Alarm(string code) => L.Alarms.FirstOrDefault(a => a.Code == code);
        public CommandAck Ack(string code) => Send(Cmds.AlarmAck, ("alarmId", Alarm(code)!.AlarmId));

        /// <summary>회복 뒤 새 원판이 끝까지 처리되는지 (팔레트 적재 또는 수거).</summary>
        public void AssertKeepsWorking()
        {
            var before = Events.Count(e => e.Type is "PLACED" or "BINNED");
            Run(120);
            Assert.True(Events.Count(e => e.Type is "PLACED" or "BINNED") > before, "회복 뒤 원판이 끝까지 가지 않음");
            Assert.DoesNotContain(L.Alarms, a => a.Level == AlarmLevel.Alarm);
        }
    }

    private static Line Started(FakeOptions? o = null)
    {
        var line = new Line(o ?? Quiet());
        line.Run(10);
        Assert.Equal(RunState.Running, line.L.Run);
        return line;
    }

    // ---------- 경고: 운전 계속, 확인하면 사라짐 ----------
    [Theory]
    [InlineData("STATION_DELAY")]
    [InlineData("PICK_RETRY")]
    [InlineData("ID_MISMATCH")]
    [InlineData("SPC_ALARM")]
    public void 경고는_운전을_멈추지_않고_확인하면_사라진다(string code)
    {
        var line = Started();
        line.L.Inject(code);
        Assert.True(line.RunUntil(() => line.Alarm(code) is not null), $"{code} 안 생김");
        Assert.Equal(AlarmLevel.Warn, line.Alarm(code)!.Level);
        Assert.Equal(RunState.Running, line.L.Run);
        Assert.Equal(AckStatus.Done, line.Ack(code).Status);
        Assert.Null(line.Alarm(code));
        line.AssertKeepsWorking();
    }

    [Fact]
    public void 번호_불일치_원판은_판정_불가로_마킹_없이_수거된다()
    {
        var line = Started(Quiet(probOk: 1, probNg: 0));
        line.L.Inject("ID_MISMATCH");
        Assert.True(line.RunUntil(() => line.Alarm("ID_MISMATCH") is not null));
        var disc = line.Alarm("ID_MISMATCH")!.Disc!.Value;
        Assert.True(line.RunUntil(() => line.Events.Any(e => e.Type == "BINNED" && e.Disc == disc)));
        Assert.DoesNotContain(line.Events, e => e.Type == "MARK_START" && e.Disc == disc);
        Assert.Equal(1, line.L.UnknownCount);
    }

    // ---------- 알람: 원인 해소 필요 없는 것 ----------
    [Theory]
    [InlineData("FEED_JAM")]
    [InlineData("MARK_CAL")]
    public void 알람은_확인하면_운전으로_돌아간다(string code)
    {
        var line = Started();
        line.L.Inject(code);
        Assert.True(line.RunUntil(() => line.Alarm(code) is not null), $"{code} 안 생김");
        Assert.Equal(RunState.Alarm, line.L.Run);
        var input = line.L.Input;
        line.Run(20);
        Assert.Equal(input, line.L.Input);                  // 알람 중 새 공급 없음
        Assert.Equal(AckStatus.Done, line.Ack(code).Status);
        Assert.Equal(RunState.Running, line.L.Run);
        line.AssertKeepsWorking();
    }

    // ---------- 알람: 시간이 지나야 원인이 사라지는 것 ----------
    [Theory]
    [InlineData("CAM1_STALE", "카메라1 영상이 아직 없습니다", 4)]
    [InlineData("COMM_LOST", "아직 통신이 돌아오지 않았습니다", 5)]
    public void 복구_전에는_확인이_거부되고_복구_뒤에는_된다(string code, string reason, double recoverSec)
    {
        var line = Started();
        line.L.Inject(code);
        Assert.Equal(RunState.Alarm, line.L.Run);
        var refused = line.Ack(code);
        Assert.Equal(AckStatus.Err, refused.Status);
        Assert.Equal(reason, refused.Reason);
        line.Run(recoverSec);
        Assert.Equal(AckStatus.Done, line.Ack(code).Status);
        Assert.Equal(RunState.Running, line.L.Run);
        line.AssertKeepsWorking();
    }

    [Fact]
    public void 카메라1이_끊긴_동안_지나간_원판은_판정_불가()
    {
        var line = Started();
        // 다음 원판이 CAM1에 닿기 직전에 끊김
        Assert.True(line.RunUntil(() => line.L.Discs.Any(d => d.Location == DiscLocation.MainBelt && d.Result is null)));
        line.L.Inject("CAM1_STALE");
        line.Run(4.5);
        Assert.Contains(line.Events, e => e.Type == "INSPECT_FAIL" && e.Inspection?.FailReason == "카메라1 영상 없음");
    }

    // ---------- 알람: 원판을 손으로 빼야 하는 것 ----------
    [Fact]
    public void 집기_2회_실패는_원판_뺌_뒤에만_확인된다()
    {
        var line = Started();
        line.L.Inject("PICK_FAIL");
        Assert.True(line.RunUntil(() => line.Alarm("PICK_FAIL") is not null));
        Assert.NotNull(line.Alarm("PICK_RETRY"));           // 1회째는 경고·재시도
        var disc = line.Alarm("PICK_FAIL")!.Disc!.Value;
        Assert.Equal(AckStatus.Err, line.Ack("PICK_FAIL").Status);
        Assert.Equal(AckStatus.Done, line.Send(Cmds.DiscRemoved, ("disc", disc.ToString())).Status);
        Assert.Equal(AckStatus.Done, line.Ack("PICK_FAIL").Status);
        line.Ack("PICK_RETRY");
        Assert.Equal(RunState.Running, line.L.Run);
        line.AssertKeepsWorking();
    }

    // ---------- 플로터 멈춤: 마킹 중이던 원판이 멈췄다가 이어짐 ----------
    [Fact]
    public void 플로터가_멈추면_마킹_중_원판이_기다렸다가_확인_뒤_이어서_수거된다()
    {
        var line = Started(Quiet(probOk: 0, probNg: 1));
        Assert.True(line.RunUntil(() => line.Events.Any(e => e.Type == "MARK_START")));
        var disc = line.Events.Last(e => e.Type == "MARK_START").Disc!.Value;
        line.L.Inject("PLOTTER_FAULT");
        line.Run(15);
        Assert.DoesNotContain(line.Events, e => e.Type == "BINNED" && e.Disc == disc);   // 멈춰 있음
        Assert.Contains(line.L.Discs, d => d.No == disc);
        Assert.Equal(AckStatus.Done, line.Ack("PLOTTER_FAULT").Status);
        Assert.True(line.RunUntil(() => line.Events.Any(e => e.Type == "BINNED" && e.Disc == disc), 30));
        Assert.Contains(line.Events, e => e.Type == "MARK_DONE" && e.Disc == disc);
    }

    // ---------- 수거함 가득 (조치 신호 필요) ----------
    [Fact]
    public void 수거함_가득은_수거함_비움_신호_뒤에만_확인된다()
    {
        var line = Started(Quiet(probOk: 0, probNg: 1));
        line.L.Inject("BIN_FULL");
        Assert.True(line.RunUntil(() => line.Alarm("BIN_FULL") is not null));
        Assert.Equal(AckStatus.Err, line.Ack("BIN_FULL").Status);
        line.Send(Cmds.BinEmptied);
        Assert.Equal(AckStatus.Done, line.Ack("BIN_FULL").Status);
        line.AssertKeepsWorking();
    }

    // ---------- 비상정지 ----------
    [Fact]
    public void 비상정지는_모두_멈추고_해제_뒤_장비_확인이_끝나면_일시정지로_돌아간다()
    {
        var line = Started();
        Assert.NotEmpty(line.L.Discs);
        line.L.Inject("ESTOP");
        Assert.Equal(RunState.EStop, line.L.Run);
        var pos = line.L.Discs.Select(d => (d.No, d.Location, d.Mm, d.Pos)).ToList();
        var input = line.L.Input;
        line.Run(20);
        Assert.Equal(pos, line.L.Discs.Select(d => (d.No, d.Location, d.Mm, d.Pos)).ToList());   // 아무것도 안 움직임
        Assert.Equal(input, line.L.Input);
        Assert.Equal(AckStatus.Err, line.Send(Cmds.Run).Status);
        Assert.Equal(AckStatus.Err, line.Send(Cmds.SetMode, ("mode", "MANUAL")).Status);

        // R1 11-17 ④: 해제해도 점검하는 동안은 ESTOP 유지, 해제 사실은 이벤트로
        line.Events.AddRange(line.L.Inject("ESTOP_RELEASE").OfType<EventMessage>().Select(m => m.Event));
        line.Run(1);
        Assert.Equal(RunState.EStop, line.L.Run);
        Assert.Contains(line.Events, e => e.Detail == "비상정지 해제 · 장비 상태 확인 중");
        Assert.Empty(line.L.Alarms);                        // 알람을 따로 만들지 않음
        Assert.Equal(AckStatus.Err, line.Send(Cmds.Run).Status);

        line.Run(3);
        Assert.Equal(RunState.Paused, line.L.Run);          // 원판이 남음 → 일시정지, 바로 운전하지 않음
        Assert.Equal(AckStatus.Done, line.Send(Cmds.Run).Status);
        line.AssertKeepsWorking();
    }

    [Fact]
    public void 라인이_빈_채로_비상정지_해제하면_정지_가능이_된다()
    {
        var line = new Line(Quiet());                       // 시작 준비 중, 원판 없음
        line.L.Inject("ESTOP");
        line.L.Inject("ESTOP_RELEASE");
        line.Run(4);
        Assert.Empty(line.L.Discs);
        Assert.Equal(RunState.Idle, line.L.Run);
    }

    [Fact]
    public void 알람이_두_개면_둘_다_확인해야_운전으로_돌아간다()
    {
        var line = Started();
        line.L.Inject("MARK_CAL");
        line.L.Inject("COMM_LOST");
        line.Run(6);
        Assert.Equal(AckStatus.Done, line.Ack("MARK_CAL").Status);
        Assert.Equal(RunState.Alarm, line.L.Run);           // 하나 남음
        Assert.Equal(AckStatus.Done, line.Ack("COMM_LOST").Status);
        Assert.Equal(RunState.Running, line.L.Run);
    }

    [Fact]
    public void 오류_넣기_목록_12종이_모두_이_테스트에_있다()
    {
        string[] covered = ["STATION_DELAY", "STATION_ARRIVE_FAIL", "PICK_RETRY", "PICK_FAIL", "BIN_FULL", "FEED_JAM",
                            "CAM1_STALE", "COMM_LOST", "PLOTTER_FAULT", "ID_MISMATCH", "SPC_ALARM", "MARK_CAL"];
        Assert.Equal(covered.OrderBy(x => x), FakeLine.InjectableFaults.OrderBy(x => x));   // STATION_ARRIVE_FAIL은 FakeLineTests
    }
}

public class RunButtonLockTests
{
    [Fact]
    public void 일시정지가_진행되는_동안은_운전_일시정지_비우기가_잠기고_위쪽_띠는_일시정지_중()
    {
        var rig = new Rig();
        var shell = rig.Shell();
        rig.State(RunState.Running);
        rig.Main.PauseCommand.Execute(null);
        var cmd = Assert.Single(rig.Source.Sent);
        Assert.False(rig.Main.PauseCommand.CanExecute(null));      // 두 번 누름 막힘
        Assert.False(rig.Main.DrainCommand.CanExecute(null));

        rig.Source.Push(new AckMessage(new CommandAck(cmd.CmdId, AckStatus.Ack)));
        Assert.Equal("일시정지 · 받음 · 현재 원판 처리 후 정지", rig.Main.LastCommand!.Text);
        rig.State(RunState.Draining);                              // R1: 진행 중 원판 처리 (R1 11-17 ②)
        Assert.Equal(DisplayText.PausingText, shell.RunStateText);  // "비우는 중"이 아님
        Assert.False(rig.Main.StartRunCommand.CanExecute(null));   // R1이 거부하므로 잠금
        Assert.False(rig.Main.PauseCommand.CanExecute(null));

        rig.Source.Push(new AckMessage(new CommandAck(cmd.CmdId, AckStatus.Done)));
        rig.State(RunState.Paused);
        Assert.Equal("일시정지", shell.RunStateText);
        Assert.True(rig.Main.StartRunCommand.CanExecute(null));
    }

    [Fact]
    public void 남이_보낸_비우기는_그대로_비우기_중으로_보인다()
    {
        var rig = new Rig();
        var shell = rig.Shell();
        rig.State(RunState.Draining);
        Assert.Equal("비우는 중", shell.RunStateText);
        Assert.True(rig.Main.PauseCommand.CanExecute(null));       // 비우는 중 일시정지 허용 (R1 11-16 ②)
        Assert.True(rig.Main.StartRunCommand.CanExecute(null));    // 비우는 중 운전 = 비우기 취소
    }

    [Fact]
    public void 운전_비우기_결과를_기다리는_동안에도_일시정지는_열려_있다()
    {
        var rig = new Rig();
        rig.State(RunState.Running);
        rig.Main.DrainCommand.Execute(null);
        Assert.False(rig.Main.DrainCommand.CanExecute(null));      // 비우기 두 번 막힘
        Assert.True(rig.Main.PauseCommand.CanExecute(null));       // 일시정지는 잠그지 않음 (R7 회신 2-1)
    }

    [Fact]
    public void 거부돼도_잠금은_풀린다()
    {
        var rig = new Rig();
        rig.State(RunState.Running);
        rig.Main.DrainCommand.Execute(null);
        var cmd = rig.Source.Sent[^1];
        rig.Source.Push(new AckMessage(new CommandAck(cmd.CmdId, AckStatus.Err, "운전 중에만 비울 수 있습니다")));
        Assert.True(rig.Main.DrainCommand.CanExecute(null));
        Assert.True(rig.Main.PauseCommand.CanExecute(null));
    }
}

public class EStopShellTests
{
    [Fact]
    public void 비상정지면_알람_요약이_비상정지를_먼저_보여_준다()
    {
        var rig = new Rig();
        var shell = rig.Shell();
        rig.Source.Push(new AlarmsMessage([Rig.Alarm("w1", AlarmLevel.Warn, "받침 지연", 1)]));
        rig.State(RunState.EStop);
        Assert.Equal("■ 소프트웨어 운전 정지", shell.AlarmSummaryLevel);   // H-018-R7-1: ESTOP = 소프트웨어 운전 정지
        Assert.Equal(Tone.Alarm, shell.AlarmSummaryTone);
        rig.State(RunState.Alarm);
        Assert.Equal("▲ 경고 1", shell.AlarmSummaryLevel);   // 해제되면 원래 요약으로
    }
}

public class WarningGroupTests
{
    private static ActiveAlarm W(string id, string code, int sec, int? disc = null)
        => new(id, code, AlarmLevel.Warn, DateTime.Today.AddHours(10).AddSeconds(sec), AlarmCatalog.Get(code).Title, $"내용 {id}", disc, "-");
    private static ActiveAlarm A(string id, string code, int sec, int? disc = null)
        => new(id, code, AlarmLevel.Alarm, DateTime.Today.AddHours(10).AddSeconds(sec), AlarmCatalog.Get(code).Title, $"내용 {id}", disc, "-");

    [Fact]
    public void 같은_경고는_한_묶음_알람은_한_건씩()
    {
        var g = AlarmGroup.Make([W("w1", "STATION_DELAY", 1, 3), W("w2", "STATION_DELAY", 5, 4), W("w3", "PICK_RETRY", 3),
                                 A("a1", "PICK_FAIL", 2, 4), A("a2", "PICK_FAIL", 4, 5)]);
        Assert.Equal(4, g.Count);                                     // 알람 2 + 경고 2종
        Assert.Equal(["a2", "a1"], g.Take(2).Select(x => x.Latest.AlarmId));   // 알람이 먼저, 최근 순
        var delay = g.Single(x => x.Key == "W:STATION_DELAY");
        Assert.Equal(2, delay.Count);
        Assert.Equal("w2", delay.Latest.AlarmId);
        Assert.Equal("w1", delay.First.AlarmId);
    }

    [Fact]
    public void 알람_화면은_묶음_카드_하나에_횟수와_처음_시각()
    {
        var rig = new Rig();
        rig.Source.Push(new AlarmsMessage([W("w1", "STATION_DELAY", 0, 3), W("w2", "STATION_DELAY", 60, 4), W("w3", "STATION_DELAY", 120, 5)]));
        var card = Assert.Single(rig.AlarmPage.Cards);
        Assert.Equal(3, card.Count);
        Assert.Equal("받침 도착 지연 ×3", card.Title);
        Assert.Equal("처음 10:00:00부터 3번 · 최근 것을 보여 줌", card.GroupText);
        Assert.Equal("내용 w3", card.Detail);                           // 최근 것
        rig.AlarmPage.Tick(DateTime.Today.AddHours(10).AddMinutes(5));
        Assert.Equal("5분 00초째", card.Elapsed);                       // 처음부터
    }

    [Fact]
    public void 묶음_확인은_묶인_것_모두_ALARM_ACK()
    {
        var rig = new Rig();
        rig.Source.Push(new AlarmsMessage([W("w1", "STATION_DELAY", 0), W("w2", "STATION_DELAY", 60)]));
        rig.AlarmPage.Cards.Single().AckCommand.Execute(null);
        Assert.Equal(["w1", "w2"], rig.Source.Sent.Select(c => c.Args!["alarmId"]).Order());
        Assert.StartsWith("경고 2건 확인", rig.AlarmPage.Cards.Single().Result!.Text);
    }

    [Fact]
    public void 경고가_더_와도_같은_카드_객체가_남는다()
    {
        var rig = new Rig();
        rig.Source.Push(new AlarmsMessage([W("w1", "STATION_DELAY", 0)]));
        var card = rig.AlarmPage.Cards.Single();
        rig.Source.Push(new AlarmsMessage([W("w1", "STATION_DELAY", 0), W("w2", "STATION_DELAY", 60)]));
        Assert.Same(card, rig.AlarmPage.Cards.Single());
        Assert.Equal(2, card.Count);
    }

    [Fact]
    public void 탭_배지와_알람_요약은_묶음_기준으로_센다()
    {
        var rig = new Rig();
        var shell = rig.Shell();
        var many = Enumerable.Range(1, 47).Select(i => W($"w{i}", "STATION_DELAY", i)).ToList();
        many.Add(W("x1", "PICK_RETRY", 0));
        rig.Source.Push(new AlarmsMessage(many));
        Assert.Equal("▲ 2", shell.AlarmPage.BadgeText);             // 49건이 아니라 2종
        Assert.Equal("▲ 경고 2", shell.AlarmSummaryLevel);
        Assert.EndsWith("받침 도착 지연 ×47", shell.AlarmSummaryText);
    }
}
