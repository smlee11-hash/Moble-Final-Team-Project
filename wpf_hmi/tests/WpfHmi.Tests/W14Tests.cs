using System.IO;
using WpfHmi.App.Infrastructure;
using WpfHmi.Core.Fake;
using WpfHmi.Core.Models;

namespace WpfHmi.Tests;

/// <summary>W14: 가짜 라인 수동 속도 검사 10~60 mm/s 정수, 시작 실패 때 로그 폴더가 없으면 만들어 그 경로를 보임.</summary>
public class W14Tests
{
    private static (FakeLine Line, StubSource Src) Manual()
    {
        var src = new StubSource();
        var line = new FakeLine(Pipe.Quiet());
        Pipe.Run(line, src, 3);                                            // 켜짐(BOOTING) → 운전
        FakeLineTests.PauseUntilPaused(line);                              // 수동은 일시정지·정지 가능 상태에서만
        Send(line, src, Cmds.SetMode, ("mode", "MANUAL"));
        Assert.True(line.Mode == ControlMode.Manual, $"모드 {line.Mode}, 운전 상태 {line.Run}");
        return (line, src);
    }

    /// <summary>명령 번호를 매번 새로 (Pipe·FakeLineTests의 "P{n}" 번호와 겹치면 가짜 라인이 같은 명령으로 보고 이전 결과를 돌려줌).</summary>
    private static void Send(FakeLine line, StubSource src, string cmd, params (string, string)[] args)
    {
        var c = new LineCommand("W14-" + Guid.NewGuid().ToString("N"), DateTimeOffset.Now, "작업자A", cmd, args.ToDictionary(a => a.Item1, a => a.Item2));
        foreach (var m in line.Handle(c)) src.Push(m);
        Pipe.Run(line, src, 0.5);
    }

    private static CommandAck Speed(FakeLine line, StubSource src, string value)
    {
        var acks = new List<CommandAck>();
        src.MessageReceivedHook(m => { if (m is AckMessage a && a.Ack.Status != AckStatus.Ack) acks.Add(a.Ack); });
        Send(line, src, Cmds.Manual, ("device", "mainbelt"), ("action", "speed"), ("value", value));
        return acks.Last();
    }

    [Theory]
    [InlineData("10")]
    [InlineData("25")]
    [InlineData("60")]
    public void 가짜_라인은_10에서_60_정수만_받는다(string value)
    {
        var (line, src) = Manual();
        Assert.Equal(AckStatus.Done, Speed(line, src, value).Status);
    }

    [Theory]
    [InlineData("9")]
    [InlineData("61")]
    [InlineData("0.5")]
    [InlineData("25.5")]
    [InlineData("200")]
    [InlineData("abc")]
    public void 가짜_라인은_범위_밖과_소수를_거부한다(string value)
    {
        var (line, src) = Manual();
        var ack = Speed(line, src, value);
        Assert.Equal(AckStatus.Err, ack.Status);
        Assert.Equal("속도 값이 올바르지 않습니다 (10~60 mm/s 정수)", ack.Reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 시작_실패_로그는_없는_폴더를_만들어_남긴다(bool twoArgs)
    {
        var dir = Path.Combine(Path.GetTempPath(), "wpfhmi-log-" + Guid.NewGuid().ToString("N"), "logs");
        try
        {
            Assert.False(Directory.Exists(dir));
            string[] args = twoArgs ? ["--Line:Mode=fake", "--Log:Dir", dir] : ["--Line:Mode=fake", $"--Log:Dir={dir}"];
            var log = FileLoggerProvider.ForStartupFailure(args, Path.GetTempPath());
            Assert.True(Directory.Exists(dir));
            Microsoft.Extensions.Logging.LoggerExtensions.LogCritical(log.CreateLogger("App"), "시작 실패");
            Assert.Equal(dir, Path.GetDirectoryName(log.CurrentPath));
            Assert.Contains("시작 실패", File.ReadAllText(log.CurrentPath));
        }
        finally
        {
            var root = Path.GetDirectoryName(dir)!;
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void 로그_폴더_인자가_없으면_실행_파일_옆_logs를_만든다()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "wpfhmi-base-" + Guid.NewGuid().ToString("N"));
        try
        {
            var log = FileLoggerProvider.ForStartupFailure(["--environment=Field"], baseDir);
            Assert.Equal(Path.Combine(baseDir, "logs"), log.Directory);
            Assert.True(Directory.Exists(log.Directory));
        }
        finally
        {
            if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true);
        }
    }
}
