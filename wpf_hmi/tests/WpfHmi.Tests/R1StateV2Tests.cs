using Microsoft.Extensions.Options;
using WpfHmi.App.ViewModels;
using WpfHmi.Core.Fake;
using WpfHmi.Core.Models;
using WpfHmi.Core.Options;
using WpfHmi.Core.Sources;
using WpfHmi.Core.Store;

namespace WpfHmi.Tests;

/// <summary>
/// R1 신규 상태 읽기 전용 표시 (A단계, 기획/WPF_A단계_지시서_20261124).
/// JSON은 R1 확인요청서(기획/받은자료/2026-11-21_R1_R7_통합점검_확인요청.md) 예시를 그대로 씀.
/// </summary>
public class R1StateV2Tests
{
    // ---------- R1 원문 예시 ----------
    private const string HoldOn = """{"run":"IDLE","mode":"AUTO","recipe":"기본","recipeVersion":1,"lot":"L-001","nextLot":"L-002","uptimeSec":0,"runHold":true,"runHoldReason":"새 로트의 장비 적용과 MES 활성화가 확인될 때까지 운전을 보류합니다."}""";
    private const string HoldOff = """{"run":"IDLE","mode":"AUTO","recipe":"기본","recipeVersion":2,"lot":"L-002","nextLot":null,"uptimeSec":0,"runHold":false}""";
    private const string Storage = """{"run":"RUNNING","mode":"AUTO","recipe":"기본","recipeVersion":1,"lot":"L-001","nextLot":null,"uptimeSec":70,"runHold":false,"mesStorage":{"pendingCount":128,"conflictCount":1,"delayed":true,"capacityWarning":false,"feedHold":false}}""";
    private const string Drained = """{"run":"IDLE","mode":"AUTO","recipe":"기본","recipeVersion":1,"lot":"L-001","nextLot":null,"uptimeSec":42,"drainCompleted":true}""";
    private const string Recovery = """{"run":"IDLE","mode":"AUTO","recipe":"STD","recipeVersion":1,"lot":"L-001","uptimeSec":12,"nextLot":null,"runHold":true,"runHoldReason":"재시작 전 미완료 1건 · 원판의 위치를 현장에서 확인한 뒤 [복구 확인]을 누르세요.","drainCompleted":false,"restartRecovery":{"id":"recovery-01","unfinishedCount":1}}""";
    private const string Discs = """[{"disc":8,"location":"AUX_BELT","pos":0.5,"result":"NG"},{"disc":7,"location":"STATION","pos":0,"result":"OK"}]""";
    private const string Counters = """{"input":3,"ok":1,"ng":1,"unknown":0}""";
    private const string Pallets = """{"pallets":[{"dock":"A","slots":[7,8,null,null],"state":"LOADING"},{"dock":"B","slots":[1,2,3,4],"state":"SWAPPING"}],"spare":2}""";
    /// <summary>예전 R1 (새 필드 없음).</summary>
    private const string Old = """{"run":"IDLE","mode":"AUTO","recipe":"기본","recipeVersion":1,"lot":"L-001","nextLot":null,"uptimeSec":5}""";

    private static string Alarms(bool acknowledged) =>
        $$"""[{"alarmId":"A1","code":"BIN_FULL","level":"ALARM","ts":"2026-11-24T01:00:00Z","title":"수거함 가득","detail":"16/16","fix":"비우기","acknowledged":{{(acknowledged ? "true" : "false")}}}]""";

    private static string Line(string json, Rig rig) { rig.Json("line/state", json); return json; }

    // ===================== 1부: 스위치와 상관없이 (v0.2 토픽 보정) =====================

    [Fact]
    public void R1_회차_수량은_저장하되_MES_조회_전의_운전_지표는_미확인()
    {
        var rig = new Rig();
        rig.Json("line/counters", Counters);
        Assert.Equal(new LineCounters(3, 1, 1, 0), rig.Store.Counters);
        Assert.All(rig.Main.Kpis.Take(7), k => Assert.Equal(DisplayText.UnknownText, k.Value));
        rig.Json("line/counters", """{"input":4}""");
        Assert.Equal(new LineCounters(4, null, null, null), rig.Store.Counters);
        Assert.Equal(DisplayText.UnknownText, rig.Main.Kpis[0].Value);
    }

    [Theory]
    [InlineData(""",\"spare\":2""", "교체용 빈 팔레트 2개")]
    [InlineData(""",\"spare\":0""", "교체용 빈 팔레트 0개")]
    [InlineData("", "교체용 빈 팔레트 미확인")]
    [InlineData(""",\"spare\":null""", "교체용 빈 팔레트 미확인")]
    public void 교체용_빈_팔레트는_2_0_생략을_구분(string spare, string expected)
    {
        var rig = new Rig();
        rig.Json("line/pallets", $$"""{"pallets":[{"dock":"A","slots":[null,null,null,null],"state":"LOADING"}]{{spare.Replace("\\\"", "\"")}}}""");
        Assert.Equal(expected, rig.Main.SpareText);
    }

    [Fact]
    public void 팔레트_칸_null은_확인된_번호_없음_상태와_수거함_생략은_미확인()
    {
        var rig = new Rig();
        Assert.Equal("교체용 빈 팔레트 미확인", rig.Main.SpareText);                      // 받기 전
        rig.Json("line/pallets", Pallets);
        Assert.Equal("교체용 빈 팔레트 2개", rig.Main.SpareText);
        Assert.Equal("팔레트 A 2/4", rig.Main.PalletAText);
        Assert.Equal("적재 중", rig.Main.PalletAStatus);
        Assert.Equal("팔레트 B", rig.Main.PalletBText);
        Assert.Equal("교환 중 · 미확인", rig.Main.PalletBStatus);
        var a = rig.Main.Slots.Take(4).ToList();
        Assert.Equal(["07", "08", "", ""], a.Select(s => s.Text));
        Assert.Equal(["#07 적재", "#08 적재", "확인된 번호 없음", "확인된 번호 없음"], a.Select(s => s.Tip));
        Assert.Equal("미확인", rig.Main.BinText);                                         // bin·binMax 생략
        rig.Json("line/pallets", """{"pallets":[{"dock":"A","slots":[1,2,3,4],"state":"FULL"}],"spare":1,"bin":3,"binMax":16}""");
        Assert.Equal("3 / 16", rig.Main.BinText);
        Assert.Equal("팔레트 A 4/4", rig.Main.PalletAText);
        Assert.Equal("가득", rig.Main.PalletAStatus);
    }

    [Fact]
    public void 상태도는_두_장_결과_생략은_결과_미정_빈_배열이면_비움()
    {
        var rig = new Rig();
        rig.Json("line/discs", Discs);
        Assert.Equal([8, 7], rig.Main.DiscDots.Select(d => d.No));
        Assert.Equal(["#08 · NG", "#07 · OK"], rig.Main.DiscDots.Select(d => d.Tip));
        rig.Json("line/discs", """[{"disc":9,"location":"MAIN_BELT","pos":0.5}]""");
        var d9 = Assert.Single(rig.Main.DiscDots);
        Assert.Null(d9.Result);
        Assert.Equal("#09 · 결과 미정", d9.Tip);
        rig.Json("line/discs", "[]");
        Assert.Empty(rig.Main.DiscDots);
    }

    // ===================== 2부: 스위치 꺼짐 = 지금 화면 그대로 =====================

    [Fact]
    public void 스위치_꺼짐이면_새_표시_없고_비우기는_W9_방식()
    {
        var rig = new Rig(r1StateV2: false);
        var shell = rig.Shell();
        Assert.False(rig.Main.R1Status.Enabled);
        Line(HoldOn, rig);
        Line(Storage, rig);
        Assert.Equal("보류 상태 미확인", rig.Main.R1Status.Hold.Text);                  // 칸은 숨김, 값도 안 봄
        Assert.DoesNotContain(rig.Store.Events, e => e.Category == "저장");

        Line(Drained, rig);                                                               // drainCompleted:true만으로는
        Assert.Equal("정지 가능", shell.RunStateText);                                    // 비우기 완료 아님 (W-9: 이벤트 기준)
        rig.Source.Push(new EventMessage(new LineEvent(1, DateTime.Now, "DRAIN_DONE")));
        Assert.Equal("비우기 완료", shell.RunStateText);

        rig.Json("line/alarm", Alarms(acknowledged: true));
        Assert.False(Assert.Single(rig.AlarmPage.Cards).IsAcknowledged);
    }

    // ===================== 2부: 스위치 켜짐 =====================

    [Fact]
    public void 운전_보류는_true_false_누락_사유_누락을_구분()
    {
        var rig = new Rig(r1StateV2: true);
        Assert.True(rig.Main.R1Status.Enabled);
        Assert.Equal("보류 상태 미확인", rig.Main.R1Status.Hold.Text);                  // 아직 line/state 없음

        Line(HoldOn, rig);
        // #87 점검: 사유에 이미 "보류"가 있으면 "운전 보류 ·"를 붙이지 않음 (보류 두 번 방지)
        Assert.Equal("새 로트의 장비 적용과 MES 활성화가 확인될 때까지 운전을 보류합니다.", rig.Main.R1Status.Hold.Text);
        Assert.Equal(Tone.Warn, rig.Main.R1Status.Hold.Tone);

        Line(HoldOff, rig);
        Assert.Equal("보류 없음", rig.Main.R1Status.Hold.Text);                           // 사유 표시도 지움

        Line(Old, rig);                                                                   // 예전 R1: 필드 없음
        Assert.Equal("보류 상태 미확인", rig.Main.R1Status.Hold.Text);
        Line("""{"run":"IDLE","mode":"AUTO","recipe":"기본","recipeVersion":1,"lot":"L-001","uptimeSec":1,"runHold":null}""", rig);
        Assert.Equal("보류 상태 미확인", rig.Main.R1Status.Hold.Text);
        Line("""{"run":"IDLE","mode":"AUTO","recipe":"기본","recipeVersion":1,"lot":"L-001","uptimeSec":1,"runHold":true}""", rig);
        Assert.Equal("운전 보류 · 사유 미확인", rig.Main.R1Status.Hold.Text);
    }

    [Fact]
    public void 재시작_복구_대기는_있으면_표시_null_생략이면_숨김()
    {
        var rig = new Rig(r1StateV2: true);
        Line(Recovery, rig);
        Assert.True(rig.Main.R1Status.HasRecovery);
        Assert.Equal("재시작 복구 대기 1건", rig.Main.R1Status.Recovery);
        Assert.StartsWith("운전 보류 · 재시작 전 미완료 1건", rig.Main.R1Status.Hold.Text);
        Line("""{"run":"IDLE","mode":"AUTO","recipe":"STD","recipeVersion":1,"lot":"L-001","uptimeSec":13,"runHold":false,"restartRecovery":null}""", rig);
        Assert.False(rig.Main.R1Status.HasRecovery);
        Line(Recovery, rig);
        Line(HoldOff, rig);                                                               // 생략
        Assert.False(rig.Main.R1Status.HasRecovery);
    }

    [Fact]
    public void MES_저장_상태는_지연_충돌_용량_투입보류_정상_객체없음()
    {
        var rig = new Rig(r1StateV2: true);
        IReadOnlyList<string> Lines() => rig.Main.R1Status.Storage.Select(s => s.Text).ToList();

        Line(Old, rig);
        Assert.Equal(["저장 상태 미확인"], Lines());                                      // 객체 없음

        Line(Storage, rig);
        Assert.Equal(["MES 저장 지연 · 로컬 보관 128건", "저장 충돌 1건"], Lines());
        Assert.All(rig.Main.R1Status.Storage, s => Assert.Equal(Tone.Warn, s.Tone));
        var warn = Assert.Single(rig.Store.Events, e => e.Category == "저장");            // 켜질 때 경고 한 번
        Assert.Contains("128건", warn.Text);
        Line(Storage.Replace("128", "130"), rig);                                         // 건수만 바뀜 → 줄만 갱신
        Assert.Equal("MES 저장 지연 · 로컬 보관 130건", Lines()[0]);
        Assert.Single(rig.Store.Events, e => e.Category == "저장");

        Line("""{"run":"IDLE","mode":"AUTO","recipe":"기본","recipeVersion":1,"lot":"L-001","uptimeSec":1,"mesStorage":{"pendingCount":49900,"conflictCount":0,"delayed":true,"capacityWarning":true,"feedHold":true,"feedHoldReason":"로컬 저장 여유 부족"}}""", rig);
        Assert.Equal(["MES 저장 지연 · 로컬 보관 49900건", "로컬 보관 용량 경고", "신규 투입 보류 · 로컬 저장 여유 부족"], Lines());
        Line("""{"run":"IDLE","mode":"AUTO","recipe":"기본","recipeVersion":1,"lot":"L-001","uptimeSec":1,"mesStorage":{"pendingCount":0,"conflictCount":0,"delayed":false,"capacityWarning":false,"feedHold":true}}""", rig);
        Assert.Equal(["신규 투입 보류 · 사유 미확인"], Lines());
        Line("""{"run":"IDLE","mode":"AUTO","recipe":"기본","recipeVersion":1,"lot":"L-001","uptimeSec":1,"mesStorage":{"pendingCount":0,"conflictCount":0,"delayed":false,"capacityWarning":false,"feedHold":false}}""", rig);
        Assert.Equal(["MES 저장 정상"], Lines());

        Line(Storage, rig);                                                               // 꺼졌다 다시 켜지면 다시 한 번 알림
        Assert.Equal(2, rig.Store.Events.Count(e => e.Category == "저장"));
    }

    [Fact]
    public void 비우기_완료는_같은_line_state의_IDLE과_drainCompleted만_따른다()
    {
        var rig = new Rig(r1StateV2: true);
        var shell = rig.Shell();
        Line(Drained, rig);
        Assert.Equal("비우기 완료", shell.RunStateText);
        Line(Old, rig);                                                                   // 생략 → 일반 정지
        Assert.Equal("정지 가능", shell.RunStateText);
        Line(Drained.Replace("true", "false"), rig);
        Assert.Equal("정지 가능", shell.RunStateText);

        // DRAIN_DONE 이벤트가 먼저 와도 표시를 바꾸지 않음 (이력에만)
        rig.Source.Push(new EventMessage(new LineEvent(1, DateTime.Now, "DRAIN_DONE")));
        Assert.Equal("정지 가능", shell.RunStateText);
        Assert.Contains(rig.Store.Events, e => e.Text.Contains("비우기"));
        Line(Drained, rig);
        Assert.Equal("비우기 완료", shell.RunStateText);
        // 이벤트가 나중에 와도 그대로
        rig.Source.Push(new EventMessage(new LineEvent(2, DateTime.Now, "DRAIN_DONE")));
        Assert.Equal("비우기 완료", shell.RunStateText);
        Line(Storage, rig);                                                               // RUNNING
        Assert.Equal("운전 중", shell.RunStateText);
    }

    [Fact]
    public void 알람_확인됨_표시와_목록에서_빠지면_제거()
    {
        var rig = new Rig(r1StateV2: true);
        rig.Json("line/alarm", Alarms(acknowledged: false));
        Assert.False(Assert.Single(rig.AlarmPage.Cards).IsAcknowledged);
        rig.Json("line/alarm", Alarms(acknowledged: true));
        Assert.True(Assert.Single(rig.AlarmPage.Cards).IsAcknowledged);
        rig.Json("line/alarm", "[]");
        Assert.Empty(rig.AlarmPage.Cards);
    }

    // ---------- Codex 점검 ④: 끊긴 동안 spare·[확인됨]이 마지막 값으로 남지 않음 ----------

    private static AlarmCardViewModel Card(Rig rig) => Assert.Single(rig.AlarmPage.Cards);

    [Fact]
    public void R1_끊김이면_교체용_빈_팔레트는_미확인_알람_확인됨은_숨김()
    {
        var rig = new Rig(r1StateV2: true);
        rig.Json("line/pallets", Pallets);
        rig.Json("line/alarm", Alarms(acknowledged: true));
        Assert.Equal("교체용 빈 팔레트 2개", rig.Main.SpareText);
        Assert.True(Card(rig).IsAcknowledged);

        rig.Source.R1Link(false);                                                         // R1 끊김 (LWT)
        Assert.Equal("교체용 빈 팔레트 미확인", rig.Main.SpareText);
        Assert.False(Card(rig).IsAcknowledged);
        Assert.Equal("팔레트 A", rig.Main.PalletAText);
        Assert.Equal("적재 미확인", rig.Main.PalletAStatus);
    }

    [Fact]
    public void MQTT_끊김이면_교체용_빈_팔레트는_미확인_알람_확인됨은_숨김()
    {
        var rig = new Rig(r1StateV2: true);
        rig.Json("line/pallets", Pallets);
        rig.Json("line/alarm", Alarms(acknowledged: true));

        rig.Source.SetConnection(ConnectionState.Disconnected);
        Assert.Equal("교체용 빈 팔레트 미확인", rig.Main.SpareText);
        Assert.False(Card(rig).IsAcknowledged);

        rig.Source.SetConnection(ConnectionState.Connected);                             // 다시 붙었지만 아직 재수신 전
        Assert.Equal("교체용 빈 팔레트 미확인", rig.Main.SpareText);
        Assert.False(Card(rig).IsAcknowledged);
    }

    [Fact]
    public void 재접속_뒤_유지_메시지를_다시_받으면_그_값으로_복원()
    {
        var rig = new Rig(r1StateV2: true);
        rig.Json("line/pallets", Pallets);
        rig.Json("line/alarm", Alarms(acknowledged: true));
        rig.Source.SetConnection(ConnectionState.Disconnected);

        // 재접속: 유지 발행(retained) pallets·alarm이 line/link보다 먼저 올 수 있음 (R1 모름)
        rig.Source.SetConnection(ConnectionState.Connected);
        rig.Json("line/pallets", Pallets);
        rig.Json("line/alarm", Alarms(acknowledged: true));
        rig.Source.R1Link(true);
        Assert.Equal("교체용 빈 팔레트 2개", rig.Main.SpareText);
        Assert.True(Card(rig).IsAcknowledged);

        // R1 끊김 → 복귀 뒤 다시 받아도 복원
        rig.Source.R1Link(false);
        rig.Source.R1Link(true);
        Assert.Equal("교체용 빈 팔레트 미확인", rig.Main.SpareText);
        rig.Json("line/pallets", Pallets.Replace("\"spare\":2", "\"spare\":0"));
        rig.Json("line/alarm", Alarms(acknowledged: true));
        Assert.Equal("교체용 빈 팔레트 0개", rig.Main.SpareText);
        Assert.True(Card(rig).IsAcknowledged);
    }

    [Fact]
    public void R1_끊김_중에_받은_pallets와_alarm은_복원으로_치지_않음()
    {
        var rig = new Rig(r1StateV2: true);
        rig.Json("line/pallets", Pallets);
        rig.Json("line/alarm", Alarms(acknowledged: true));
        rig.Source.R1Link(false);

        rig.Json("line/pallets", Pallets);                                                // 끊김 중 받음
        rig.Json("line/alarm", Alarms(acknowledged: true));
        Assert.Equal("교체용 빈 팔레트 미확인", rig.Main.SpareText);
        Assert.False(Card(rig).IsAcknowledged);

        rig.Source.R1Link(true);                                                          // 복귀만으로는 복원 안 됨
        Assert.Equal("교체용 빈 팔레트 미확인", rig.Main.SpareText);
        Assert.False(Card(rig).IsAcknowledged);
    }

    [Fact]
    public void R1_끊김이면_스위치_꺼짐에서도_교체용_빈_팔레트는_미확인()
    {
        var rig = new Rig();                                                              // 1부: 스위치와 상관없이
        rig.Json("line/pallets", Pallets);
        Assert.Equal("교체용 빈 팔레트 2개", rig.Main.SpareText);
        rig.Source.R1Link(false);
        Assert.Equal("교체용 빈 팔레트 미확인", rig.Main.SpareText);
        rig.Json("line/alarm", Alarms(acknowledged: true));
        Assert.False(Card(rig).IsAcknowledged);                                           // 스위치 꺼짐은 원래 숨김
    }

    [Fact]
    public void R1_끊김이면_새_표시_전부_미확인_다시_붙어도_새_line_state_전까지_미확인()
    {
        var rig = new Rig(r1StateV2: true);
        var shell = rig.Shell();
        Line(Recovery.Replace("\"drainCompleted\":false", "\"drainCompleted\":true"), rig);
        Line(Storage.Replace("RUNNING", "IDLE").Replace("\"runHold\":false", "\"runHold\":true,\"runHoldReason\":\"예전 사유\",\"drainCompleted\":true"), rig);
        Assert.Equal("운전 보류 · 예전 사유", rig.Main.R1Status.Hold.Text);
        Assert.Equal("비우기 완료", shell.RunStateText);

        rig.Source.R1Link(false);                                                         // R1 끊김 (LWT)
        Assert.Equal("보류 상태 미확인", rig.Main.R1Status.Hold.Text);
        Assert.Equal(["저장 상태 미확인"], rig.Main.R1Status.Storage.Select(s => s.Text));
        Assert.False(rig.Main.R1Status.HasRecovery);
        Assert.Equal("정지 가능", shell.RunStateText);

        Line(HoldOn, rig);                                                                // 끊김 중 받은 상태는 받음으로 치지 않음
        rig.Source.R1Link(true);
        Assert.Equal("보류 상태 미확인", rig.Main.R1Status.Hold.Text);                  // 예전 값이 되살아나지 않음
        Line(HoldOff, rig);                                                               // 새 line/state
        Assert.Equal("보류 없음", rig.Main.R1Status.Hold.Text);
        Assert.Equal(["저장 상태 미확인"], rig.Main.R1Status.Storage.Select(s => s.Text));   // 새 상태엔 mesStorage 없음

        rig.Source.SetConnection(ConnectionState.Disconnected);                          // MQTT 끊김
        Assert.Equal("보류 상태 미확인", rig.Main.R1Status.Hold.Text);
        rig.Source.SetConnection(ConnectionState.Connected);
        rig.Source.R1Link(true);
        Assert.Equal("보류 상태 미확인", rig.Main.R1Status.Hold.Text);                  // 재접속 뒤 line/state 전
        Line(HoldOn, rig);
        Assert.StartsWith("새 로트의 장비 적용", rig.Main.R1Status.Hold.Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 운전_시작은_스위치_켬일_때만_보류면_잠기고_착수는_보류와_무관(bool v2)
    {
        // #87 점검: Line:R1StateV2 켬이면 runHold:true일 때 [운전] 잠금 (스위치 꺼짐은 예전 그대로). [착수]는 runHold와 무관
        var src = new StubSource();
        var ui = new ImmediateDispatcher();
        var store = new LineStore(src, ui);
        src.R1Link();
        var opts = Options.Create(new LineOptions { Mode = "fake", Operator = "테스트", R1StateV2 = v2 });
        var cmds = new CommandService(src, store, ui, opts);
        var lot = new StartLotService(src, store, cmds, ui, opts);
        var main = new MainViewModel(store, cmds, new FakeDialog(true), null, lot, opts);
        void Push(string json) => src.Push(WpfHmi.Core.Sources.Mqtt.LineMapper.Map("line/state", System.Text.Encoding.UTF8.GetBytes(json))!);

        Push(HoldOn);                                                                     // IDLE + nextLot + 보류 중
        var withHold = (main.StartRunCommand.CanExecute(null), main.StartLotCommand.CanExecute(null));
        Push(HoldOn.Replace("\"runHold\":true", "\"runHold\":false"));
        var noHold = (main.StartRunCommand.CanExecute(null), main.StartLotCommand.CanExecute(null));
        Push(HoldOn.Replace(",\"runHold\":true", ""));
        var missing = (main.StartRunCommand.CanExecute(null), main.StartLotCommand.CanExecute(null));
        // 스위치 켬이면 [착수]는 startLotAllowed로 판단 (B단계 일부) — 이 JSON에는 그 필드가 없어 잠금. runHold와는 여전히 무관.
        Assert.Equal((!v2, !v2), withHold);
        Assert.Equal((true, !v2), noHold);
        Assert.Equal(noHold, missing);                                                    // 누락 = 모름 → 막지 않음
    }

    // ===================== FakeLine 시험 선택 =====================

    private static List<LineMessage> Step(FakeLine line, double sec)
    {
        var all = new List<LineMessage>();
        for (var t = 0.0; t < sec; t += 0.1) all.AddRange(line.Step(0.1));
        return all;
    }

    [Fact]
    public void 가짜_라인_기본은_새_필드를_안_보냄()
    {
        var msgs = Step(new FakeLine(Pipe.Quiet()), 3);
        Assert.All(msgs.OfType<StateMessage>(), m => Assert.Null(m.Extras));
        Assert.NotNull(msgs.OfType<CountersMessage>().Last().Counters.OeePct);           // 가짜 라인은 KPI도 보냄 (기본)
    }

    [Fact]
    public void 가짜_라인_시험_선택이_R1_예시_값을_보낸다()
    {
        var o = Pipe.Quiet();
        o.R1RunHold = "on"; o.R1RestartRecovery = 1; o.R1MesStorage = "delayed"; o.R1DrainCompleted = true;
        o.R1Spare = "omit"; o.CountersKpi = false;
        var line = new FakeLine(o);
        var msgs = Step(line, 3);
        var x = msgs.OfType<StateMessage>().Last().Extras!;
        Assert.Equal((true, 1, 128, 1, true), (x.RunHold, x.RestartRecovery!.UnfinishedCount, x.MesStorage!.PendingCount, x.MesStorage.ConflictCount, x.MesStorage.Delayed));
        Assert.StartsWith("재시작 전 미완료 1건", x.RunHoldReason);
        Assert.False(x.DrainCompleted);                                                   // 운전 중
        var c = msgs.OfType<CountersMessage>().Last().Counters;
        Assert.Null(c.OeePct);
        Assert.NotNull(c.Input);
        Assert.Null(msgs.OfType<PalletsMessage>().First().Pallets.Spare);                // spare 생략

        line.Handle(new LineCommand("D1", DateTime.Now, "t", Cmds.Drain));
        var after = Step(line, 120);
        Assert.Equal(RunState.Idle, line.Run);
        Assert.True(after.OfType<StateMessage>().Last().Extras!.DrainCompleted);         // IDLE + drainCompleted
    }

    [Fact]
    public void 가짜_라인_알람_확인은_원인이_남으면_확인됨으로_목록에_둔다()
    {
        var o = Pipe.Quiet();
        o.R1AlarmAckKeeps = true;
        var line = new FakeLine(o);
        Step(line, 3);
        line.Inject("COMM_LOST");                                                         // 5 s 동안 원인이 남음
        var a = line.Alarms.Single(x => x.Code == "COMM_LOST");
        var msgs = line.Handle(new LineCommand("K1", DateTime.Now, "t", Cmds.AlarmAck, new Dictionary<string, string> { ["alarmId"] = a.AlarmId })).ToList();
        msgs.AddRange(Step(line, 1));
        Assert.Equal(AckStatus.Done, msgs.OfType<AckMessage>().Last().Ack.Status);       // 확인은 DONE
        Assert.True(line.Alarms.Single(x => x.AlarmId == a.AlarmId).Acknowledged);       // 목록에 남고 확인됨
        Assert.True(msgs.OfType<AlarmsMessage>().Last().Alarms.Single().Acknowledged);

        var normal = new FakeLine(Pipe.Quiet());                                          // 기본 = 지금처럼 거부
        Step(normal, 3);
        normal.Inject("COMM_LOST");
        var b = normal.Alarms.Single(x => x.Code == "COMM_LOST");
        normal.Handle(new LineCommand("K2", DateTime.Now, "t", Cmds.AlarmAck, new Dictionary<string, string> { ["alarmId"] = b.AlarmId }));
        Assert.Equal(AckStatus.Err, Step(normal, 1).OfType<AckMessage>().Last().Ack.Status);
    }
}
