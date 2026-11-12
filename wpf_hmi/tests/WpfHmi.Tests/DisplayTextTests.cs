using WpfHmi.Core.Models;

namespace WpfHmi.Tests;

public class DisplayTextTests
{
    [Fact]
    public void 운전_상태_7개_모두_한국어_문구가_있다()
    {
        foreach (var s in Enum.GetValues<RunState>())
        {
            var text = DisplayText.Of(s);
            Assert.False(string.IsNullOrWhiteSpace(text));
            Assert.NotEqual(s.ToString(), text); // 영어 이름이 그대로 나오면 안 됨
        }
    }

    [Theory]
    [InlineData(RunState.Running, Tone.Ok)]
    [InlineData(RunState.Alarm, Tone.Alarm)]
    [InlineData(RunState.EStop, Tone.Alarm)]
    [InlineData(RunState.Paused, Tone.Neutral)]
    [InlineData(RunState.Draining, Tone.Neutral)]
    [InlineData(RunState.Booting, Tone.Neutral)]
    [InlineData(RunState.Idle, Tone.Neutral)]
    public void 평소엔_회색_이상할_때만_색(RunState state, Tone expected)
        => Assert.Equal(expected, DisplayText.ToneOf(state));

    [Fact]
    public void 알람은_색만이_아니라_기호로도_구분한다()
    {
        Assert.StartsWith("■", DisplayText.Of(AlarmLevel.Alarm));
        Assert.StartsWith("▲", DisplayText.Of(AlarmLevel.Warn));
    }
}
