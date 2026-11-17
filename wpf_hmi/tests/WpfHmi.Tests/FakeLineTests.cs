using WpfHmi.Core.Fake;
using WpfHmi.Core.Models;
using WpfHmi.Core.Options;

namespace WpfHmi.Tests;

public class FakeLineTests
{
    /// <summary>무작위 오류 없이 같은 흐름이 나오는 설정.</summary>
    private static FakeOptions Quiet(int seed = 42) => new()
    {
        Seed = seed,
        ProbStationDelay = 0, ProbStationFail = 0, ProbPickRetry = 0, ProbPickFail = 0,
        ProbIdMismatch = 0, ProbFeedJam = 0,
        MagazineCount = 100, BinMax = 100, SpareStart = 100,
    };

    private static List<LineMessage> Run(FakeLine line, double seconds)
    {
        var all = new List<LineMessage>();
        for (var t = 0.0; t < seconds; t += 0.1) all.AddRange(line.Step(0.1));
        return all;
    }

    private static int cmdNo;
    private static List<LineMessage> Send(FakeLine line, string cmd, params (string, string)[] args)
    {
        var c = new LineCommand($"T{++cmdNo}", DateTime.Now, "test", cmd, args.ToDictionary(a => a.Item1, a => a.Item2));
        var msgs = line.Handle(c).ToList();
        msgs.AddRange(Run(line, 0.5));   // 끝남/실패는 0.3 s 뒤에 온다
        return msgs;
    }

    private static CommandAck Final(List<LineMessage> msgs)
        => msgs.OfType<AckMessage>().Select(m => m.Ack).Last(a => a.Status != AckStatus.Ack);

    /// <summary>일시정지를 보내고 PAUSED가 될 때까지 (R1과 같게: 라인이 비면 PAUSED + DONE).</summary>
    internal static (CommandAck Final, List<LineMessage> Msgs) PauseUntilPaused(FakeLine line, double maxSec = 120)
    {
        var c = new LineCommand($"P{++cmdNo}", DateTimeOffset.Now, "test", Cmds.Pause);
        var msgs = line.Handle(c).ToList();
        for (var t = 0.0; t < maxSec && line.Run != RunState.Paused; t += 0.1) msgs.AddRange(line.Step(0.1));
        msgs.AddRange(Run(line, 0.2));
        return (msgs.OfType<AckMessage>().Select(m => m.Ack).Last(a => a.CmdId == c.CmdId), msgs);
    }

    private static IEnumerable<LineEvent> Events(IEnumerable<LineMessage> msgs) => msgs.OfType<EventMessage>().Select(m => m.Event);

    [Fact]
    public void 시작_준비_뒤_운전하고_원판이_끝까지_흐른다()
    {
        var line = new FakeLine(Quiet());
        var msgs = Run(line, 300);

        Assert.Equal(RunState.Running, line.Run);
        Assert.True(line.Input >= 10, $"투입 {line.Input}");
        var ev = Events(msgs).ToList();
        Assert.Contains(ev, e => e.Type == "INSPECTED");
        Assert.Contains(ev, e => e.Type == "PLACED" && e.To!.StartsWith("팔레트"));
        Assert.Contains(ev, e => e.Type == "BINNED");

        // 원판은 사라지지 않는다: 투입 = 팔레트 적재 + 수거 + 라인 위
        var placedOk = ev.Count(e => e.Type == "PLACED" && e.To!.StartsWith("팔레트"));
        var binned = ev.Count(e => e.Type == "BINNED");
        Assert.Equal(line.Input, placedOk + binned + line.Discs.Count);
        // 검사 수 = OK + NG + 판정 불가
        Assert.Equal(ev.Count(e => e.Type is "INSPECTED" or "INSPECT_FAIL"), line.OkCount + line.NgCount + line.UnknownCount);
    }

    [Fact]
    public void 같은_시드면_같은_흐름()
    {
        var a = Events(Run(new FakeLine(Quiet(7), DateTime.Today), 120)).Select(e => $"{e.Type}{e.Disc}").ToList();
        var b = Events(Run(new FakeLine(Quiet(7), DateTime.Today), 120)).Select(e => $"{e.Type}{e.Disc}").ToList();
        Assert.Equal(a, b);
    }

    [Fact]
    public void 일시정지는_비우는_중을_거쳐_라인이_비면_PAUSED와_완료가_온다()
    {
        var line = new FakeLine(Quiet());
        Run(line, 30);
        Assert.NotEmpty(line.Discs);
        var input = line.Input;

        var first = line.Handle(new LineCommand("PZ-1", DateTimeOffset.Now, "test", Cmds.Pause)).Concat(Run(line, 0.5)).ToList();
        Assert.Equal(RunState.Draining, line.Run);                                    // 바로 PAUSED가 아님 (R1 11-17 ②)
        Assert.DoesNotContain(first.OfType<AckMessage>(), m => m.Ack.Status != AckStatus.Ack);   // 완료는 아직

        var rest = new List<LineMessage>();
        for (var i = 0; i < 1200 && line.Run != RunState.Paused; i++) rest.AddRange(line.Step(0.1));
        Assert.Equal(RunState.Paused, line.Run);
        Assert.Empty(line.Discs);
        Assert.Contains(rest.OfType<AckMessage>(), m => m.Ack is { CmdId: "PZ-1", Status: AckStatus.Done });
        Assert.DoesNotContain(Events(rest), e => e.Type == "DRAIN_DONE");
        Assert.Equal(input, line.Input);                                               // 새 공급 없음
        Run(line, 30);
        Assert.Equal(input, line.Input);
    }

    [Fact]
    public void 일시정지_처리_중에는_운전_일시정지_비우기를_거부한다()
    {
        var line = new FakeLine(Quiet());
        Run(line, 30);
        line.Handle(new LineCommand("PZ-2", DateTimeOffset.Now, "test", Cmds.Pause));
        Assert.Equal(AckStatus.Err, Final(Send(line, Cmds.Run)).Status);
        Assert.Equal(AckStatus.Err, Final(Send(line, Cmds.Pause)).Status);
        Assert.Equal(AckStatus.Err, Final(Send(line, Cmds.Drain)).Status);
    }

    [Fact]
    public void 일시정지_중에는_비우기를_거부한다()
    {
        var line = new FakeLine(Quiet());
        Run(line, 30);
        Assert.Equal(AckStatus.Done, PauseUntilPaused(line).Final.Status);
        var refused = Final(Send(line, Cmds.Drain));
        Assert.Equal(AckStatus.Err, refused.Status);                                 // R1 11-17 ①: 운전 중에만
        Assert.Equal("운전 중에만 비울 수 있습니다", refused.Reason);
    }

    [Fact]
    public void 비우는_중_운전은_비우기를_취소하고_DRAIN_DONE을_보내지_않는다()
    {
        var line = new FakeLine(Quiet());
        Run(line, 40);
        Assert.Equal(AckStatus.Done, Final(Send(line, Cmds.Drain)).Status);
        Assert.Equal(RunState.Draining, line.Run);
        Assert.Equal(AckStatus.Done, Final(Send(line, Cmds.Run)).Status);
        Assert.Equal(RunState.Running, line.Run);
        var msgs = Run(line, 120);
        Assert.DoesNotContain(Events(msgs), e => e.Type == "DRAIN_DONE");
        Assert.Equal(RunState.Running, line.Run);
    }

    [Fact]
    public void 비우는_중_일시정지는_PAUSED로_끝나고_DRAIN_DONE은_없다()
    {
        var line = new FakeLine(Quiet());
        Run(line, 40);
        Assert.Equal(AckStatus.Done, Final(Send(line, Cmds.Drain)).Status);
        var (final, msgs) = PauseUntilPaused(line);
        Assert.Equal(AckStatus.Done, final.Status);
        Assert.Equal(RunState.Paused, line.Run);
        Assert.DoesNotContain(Events(msgs), e => e.Type == "DRAIN_DONE");
    }

    [Fact]
    public void 일시정지_처리_중_알람이_나면_일시정지는_거부로_끝난다()
    {
        var line = new FakeLine(Quiet());
        Run(line, 30);
        var msgs = line.Handle(new LineCommand("PZ-3", DateTimeOffset.Now, "test", Cmds.Pause)).ToList();
        line.Inject("MARK_CAL");
        msgs.AddRange(Run(line, 0.5));
        var final = msgs.OfType<AckMessage>().Select(m => m.Ack).Last(a => a.CmdId == "PZ-3");
        Assert.Equal(AckStatus.Err, final.Status);
        Assert.Contains("알람", final.Reason);
    }

    [Fact]
    public void 비우기는_남은_원판을_처리하고_정지_가능이_된다()
    {
        var line = new FakeLine(Quiet());
        Run(line, 40);
        Assert.Equal(AckStatus.Done, Final(Send(line, Cmds.Drain)).Status);
        var msgs = Run(line, 120);
        Assert.Equal(RunState.Idle, line.Run);
        Assert.Empty(line.Discs);
        Assert.Contains(Events(msgs), e => e.Type == "DRAIN_DONE");
    }

    [Fact]
    public void 수거함_가득은_비우기_전에는_확인이_거부된다()
    {
        var o = Quiet();
        o.ProbOk = 0; o.ProbNg = 1; o.BinMax = 3;   // 모두 NG → 수거함 금방 가득
        var line = new FakeLine(o);
        for (var i = 0; i < 4000 && !line.Alarms.Any(a => a.Code == "BIN_FULL"); i++) line.Step(0.1);

        var alarm = Assert.Single(line.Alarms, a => a.Code == "BIN_FULL");
        Assert.Equal(RunState.Alarm, line.Run);

        var refused = Final(Send(line, Cmds.AlarmAck, ("alarmId", alarm.AlarmId)));
        Assert.Equal(AckStatus.Err, refused.Status);
        Assert.Contains("수거함", refused.Reason);

        Assert.Equal(AckStatus.Done, Final(Send(line, Cmds.BinEmptied)).Status);
        Assert.Equal(AckStatus.Done, Final(Send(line, Cmds.AlarmAck, ("alarmId", alarm.AlarmId))).Status);
        Assert.DoesNotContain(line.Alarms, a => a.Code == "BIN_FULL");
        Assert.Equal(RunState.Running, line.Run);
    }

    [Fact]
    public void 받침_도착_실패는_원판_뺌_신호_뒤에만_확인된다()
    {
        var line = new FakeLine(Quiet());
        Run(line, 5);
        line.Inject("STATION_ARRIVE_FAIL");
        for (var i = 0; i < 3000 && !line.Alarms.Any(a => a.Code == "STATION_ARRIVE_FAIL"); i++) line.Step(0.1);
        var alarm = Assert.Single(line.Alarms, a => a.Code == "STATION_ARRIVE_FAIL");
        Assert.NotNull(alarm.Disc);

        Assert.Equal(AckStatus.Err, Final(Send(line, Cmds.AlarmAck, ("alarmId", alarm.AlarmId))).Status);
        Assert.Equal(AckStatus.Done, Final(Send(line, Cmds.DiscRemoved, ("disc", alarm.Disc!.Value.ToString()))).Status);
        Assert.DoesNotContain(line.Discs, d => d.No == alarm.Disc);
        Assert.Equal(AckStatus.Done, Final(Send(line, Cmds.AlarmAck, ("alarmId", alarm.AlarmId))).Status);
        Assert.Equal(RunState.Running, line.Run);

        // 다음 원판부터 정상 처리
        var after = Run(line, 120);
        Assert.Contains(Events(after), e => e.Type == "PLACED");
    }

    [Fact]
    public void 같은_번호_명령은_다시_실행하지_않는다()
    {
        var line = new FakeLine(Quiet());
        Run(line, 3);
        var cmd = new LineCommand("SAME-1", DateTime.Now, "test", Cmds.MagRefilled);
        var first = line.Handle(cmd).Concat(Run(line, 0.5)).ToList();
        var second = line.Handle(cmd).Concat(Run(line, 0.5)).ToList();
        Assert.Single(Events(first), e => e.Type == "OPERATOR");
        Assert.DoesNotContain(Events(second), e => e.Type == "OPERATOR");
        Assert.Equal(AckStatus.Done, Final(second).Status);
    }

    [Fact]
    public void 자동_모드에서는_수동_명령이_거부된다()
    {
        var line = new FakeLine(Quiet());
        Run(line, 3);
        var ack = Final(Send(line, Cmds.Manual, ("device", "gate"), ("action", "open")));
        Assert.Equal(AckStatus.Err, ack.Status);
        Assert.Equal("수동 모드가 아닙니다", ack.Reason);
    }

    [Fact]
    public void 운전_중에는_수동_모드로_못_바꾼다()
    {
        var line = new FakeLine(Quiet());
        Run(line, 3);
        Assert.Equal(AckStatus.Err, Final(Send(line, Cmds.SetMode, ("mode", "MANUAL"))).Status);
        PauseUntilPaused(line);
        Assert.Equal(AckStatus.Done, Final(Send(line, Cmds.SetMode, ("mode", "MANUAL"))).Status);
        Assert.Equal(ControlMode.Manual, line.Mode);
    }

    [Fact]
    public void 팔레트가_차면_AGV가_교환한다()
    {
        var o = Quiet();
        o.ProbOk = 1; o.ProbNg = 0;
        var line = new FakeLine(o);
        var msgs = Run(line, 400);
        var ev = Events(msgs).ToList();
        Assert.Contains(ev, e => e.Type == "PALLET_FULL");
        Assert.Contains(ev, e => e.Type == "AGV_SWAP" && e.Detail!.Contains("완료"));
    }

    [Fact]
    public void 오류_넣기_목록은_모두_카탈로그에_있다()
    {
        foreach (var code in FakeLine.InjectableFaults)
            Assert.NotEqual(code, AlarmCatalog.Get(code).Title);
    }
}
