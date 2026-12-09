using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WpfHmi.App.ViewModels;
using WpfHmi.Core.Mes;
using WpfHmi.Core.Models;
using WpfHmi.Core.Options;
using WpfHmi.Core.Sources;
using WpfHmi.Core.Store;

namespace WpfHmi.Tests;

/// <summary>
/// 12-07 실물 재시험 후속 (docs/시험기록/2026-12-07_실물_재시험.md · docs/문제목록.md).
/// R7-27(V14) 이미 제거한 원판의 [밀대 후퇴 승인] · R7-31(#145 후속) 고정부 열기 승인 cmdId별 추적 · R7-29(V17) KPI 조회 예외 관찰.
/// </summary>
public class Followup1207Tests
{
    private const string Cycle07 = "07070707070707070707070707070707-1";
    private const string AlarmState = """{"run":"ALARM","mode":"AUTO","recipe":"TRIAL25","recipeVersion":1,"lot":"L-1","uptimeSec":1}""";
    private const string Retract = """{"code":"R2_PUSHER_RETRACT_REQUIRED","reason":"밀대 주변을 확인하세요. 현장 조치에서 승인하면 밀대가 후퇴합니다."}""";

    private static string ClampAlarm(string? reason = null, string id = "A-7") =>
        $$"""[{"alarmId":"{{id}}","code":"AUX_CLAMP_UNCONFIRMED","level":"ALARM","ts":"2026-12-07T17:35:00+09:00","title":"NG 고정부 위치 확인 필요","detail":"","disc":7,"cycleId":"{{Cycle07}}"{{(reason is null ? "" : $",\"clearBlockReasons\":[{reason}]")}}}]""";

    // ---------- R7-27 (V14) ----------

    [Fact]
    public void 이미_제거한_원판이면_밀대_후퇴_승인을_보내지_않고_사유를_보인다()
    {
        var rig = new Rig();
        rig.Json("line/state", AlarmState);
        rig.Json("line/alarm", ClampAlarm());
        var card = Assert.Single(rig.AlarmPage.Cards);
        card.DiscRemovedCommand.Execute(null);
        var removed = Assert.Single(rig.Source.Sent, c => c.Cmd == Cmds.DiscRemoved);
        rig.Json("line/cmd/ack", $$"""{"cmdId":"{{removed.CmdId}}","status":"DONE"}""");

        // 12-07 17:35: 공급 고장이 같은 #07 고정부 알람의 남은 조건으로 붙음
        rig.Json("line/alarm", ClampAlarm(Retract));
        card = Assert.Single(rig.AlarmPage.Cards);
        Assert.True(card.HasPusherRetract);
        Assert.False(card.PusherRetractCommand.CanExecute(null));
        Assert.Contains("이미 제거", card.PusherRetractBlockedText);
        card.PusherRetractCommand.Execute(null);
        Assert.Single(rig.Source.Sent, c => c.Cmd == Cmds.DiscRemoved);   // 새로 보내지 않음
    }

    [Fact]
    public void 제거하지_않은_처리_건이면_밀대_후퇴_승인은_그대로_켜진다()
    {
        var rig = new Rig();
        rig.Json("line/state", AlarmState);
        rig.Json("line/alarm", ClampAlarm(Retract));
        var card = Assert.Single(rig.AlarmPage.Cards);
        Assert.True(card.PusherRetractCommand.CanExecute(null));
        Assert.Equal("", card.PusherRetractBlockedText);
    }

    // ---------- R7-31 (#145 후속) ----------

    private static SentCommand Cmd(string id) => new(id, Cmds.ConfirmAuxClampOpen, "고정부 열기 승인");

    [Fact]
    public void 펜_승인_결과_미확인_뒤_자동_재승인만으로는_펜_기록을_지우지_않는다()
    {
        var a = new ClampPenApprovals();
        var pen = Cmd("W-1");
        a.RecordPen("A-7", Cycle07, pen);
        pen.Unconfirmed = true;
        a.RecordAutomatic("A-7", Cycle07, Cmd("W-2"));
        Assert.True(a.IsPenApproved("A-7", Cycle07));
    }

    [Fact]
    public void 자동_재승인이_완료되면_자동_경로로_연_것이다()
    {
        var a = new ClampPenApprovals();
        var pen = Cmd("W-1");
        var auto = Cmd("W-2");
        a.RecordPen("A-7", Cycle07, pen);
        pen.Unconfirmed = true;
        a.RecordAutomatic("A-7", Cycle07, auto);
        auto.Done = true;
        Assert.False(a.IsPenApproved("A-7", Cycle07));
    }

    [Fact]
    public void 자동_재승인이_거부되고_펜_승인이_늦게_완료되면_펜_경로로_잠근다()
    {
        var a = new ClampPenApprovals();
        var pen = Cmd("W-1");
        var auto = Cmd("W-2");
        a.RecordPen("A-7", Cycle07, pen);
        pen.Unconfirmed = true;
        a.RecordAutomatic("A-7", Cycle07, auto);
        auto.Failed = true;           // 재승인 ERR
        pen.Done = true;              // 늦은 DONE
        Assert.True(a.IsPenApproved("A-7", Cycle07));
    }

    [Fact]
    public void 자동_완료_뒤_펜_승인이_늦게_완료되면_마지막_완료인_펜_경로로_잠근다()
    {
        var a = new ClampPenApprovals();
        var pen = Cmd("W-1");
        var auto = Cmd("W-2");
        a.RecordPen("A-7", Cycle07, pen);
        a.RecordAutomatic("A-7", Cycle07, auto);
        auto.Done = true;
        Assert.False(a.IsPenApproved("A-7", Cycle07));
        pen.Done = true;
        Assert.True(a.IsPenApproved("A-7", Cycle07));
    }

    [Fact]
    public void 펜_승인이_거부되면_펜_기록으로_잠그지_않는다()
    {
        var a = new ClampPenApprovals();
        var pen = Cmd("W-1");
        a.RecordPen("A-7", Cycle07, pen);
        Assert.True(a.IsPenApproved("A-7", Cycle07));
        pen.Failed = true;
        Assert.False(a.IsPenApproved("A-7", Cycle07));
    }

    [Fact]
    public void 결과가_바뀌면_Changed로_알린다()
    {
        var a = new ClampPenApprovals();
        var pen = Cmd("W-1");
        a.RecordPen("A-7", Cycle07, pen);
        var n = 0;
        a.Changed += () => n++;
        pen.Failed = true;
        Assert.True(n > 0);
    }

    [Fact]
    public void 처리_건이_다르면_기록을_쓰지_않는다()
    {
        var a = new ClampPenApprovals();
        a.RecordPen("A-7", Cycle07, Cmd("W-1"));
        Assert.False(a.IsPenApproved("A-7", "OTHER-1"));
    }

    // ---------- R7-29 (V17) ----------

    /// <summary>KPI 조회가 대기 시간을 넘긴 뒤에야 실패하는 MES (12-07 17:40:44: "3 s 안에 응답 없음").</summary>
    private sealed class LateFailMes : IMesClient
    {
        public readonly TaskCompletionSource<LiveKpi> Next = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<LiveKpi> GetLiveKpiAsync() => Next.Task;
        public Task<IReadOnlyList<DiscRecord>> GetDiscsAsync(DiscQuery query) => throw new NotSupportedException();
        public Task<DiscRecord?> GetDiscAsync(int no, string? key = null) => throw new NotSupportedException();
        public Task<IReadOnlyList<AlarmHistoryRow>> GetAlarmsAsync(DateTime from) => throw new NotSupportedException();
        public Task<IReadOnlyList<RecipeField>> GetRecipeFieldsAsync() => throw new NotSupportedException();
        public Task<IReadOnlyList<RecipeInfo>> GetRecipesAsync() => throw new NotSupportedException();
        public Task<RecipeInfo> SaveRecipeAsync(string name, IReadOnlyDictionary<string, string> values, string author, string note, int? baseVersion = null)
            => throw new NotSupportedException();
        public Task<IReadOnlyList<LotSummary>> GetLotsAsync() => throw new NotSupportedException();
        public Task<KpiReport> GetKpiAsync(string? lotKey = null) => throw new NotSupportedException();
        public event Action? Changed { add { } remove { } }
    }

    private sealed class LineLogger : ILogger<LiveKpiService>
    {
        public readonly List<string> Lines = [];
        public readonly SemaphoreSlim Wrote = new(0);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Lines) Lines.Add(formatter(state, exception));
            Wrote.Release();
        }
    }

    [Fact]
    public async Task 대기_시간을_넘긴_KPI_조회의_늦은_실패를_관찰하고_로그_한_줄을_남긴다()
    {
        var mes = new LateFailMes();
        var log = new LineLogger();
        var svc = new LiveKpiService(mes, new ImmediateDispatcher(), Options.Create(new MesOptions { TimeoutSec = 0.05 }), logger: log);
        await svc.RefreshAsync();                 // 대기 시간 초과 → 미확인
        Assert.Null(svc.Current);
        mes.Next.SetException(new MesUnavailableException("MES 조회 실패: 3 s 안에 응답 없음"));
        Assert.True(await log.Wrote.WaitAsync(TimeSpan.FromSeconds(5)));
        lock (log.Lines)
        {
            var line = Assert.Single(log.Lines);
            Assert.Contains("3 s 안에 응답 없음", line);
        }
    }
}
