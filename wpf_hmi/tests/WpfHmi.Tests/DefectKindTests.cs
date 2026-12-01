using System.Text;
using WpfHmi.Core.Mes.Http;
using WpfHmi.Core.Models;
using WpfHmi.Core.Sources.Mqtt;
using WpfHmi.Core.Store;

namespace WpfHmi.Tests;

/// <summary>W6: CAM1이 보내는 MISSING_PAD와 약속 이름 PAD_MISSING을 둘 다 "패드 누락"으로 (11-30 실물 A13).</summary>
public class DefectKindTests
{
    [Theory]
    [InlineData("PAD_MISSING")]
    [InlineData("MISSING_PAD")]
    [InlineData("missing_pad")]
    public void 두_이름_모두_패드_누락(string name)
    {
        Assert.Equal(DieState.MissingPad, DieKinds.Parse(name));
        Assert.Equal(DieState.MissingPad, MesMapper.Die("NG", name));
        Assert.Equal(EventText.Of(DieState.MissingPad), EventText.Of(MesMapper.Die("NG", name)));
    }

    [Theory]
    [InlineData("OPEN", DieState.Open)]
    [InlineData("BRIDGE", DieState.Bridge)]
    [InlineData("OTHER", DieState.Other)]
    [InlineData("SCRATCH", DieState.Other)]
    [InlineData(null, DieState.Other)]
    public void MES_NG_종류는_그대로_모르면_기타(string? type, DieState expected)
        => Assert.Equal(expected, MesMapper.Die("NG", type));

    [Fact]
    public void MES_정상_다이는_종류와_상관없이_정상()
        => Assert.Equal(DieState.Normal, MesMapper.Die("OK", "MISSING_PAD"));

    [Theory]
    [InlineData("MISSING_PAD")]
    [InlineData("PAD_MISSING")]
    public void MQTT_검사_이벤트도_두_이름을_받는다(string name)
    {
        var json = "{\"id\":3,\"ts\":\"2026-11-30T09:00:00+09:00\",\"type\":\"INSPECTED\",\"disc\":2,"
                 + "\"inspection\":{\"result\":\"NG\",\"dies\":[{\"name\":\"D2\",\"state\":\"" + name + "\"},{\"name\":\"D1\",\"state\":\"NORMAL\"}],\"angleDeg\":0,\"procMs\":100}}";
        var ev = Assert.IsType<EventMessage>(LineMapper.Map("line/event", Encoding.UTF8.GetBytes(json))).Event;
        Assert.Equal(DieState.MissingPad, ev.Inspection!.Dies[0].State);
        Assert.Equal(DieState.Normal, ev.Inspection.Dies[1].State);
    }
}
