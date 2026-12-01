using System.IO;
using Microsoft.Extensions.Options;
using WpfHmi.Core.Models;
using WpfHmi.Core.Options;
using WpfHmi.Core.Sources;
using WpfHmi.Core.Store;

namespace WpfHmi.Tests;

/// <summary>기록을 메모리에 두는 시험용 (저장 횟수도 셈).</summary>
internal sealed class MemoryJournal(params JournalEntry[] entries) : ICommandJournal
{
    public List<JournalEntry> Entries { get; private set; } = [.. entries];
    public int Saves { get; private set; }
    public IReadOnlyList<JournalEntry> Load() => Entries.ToList();
    public void Save(IReadOnlyList<JournalEntry> entries) { Entries = [.. entries]; Saves++; }
}

/// <summary>
/// W25 (R7-16): 보낸 명령(cmdId·cmd·보낸 시각)을 파일로 남기고, WPF를 다시 켜면 결과 없는 것만 line/cmd/result/get으로 한 번 조회.
/// 명령은 다시 보내지 않는다. 10분이 지난 기록은 조회하지 않는다.
/// 번호는 12-01 실물 WPF가 보낸 형식(W{켠 시각}-{실행 4자}-{순번}) 그대로.
/// </summary>
public class CommandJournalTests
{
    // 12-01 오전 WPF(11:17 실행)가 보낸 명령 번호
    private const string Run1201 = "W20261201T111736-4e66-4";
    private const string Recovery1201 = "W20261201T111736-4e66-11";
    private const string Removed1201 = "W20261201T111736-4e66-7";

    private static (StubSource Src, LineStore Store, CommandService Svc) Make(ICommandJournal journal,
        ConnectionState initial = ConnectionState.Connected, double ackSec = 60, double maxAgeMin = 10, Func<DateTimeOffset>? clock = null)
    {
        var src = new StubSource(initial);
        var store = new LineStore(src, new ImmediateDispatcher());
        var svc = new CommandService(src, store, new ImmediateDispatcher(), Options.Create(new LineOptions
        {
            AckTimeoutSec = ackSec, DoneTimeoutSec = new() { ["Default"] = 60 }, Operator = "테스트", CommandJournalMaxAgeMin = maxAgeMin,
        }), journal: journal, clock: clock);
        return (src, store, svc);
    }

    // ---------- #101 Codex 점검 ① 첫 연결을 기다리는 동안 10분이 지난 기록 ----------

    [Fact]
    public void 첫_연결을_기다리는_동안_10분이_지난_기록은_조회하지_않고_지운다()
    {
        var now = DateTimeOffset.Now;
        var journal = new MemoryJournal(Entry(Removed1201, Cmds.DiscRemoved, 9), Entry(Run1201, Cmds.Run, 1));
        var (src, _, svc) = Make(journal, ConnectionState.Connecting, clock: () => now);
        Assert.Equal(2, svc.Restored.Count);                               // 켤 때는 둘 다 10분 안

        now = now.AddMinutes(2);                                           // 브로커를 2분 기다림 → 9분 전 기록은 11분이 됨
        src.SetConnection(ConnectionState.Connected);
        Assert.Equal([Run1201], src.Queried);                              // 지난 것은 조회 안 함
        var expired = svc.Restored.Single(r => r.CmdId == Removed1201);
        Assert.Equal("결과 미확인", expired.Status);
        Assert.Contains("10분이 지나 조회하지 않음", expired.Reason);
        Assert.DoesNotContain(journal.Entries, e => e.CmdId == Removed1201);   // 기록에서도 지움

        src.Push(new ResultMessage(new CommandResult(Removed1201, true, AckStatus.Done)));   // 늦게 온 답은 무시
        Assert.False(expired.Done);
    }

    // ---------- #101 Codex 점검 ② 이전 명령 50건 조회 중 새 명령 ----------

    [Fact]
    public void 이전_명령_50건을_조회하는_중에_새_명령을_보내도_50건_답이_모두_반영된다()
    {
        var entries = Enumerable.Range(1, 50).Select(i => Entry($"W20261201T111736-4e66-{i}", Cmds.AlarmAck, 1)).ToArray();
        var journal = new MemoryJournal(entries);
        var (src, _, svc) = Make(journal);
        Assert.Equal(50, src.Queried.Count);

        for (var i = 0; i < 25; i++) svc.Send(Cmds.AlarmAck, new Dictionary<string, string> { ["alarmId"] = $"새{i}" });   // 답 오기 전에 새 명령
        foreach (var id in src.Queried) src.Push(new ResultMessage(new CommandResult(id, true, AckStatus.Done)));

        Assert.Equal(50, svc.Restored.Count(r => r.Done));                 // 고치기 전: 19건만
        Assert.All(journal.Entries.Where(e => e.CmdId.StartsWith("W20261201T111736")), e => Assert.True(e.Resolved));
    }

    [Fact]
    public void 이번_실행_명령은_기존처럼_20개까지만_기억한다()
    {
        var (src, _, svc) = Make(new MemoryJournal());
        var first = svc.Send(Cmds.AlarmAck, new Dictionary<string, string> { ["alarmId"] = "처음" });
        for (var i = 0; i < CommandService.MaxTracked; i++) svc.Send(Cmds.AlarmAck, new Dictionary<string, string> { ["alarmId"] = $"A{i}" });
        src.Push(new AckMessage(new CommandAck(first.CmdId, AckStatus.Done)));
        Assert.False(first.Done);                                          // 잊어서 반영 안 됨 (기존 동작 그대로)
    }

    // ---------- #101 Codex 점검 ③ 착수 결과를 조회로 받아도 기록이 미확인으로 남음 ----------

    [Theory]
    [InlineData(true, AckStatus.Done)]
    [InlineData(true, AckStatus.Err)]
    [InlineData(false, null)]
    public void 착수_결과를_조회로_받으면_기록이_결과_있음이_되고_다음_실행에서_묻지_않는다(bool found, AckStatus? status)
    {
        var journal = new MemoryJournal();
        var src = new StubSource();
        var ui = new ImmediateDispatcher();
        var store = new LineStore(src, ui);
        src.R1Link();
        var opts = Options.Create(new LineOptions { AckTimeoutSec = 60, StartLotDoneAfterAckSec = 60, Operator = "테스트" });
        var cmds = new CommandService(src, store, ui, opts, journal: journal);
        _ = new StartLotService(src, store, cmds, ui, opts);
        var sent = cmds.Send(Cmds.StartLot, new Dictionary<string, string> { ["lotNo"] = "L-261201-111340" }, watchedElsewhere: true);
        src.Push(new ResultMessage(new CommandResult(sent.CmdId, found, status, status == AckStatus.Err ? "R1 거부" : null)));
        Assert.True(Assert.Single(journal.Entries).Resolved);              // 고치기 전: false → 다음 실행이 또 조회

        var (src2, _, _) = Make(journal);
        Assert.Empty(src2.Queried);
    }

    [Fact]
    public void 착수_조회_답이_아직_처리_중이면_결과_없음으로_남긴다()
    {
        var journal = new MemoryJournal();
        var (src, _, cmds) = Make(journal);
        var sent = cmds.Send(Cmds.StartLot, new Dictionary<string, string> { ["lotNo"] = "L-1" }, watchedElsewhere: true);
        src.Push(new ResultMessage(new CommandResult(sent.CmdId, true, AckStatus.Ack)));
        Assert.False(Assert.Single(journal.Entries).Resolved);
    }

    /// <summary>모든 명령 이름 (Cmds 상수) — 종류마다 결과 기록 누락이 없는지.</summary>
    public static IEnumerable<object[]> AllCmds() => typeof(Cmds)
        .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
        .Where(f => f.IsLiteral).Select(f => new object[] { (string)f.GetRawConstantValue()! });

    [Theory]
    [MemberData(nameof(AllCmds))]
    public void 모든_명령_종류가_완료_응답과_조회_답_모두에서_결과_있음이_된다(string cmd)
    {
        foreach (var watched in new[] { false, true })
        {
            var journal = new MemoryJournal();
            var (src, _, svc) = Make(journal);
            var byAck = svc.Send(cmd, watchedElsewhere: watched);
            var byResult = svc.Send(cmd, watchedElsewhere: watched);
            src.Push(new AckMessage(new CommandAck(byAck.CmdId, AckStatus.Done)));
            src.Push(new ResultMessage(new CommandResult(byResult.CmdId, true, AckStatus.Err, "거부")));
            Assert.All(journal.Entries, e => Assert.True(e.Resolved, $"{cmd} watched={watched} {e.CmdId}"));
        }
    }

    [Fact]
    public void 기록_파일에_null이나_빈_번호가_있어도_시작을_막지_않는다()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wpfhmi-journal-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "sent_commands.json");
            var sentAt = DateTimeOffset.Now.AddMinutes(-1).ToString("O");
            File.WriteAllText(path, $$"""[null, {"CmdId": "", "Cmd": "RUN", "Label": "운전", "SentAt": "{{sentAt}}"}, {"CmdId": "{{Removed1201}}", "Cmd": "DISC_REMOVED", "Label": "원판 뺌", "SentAt": "{{sentAt}}", "Resolved": false}]""");
            var (src, _, _) = Make(new FileCommandJournal(path));
            Assert.Equal([Removed1201], src.Queried);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    private static JournalEntry Entry(string id, string cmd, double minutesAgo, bool resolved = false)
        => new(id, cmd, DisplayText.CommandLabel(cmd), DateTimeOffset.Now.AddMinutes(-minutesAgo), resolved);

    private static async Task Until(Func<bool> cond, double sec = 5)
    {
        var end = DateTime.UtcNow.AddSeconds(sec);
        while (!cond() && DateTime.UtcNow < end) await Task.Delay(20);
        Assert.True(cond(), "시간 안에 조건이 되지 않음");
    }

    [Fact]
    public void 보낸_명령을_기록하고_완료되면_결과_있음으로_표시한다()
    {
        var journal = new MemoryJournal();
        var (src, _, svc) = Make(journal);
        var sent = svc.Send(Cmds.DiscRemoved, new Dictionary<string, string> { ["cycleId"] = "65B62C0224A3419B9D7E05DF94766A1C-1" });
        var e = Assert.Single(journal.Entries);
        Assert.Equal((sent.CmdId, Cmds.DiscRemoved, false), (e.CmdId, e.Cmd, e.Resolved));
        Assert.True(DateTimeOffset.Now - e.SentAt < TimeSpan.FromSeconds(5));

        src.Push(new AckMessage(new CommandAck(sent.CmdId, AckStatus.Done)));
        Assert.True(Assert.Single(journal.Entries).Resolved);
    }

    [Fact]
    public void 거부도_결과_있음이다()
    {
        var journal = new MemoryJournal();
        var (src, _, svc) = Make(journal);
        var sent = svc.Send(Cmds.DiscRemoved, new Dictionary<string, string> { ["disc"] = "15" });
        src.Push(new AckMessage(new CommandAck(sent.CmdId, AckStatus.Err, Field1201.RejectTransfer)));
        Assert.True(Assert.Single(journal.Entries).Resolved);
    }

    [Fact]
    public void 다시_켜면_결과_없는_명령만_한_번_조회하고_다시_보내지_않는다()
    {
        var journal = new MemoryJournal(
            Entry(Run1201, Cmds.Run, 3),
            Entry(Recovery1201, Cmds.ConfirmRestartRecovery, 2, resolved: true),
            Entry(Removed1201, Cmds.DiscRemoved, 1));
        var (src, _, svc) = Make(journal);
        Assert.Equal([Run1201, Removed1201], src.Queried);
        Assert.Empty(src.Sent);                                            // 명령은 다시 보내지 않음
        Assert.All(svc.Restored, r => Assert.StartsWith(CommandService.RestoredPrefix, r.Label));

        src.SetConnection(ConnectionState.Disconnected);                   // 재접속 때 또 묻지 않음 (한 번만)
        src.SetConnection(ConnectionState.Connected);
        Assert.Equal(2, src.Queried.Count);
    }

    [Fact]
    public void 십분이_지난_기록은_조회하지_않고_지운다()
    {
        var journal = new MemoryJournal(Entry(Run1201, Cmds.Run, 11), Entry(Removed1201, Cmds.DiscRemoved, 9));
        var (src, _, _) = Make(journal);
        Assert.Equal([Removed1201], src.Queried);
        Assert.DoesNotContain(journal.Entries, e => e.CmdId == Run1201);
    }

    [Fact]
    public void 연결이_안_됐으면_처음_연결될_때_조회한다()
    {
        var journal = new MemoryJournal(Entry(Removed1201, Cmds.DiscRemoved, 1));
        var (src, store, _) = Make(journal, ConnectionState.Connecting);
        Assert.Empty(src.Queried);
        src.SetConnection(ConnectionState.Connected);
        Assert.Equal([Removed1201], src.Queried);
    }

    [Fact]
    public void 조회_답이_완료면_완료로_보이고_이벤트_기록에_남고_기록은_결과_있음이_된다()
    {
        var journal = new MemoryJournal(Entry(Removed1201, Cmds.DiscRemoved, 1));
        var src = new StubSource { Answer = id => new CommandResult(id, true, AckStatus.Done) };
        var store = new LineStore(src, new ImmediateDispatcher());
        var svc = new CommandService(src, store, new ImmediateDispatcher(),
            Options.Create(new LineOptions { AckTimeoutSec = 60, Operator = "테스트" }), journal: journal);
        var r = Assert.Single(svc.Restored);
        Assert.True(r.Done);
        Assert.Equal("이전 실행 · 원판 뺌 · 완료", r.Text);
        Assert.Contains(store.Events, e => e.Text.Contains(Removed1201) && e.Text.Contains("완료"));
        Assert.True(Assert.Single(journal.Entries).Resolved);
    }

    [Fact]
    public void 조회_답이_거부면_R1_사유를_보인다()
    {
        var journal = new MemoryJournal(Entry(Removed1201, Cmds.DiscRemoved, 1));
        var src = new StubSource { Answer = id => new CommandResult(id, true, AckStatus.Err, Field1201.RejectStop) };
        var store = new LineStore(src, new ImmediateDispatcher());
        var svc = new CommandService(src, store, new ImmediateDispatcher(),
            Options.Create(new LineOptions { AckTimeoutSec = 60, Operator = "테스트" }), journal: journal);
        Assert.Contains(Field1201.RejectStop, Assert.Single(svc.Restored).Text);
    }

    [Fact]
    public void R1에_기록이_없으면_결과_미확인이고_다음에_다시_켜도_묻지_않는다()
    {
        var journal = new MemoryJournal(Entry(Removed1201, Cmds.DiscRemoved, 1));
        var src = new StubSource { Answer = id => new CommandResult(id, false) };
        var store = new LineStore(src, new ImmediateDispatcher());
        var svc = new CommandService(src, store, new ImmediateDispatcher(),
            Options.Create(new LineOptions { AckTimeoutSec = 60, Operator = "테스트" }), journal: journal);
        var r = Assert.Single(svc.Restored);
        Assert.Equal("결과 미확인", r.Status);
        Assert.Contains("기록 없음", r.Reason);
        Assert.True(Assert.Single(journal.Entries).Resolved);

        var (src2, _, _) = Make(journal);                                  // 또 다시 켬
        Assert.Empty(src2.Queried);
    }

    [Fact]
    public async Task 조회_답이_없으면_결과_미확인으로_끝나고_기록은_남긴다()
    {
        var journal = new MemoryJournal(Entry(Removed1201, Cmds.DiscRemoved, 1));
        var (_, _, svc) = Make(journal, ackSec: 0.1);
        var r = Assert.Single(svc.Restored);
        await Until(() => r.Status == "결과 미확인");
        Assert.Contains("WPF 다시 켬 · 조회 응답 없음", r.Reason);
        Assert.False(Assert.Single(journal.Entries).Resolved);             // 10분 안에 또 켜면 한 번 더 물을 수 있음
    }

    [Fact]
    public void 기록은_최근_50개까지만_남긴다()
    {
        var journal = new MemoryJournal();
        var (_, _, svc) = Make(journal);
        for (var i = 0; i < 60; i++) svc.Send(Cmds.AlarmAck, new Dictionary<string, string> { ["alarmId"] = $"A{i}" });
        Assert.Equal(50, journal.Entries.Count);
    }

    [Fact]
    public void 파일_기록은_다시_읽을_수_있고_깨진_파일은_기록_없음으로_다룬다()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wpfhmi-journal-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(dir, "sent_commands.json");
            var file = new FileCommandJournal(path);
            var (_, _, svc) = Make(file);
            var sent = svc.Send(Cmds.Run);
            var back = new FileCommandJournal(path).Load();
            Assert.Equal(sent.CmdId, Assert.Single(back).CmdId);

            var (src2, _, _) = Make(new FileCommandJournal(path));         // 다시 켬 → 파일에서 읽어 조회
            Assert.Equal([sent.CmdId], src2.Queried);

            File.WriteAllText(path, "{ 깨진 파일");
            var broken = new FileCommandJournal(path);
            Exception? error = null;
            broken.Error += ex => error = ex;
            Assert.Empty(broken.Load());
            Assert.NotNull(error);
            var (src3, _, _) = Make(broken);
            Assert.Empty(src3.Queried);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
