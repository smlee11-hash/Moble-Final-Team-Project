using WpfHmi.App.ViewModels;
using WpfHmi.Core.Mes;
using WpfHmi.Core.Models;
using WpfHmi.Core.Sources;

namespace WpfHmi.Tests;

/// <summary>원판 목록을 정해 둔 MES (W1·W7 시험용). 로트 키로 거르기.</summary>
internal sealed class ListMes(params DiscRecord[] discs) : IMesClient
{
    public List<DiscRecord> Discs { get; } = [.. discs];
    public List<LotSummary> Lots { get; } = [];
    public List<DiscQuery> Queries { get; } = [];

    public Task<IReadOnlyList<DiscRecord>> GetDiscsAsync(DiscQuery query)
    {
        Queries.Add(query);
        IEnumerable<DiscRecord> q = Discs;
        if (query.No is int n) q = q.Where(d => d.No == n);
        if (query.OnlyNg) q = q.Where(d => d.Result is InspectResult.Ng or InspectResult.Unknown);
        if (query.Lot is { } lot) q = q.Where(d => d.Lot == lot);

        return Task.FromResult<IReadOnlyList<DiscRecord>>(q.ToList());
    }

    public Task<DiscRecord?> GetDiscAsync(int no, string? key = null)
        => Task.FromResult(Discs.FirstOrDefault(d => d.No == no && (key is null || d.Id == key)));

    /// <summary>W19: true면 로트 목록 조회가 MES 실패(MesUnavailableException).</summary>
    public bool LotsDown { get; set; }
    public Task<IReadOnlyList<LotSummary>> GetLotsAsync()
        => LotsDown ? throw new MesUnavailableException("MES 연결 끊김") : Task.FromResult<IReadOnlyList<LotSummary>>(Lots);
    public Task<IReadOnlyList<AlarmHistoryRow>> GetAlarmsAsync(DateTime from) => Task.FromResult<IReadOnlyList<AlarmHistoryRow>>([]);
    public Task<IReadOnlyList<RecipeField>> GetRecipeFieldsAsync() => throw new NotSupportedException();
    public Task<IReadOnlyList<RecipeInfo>> GetRecipesAsync() => throw new NotSupportedException();
    public Task<RecipeInfo> SaveRecipeAsync(string name, IReadOnlyDictionary<string, string> values, string author, string note, int? baseVersion = null) => throw new NotSupportedException();
    public Task<KpiReport> GetKpiAsync(string? lotKey = null) => throw new NotSupportedException();
    public Task<LiveKpi> GetLiveKpiAsync() => throw new NotSupportedException();
    public event Action? Changed { add { } remove { } }

    public static DiscRecord Disc(int no, bool onLine, string? cycleId = null, string lot = "L-1", InspectResult? result = InspectResult.Ok)
        => new(no, DateTime.Today.AddHours(10).AddMinutes(no), result, "-", onLine ? "받침" : "팔레트", onLine, null, [], lot, "R v1",
            Key: cycleId ?? $"{lot}/{no}", CycleId: cycleId);
}

/// <summary>W1: ② 맵 탭 [원판 뺌 신호] — 진행 중 원판만, 확인창 2항목, cycleId 우선, DONE 뒤 잠금·"제거 확인됨" 고정.</summary>
public class DiscRemovedTests
{
    private static async Task<(Rig Rig, WaferViewModel Wafer)> Open(bool answer, params DiscRecord[] discs)
    {
        var rig = new Rig(dialogAnswer: answer);
        var wafer = new WaferViewModel(new ListMes(discs), rig.Commands, rig.Dialog, new ImmediateDispatcher());
        wafer.IsSelected = true;
        await wafer.ReloadAsync();
        return (rig, wafer);
    }

    [Fact]
    public async Task 끝난_원판에서는_꺼지고_진행_중_원판에서만_켜진다()
    {
        var (_, w) = await Open(true, ListMes.Disc(2, onLine: false), ListMes.Disc(3, onLine: true));
        w.Selected = w.Rows.Single(r => r.No == 2);
        Assert.False(w.DiscRemovedCommand.CanExecute(null));
        w.Selected = w.Rows.Single(r => r.No == 3);
        Assert.True(w.DiscRemovedCommand.CanExecute(null));
    }

    [Fact]
    public async Task 확인창은_원판_제거와_그리퍼_비움을_묻고_아니오면_안_보낸다()
    {
        var (rig, w) = await Open(false, ListMes.Disc(3, onLine: true));
        w.Selected = w.Rows.Single();
        w.DiscRemovedCommand.Execute(null);
        Assert.Equal(1, rig.Dialog.Asked);
        Assert.Contains("원판을 라인에서", WaferViewModel.RemoveConfirmText);
        Assert.Contains("그리퍼가 비어", WaferViewModel.RemoveConfirmText);
        Assert.Empty(rig.Source.Sent);
    }

    [Fact]
    public async Task cycleId가_있으면_cycleId로_보낸다()
    {
        var (rig, w) = await Open(true, ListMes.Disc(13, onLine: true, cycleId: "run77-0013"));
        w.Selected = w.Rows.Single();
        w.DiscRemovedCommand.Execute(null);
        var sent = Assert.Single(rig.Source.Sent);
        Assert.Equal(Cmds.DiscRemoved, sent.Cmd);
        Assert.Equal("run77-0013", sent.Args!["cycleId"]);
        Assert.False(sent.Args.ContainsKey("disc"));
    }

    [Fact]
    public async Task cycleId가_없을_때만_원판_번호로_보낸다()
    {
        var (rig, w) = await Open(true, ListMes.Disc(13, onLine: true));
        w.Selected = w.Rows.Single();
        w.DiscRemovedCommand.Execute(null);
        var sent = Assert.Single(rig.Source.Sent);
        Assert.Equal("13", sent.Args!["disc"]);
        Assert.False(sent.Args.ContainsKey("cycleId"));
    }

    [Fact]
    public async Task 보내는_중에는_잠기고_DONE_뒤에는_제거_확인됨으로_고정된다()
    {
        var (rig, w) = await Open(true, ListMes.Disc(13, onLine: true, cycleId: "cy-13"));
        w.Selected = w.Rows.Single();
        w.DiscRemovedCommand.Execute(null);
        var sent = Assert.Single(rig.Source.Sent);
        Assert.False(w.DiscRemovedCommand.CanExecute(null));             // 보내는 중 다시 못 누름

        rig.Source.Push(new AckMessage(new CommandAck(sent.CmdId, AckStatus.Done)));
        Assert.True(w.SelectedRemoved);
        Assert.False(w.ShowLastCommand);                                  // 결과 줄 대신 "제거 확인됨"
        Assert.False(w.DiscRemovedCommand.CanExecute(null));
        w.DiscRemovedCommand.Execute(null);                               // 눌러도 안 보냄 (11-30 #13)
        Assert.Single(rig.Source.Sent);

        await w.ReloadAsync();                                            // 목록을 다시 읽어도 유지 (MES가 아직 라인에 있다고 해도)
        Assert.True(w.SelectedRemoved);
        Assert.False(w.DiscRemovedCommand.CanExecute(null));
    }

    [Fact]
    public async Task 거부면_이유를_보이고_다시_보낼_수_있다()
    {
        var (rig, w) = await Open(true, ListMes.Disc(13, onLine: true));
        w.Selected = w.Rows.Single();
        w.DiscRemovedCommand.Execute(null);
        var sent = Assert.Single(rig.Source.Sent);
        rig.Source.Push(new AckMessage(new CommandAck(sent.CmdId, AckStatus.Err, "원판이 아직 받침에 있습니다")));
        Assert.False(w.SelectedRemoved);
        Assert.True(w.ShowLastCommand);
        Assert.Contains("원판이 아직 받침에 있습니다", w.LastCommand!.Text);
        Assert.True(w.DiscRemovedCommand.CanExecute(null));
    }

    [Fact]
    public async Task 다른_원판으로_바꾸면_그_원판은_따로_보낼_수_있다()
    {
        var (rig, w) = await Open(true, ListMes.Disc(13, onLine: true, cycleId: "cy-13"), ListMes.Disc(14, onLine: true, cycleId: "cy-14"));
        w.Selected = w.Rows.Single(r => r.No == 13);
        w.DiscRemovedCommand.Execute(null);
        rig.Source.Push(new AckMessage(new CommandAck(rig.Source.Sent[0].CmdId, AckStatus.Done)));
        w.Selected = w.Rows.Single(r => r.No == 14);
        Assert.False(w.SelectedRemoved);
        Assert.True(w.DiscRemovedCommand.CanExecute(null));
    }

    [Fact]
    public void cycleId_앞_8자리()
    {
        Assert.Equal("1a2b3c4d", WaferViewModel.Short("1a2b3c4d5e6f"));
        Assert.Equal("cy-13", WaferViewModel.Short("cy-13"));
    }
}
