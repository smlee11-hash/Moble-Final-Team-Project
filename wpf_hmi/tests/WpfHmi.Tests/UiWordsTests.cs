using WpfHmi.App.ViewModels;
using WpfHmi.Core.Models;
using WpfHmi.Core.Sources;

namespace WpfHmi.Tests;

/// <summary>W10 비우고 정지 진행 · W11 현장 말 · W12 꺼진 버튼 이유 (11-30 화면 점검 1-3·1-7·2-2·2-3·4-1).</summary>
public class UiWordsTests
{
    // ---------- W10 ----------

    [Fact]
    public void W10_버튼과_명령_이름은_비우고_정지()
    {
        Assert.Equal("비우고 정지", DisplayText.CommandLabel(Cmds.Drain));
        Assert.Equal("비우고 정지", DisplayText.DrainLabel);
    }

    [Fact]
    public void W10_비우는_중이면_남은_원판_수를_보이고_끝나면_완료()
    {
        var rig = new Rig();
        rig.State(RunState.Running);
        Assert.False(rig.Main.HasDrainProgress);

        rig.State(RunState.Draining);
        rig.Json("line/discs", """[{"disc": 17, "location": "ROBOT", "pos": 0, "result": "NG"}, {"disc": 5, "location": "MAIN_BELT", "pos": 0.5, "result": "OK"}]""");
        Assert.Equal("비우고 정지 중 · 남은 원판 2장", rig.Main.DrainProgressText);
        rig.Json("line/discs", """[{"disc": 5, "location": "STATION", "pos": 0, "result": "OK"}]""");
        Assert.Equal("비우고 정지 중 · 남은 원판 1장", rig.Main.DrainProgressText);

        rig.Json("line/discs", "[]");
        rig.Source.Push(new EventMessage(new LineEvent(1, DateTime.Now, "DRAIN_DONE")));
        rig.State(RunState.Idle);
        Assert.Equal("비우고 정지 완료 · 남은 원판 0장", rig.Main.DrainProgressText);

        rig.State(RunState.Running);                                       // 다시 운전 → 숨김
        Assert.False(rig.Main.HasDrainProgress);
    }

    [Fact]
    public void W10_비우는_중_원판_목록을_아직_못_받았으면_0장이_아니라_미확인()
    {
        // #106 Codex 재현: DRAINING부터 받으면 "남은 원판 0장"으로 보였음
        var rig = new Rig();
        rig.State(RunState.Draining);
        Assert.Equal("비우고 정지 중 · 남은 원판 미확인", rig.Main.DrainProgressText);
        rig.Json("line/discs", """[{"disc": 5, "location": "MAIN_BELT", "pos": 0.5, "result": "OK"}]""");
        Assert.Equal("비우고 정지 중 · 남은 원판 1장", rig.Main.DrainProgressText);
    }

    [Theory]
    [InlineData(true)]    // R1 끊김 (line/link connected:false)
    [InlineData(false)]   // WPF MQTT 끊김
    public void W10_원판_목록을_받은_뒤_끊기면_이전_수량_대신_미확인(bool r1Only)
    {
        // #106 Codex 재현: 1장 받은 뒤 연결이 끊기면 "남은 원판 1장"이 그대로 남았음
        var rig = new Rig();
        rig.State(RunState.Draining);
        rig.Json("line/discs", """[{"disc": 5, "location": "MAIN_BELT", "pos": 0.5, "result": "OK"}]""");
        if (r1Only) rig.Source.R1Link(false);
        else rig.Source.SetConnection(ConnectionState.Disconnected);
        Assert.Equal("비우고 정지 중 · 남은 원판 미확인", rig.Main.DrainProgressText);
    }

    [Fact]
    public void W10_비우기_완료_신호_뒤에는_끊겨도_완료_표시를_유지()
    {
        var rig = new Rig();
        rig.State(RunState.Draining);
        rig.Json("line/discs", "[]");
        rig.Source.Push(new EventMessage(new LineEvent(1, DateTime.Now, "DRAIN_DONE")));
        rig.State(RunState.Idle);
        rig.Source.SetConnection(ConnectionState.Disconnected);
        Assert.Equal("비우고 정지 완료 · 남은 원판 0장", rig.Main.DrainProgressText);
    }

    [Fact]
    public void W10_내가_보낸_일시정지로_생긴_비우는_중은_진행을_보이지_않는다()
        => Assert.Equal("", DisplayText.DrainProgress(RunState.Draining, pauseInProgress: true, 1, false));

    // ---------- W11 ----------

    [Theory]
    // 12-01 R1 line/equip sub 원문 → 현장 말
    [InlineData("펄스 출력 켜짐", "돌고 있음")]
    [InlineData("펄스 출력 꺼짐", "멈춤")]
    [InlineData("■ 출력 미확인", "■ 돌고 있는지 확인 안 됨")]
    [InlineData("밀대 출력 켜짐", "밀대 동작 중")]
    [InlineData("■ USB 시리얼 통신 끊김", "■ 공급 장치(UNO) 연결 끊김")]
    [InlineData("매거진 바닥 IR 빔 → 공급 중지", "매거진에 원판이 없어 새 공급을 멈췄습니다")]
    // 이미 현장 말·모르는 문구는 그대로
    [InlineData("공급 대기", "공급 대기")]
    [InlineData("■ R4 로봇·CAM3의 최신 상태 응답을 받지 못했습니다.", "■ R4 로봇·CAM3의 최신 상태 응답을 받지 못했습니다.")]
    public void W11_장비_용어를_현장_말로(string r1, string shown) => Assert.Equal(shown, DisplayText.SiteWords(r1));

    [Fact]
    public void W11_공정_칸과_주_벨트_문구에_실물_R1_값을_현장_말로_보인다()
    {
        var rig = new Rig();
        rig.Json("line/equip/mainbelt", """{"state": "RUN", "sub": "펄스 출력 켜짐"}""");
        rig.Json("line/equip/feeder", """{"state": "RUN", "sub": "밀대 출력 켜짐"}""");
        Assert.Equal("주 벨트 · 돌고 있음", rig.Main.BeltText);
        Assert.Equal("밀대 동작 중", rig.Store.Equip["feeder"].DisplayStatus);
        Assert.Equal("밀대 출력 켜짐", rig.Store.Equip["feeder"].Status);    // 받은 원래 값은 그대로 둠

        rig.Json("line/equip/mainbelt", """{"state": "IDLE", "sub": "펄스 출력 꺼짐"}""");
        Assert.Equal("주 벨트 · 멈춤", rig.Main.BeltText);
        rig.Json("line/equip/mainbelt", """{"state": "DOWN", "sub": "■ 출력 미확인"}""");
        Assert.Equal("주 벨트 · ■ 돌고 있는지 확인 안 됨", rig.Main.BeltText);
    }

    [Theory]
    [InlineData("MAG_EMPTY", "원판을 채운 뒤 오른쪽 [매거진 보충]")]
    [InlineData("BIN_FULL", "수거함을 비운 뒤 오른쪽 [수거함 비움] → [확인]")]
    [InlineData("NO_SPARE", "빈 팔레트를 예비 자리에 놓은 뒤 오른쪽 [빈 팔레트 반납]")]
    [InlineData("STATION_ARRIVE_FAIL", "걸린 원판을 뺀 뒤 오른쪽 [원판 뺌] → [확인]")]
    [InlineData("AUX_MARK_ARRIVAL_TIMEOUT", "보조 벨트 정지 확인 → 원판 위치 확인 후 제거 → 오른쪽 [원판 뺌]")]
    public void W11_옆에_버튼이_있는_조치는_오른쪽_버튼으로(string code, string fix) => Assert.Equal(fix, AlarmCatalog.Get(code).Fix);

    [Fact]
    public void W11_조치_문구에_작업자_신호_화살표가_남아_있지_않다()
        => Assert.DoesNotContain(AlarmCatalog.All, a => a.Fix.Contains("[작업자 신호 →"));

    [Fact]
    public void W11_가짜_라인_매거진_빔_알람도_현장_말()
    {
        var src = new StubSource();
        var line = new WpfHmi.Core.Fake.FakeLine(MagOne());
        var texts = new List<string>();
        for (var i = 0; i < 600 && !texts.Any(t => t.Contains("매거진")); i++)
            foreach (var m in line.Step(0.1))
                if (m is AlarmsMessage a) texts.AddRange(a.Alarms.Select(x => x.Detail));
        Assert.Contains("매거진에 원판이 없어 새 공급을 멈췄습니다", texts);
        Assert.DoesNotContain(texts, t => t.Contains("IR 빔"));
    }

    private static WpfHmi.Core.Options.FakeOptions MagOne() { var o = Pipe.Quiet(); o.MagazineCount = 1; return o; }

    // ---------- W12 ----------

    [Fact]
    public async Task W12_끝난_원판은_원판_뺌이_꺼진_이유를_보인다()
    {
        var rig = new Rig();
        var w = new WaferViewModel(new ListMes(ListMes.Disc(3, onLine: false)), rig.Commands, rig.Dialog, new ImmediateDispatcher());
        w.IsSelected = true;
        await w.ReloadAsync();
        w.Selected = w.Rows.Single();
        Assert.False(w.DiscRemovedCommand.CanExecute(null));
        Assert.Equal("지금 누를 수 없음: 처리가 끝난 원판 (라인에 없음 — 팔레트·수거함·제거됨)", w.RemoveBlockedText);
    }

    [Fact]
    public void W12_사진_버튼_두_개가_꺼진_이유가_있다()
        => Assert.Contains("준비 중", WaferViewModel.PhotoBlockedText);   // H-023: 팀 내부 표기 대신 시연용 문구
}
