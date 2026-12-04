using WpfHmi.Core.Models;

namespace WpfHmi.Tests;

/// <summary>
/// R1 #103 새 알람 코드의 전용 제목·조치 (AUX_MARK_ARRIVAL_TIMEOUT·R5_UNHEALTHY, 문제 R1-28·R1-30).
/// 입력 모양은 12-01 실물 line/alarm(범용 제목 "라인 운전 보류")과 같고, detail은 #103 line_controller의 문구 그대로.
/// </summary>
public class R1AlarmTextTests
{
    private const string AuxTimeout13 = """[{"alarmId": "A0000000000000000000000000000013", "code": "AUX_MARK_ARRIVAL_TIMEOUT", "level": "ALARM", "ts": "2026-12-02T09:15:57+00:00", "title": "라인 운전 보류", "detail": "보조 벨트 구동 확인 후 10초 안에 CAM2 마킹 위치 도착을 확인하지 못했습니다.", "disc": 13, "fix": "장비 상태와 원판 위치를 확인하세요.", "acknowledged": false, "cycleId": "29F5761F05BF4CF39B23EC8B616A23D5-1"}]""";
    private const string R5Unhealthy = """[{"alarmId": "A0000000000000000000000000000005", "code": "R5_UNHEALTHY", "level": "ALARM", "ts": "2026-12-02T09:16:00+00:00", "title": "라인 운전 보류", "detail": "R5 마킹 장치 이상 · CAM2와 플로터의 상태를 확인하세요.", "fix": "장비 상태와 원판 위치를 확인하세요.", "acknowledged": false}]""";
    private const string R5MarkErr13 = """[{"alarmId": "A0000000000000000000000000000006", "code": "R5_UNHEALTHY", "level": "ALARM", "ts": "2026-12-02T09:16:00+00:00", "title": "라인 운전 보류", "detail": "R5 마킹 장치 이상 · 원판 기준점/정지 상태를 안정적으로 확인하지 못했습니다.", "disc": 13, "fix": "장비 상태와 원판 위치를 확인하세요.", "acknowledged": false, "cycleId": "29F5761F05BF4CF39B23EC8B616A23D5-1"}]""";

    private static WpfHmi.App.ViewModels.AlarmCardViewModel Card(string json)
    {
        var rig = new Rig();
        rig.Json("line/alarm", json);
        return Assert.Single(rig.AlarmPage.Cards);
    }

    [Fact]
    public void 마킹_위치_미도착은_전용_제목과_조치를_보이고_원판_뺌이_있다()
    {
        var card = Card(AuxTimeout13);
        Assert.Equal("CAM2 마킹 위치 미도착 — 원판 #13", card.Title);
        Assert.Equal("보조 벨트 정지 확인 → 원판 위치 확인 후 제거 → 오른쪽 [원판 뺌]"   /* W11 */, card.Fix);
        Assert.Equal("보조 벨트 구동 확인 후 10초 안에 CAM2 마킹 위치 도착을 확인하지 못했습니다.", card.Detail);   // R1 내용은 그대로
        Assert.True(card.HasDiscRemoved);                                  // W24 조건(원판·cycleId 있는 ■ 알람) 그대로
        Assert.Equal("#13 원판 뺌", card.DiscRemovedLabel);
    }

    [Fact]
    public void 마킹_장치_이상은_전용_제목과_조치를_보이고_원판이_없으면_원판_뺌이_없다()
    {
        var card = Card(R5Unhealthy);
        Assert.Equal("마킹 장치(CAM2·플로터) 이상", card.Title);
        Assert.Equal("펜이 올라가 대기 위치인지 확인 → CAM2 프로그램에서 R1 자동 운전 다시 켜기", card.Fix);
        Assert.False(card.HasDiscRemoved);
    }

    [Fact]
    public void 마킹_명령_실패로_원판이_걸린_장치_이상은_원판_뺌이_있다()
    {
        var card = Card(R5MarkErr13);
        Assert.Equal("마킹 장치(CAM2·플로터) 이상 — 원판 #13", card.Title);
        Assert.True(card.HasDiscRemoved);
    }

    [Theory]
    [InlineData(Field1201.R1Fault17, "라인 운전 보류 — 원판 #17")]
    [InlineData(Field1201.R4PickFailed02, "라인 운전 보류 — 원판 #02")]
    [InlineData(Field1201.R4Unhealthy15, "라인 운전 보류 — 원판 #15")]
    [InlineData(Field1201.CommLost19, "라인 운전 보류 — 원판 #19")]
    public void 기존_R1_알람은_R1_제목과_조치를_그대로_쓴다(string json, string title)
    {
        var card = Card(json);
        Assert.Equal(title, card.Title);
        Assert.Equal("장비 상태와 원판 위치를 확인하세요.", card.Fix);
        Assert.True(card.HasDiscRemoved);
    }

    [Fact]
    public void 공급_실패는_원판_뺌_없이_현장_조치_완료_그대로다()
    {
        var card = Card(Field1201.FeedFault);
        Assert.False(card.HasDiscRemoved);
        Assert.True(card.HasFieldFixDone);
    }

    [Fact]
    public void 전용_문구는_정한_코드에만_있고_화면설계용_코드는_R1_문구를_바꾸지_않는다()
    {
        // #103 두 코드 + H-016-R7-1 고정부 알람(AUX_CLAMP_UNCONFIRMED: 조치를 운전 화면 [복구 확인]으로 안내)
        Assert.Equal(["AUX_CLAMP_UNCONFIRMED", "AUX_MARK_ARRIVAL_TIMEOUT", "R5_UNHEALTHY"],
            AlarmCatalog.All.Where(a => a.ReplacesR1Text).Select(a => a.Code).Order().ToArray());
        Assert.Null(AlarmCatalog.ReplacementFor("STATION_ARRIVE_FAIL"));
        Assert.Null(AlarmCatalog.ReplacementFor("R1_FAULT"));
    }
}
