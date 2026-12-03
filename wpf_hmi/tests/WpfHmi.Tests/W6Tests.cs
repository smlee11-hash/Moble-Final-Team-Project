using WpfHmi.App.ViewModels;
using WpfHmi.Core.Fake;
using WpfHmi.Core.Mes;
using WpfHmi.Core.Models;

namespace WpfHmi.Tests;

public class FakeKpiTests
{
    [Fact]
    public async Task 통계_숫자는_서로_맞는다()
    {
        var src = new StubSource();
        var mes = new FakeMesClient(src);
        var o = Pipe.Quiet();
        o.ProbOk = 0.5; o.ProbNg = 0.4;
        Pipe.Run(new FakeLine(o), src, 400);

        var k = await mes.GetKpiAsync();
        Assert.True(k.Inspected > 10);
        Assert.Equal(k.Inspected, k.Ok + k.Ng + k.Unknown);
        Assert.Equal(k.Defects.Sum(d => d.Count), k.DefectsByDie.Values.Sum());
        Assert.True(k.Defects.Sum(d => d.Count) >= k.Ng);                 // NG 원판마다 불량 다이 1개 이상
        Assert.Equal(k.Defects.OrderByDescending(d => d.Count).Select(d => d.Count), k.Defects.Select(d => d.Count));   // 많은 순
        Assert.Equal(k.Inspected, k.YieldBuckets.Sum(b => b.Inspected));
        Assert.Null(k.Extra);                                             // 가짜 MES는 추가 지표 없음
        Assert.True(k.OeePct > 0);
        Assert.Equal(4, k.EquipTimes.Count);
    }

    [Fact]
    public async Task 설비_상태_시간은_가동_대기_고장으로_나뉜다()
    {
        var now = new DateTime(2026, 11, 12, 10, 0, 0);
        var src = new StubSource();
        var mes = new FakeMesClient(src, clock: () => now);
        src.Push(new EquipMessage(new EquipStatus("robot", EquipState.Run, "적재")));
        now = now.AddSeconds(60);
        src.Push(new EquipMessage(new EquipStatus("robot", EquipState.Down, "■ 집기 실패")));
        now = now.AddSeconds(30);
        src.Push(new EquipMessage(new EquipStatus("robot", EquipState.Idle, "대기")));
        now = now.AddSeconds(30);

        var robot = (await mes.GetKpiAsync()).EquipTimes.Single(e => e.Key == "robot");
        Assert.Equal(60, robot.RunSec, 1);
        Assert.Equal(30, robot.DownSec, 1);
        Assert.Equal(30, robot.IdleSec, 1);

        now = now.AddMinutes(20);    // 15분 창 밖으로 밀리면 지금 상태(대기)만
        robot = (await mes.GetKpiAsync()).EquipTimes.Single(e => e.Key == "robot");
        Assert.Equal(0, robot.RunSec, 1);
        Assert.Equal(FakeMesClient.EquipWindowSec, robot.IdleSec, 1);
    }

    [Fact]
    public async Task SPC_경고는_해제까지_걸린_시간이_남는다()
    {
        var now = new DateTime(2026, 11, 12, 10, 0, 0);
        var src = new StubSource();
        var mes = new FakeMesClient(src, clock: () => now);
        var spc = new ActiveAlarm("s1", "SPC_ALARM", AlarmLevel.Warn, now, "같은 다이 위치 불량 연속", "D2 위치 불량 3연속 (#03·#05·#07)", null, "-");
        src.Push(new AlarmsMessage([spc]));
        Assert.Null((await mes.GetKpiAsync()).Spc.Single().DurationSec);
        now = now.AddSeconds(32);
        src.Push(new AlarmsMessage([]));
        var rec = (await mes.GetKpiAsync()).Spc.Single();
        Assert.Equal(32, rec.DurationSec!.Value, 1);
        Assert.Contains("D2", rec.Text);
    }

    [Fact]
    public async Task 이번_로트는_지금_로트_원판만()
    {
        var src = new StubSource();
        var mes = new FakeMesClient(src);
        var t = DateTime.Today.AddHours(9);
        void Disc(int no, string lot)
        {
            src.Push(new StateMessage(new LineStateInfo(RunState.Running, ControlMode.Auto, "R", 1, lot, 0)));
            src.Push(new EventMessage(new LineEvent(no * 10, t, "DISC_FED", no)));
            var insp = new InspectionRecord(no, t, InspectResult.Ok, [new("D1", DieState.Normal)], 0, 100);
            src.Push(new EventMessage(new LineEvent(no * 10 + 1, t, "INSPECTED", no, insp)));
        }
        Disc(1, "L-A");
        Disc(2, "L-B");
        Disc(3, "L-B");
        var k = await mes.GetKpiAsync();                 // 이번 로트 = 지금 로트 L-B
        Assert.Equal(2, k.Inspected);
        Assert.Equal("L-B", k.Lot!.LotNo);
        Assert.True(k.Lot.Running);

        var lots = await mes.GetLotsAsync();             // 진행 중이 위
        Assert.Equal(["L-B", "L-A"], lots.Select(l => l.LotNo));
        Assert.False(lots[1].Running);
        Assert.Equal(1, (await mes.GetKpiAsync("L-A")).Inspected);   // 지난 로트
    }
}

public class StatsViewModelTests
{
    private static KpiReport Sample() => new(null, 20, 15, 4, 1, 71, 92, 81, 95,
        [new(DieState.Open, 5), new(DieState.Bridge, 3), new(DieState.MissingPad, 2), new(DieState.Other, 1)],
        new Dictionary<string, int> { ["D1"] = 2, ["D2"] = 6, ["D3"] = 1, ["D4"] = 2 },
        [new(DateTime.Today.AddHours(9).AddMinutes(45), 7, 6, 86), new(DateTime.Today.AddHours(9).AddMinutes(55), 11, 7, 64)], 300,
        [new("feeder", "공급", 600, 240, 60)], 900, false,
        [new(DateTime.Today.AddHours(9).AddMinutes(58).AddSeconds(40), "D2 3연속 (#03·#05·#07)", 32), new(DateTime.Today.AddHours(10), "D1 3연속", null)]);

    [Fact]
    public void 화면설계처럼_OEE와_불량_종류가_나온다()
    {
        var rig = new Rig();
        rig.Stats.Show(Sample());
        Assert.Equal("71", rig.Stats.OeeText);
        Assert.Equal(["92 %", "81 %", "95 %"], rig.Stats.OeeParts.Select(p => p.ValueText));
        Assert.Equal("불량 종류 (많은 순, 다이 11개)", rig.Stats.DefectTitle);
        Assert.Equal(["끊김", "브리지", "패드누락", "기타"], rig.Stats.Defects.Select(d => d.Label));
        Assert.Equal(Tone.Neutral, rig.Stats.Defects[^1].Tone);   // 기타는 회색
        Assert.Equal("판정 20장 · OK 15 · NG 4 · 판정 불가 1", rig.Stats.CountText);
    }

    [Fact]
    public void 다이_위치는_몰린_곳이_진하고_설명이_붙는다()
    {
        var rig = new Rig();
        rig.Stats.Show(Sample());
        Assert.Equal(["D1", "D2", "D4", "D3"], rig.Stats.Dies.Select(d => d.Name));
        var d2 = rig.Stats.Dies.Single(d => d.Name == "D2");
        Assert.Equal(1.0, d2.Opacity, 2);
        Assert.True(d2.Dark);
        Assert.StartsWith("D2에 몰림 (6개, 55 %)", rig.Stats.DieNote);
    }

    [Fact]
    public void 수율이_기준보다_낮은_구간은_빨강()
    {
        var rig = new Rig();
        rig.Stats.Show(Sample());
        Assert.Equal(["09:45", "09:55"], rig.Stats.YieldBars.Select(b => b.Time));
        Assert.Equal(Tone.Neutral, rig.Stats.YieldBars[0].Tone);
        Assert.Equal(Tone.Alarm, rig.Stats.YieldBars[1].Tone);     // 64 % < 70 %
        Assert.Equal(64.0 / 100 * StatsViewModel.YieldBarMax, rig.Stats.YieldBars[1].Height, 1);
    }

    [Fact]
    public void 설비_시간과_SPC_이력()
    {
        var rig = new Rig();
        rig.Stats.Show(Sample());
        Assert.Equal("설비 상태 시간 (최근 15분)", rig.Stats.EquipTitle);
        Assert.Equal("가동 10분 00초 · 대기 4분 00초 · 고장·알람 1분 00초", rig.Stats.EquipRows.Single().Tip);
        Assert.Equal("09:58:40  D2 3연속 (#03·#05·#07)  → 32 s 뒤 해제", rig.Stats.SpcLines[0]);
        Assert.EndsWith("(걸려 있음)", rig.Stats.SpcLines[1]);
    }

    [Fact]
    public async Task 범위_버튼과_실제_조회()
    {
        var rig = new Rig();
        Pipe.Run(new FakeLine(Pipe.Quiet()), rig.Source, 120);
        Assert.True(rig.Stats.IsCurrentLot);
        await rig.Stats.ReloadAsync();
        Assert.StartsWith("판정 ", rig.Stats.CountText);
        Assert.NotEqual("-", rig.Stats.OeeText);
        Assert.Contains("진행 중", rig.Stats.LotText);
        Assert.Equal(["수율", "UPH · MTTR · 마킹 정확도"], rig.Stats.Metrics.Select(m => m.Label));   // 가짜 MES

        rig.Stats.IsPastLot = true;                       // 가짜 라인은 로트 하나 (진행 중) → 지난 로트 없음
        Assert.False(rig.Stats.IsCurrentLot);
        await rig.Stats.ReloadAsync(reloadLots: true);
        Assert.Empty(rig.Stats.PastLots);
        Assert.Equal("지난 로트 없음", rig.Stats.LotText);
    }

    [Fact]
    public void 로트_없음과_구간_제목()
    {
        var rig = new Rig();
        rig.Stats.Show(Sample());
        Assert.Equal("로트 없음 — 로트는 MES 웹에서 만듭니다", rig.Stats.LotText);
        Assert.Equal("구간별 수율 (5분 간격)", rig.Stats.YieldTitle);
        Assert.StartsWith("09:45 부터 5분", rig.Stats.YieldBars[0].Tip);
    }
}
