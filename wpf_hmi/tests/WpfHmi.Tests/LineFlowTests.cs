using WpfHmi.Core.Models;

namespace WpfHmi.Tests;

public class LineFlowTests
{
    [Fact]
    public void 흐름_띠는_원판_한_장의_길_순서를_따른다()
    {
        var names = LineFlow.Stations.Select(s => s.Name).ToArray();
        Assert.Equal(
            ["공급", "CAM1 검사", "게이트", "받침", "로봇", "OK · 팔레트", "NG · 마킹", "수거함", "AGV"],
            names);
    }

    [Fact]
    public void 첫_칸과_OK_NG_갈림길에는_화살표가_없다()
    {
        Assert.False(LineFlow.Stations[0].ArrowBefore);
        Assert.False(LineFlow.Stations.Single(s => s.Key == "marking").ArrowBefore);
        Assert.Equal(7, LineFlow.Stations.Count(s => s.ArrowBefore));
    }

    [Fact]
    public void 칸_이름표는_겹치지_않는다()
        => Assert.Equal(LineFlow.Stations.Count, LineFlow.Stations.Select(s => s.Key).Distinct().Count());
}
