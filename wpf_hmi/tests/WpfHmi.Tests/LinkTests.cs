using System.IO;
using System.Text;
using System.Text.Json;
using WpfHmi.App.ViewModels;
using WpfHmi.Core.Fake;
using WpfHmi.Core.Models;
using WpfHmi.Core.Sources;
using WpfHmi.Core.Sources.Mqtt;
using WpfHmi.Core.Store;

namespace WpfHmi.Tests;

/// <summary>
/// 라인 컨트롤러 생존 표시 (W-7 마무리, 11-18): line/link의 owner R1 줄 connected로 ●/○, 못 받았거나 WPF가 끊기면 ?.
/// 새 목록에서 빠진 장비(R1 LWT로 R1 줄만 옴)는 끊김이 아니라 알 수 없음.
/// </summary>
public class LinkTests
{
    /// <summary>R1 예제 파일(contracts/messages/r1-r7-mqtt-examples.json)의 payload 그대로.</summary>
    private static string Example(string name)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "contracts", "messages", "r1-r7-mqtt-examples.json")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir!.FullName, "contracts", "messages", "r1-r7-mqtt-examples.json")));
        var item = doc.RootElement.GetProperty(name);
        Assert.Equal("line/link", item.GetProperty("topic").GetString());
        return item.GetProperty("payload").GetRawText();
    }

    private static IReadOnlyList<LinkStatus> Map(string json)
        => Assert.IsType<LinksMessage>(LineMapper.Map("line/link", Encoding.UTF8.GetBytes(json))).Links;

    private static LinkStatus L(string device, string owner, bool? connected) => new(device, owner, "가짜", connected, null, null);

    private static IReadOnlyList<LinkStatus> FullList(bool r1 = true) =>
    [
        L("라인 컨트롤러 (C#)", "R1", r1), L("아두이노", "R2", true), L("MES 서버", "R6", true), L("AGV", "R6", false),
    ];

    // ---------- LineMapper (공통 타입 LineLinkStatus) ----------

    [Fact]
    public void R1_예제_online_offline을_공통_타입으로_읽는다()
    {
        var on = Assert.Single(Map(Example("r1Online")));
        Assert.Equal("R1", on.Owner);
        Assert.Equal("라인 컨트롤러 (C#)", on.Device);
        Assert.True(on.Connected);
        Assert.Null(on.LatencyMs);                                              // 예제에 latencyMs 없음
        Assert.Equal(new DateTimeOffset(2026, 11, 17, 0, 0, 0, TimeSpan.Zero).ToLocalTime().DateTime, on.LastSeen);   // UTC → 이 PC 시각

        var off = Assert.Single(Map(Example("r1Offline")));
        Assert.False(off.Connected);
        Assert.Null(off.LastSeen);                                              // LWT에는 lastSeen 없음
    }

    [Fact]
    public void 깨진_link는_예외로_버린다()
    {
        Assert.ThrowsAny<Exception>(() => Map("""[{"device":"x","owner":"R1","address":"a","connected":"예"}]"""));
    }

    // ---------- LineStore ----------

    [Fact]
    public void 아직_못_받으면_알_수_없음()
    {
        var store = new LineStore(new StubSource(), new ImmediateDispatcher());
        Assert.Null(store.LineControllerOnline);
        Assert.Empty(store.Links);
    }

    [Fact]
    public void R1_줄의_connected로_온라인_오프라인()
    {
        var src = new StubSource();
        var store = new LineStore(src, new ImmediateDispatcher());
        src.Push(new LinksMessage(FullList(r1: true)));
        Assert.True(store.LineControllerOnline);
        src.Push(new LinksMessage(FullList(r1: false)));
        Assert.False(store.LineControllerOnline);
        Assert.Equal(4, store.Links.Count);
        Assert.All(store.Links.Skip(1), l => Assert.NotNull(l.Connected));
    }

    [Fact]
    public void LWT로_R1_줄만_오면_다른_장비는_알_수_없음이고_다시_전체가_오면_돌아온다()
    {
        var src = new StubSource();
        var store = new LineStore(src, new ImmediateDispatcher());
        src.Push(new LinksMessage(FullList()));
        src.Push(new LinksMessage(Map(Example("r1Offline"))));                 // R1 비정상 종료 → LWT

        Assert.False(store.LineControllerOnline);
        Assert.Equal(["R1", "R2", "R6", "R6"], store.Links.Select(l => l.Owner));   // 순서 유지, 사라지지 않음
        Assert.False(store.Links[0].Connected);
        Assert.All(store.Links.Skip(1), l => Assert.Null(l.Connected));        // 끊김이 아니라 알 수 없음
        Assert.All(store.Links.Skip(1), l => Assert.Null(l.LatencyMs));

        src.Push(new LinksMessage(FullList()));                                // R1 다시 켜짐
        Assert.True(store.LineControllerOnline);
        Assert.Equal([true, true, true, false], store.Links.Select(l => l.Connected));
    }

    [Fact]
    public void 새로_생긴_장비는_뒤에_붙는다()
    {
        var merged = LineStore.MergeLinks([L("A", "R2", true)], [L("B", "R3", true), L("A", "R2", false)]);
        Assert.Equal(["A", "B"], merged.Select(l => l.Device));
        Assert.False(merged[0].Connected);
    }

    [Fact]
    public void WPF_연결이_끊기면_알_수_없음으로_돌아간다()
    {
        var src = new StubSource();
        var store = new LineStore(src, new ImmediateDispatcher());
        src.Push(new LinksMessage(FullList()));
        src.SetConnection(ConnectionState.Disconnected);
        Assert.Null(store.LineControllerOnline);
    }

    // ---------- 위쪽 띠 (ShellViewModel) ----------

    [Fact]
    public void 위쪽_띠는_받기_전_물음표_R1에_따라_동그라미()
    {
        var rig = new Rig(r1Online: false);
        var shell = rig.Shell("mqtt");
        Assert.Equal("?", shell.LineControllerDot);                             // line/link 전
        Assert.False(shell.LineControllerConnected);

        rig.Source.Push(new LinksMessage(Map(Example("r1Online"))));
        Assert.Equal("●", shell.LineControllerDot);
        Assert.True(shell.LineControllerConnected);

        rig.Source.Push(new LinksMessage(Map(Example("r1Offline"))));
        Assert.Equal("○", shell.LineControllerDot);
        Assert.False(shell.LineControllerConnected);
    }

    [Fact]
    public void WPF_MQTT가_끊기면_물음표이고_다시_붙어_유지_메시지를_받으면_돌아온다()
    {
        var rig = new Rig();
        var shell = rig.Shell("mqtt");
        rig.Source.Push(new LinksMessage(Map(Example("r1Online"))));
        Assert.Equal("●", shell.LineControllerDot);

        rig.Source.SetConnection(ConnectionState.Disconnected);
        Assert.Equal("?", shell.LineControllerDot);                             // R1은 살아 있을 수 있음 → ○ 아님
        Assert.False(shell.MqttConnected);

        rig.Source.SetConnection(ConnectionState.Connected);
        Assert.Equal("?", shell.LineControllerDot);                             // 유지 메시지 전
        rig.Source.Push(new LinksMessage(Map(Example("r1Online"))));           // 다시 구독 → retain된 line/link
        Assert.Equal("●", shell.LineControllerDot);
    }

    [Fact]
    public void 가짜_모드도_같은_규칙()
    {
        var rig = new Rig(r1Online: false);
        var shell = rig.Shell();
        Assert.Equal("?", shell.LineControllerDot);
        rig.Source.Push(new LinksMessage(FullList()));
        Assert.Equal("●", shell.LineControllerDot);
    }

    // ---------- ⑥ 설비 연결 표 ----------

    [Fact]
    public void 표에서_알_수_없음은_회색()
    {
        var row = new LinkRow(L("아두이노", "R2", null));
        Assert.Equal("? 알 수 없음", row.StateText);
        Assert.Equal(Tone.Neutral, row.Tone);
        Assert.Equal("-", row.Latency);
    }

    // ---------- 가짜 라인 ----------

    [Fact]
    public void 가짜_라인의_R1_줄은_R1_예제와_같은_모양()
    {
        var line = new FakeLine(Pipe.Quiet());
        IReadOnlyList<LinkStatus>? links = null;
        for (var i = 0; i < 40 && links is null; i++)
            links = line.Step(0.1).OfType<LinksMessage>().LastOrDefault()?.Links;
        Assert.NotNull(links);
        var r1 = Assert.Single(links!, l => l.Owner == LineStore.LineControllerOwner);
        var example = Assert.Single(Map(Example("r1Online")));
        Assert.Equal(example.Device, r1.Device);
        Assert.True(r1.Connected);
        Assert.Null(r1.LatencyMs);
        Assert.NotNull(r1.LastSeen);
    }
}
