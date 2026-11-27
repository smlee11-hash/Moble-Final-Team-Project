using Microsoft.Extensions.Options;
using WpfHmi.App.ViewModels;
using WpfHmi.Core.Models;
using WpfHmi.Core.Options;
using WpfHmi.Core.Sources;
using WpfHmi.Core.Store;

namespace WpfHmi.Tests;

/// <summary>
/// ④ 수동 점검 주 벨트 속도 입력. 근거: 결정사항 11-25 "주 벨트 속도 허용 범위" — 10~60 mm/s 정수
/// (H-001 R1 재회신 #63). 범위는 Line:MainBeltSpeedMin/Max(기본 10/60).
/// </summary>
public class ManualSpeedTests
{
    private static ManualViewModel Make(StubSource src, LineOptions? o = null)
    {
        var ui = new ImmediateDispatcher();
        var store = new LineStore(src, ui);
        src.R1Link();
        var opts = Options.Create(o ?? new LineOptions { Operator = "테스트" });
        var cmds = new CommandService(src, store, ui, Options.Create(new LineOptions
        {
            AckTimeoutSec = 60, DoneTimeoutSec = new() { ["Default"] = 60 }, Operator = "테스트",
        }));
        var vm = new ManualViewModel(store, cmds, new FakeDialog(true), opts);
        src.Push(new StateMessage(new LineStateInfo(RunState.Paused, ControlMode.Manual, "WAFER-8MM", 3, "L-1", 0)));
        return vm;
    }

    [Theory]
    [InlineData("9", false)]
    [InlineData("10", true)]
    [InlineData("60", true)]
    [InlineData("61", false)]
    [InlineData("25.5", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("25", true)]
    [InlineData(" 25 ", true)]     // 앞뒤 공백은 지움
    [InlineData("+25", false)]
    [InlineData("-10", false)]
    [InlineData("25,0", false)]
    [InlineData("2 5", false)]
    [InlineData("빠르게", false)]
    [InlineData("99999999999", false)]   // int 넘침도 예외 없이 꺼짐
    public void 경계값과_정수가_아닌_입력이면_적용이_꺼진다(string input, bool enabled)
    {
        var vm = Make(new StubSource());
        vm.BeltSpeedInput = input;
        Assert.Equal(enabled, vm.ApplySpeedCommand.CanExecute(null));
    }

    [Theory]
    [InlineData("25", "25")]
    [InlineData(" 25 ", "25")]
    [InlineData("010", "10")]        // 앞 0은 떼고 정수 문자열로
    public void 적용하면_value에_정수_문자열을_보낸다(string input, string sent)
    {
        var src = new StubSource();
        var vm = Make(src);
        vm.BeltSpeedInput = input;
        vm.ApplySpeedCommand.Execute(null);
        var cmd = Assert.Single(src.Sent);
        Assert.Equal(Cmds.Manual, cmd.Cmd);
        Assert.NotNull(cmd.Args);
        Assert.Equal("mainbelt", cmd.Args["device"]);
        Assert.Equal("speed", cmd.Args["action"]);
        Assert.Equal(sent, cmd.Args["value"]);
    }

    [Fact]
    public void 자동_모드면_범위_안이어도_꺼진다()
    {
        var src = new StubSource();
        var vm = Make(src);
        src.Push(new StateMessage(new LineStateInfo(RunState.Paused, ControlMode.Auto, "WAFER-8MM", 3, "L-1", 0)));
        vm.BeltSpeedInput = "25";
        Assert.False(vm.ApplySpeedCommand.CanExecute(null));
    }

    [Fact]
    public void 범위는_설정값을_따르고_입력란_옆에_보인다()
    {
        var vm = Make(new StubSource());
        Assert.Equal("10~60 정수", vm.SpeedRangeText);

        var narrow = Make(new StubSource(), new LineOptions { Operator = "테스트", MainBeltSpeedMin = 20, MainBeltSpeedMax = 30 });
        Assert.Equal("20~30 정수", narrow.SpeedRangeText);
        narrow.BeltSpeedInput = "10";
        Assert.False(narrow.ApplySpeedCommand.CanExecute(null));
        narrow.BeltSpeedInput = "30";
        Assert.True(narrow.ApplySpeedCommand.CanExecute(null));
    }

    [Fact]
    public void ACK는_접수_ERR은_사유를_카드_기록에_보인다()
    {
        var src = new StubSource();
        var vm = Make(src);
        vm.BeltSpeedInput = "25";
        vm.ApplySpeedCommand.Execute(null);
        var cmd = Assert.Single(src.Sent);
        var log = Assert.Single(vm.Logs["feeder"]);
        Assert.Contains("(25)", log.Text);

        src.Push(new AckMessage(new CommandAck(cmd.CmdId, AckStatus.Err, "속도는 10~60 mm/s 정수입니다")));
        Assert.Contains("속도는 10~60 mm/s 정수입니다", log.Text);
        Assert.Equal(Tone.Warn, log.Tone);
    }
}
