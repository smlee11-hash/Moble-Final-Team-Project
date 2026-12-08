using WpfHmi.Core.Models;
using WpfHmi.Core.Sources;

namespace WpfHmi.Tests;

/// <summary>
/// H-020-R7-1 팔레트 칸 점유 — R1 #147(2cc299c) 요청 docs/협의/2026-12-08_팔레트_칸점유_표시/요청.md,
/// contracts/messages/r1-r7-mqtt-examples.json linePalletsWithSlotStates.
/// slotStates(선택)가 있으면 OCCUPIED를 세고, UNKNOWN은 빈 칸과 구분, 길이·값이 틀리면 그 도크 전체 미확인,
/// SWAPPING이면 교환 중 우선, R1·MQTT 끊김이면 미확인. 없거나 null이면 기존 slots 번호 기준.
/// </summary>
public class PalletSlotStatesTests
{
    /// <summary>R1 요청 문서의 예시 그대로.</summary>
    private const string Example = """{"pallets":[{"dock":"A","slots":[7,null,null,null],"state":"LOADING","slotStates":["OCCUPIED","OCCUPIED","EMPTY","UNKNOWN"]},{"dock":"B","slots":[1,2,3,4],"state":"SWAPPING","slotStates":["UNKNOWN","UNKNOWN","UNKNOWN","UNKNOWN"]}],"spare":2}""";

    private static Rig Rig(string pallets)
    {
        var rig = new Rig();
        rig.Json("line/pallets", pallets);
        return rig;
    }

    [Fact]
    public void 매퍼가_slotStates를_읽는다()
    {
        var m = (PalletsMessage)WpfHmi.Core.Sources.Mqtt.LineMapper.Map("line/pallets", System.Text.Encoding.UTF8.GetBytes(Example))!;
        Assert.Equal([SlotState.Occupied, SlotState.Occupied, SlotState.Empty, SlotState.Unknown], m.Pallets.Pallets[0].SlotStates);
    }

    [Fact]
    public void 요청_예시는_A_2칸_적재_1칸_미확인_B_교환_중이다()
    {
        var rig = Rig(Example);
        Assert.Contains("2/4", rig.Main.PalletAText);
        Assert.Contains("1칸 미확인", rig.Main.PalletAText);
        Assert.Equal("팔레트 B · 교환 중", rig.Main.PalletBText);
    }

    [Fact]
    public void 칸_표시는_번호_번호없는_점유_비움_미확인을_구분한다()
    {
        var rig = Rig(Example);
        var a = rig.Main.Slots.Take(4).ToList();
        Assert.Equal("07", a[0].Text);
        Assert.True(a[0].Filled);
        Assert.True(a[1].Filled);                 // 번호 없는 점유
        Assert.Equal("", a[1].Text);
        Assert.Contains("번호 없는 점유", a[1].Tip);
        Assert.False(a[2].Filled);
        Assert.False(a[2].Unknown);
        Assert.Contains("비움", a[2].Tip);
        Assert.True(a[3].Unknown);
        Assert.Equal("?", a[3].Text);
        Assert.Contains("미확인", a[3].Tip);
    }

    [Fact]
    public void EMPTY면_이전_번호가_있어도_번호를_보이지_않는다()
    {
        var rig = Rig("""{"pallets":[{"dock":"A","slots":[7,8,null,null],"state":"LOADING","slotStates":["EMPTY","OCCUPIED","EMPTY","EMPTY"]}]}""");
        var a = rig.Main.Slots.Take(4).ToList();
        Assert.Equal("", a[0].Text);
        Assert.False(a[0].Filled);
        Assert.Contains("1/4", rig.Main.PalletAText);
    }

    [Fact]
    public void 모든_칸이_미확인이면_적재_수도_미확인이다()
    {
        var rig = Rig("""{"pallets":[{"dock":"A","slots":[null,null,null,null],"state":"LOADING","slotStates":["UNKNOWN","UNKNOWN","UNKNOWN","UNKNOWN"]}]}""");
        Assert.Contains("적재 미확인", rig.Main.PalletAText);
        Assert.DoesNotContain("0/4", rig.Main.PalletAText);
    }

    [Theory]
    [InlineData("""["OCCUPIED","EMPTY","EMPTY"]""")]                 // 길이 다름
    [InlineData("""["OCCUPIED","FULL","EMPTY","EMPTY"]""")]          // 모르는 값
    public void 길이나_값이_틀리면_그_도크는_미확인이다(string states)
    {
        var rig = Rig($$"""{"pallets":[{"dock":"A","slots":[7,null,null,null],"state":"LOADING","slotStates":{{states}}},{"dock":"B","slots":[null,null,null,null],"state":"LOADING","slotStates":["EMPTY","EMPTY","EMPTY","EMPTY"]}]}""");
        Assert.Contains("적재 미확인", rig.Main.PalletAText);
        Assert.All(rig.Main.Slots.Take(4), s => Assert.True(s.Unknown));
        Assert.Contains("0/4", rig.Main.PalletBText);   // 다른 도크는 그대로
    }

    [Fact]
    public void slotStates가_없거나_null이면_기존_번호_표시다()
    {
        var rig = Rig("""{"pallets":[{"dock":"A","slots":[7,null,null,null],"state":"LOADING"},{"dock":"B","slots":[1,null,null,null],"state":"LOADING","slotStates":null}]}""");
        Assert.Equal("팔레트 A 1/4 · 적재 중", rig.Main.PalletAText);
        Assert.Equal("팔레트 B 1/4 · 적재 중", rig.Main.PalletBText);
        Assert.DoesNotContain(rig.Main.Slots, s => s.Unknown);
    }

    [Fact]
    public void R1_재시작으로_번호가_없어도_점유는_센다()
    {
        // V18: 팔레트에 원판이 남은 채 R1 재시작 → slots는 비고 CAM3는 점유
        var rig = Rig("""{"pallets":[{"dock":"A","slots":[null,null,null,null],"state":"LOADING","slotStates":["OCCUPIED","OCCUPIED","OCCUPIED","EMPTY"]}]}""");
        Assert.Contains("3/4", rig.Main.PalletAText);
        Assert.Contains("번호 없는 점유 3칸", rig.Main.PalletAText);
    }

    [Fact]
    public void R1이_끊기면_칸_점유는_미확인이다()
    {
        var rig = Rig(Example);
        rig.Source.R1Link(false);
        Assert.Contains("적재 미확인", rig.Main.PalletAText);
        Assert.All(rig.Main.Slots.Take(4), s => Assert.True(s.Unknown));
        rig.Source.R1Link();
        rig.Json("line/pallets", Example);
        Assert.Contains("2/4", rig.Main.PalletAText);
    }

    [Fact]
    public void MQTT가_끊기면_칸_점유는_미확인이다()
    {
        var rig = Rig(Example);
        rig.Source.SetConnection(ConnectionState.Disconnected);
        Assert.Contains("적재 미확인", rig.Main.PalletAText);
    }
}
