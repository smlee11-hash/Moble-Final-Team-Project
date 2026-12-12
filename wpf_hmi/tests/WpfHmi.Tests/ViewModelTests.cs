using Microsoft.Extensions.Options;
using WpfHmi.App.Infrastructure;
using WpfHmi.App.Shell;
using WpfHmi.App.ViewModels;
using WpfHmi.Core.Camera;
using WpfHmi.Core.Mes;
using WpfHmi.Core.Models;
using WpfHmi.Core.Options;
using WpfHmi.Core.Sources;
using WpfHmi.Core.Store;

namespace WpfHmi.Tests;

/// <summary>확인 창 대신: 미리 정한 대답을 돌려주고, 물어본 횟수를 센다.</summary>
internal sealed class FakeDialog(bool answer) : IDialogService
{
    public int Asked { get; private set; }
    public string? LastTitle { get; private set; }
    public string? LastMessage { get; private set; }

    /// <summary>확인창이 떠 있는 동안 일어나는 일 (작업자가 읽는 사이 MQTT로 알람이 바뀌는 경우 등).</summary>
    public Action? During { get; set; }

    public bool Confirm(string title, string message)
    {
        Asked++;
        LastTitle = title;
        LastMessage = message;
        During?.Invoke();
        return answer;
    }
}

internal sealed class Rig
{
    public StubSource Source { get; } = new();
    public LineStore Store { get; }
    public CommandService Commands { get; }
    public FakeDialog Dialog { get; }
    public FakeMesClient Mes { get; }
    public WaferViewModel Wafer { get; }
    public AlarmViewModel AlarmPage { get; }
    public MainViewModel Main { get; }
    public ManualViewModel Manual { get; }
    public RecipeViewModel Recipe { get; }
    public StatsViewModel Stats { get; }

    /// <param name="r1StateV2">Line:R1StateV2 (R1 신규 상태 표시, A단계).</param>
    /// <param name="commandOptions">명령 대기 시간 (없으면 ACK·완료 60 s — 시간 초과가 시험 중에 안 나게).</param>
    /// <param name="delay">명령 대기 시간 기다리기 (가상 시계 <see cref="StartLotTests.VirtualDelay"/>). 없으면 실제 시간.</param>
    public Rig(bool dialogAnswer = true, RecipeFile? recipes = null, bool r1Online = true, bool r1StateV2 = false,
        LineOptions? commandOptions = null, Func<TimeSpan, Task>? delay = null, IMesClient? mes = null,
        CameraFeed? camera = null)
    {
        _r1StateV2 = r1StateV2;
        _camera = camera;
        var lineOpts = Options.Create(new LineOptions { Operator = "테스트", R1StateV2 = r1StateV2 });
        var ui = new ImmediateDispatcher();
        Store = new LineStore(Source, ui);
        // 짧은 대기 시간 시험: 시간 초과 처리가 다른 스레드에서 돌며 이벤트 기록에 줄을 넣음 → 운전 화면 기록 보기(ListCollectionView)가
        // 스레드 예외를 내지 않게 (실제 앱은 WpfDispatcher가 UI 스레드로 넘김)
        if (commandOptions is not null) System.Windows.Data.BindingOperations.EnableCollectionSynchronization(Store.Events, Store.Events);
        if (r1Online) Source.R1Link();   // 라인 컨트롤러 ● (운전 시작 조건)
        Mes = new FakeMesClient(Source, recipes);
        Commands = new CommandService(Source, Store, ui, Options.Create(commandOptions ?? new LineOptions
        {
            AckTimeoutSec = 60, DoneTimeoutSec = new() { ["Default"] = 60 }, Operator = "테스트",
        }), delay: delay);
        Dialog = new FakeDialog(dialogAnswer);
        Wafer = new WaferViewModel(Mes, Commands, Dialog, ui);
        AlarmPage = new AlarmViewModel(Store, Commands, Dialog, Mes, ui, Wafer, lineOpts);
        Main = new MainViewModel(Store, Commands, Dialog, Wafer, lineOptions: lineOpts);
        var opts = Options.Create(new LineOptions { Operator = "테스트", RobotPoses = RobotPoseNames.R4Ids });
        Manual = new ManualViewModel(Store, Commands, Dialog, opts);
        Recipe = new RecipeViewModel(mes ?? Mes, Store, Commands, Dialog, opts);
        Stats = new StatsViewModel(Mes, Options.Create(new WpfHmi.App.Infrastructure.UiOptions { YieldWarnPct = 70 }));
    }

    public void State(RunState run, ControlMode mode = ControlMode.Auto)
        => Source.Push(new StateMessage(new LineStateInfo(run, mode, "WAFER-8MM", 3, "L-1111-02", 75)));

    public ShellViewModel Shell(string mode = "fake") => new(Store, Commands,
        Options.Create(new LineOptions { Operator = "테스트", Mode = mode, R1StateV2 = _r1StateV2 }),
        Main, Wafer, AlarmPage, Manual, Stats, Recipe, cameraFeed: _camera);

    private readonly bool _r1StateV2;
    private readonly CameraFeed? _camera;

    /// <summary>R1 원본 JSON을 실제 매퍼로 읽어 넣기 (토픽 + 본문).</summary>
    public void Json(string topic, string json)
        => Source.Push(WpfHmi.Core.Sources.Mqtt.LineMapper.Map(topic, System.Text.Encoding.UTF8.GetBytes(json))!);

    public static ActiveAlarm Alarm(string id, AlarmLevel level, string title, int sec, int? disc = null)
        => new(id, title, level, DateTime.Today.AddHours(10).AddSeconds(sec), title, "내용", disc, "조치");   // 코드 = 제목 (경고는 같은 코드끼리 묶이므로)
}

public class MainViewModelTests
{
    [Theory]
    // 계획서 9-1 표 + R1 11-17: 운전 상태별 [운전, 일시정지, 비우기]
    [InlineData(RunState.Booting, false, false, false)]
    [InlineData(RunState.Running, false, true, true)]
    [InlineData(RunState.Paused, true, false, false)]        // 일시정지 중 비우기는 R1이 받지 않음
    [InlineData(RunState.Draining, true, true, false)]       // 비우는 중 일시정지 허용
    [InlineData(RunState.Idle, true, false, false)]
    [InlineData(RunState.Alarm, false, false, false)]
    [InlineData(RunState.EStop, false, false, false)]
    public void 운전_상태별로_버튼이_켜지고_꺼진다(RunState run, bool canRun, bool canPause, bool canDrain)
    {
        var rig = new Rig();
        rig.State(run);
        Assert.Equal(canRun, rig.Main.StartRunCommand.CanExecute(null));
        Assert.Equal(canPause, rig.Main.PauseCommand.CanExecute(null));
        Assert.Equal(canDrain, rig.Main.DrainCommand.CanExecute(null));
        Assert.Equal(run != RunState.EStop, rig.Main.BinEmptiedCommand.CanExecute(null));
    }

    [Fact]
    public void 수동_모드면_운전_버튼이_꺼진다()
    {
        var rig = new Rig();
        rig.State(RunState.Paused, ControlMode.Manual);
        Assert.False(rig.Main.StartRunCommand.CanExecute(null));
    }

    [Fact]
    public void 비우기는_확인_창에서_아니오면_명령을_보내지_않는다()
    {
        var rig = new Rig(dialogAnswer: false);
        rig.State(RunState.Running);
        rig.Main.DrainCommand.Execute(null);
        Assert.Equal(1, rig.Dialog.Asked);
        Assert.Empty(rig.Source.Sent);
    }

    [Fact]
    public void 비우기는_확인_창에서_예면_DRAIN을_보내고_결과_줄에_보인다()
    {
        var rig = new Rig(dialogAnswer: true);
        rig.State(RunState.Running);
        rig.Main.DrainCommand.Execute(null);
        var cmd = Assert.Single(rig.Source.Sent);
        Assert.Equal(Cmds.Drain, cmd.Cmd);
        Assert.Equal("비우고 정지 · 보냄", rig.Main.LastCommand!.Text);   // W10
        rig.Source.Push(new AckMessage(new CommandAck(cmd.CmdId, AckStatus.Err, "운전 또는 일시정지 중에만 비울 수 있습니다")));
        Assert.Equal(Tone.Warn, rig.Main.LastCommand.Tone);
    }

    [Fact]
    public void 작업자_신호는_확인_창_없이_바로_보낸다()
    {
        var rig = new Rig();
        rig.State(RunState.Alarm);
        rig.Main.BinEmptiedCommand.Execute(null);
        Assert.Equal(0, rig.Dialog.Asked);
        Assert.Equal(Cmds.BinEmptied, Assert.Single(rig.Source.Sent).Cmd);
    }

    [Fact]
    public void MES_조회_전에는_R1_회차_수량을_로트_누계로_표시하지_않는다()
    {
        var rig = new Rig();
        rig.Source.Push(new CountersMessage(new LineCounters(42, 31, 9, 2, 77.5, 2.7, 71, 92, 81, 95)));
        rig.State(RunState.Running);
        var v = rig.Main.Kpis.ToDictionary(k => k.Label, k => k.Value);
        Assert.Equal(DisplayText.UnknownText, v["투입"]);
        Assert.Equal(DisplayText.UnknownText, v["NG"]);
        Assert.Equal(DisplayText.UnknownText, v["수율"]);    // 수율·처리량·OEE는 MES HTTP만 (counters 값 안 씀, LiveKpiTests)
        Assert.Equal(DisplayText.UnknownText, v["처리량"]);
        Assert.Equal("01:15", v["가동 시간"]);
        Assert.Equal(Tone.Neutral, rig.Main.Kpis.Single(k => k.Label == "NG").Tone);
        Assert.Equal(Tone.Neutral, rig.Main.Kpis.Single(k => k.Label == "OK").Tone);
    }

    [Theory]
    [InlineData(59, "00:59")]
    [InlineData(932, "15:32")]
    [InlineData(3725, "1:02:05")]
    public void 가동_시간은_한_시간_전에는_분초로(double sec, string text)
        => Assert.Equal(text, MainViewModel.FormatUptime(sec));

    [Fact]
    public void 최근_검사_웨이퍼_맵은_D1_D2_D4_D3_순서로_불량_칸에_색()
    {
        var rig = new Rig();
        var r = new InspectionRecord(7, DateTime.Today.AddHours(10), InspectResult.Ng,
            [new("D1", DieState.Normal), new("D2", DieState.Open), new("D3", DieState.Normal), new("D4", DieState.Normal)], 3.2, 118);
        rig.Source.Push(new EventMessage(new LineEvent(1, r.Ts, "INSPECTED", 7, r)));

        Assert.Equal(["D1", "D2", "D4", "D3"], rig.Main.WaferCells.Select(c => c.Name));
        Assert.Equal(Tone.Alarm, rig.Main.WaferCells.Single(c => c.Name == "D2").Tone);
        Assert.Equal("끊김", rig.Main.WaferCells.Single(c => c.Name == "D2").StateText);
        Assert.Equal("#07", rig.Main.InspDisc);
        Assert.Equal("NG", rig.Main.InspResult);
        Assert.Equal(Tone.Alarm, rig.Main.InspTone);
        Assert.Equal("#07 NG · D2 끊김", rig.Main.LastNgText);
        Assert.Equal("10:00:00 · 118 ms", rig.Main.InspTime);
    }

    [Fact]
    public void 이벤트_기록은_알람_경고만_거를_수_있다()
    {
        var rig = new Rig();
        rig.Source.Push(new EventMessage(new LineEvent(1, DateTime.Now, "DISC_FED", 1)));
        rig.Source.Push(new EventMessage(new LineEvent(2, DateTime.Now, "ALARM", null, Detail: "수거함 가득", Level: AlarmLevel.Alarm)));
        rig.Source.Push(new EventMessage(new LineEvent(3, DateTime.Now, "ALARM", null, Detail: "받침 지연", Level: AlarmLevel.Warn)));
        Assert.Equal(3, rig.Main.EventsView.Count);
        rig.Main.OnlyAlarms = true;
        Assert.Equal(2, rig.Main.EventsView.Count);
        rig.Main.OnlyAlarms = false;
        Assert.Equal(3, rig.Main.EventsView.Count);
    }

    [Fact]
    public void 카메라를_바꾸면_담당_표시가_바뀐다()
    {
        var rig = new Rig();
        var camera = rig.Shell().CameraPreview;
        Assert.Equal("검사 · R3", camera.CameraCaption);
        camera.SelectCameraCommand.Execute("CAM3");
        Assert.Equal("받침·팔레트 · R4", camera.CameraCaption);
        Assert.Contains("R4", camera.CameraTodo);
    }
}

public class ShellViewModelTests
{
    [Fact]
    public void 알람이_없으면_요약은_회색_알람_없음이고_배지는_없다()
    {
        var rig = new Rig();
        var shell = rig.Shell();
        Assert.Equal("알람·경고 없음", shell.AlarmSummaryLevel);
        Assert.Equal(Tone.Neutral, shell.AlarmSummaryTone);
        Assert.False(shell.AlarmPage.HasBadge);
    }

    [Fact]
    public void 경고만_있으면_노랑_세모와_개수()
    {
        var rig = new Rig();
        var shell = rig.Shell();
        rig.Source.Push(new AlarmsMessage([Rig.Alarm("w1", AlarmLevel.Warn, "받침 도착 지연", 1, 9), Rig.Alarm("w2", AlarmLevel.Warn, "원판 번호 불일치", 2)]));
        Assert.Equal("▲ 경고 2", shell.AlarmSummaryLevel);
        Assert.Equal(Tone.Warn, shell.AlarmSummaryTone);
        Assert.Equal("▲ 2", shell.AlarmPage.BadgeText);
        Assert.Equal("10:00:02 원판 번호 불일치", shell.AlarmSummaryText);   // 가장 최근 경고
    }

    [Fact]
    public void 알람이_있으면_빨강_네모가_먼저_나온다()
    {
        var rig = new Rig();
        var shell = rig.Shell();
        rig.Source.Push(new AlarmsMessage([Rig.Alarm("w1", AlarmLevel.Warn, "받침 도착 지연", 30), Rig.Alarm("a1", AlarmLevel.Alarm, "보조 벨트 수거함 가득", 10)]));
        Assert.Equal("■ 알람 1 · ▲ 경고 1", shell.AlarmSummaryLevel);
        Assert.Equal(Tone.Alarm, shell.AlarmSummaryTone);
        Assert.Equal("■ 2", shell.AlarmPage.BadgeText);
        Assert.Contains("수거함 가득", shell.AlarmSummaryText);       // 경고가 더 최근이어도 알람을 보여 줌

        rig.Source.Push(new AlarmsMessage([]));
        Assert.Equal("알람·경고 없음", shell.AlarmSummaryLevel);
        Assert.False(shell.AlarmPage.HasBadge);
    }

    [Fact]
    public void 위쪽_띠는_라인_상태를_따라간다()
    {
        var rig = new Rig();
        var shell = rig.Shell();
        Assert.Equal("시작 준비", shell.RunStateText);
        rig.State(RunState.Running);
        Assert.Equal("운전 중", shell.RunStateText);
        Assert.Equal(Tone.Ok, shell.RunTone);
        Assert.Equal("WAFER-8MM v3", shell.RecipeText);
        Assert.Equal("현재 L-1111-02", shell.LotText);
        rig.State(RunState.Alarm, ControlMode.Manual);
        Assert.Equal("■ 알람", shell.RunStateText);
        Assert.Equal("수동", shell.ControlModeText);
    }

    [Fact]
    public void 흐름_띠_칸은_설비_상태를_바로_보여_준다()
    {
        var rig = new Rig();
        var shell = rig.Shell();
        rig.Source.Push(new EquipMessage(new EquipStatus("station", EquipState.Warn, "▲ 도착 지연")));
        var node = shell.FlowNodes.Single(n => n.Name == "받침");
        Assert.Equal("▲ 도착 지연", node.Equip.Status);
        Assert.Equal(Tone.Warn, node.Equip.Tone);
    }

    [Fact]
    public void 알람_요약을_누르면_알람_화면으로_간다()
    {
        var rig = new Rig();
        var shell = rig.Shell();
        Assert.Equal("웨이퍼 검사 라인 · 운전", shell.WindowTitle);
        shell.OpenAlarmPageCommand.Execute(null);
        Assert.IsType<AlarmViewModel>(shell.CurrentPage);
        Assert.Equal("웨이퍼 검사 라인 · 알람", shell.WindowTitle);
        Assert.Single(shell.Pages, p => p.IsSelected);
    }
}
