using WpfHmi.App.ViewModels;
using WpfHmi.Core.Models;

namespace WpfHmi.Tests;

/// <summary>
/// W13 (11-30 화면 점검 1-9): 라인 그림의 원판 위치를 R1 line/discs 실제 값과 대조.
/// 12-01 MQTT 녹화 3개의 line/discs 전부에서 나온 값: MAIN_BELT pos 0.5 · STATION 0 · ROBOT 0 · AUX_BELT 0.5
/// (R1은 벨트 구간 안 진행률을 재지 않아 늘 0.5, GATE·IN_FLIGHT는 보내지 않음).
/// </summary>
public class DiagramDiscsTests
{
    [Theory]
    // 12-01 11:20:13 / 11:20:32 / 11:20:33 (#15), 18:15:45 (#13 보조 벨트)
    [InlineData("""[{"disc":15,"location":"MAIN_BELT","pos":0.5,"result":"OK"}]""", DiscLocation.MainBelt)]
    [InlineData("""[{"disc":15,"location":"STATION","pos":0,"result":"OK"}]""", DiscLocation.Station)]
    [InlineData("""[{"disc":15,"location":"ROBOT","pos":0,"result":"OK"}]""", DiscLocation.Robot)]
    [InlineData("""[{"disc":13,"location":"AUX_BELT","pos":0.5,"result":"NG"}]""", DiscLocation.AuxBelt)]
    public void 실물_line_discs를_그_구간에_그린다(string json, DiscLocation where)
    {
        var rig = new Rig();
        rig.Json("line/discs", json);
        var d = Assert.Single(rig.Store.Discs);
        Assert.Equal(where, d.Location);
        var dot = Assert.Single(rig.Main.DiscDots);
        var (x, y) = (dot.X, dot.Y);
        switch (where)
        {
            case DiscLocation.MainBelt:   // 공급 출구 ~ 게이트 앞 사이 주 벨트 위 (받침 도착 전)
                Assert.Equal(DiagramLayout.BeltY, y);
                Assert.InRange(x, DiagramLayout.BeltStartX, DiagramLayout.GateWaitX);
                break;
            case DiscLocation.Station:
                Assert.Equal((DiagramLayout.StationX, DiagramLayout.BeltY), (x, y));
                break;
            case DiscLocation.Robot:
                Assert.Equal((DiagramLayout.RobotX, DiagramLayout.RobotY), (x, y));
                break;
            case DiscLocation.AuxBelt:    // 보조 벨트 위 (시작 ~ 수거함 사이)
                Assert.Equal(DiagramLayout.AuxY, y);
                Assert.InRange(x, DiagramLayout.AuxEndX, DiagramLayout.AuxStartX);
                break;
        }
    }

    [Fact]
    public void 빈_목록이면_그림에서_원판을_지운다()
    {
        var rig = new Rig();
        rig.Json("line/discs", """[{"disc":2,"location":"STATION","pos":0,"result":"OK"}]""");
        rig.Json("line/discs", "[]");                                      // 12-01 18:14:08 원판 뺌 DONE 직후
        Assert.Empty(rig.Main.DiscDots);
    }
}
