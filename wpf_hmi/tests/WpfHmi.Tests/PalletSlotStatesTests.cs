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
    private const string Measured = """{"pallets":[{"dock":"A","slots":[7,null,null,null],"state":"LOADING","slotStates":["OCCUPIED","EMPTY","OCCUPIED","UNKNOWN"]},{"dock":"B","slots":[8,null,null,null],"state":"LOADING","slotStates":["OCCUPIED","EMPTY","EMPTY","EMPTY"]}]}""";
    private const string Unknown = """{"pallets":[{"dock":"A","slots":[null,null,null,null],"state":"LOADING","slotStates":["UNKNOWN","UNKNOWN","UNKNOWN","UNKNOWN"]},{"dock":"B","slots":[null,null,null,null],"state":"LOADING","slotStates":["UNKNOWN","UNKNOWN","UNKNOWN","UNKNOWN"]}]}""";
    private const string MeasuredAfterTransfer = """{"pallets":[{"dock":"A","slots":[null,9,null,null],"state":"LOADING","slotStates":["EMPTY","OCCUPIED","EMPTY","EMPTY"]},{"dock":"B","slots":[null,null,null,null],"state":"LOADING","slotStates":["EMPTY","EMPTY","EMPTY","EMPTY"]}]}""";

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
        Assert.Contains("1칸 미확인", rig.Main.PalletAStatus);
        Assert.Equal("팔레트 B", rig.Main.PalletBText);
        Assert.Equal("교환 중 · 미확인", rig.Main.PalletBStatus);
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
        Assert.Equal("적재 미확인", rig.Main.PalletAStatus);
        Assert.DoesNotContain("0/4", rig.Main.PalletAText);
    }

    [Theory]
    [InlineData("""["OCCUPIED","EMPTY","EMPTY"]""")]                 // 길이 다름
    [InlineData("""["OCCUPIED","FULL","EMPTY","EMPTY"]""")]          // 모르는 값
    public void 길이나_값이_틀리면_그_도크는_미확인이다(string states)
    {
        var rig = Rig($$"""{"pallets":[{"dock":"A","slots":[7,null,null,null],"state":"LOADING","slotStates":{{states}}},{"dock":"B","slots":[null,null,null,null],"state":"LOADING","slotStates":["EMPTY","EMPTY","EMPTY","EMPTY"]}]}""");
        Assert.Equal("적재 미확인", rig.Main.PalletAStatus);
        Assert.All(rig.Main.Slots.Take(4), s => Assert.True(s.Unknown));
        Assert.Contains("0/4", rig.Main.PalletBText);   // 다른 도크는 그대로
    }

    [Fact]
    public void slotStates가_없거나_null이면_기존_번호_표시다()
    {
        var rig = Rig("""{"pallets":[{"dock":"A","slots":[7,null,null,null],"state":"LOADING"},{"dock":"B","slots":[1,null,null,null],"state":"LOADING","slotStates":null}]}""");
        Assert.Equal("팔레트 A 1/4", rig.Main.PalletAText);
        Assert.Equal("팔레트 B 1/4", rig.Main.PalletBText);
        Assert.Equal("적재 중", rig.Main.PalletAStatus);
        Assert.Equal("적재 중", rig.Main.PalletBStatus);
        Assert.DoesNotContain(rig.Main.Slots, s => s.Unknown);
    }

    [Fact]
    public void R1_재시작으로_번호가_없어도_점유는_센다()
    {
        // V18: 팔레트에 원판이 남은 채 R1 재시작 → slots는 비고 CAM3는 점유
        var rig = Rig("""{"pallets":[{"dock":"A","slots":[null,null,null,null],"state":"LOADING","slotStates":["OCCUPIED","OCCUPIED","OCCUPIED","EMPTY"]}]}""");
        Assert.Contains("3/4", rig.Main.PalletAText);
        Assert.Contains("번호 없는 점유 3칸", rig.Main.PalletAStatus);
    }

    [Fact]
    public void R1이_끊기면_칸_점유는_미확인이다()
    {
        var rig = Rig(Example);
        rig.Source.R1Link(false);
        Assert.Equal("적재 미확인", rig.Main.PalletAStatus);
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
        Assert.Equal("적재 미확인", rig.Main.PalletAStatus);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OK_두_장은_NG와_다음_OK_이송을_지나_세번째_칸의_실측이_올_때_세_장으로_바뀐다(bool reportBeforeIdle)
    {
        const string twoPlaced = """{"pallets":[{"dock":"A","slots":[7,8,null,null],"state":"LOADING","slotStates":["OCCUPIED","OCCUPIED","EMPTY","EMPTY"]}]}""";
        const string thirdUnconfirmed = """{"pallets":[{"dock":"A","slots":[7,8,9,null],"state":"LOADING","slotStates":["UNKNOWN","UNKNOWN","UNKNOWN","UNKNOWN"]}]}""";
        const string threeMeasured = """{"pallets":[{"dock":"A","slots":[7,8,9,null],"state":"LOADING","slotStates":["OCCUPIED","OCCUPIED","OCCUPIED","EMPTY"]}]}""";
        var rig = Rig(twoPlaced);
        rig.State(RunState.Running);
        AssertTwoPlaced();

        rig.Source.Push(new DiscsMessage([new DiscPosition(22, DiscLocation.Robot, 0, InspectResult.Ng)]));
        rig.Json("line/pallets", Unknown);
        Robot(rig, EquipState.Run, "이송 작업 중");
        AssertTwoPlaced();
        Assert.Contains("갱신 대기", rig.Main.PalletAStatus);

        rig.Source.Push(new DiscsMessage([new DiscPosition(22, DiscLocation.AuxBelt, 0, InspectResult.Ng)]));
        Robot(rig, EquipState.Idle, "이송 대기");
        AssertTwoPlaced();                     // 복귀 뒤 첫 실제 보고까지 유지
        rig.Json("line/pallets", twoPlaced);
        AssertTwoPlaced();
        Assert.DoesNotContain("갱신 대기", rig.Main.PalletAStatus);

        rig.Source.Push(new DiscsMessage([new DiscPosition(9, DiscLocation.Robot, 0, InspectResult.Ok)]));
        rig.Json("line/pallets", thirdUnconfirmed);
        Robot(rig, EquipState.Run, "이송 작업 중");
        AssertTwoPlaced();
        Assert.False(rig.Main.Slots[2].Filled);
        rig.Source.Push(new DiscsMessage([]));

        if (reportBeforeIdle)
        {
            // R1은 팔레트 보고를 로봇 IDLE 상태보다 먼저 발행할 수 있다.
            rig.Json("line/pallets", threeMeasured);
            AssertTwoPlaced();
            Robot(rig, EquipState.Idle, "이송 대기");
        }
        else
        {
            Robot(rig, EquipState.Idle, "이송 대기");
            AssertTwoPlaced();                 // R1 번호만 받아서는 점유가 늘지 않음
            Assert.False(rig.Main.Slots[2].Filled);
            rig.Json("line/pallets", threeMeasured);
        }
        Assert.Equal("팔레트 A 3/4", rig.Main.PalletAText);
        Assert.Equal("09", rig.Main.Slots[2].Text);
        Assert.DoesNotContain(rig.Main.Slots, c => c.RefreshPending);

        void AssertTwoPlaced()
        {
            Assert.Equal("팔레트 A 2/4", rig.Main.PalletAText);
            Assert.Equal(["07", "08"], rig.Main.Slots.Take(2).Select(c => c.Text));
        }
    }

    [Fact]
    public void 이송으로_미확인이_되어도_실측한_칸만_갱신_대기이고_새_실측을_즉시_반영한다()
    {
        var rig = Rig(Measured);
        rig.State(RunState.Running);
        // R1은 같은 주기에 원판 위치 → 팔레트 → 설비 상태 순서로 보낸다.
        rig.Source.Push(new DiscsMessage([new DiscPosition(22, DiscLocation.Robot, 0, InspectResult.Ng)]));
        rig.Json("line/pallets", Unknown);
        Robot(rig, EquipState.Run, "이송 작업 중");

        Assert.Equal("팔레트 A 2/4", rig.Main.PalletAText);
        Assert.Contains("갱신 대기", rig.Main.PalletAStatus);
        Assert.Equal("07", rig.Main.Slots[0].Text);
        Assert.True(rig.Main.Slots[0].RefreshPending);
        Assert.True(rig.Main.Slots[1].RefreshPending);       // 확인한 빈 칸
        Assert.False(rig.Main.Slots[1].Filled);
        Assert.True(rig.Main.Slots[2].RefreshPending);       // 번호 없는 점유
        Assert.True(rig.Main.Slots[2].Filled);
        Assert.True(rig.Main.Slots[3].Unknown);              // 최초 미관측
        Assert.False(rig.Main.Slots[3].RefreshPending);
        Assert.All(rig.Store.Pallets!.Pallets[0].SlotStates!, s => Assert.Equal(SlotState.Unknown, s));

        rig.Source.Push(new DiscsMessage([]));
        rig.Json("line/pallets", Measured);
        Assert.Equal("07", rig.Main.Slots[0].Text);
        Robot(rig, EquipState.Idle, "이송 대기");
        Assert.False(rig.Main.Slots[0].RefreshPending);
        rig.Json("line/pallets", MeasuredAfterTransfer);
        Assert.Equal("팔레트 A 1/4", rig.Main.PalletAText);
        Assert.Equal("팔레트 B 0/4", rig.Main.PalletBText);
        Assert.Equal("09", rig.Main.Slots[1].Text);
        Assert.DoesNotContain(rig.Main.Slots, c => c.RefreshPending || c.Unknown);
    }

    [Theory]
    [InlineData("R1")]
    [InlineData("MQTT")]
    public void R1이나_MQTT가_끊기면_이송_중_보관한_값도_미확인이다(string link)
    {
        var rig = Rig(Measured);
        rig.State(RunState.Running);
        Robot(rig, EquipState.Run, "이송 작업 중");
        rig.Json("line/pallets", Unknown);
        Assert.Contains(rig.Main.Slots, c => c.RefreshPending);

        if (link == "R1") rig.Source.R1Link(false);
        else rig.Source.SetConnection(ConnectionState.Disconnected);
        Assert.All(rig.Main.Slots, c => Assert.True(c.Unknown));

        if (link == "MQTT") rig.Source.SetConnection(ConnectionState.Connected);
        rig.Source.R1Link();
        rig.State(RunState.Running);
        Robot(rig, EquipState.Run, "이송 작업 중");
        rig.Json("line/pallets", Unknown);
        Assert.All(rig.Main.Slots, c => Assert.True(c.Unknown));

        Robot(rig, EquipState.Idle, "이송 대기");
        rig.Json("line/pallets", MeasuredAfterTransfer);
        Assert.Equal("09", rig.Main.Slots[1].Text);
        Assert.DoesNotContain(rig.Main.Slots, c => c.RefreshPending || c.Unknown);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void R4_재연결_때_마지막_실측을_유지하고_새로_확인한_칸만_갱신한다(bool cam3, bool unknownBeforeLoss)
    {
        var rig = Rig(Measured);
        if (unknownBeforeLoss) rig.Json("line/pallets", Unknown);
        SetAvailable(false);
        AssertWaiting();

        if (!unknownBeforeLoss)
        {
            rig.Json("line/pallets", Unknown);
            rig.Json("line/pallets", Measured);
            AssertWaiting();
        }
        SetAvailable(true);
        AssertWaiting();
        if (!unknownBeforeLoss)
        {
            rig.Json("line/pallets", Measured);    // 같은 옛 JSON을 다시 받아도 갱신 대기
            AssertWaiting();
            rig.Json("line/pallets", Unknown);
            AssertWaiting();
        }

        rig.Json("line/pallets", """
            {"pallets":[
              {"dock":"A","slots":[7,null,null,null],"state":"LOADING","slotStates":["OCCUPIED","UNKNOWN","UNKNOWN","UNKNOWN"]},
              {"dock":"B","slots":[null,null,null,null],"state":"LOADING","slotStates":["UNKNOWN","UNKNOWN","UNKNOWN","UNKNOWN"]}
            ]}
            """);
        Assert.Equal("07", rig.Main.Slots[0].Text);    // 같은 값이어도 미관측 뒤 새로 확인된 칸
        Assert.False(rig.Main.Slots[0].RefreshPending);
        Assert.True(rig.Main.Slots[2].RefreshPending);
        Assert.True(rig.Main.Slots[4].RefreshPending);

        rig.Json("line/pallets", MeasuredAfterTransfer);
        Assert.Equal("팔레트 A 1/4", rig.Main.PalletAText);
        Assert.Equal("09", rig.Main.Slots[1].Text);
        Assert.Equal("팔레트 B 0/4", rig.Main.PalletBText);
        Assert.DoesNotContain(rig.Main.Slots, c => c.Unknown || c.RefreshPending);

        void AssertWaiting()
        {
            Assert.Equal("팔레트 A 2/4", rig.Main.PalletAText);
            Assert.Equal("팔레트 B 1/4", rig.Main.PalletBText);
            Assert.Equal("07", rig.Main.Slots[0].Text);
            Assert.Equal("08", rig.Main.Slots[4].Text);
            Assert.True(rig.Main.Slots[0].RefreshPending);
            Assert.True(rig.Main.Slots[4].RefreshPending);
            Assert.True(rig.Main.Slots[3].Unknown);
        }

        void SetAvailable(bool available)
        {
            if (cam3)
                rig.Source.Push(new EquipMessage(new EquipStatus("cam3", available ? EquipState.Idle : EquipState.Down,
                    available ? "관측 대기" : "■ 응답 없음")));
            else R4Link(rig, available);
        }
    }

    [Fact]
    public void 만재_A를_빈_팔레트로_교체하면_A만_0장이_된다()
    {
        const string fullA = """
            {"pallets":[
              {"dock":"A","slots":[7,8,9,10],"state":"FULL","slotStates":["OCCUPIED","OCCUPIED","OCCUPIED","OCCUPIED"]},
              {"dock":"B","slots":[11,12,null,null],"state":"LOADING","slotStates":["OCCUPIED","OCCUPIED","EMPTY","EMPTY"]}
            ]}
            """;
        const string emptyA = """
            {"pallets":[
              {"dock":"A","slots":[null,null,null,null],"state":"LOADING","slotStates":["EMPTY","EMPTY","EMPTY","EMPTY"]},
              {"dock":"B","slots":[11,12,null,null],"state":"LOADING","slotStates":["OCCUPIED","OCCUPIED","EMPTY","EMPTY"]}
            ]}
            """;
        var rig = Rig(fullA);
        rig.State(RunState.Running);
        Assert.Equal("팔레트 A 4/4", rig.Main.PalletAText);
        Assert.Equal("팔레트 B 2/4", rig.Main.PalletBText);
        var bCells = rig.Main.Slots.Skip(4).ToArray();
        var bStatus = rig.Main.PalletBStatus;

        rig.Json("line/pallets", fullA.Replace(
            """{"dock":"A","slots":[7,8,9,10],"state":"FULL","slotStates":["OCCUPIED","OCCUPIED","OCCUPIED","OCCUPIED"]}""",
            """{"dock":"A","slots":[7,8,9,10],"state":"SWAPPING","slotStates":["UNKNOWN","UNKNOWN","UNKNOWN","UNKNOWN"]}"""));
        Assert.Equal("교환 중 · 미확인", rig.Main.PalletAStatus);
        rig.Source.Push(new EventMessage(new LineEvent(1, DateTime.Today, "AGV_SWAP",
            To: "A", Detail: "빈 팔레트 배치·차량 이탈 완료")));
        rig.Json("line/pallets", fullA);   // 교체 전에 보낸 보고가 다시 도착해도 A는 미확인
        Assert.All(rig.Main.Slots.Take(4), c => Assert.True(c.Unknown));
        Assert.Equal(bCells.AsEnumerable(), rig.Main.Slots.Skip(4));

        rig.Json("line/pallets", emptyA);
        Assert.Equal("팔레트 A 0/4", rig.Main.PalletAText);
        Assert.All(rig.Main.Slots.Take(4), c => Assert.False(c.Unknown || c.Filled || c.RefreshPending));
        Assert.Equal("팔레트 B 2/4", rig.Main.PalletBText);
        Assert.Equal(bStatus, rig.Main.PalletBStatus);
        Assert.Equal(bCells.AsEnumerable(), rig.Main.Slots.Skip(4));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 도크_교체_상태나_이벤트가_오면_그_도크만_이전_실측을_비운다(bool swapping)
    {
        var rig = Rig(Measured);
        rig.State(RunState.Running);
        Robot(rig, EquipState.Run, "이송 작업 중");
        rig.Json("line/pallets", Unknown);
        if (swapping)
            rig.Json("line/pallets", Unknown.Replace(
                """"dock":"A","slots":[null,null,null,null],"state":"LOADING"""",
                """"dock":"A","slots":[null,null,null,null],"state":"SWAPPING""""));
        else
            rig.Source.Push(new EventMessage(new LineEvent(1, DateTime.Today, "AGV_SWAP", To: "A")));

        Assert.All(rig.Main.Slots.Take(4), c => Assert.True(c.Unknown));
        Assert.All(rig.Main.Slots.Skip(4), c => Assert.True(c.RefreshPending));
        rig.Json("line/pallets", Unknown);           // 교체 뒤 새 실측 오기 전
        Assert.All(rig.Main.Slots.Take(4), c => Assert.True(c.Unknown));
        Robot(rig, EquipState.Idle, "이송 대기");
        rig.Json("line/pallets", MeasuredAfterTransfer);
        Assert.Equal("09", rig.Main.Slots[1].Text);
        Assert.All(rig.Main.Slots.Skip(4), c => Assert.False(c.Unknown || c.RefreshPending || c.Filled));
    }

    [Theory]
    [InlineData(EquipState.Idle, "이송 대기")]
    [InlineData(EquipState.Run, "로봇 수동 점검 중")]
    [InlineData(EquipState.Down, "■ 준비 미확인")]
    public void 정상_이송을_확인하지_못한_UNKNOWN은_이전_실측으로_덮지_않는다(EquipState state, string status)
    {
        var rig = Rig(Measured);
        rig.State(RunState.Running);
        Robot(rig, state, status);
        rig.Json("line/pallets", Unknown);
        Assert.All(rig.Main.Slots, c => Assert.True(c.Unknown));
        Robot(rig, EquipState.Run, "이송 작업 중");  // 이후 이송을 시작해도 무효가 된 관측을 다시 표시하지 않음
        Assert.All(rig.Main.Slots, c => Assert.True(c.Unknown));
    }

    [Fact]
    public void 정상_이송_중이라도_형식이_틀린_칸_보고는_미확인이다()
    {
        var rig = Rig(Measured);
        rig.State(RunState.Running);
        Robot(rig, EquipState.Run, "이송 작업 중");
        rig.Json("line/pallets", Unknown.Replace("""["UNKNOWN","UNKNOWN","UNKNOWN","UNKNOWN"]""", """["UNKNOWN"]"""));
        Assert.All(rig.Main.Slots, c => Assert.True(c.Unknown));
    }

    private static void Robot(Rig rig, EquipState state, string status)
        => rig.Source.Push(new EquipMessage(new EquipStatus("robot", state, status)));

    private static void R4Link(Rig rig, bool connected)
        => rig.Source.Push(new LinksMessage(
        [
            new LinkStatus("라인 컨트롤러 (C#)", "R1", "-", true, null, DateTime.Today),
            new LinkStatus("로봇 서비스", "R4", "-", connected, null, DateTime.Today),
        ]));
}
