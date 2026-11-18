using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Options;
using WpfHmi.App.Infrastructure;
using WpfHmi.Core.Mes;
using WpfHmi.Core.Models;
using WpfHmi.Core.Store;

namespace WpfHmi.App.ViewModels;

/// <summary>막대 하나 (OEE 3요소·불량 종류). Value / Max 비율로 그림.</summary>
public sealed record BarItem(string Label, string ValueText, double Value, double Max, Tone Tone, string Sub = "")
{
    public double Rest => Math.Max(0, Max - Value);
}

/// <summary>다이 위치별 불량 칸 (진할수록 많음).</summary>
public sealed record DieHeat(string Name, int Count, double Opacity, int Row, int Col)
{
    public bool Dark => Opacity > 0.55;   // 진한 칸은 흰 글자
}

/// <summary>5분 수율 막대 하나.</summary>
public sealed record YieldBar(string Time, double Pct, int Count, double Height, Tone Tone)
{
    public string PctText => $"{Pct:0}";
    public string Tip => $"{Time} 부터 5분 · 판정 {Count}장 · 수율 {Pct:0.0} %";
}

/// <summary>설비 상태 시간 한 줄 (가동·대기·고장 비율).</summary>
public sealed record EquipRow(string Name, double Run, double Idle, double Down)
{
    public string Tip => $"가동 {Fmt(Run)} · 대기 {Fmt(Idle)} · 고장·알람 {Fmt(Down)}";
    private static string Fmt(double s) => s >= 60 ? $"{(int)(s / 60)}분 {(int)(s % 60):00}초" : $"{s:0}초";
}

/// <summary>⑤ 통계·OEE: OEE 3요소 · 불량 종류 · 다이 위치별 · 5분 수율 · 설비 상태 시간 · 자동 보류 이력. 값은 MES(GET /kpi).</summary>
public sealed partial class StatsViewModel : PageViewModel
{
    private readonly IMesClient _mes;
    private readonly double _yieldWarn;
    private readonly DispatcherTimer _timer;

    public StatsViewModel(IMesClient mes, IOptions<UiOptions> ui) : base("통계·OEE")
    {
        _mes = mes;
        _yieldWarn = ui.Value.YieldWarnPct;
        // 화면을 보고 있는 동안 2초마다 새로 조회 (설비 상태 시간은 계속 흐르므로)
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _timer.Tick += (_, _) => _ = ReloadAsync();
    }

    protected override void OnSelectionChanged(bool selected)
    {
        if (selected) { _ = ReloadAsync(); _timer.Start(); }
        else _timer.Stop();
    }

    // ---------- 범위 ----------
    [ObservableProperty] private KpiRange _range = KpiRange.Lot;
    public bool IsLot { get => Range == KpiRange.Lot; set { if (value) Range = KpiRange.Lot; } }
    public bool IsToday { get => Range == KpiRange.Today; set { if (value) Range = KpiRange.Today; } }
    public bool IsAll { get => Range == KpiRange.All; set { if (value) Range = KpiRange.All; } }

    partial void OnRangeChanged(KpiRange value)
    {
        OnPropertyChanged(nameof(IsLot)); OnPropertyChanged(nameof(IsToday)); OnPropertyChanged(nameof(IsAll));
        _ = ReloadAsync();
    }

    // ---------- 카드 값 ----------
    [ObservableProperty] private string _oeeText = "-";
    [ObservableProperty] private IReadOnlyList<BarItem> _oeeParts = [];
    [ObservableProperty] private string _countText = "";
    [ObservableProperty] private string _defectTitle = "불량 종류";
    [ObservableProperty] private IReadOnlyList<BarItem> _defects = [];
    [ObservableProperty] private IReadOnlyList<DieHeat> _dies = [];
    [ObservableProperty] private string _dieNote = "";
    [ObservableProperty] private IReadOnlyList<YieldBar> _yieldBars = [];
    [ObservableProperty] private string _yieldNote = "";
    [ObservableProperty] private IReadOnlyList<EquipRow> _equipRows = [];
    [ObservableProperty] private string _equipTitle = "설비 상태 시간";
    [ObservableProperty] private IReadOnlyList<string> _spcLines = [];

    public const double YieldBarMax = 120;   // 막대 최대 높이 (px)

    public Task ReloadAsync() => TryMesAsync(async () => Show(await _mes.GetKpiAsync(Range)));

    public void Show(KpiReport r)
    {
        OeeText = $"{r.OeePct:0}";
        OeeParts =
        [
            new("가용률 (멈추지 않은 시간)", $"{r.AvailPct:0}", r.AvailPct, 100, Tone.Neutral),
            new("성능 (목표 속도 대비)", $"{r.PerfPct:0}", r.PerfPct, 100, Tone.Neutral),
            new("품질 (판정 가능 비율)", $"{r.QualPct:0}", r.QualPct, 100, Tone.Neutral),
        ];
        CountText = $"판정 {r.Inspected}장 · OK {r.Ok} · NG {r.Ng} · 판정 불가 {r.Unknown}";

        // 불량 종류 (많은 순). 기타는 회색
        var total = r.Defects.Sum(d => d.Count);
        var max = Math.Max(1, r.Defects.Select(d => d.Count).DefaultIfEmpty(0).Max());
        DefectTitle = $"불량 종류 (많은 순, 다이 {total}개)";
        Defects = r.Defects.Select(d => new BarItem(EventText.Of(d.Kind), d.Count.ToString(), d.Count, max,
            d.Kind == DieState.Other ? Tone.Neutral : Tone.Alarm)).ToList();

        // 다이 위치별
        var dmax = Math.Max(1, r.DefectsByDie.Values.DefaultIfEmpty(0).Max());
        (int, int) Pos(string n) => n switch { "D1" => (0, 0), "D2" => (0, 1), "D3" => (1, 1), _ => (1, 0) };
        Dies = r.DefectsByDie
            .Select(kv => new DieHeat(kv.Key, kv.Value, kv.Value == 0 ? 0.06 : 0.18 + 0.82 * kv.Value / dmax, Pos(kv.Key).Item1, Pos(kv.Key).Item2))
            .OrderBy(d => d.Row).ThenBy(d => d.Col).ToList();
        var top = r.DefectsByDie.OrderByDescending(kv => kv.Value).FirstOrDefault();
        DieNote = total == 0 ? "아직 불량 다이 없음"
            : top.Value * 100 / Math.Max(1, total) >= 40 && top.Value >= 3
                ? $"{top.Key}에 몰림 ({top.Value}개, {100.0 * top.Value / total:0} %) → 같은 위치 3연속이면 SPC 경고"
                : "위치별로 고르게 나뉨";

        // 5분 수율 (최근 12칸)
        YieldBars = r.Yield5Min.TakeLast(12)
            .Select(b => new YieldBar($"{b.Start:HH:mm}", b.YieldPct, b.Inspected, Math.Max(2, b.YieldPct / 100 * YieldBarMax),
                b.YieldPct < _yieldWarn ? Tone.Alarm : Tone.Neutral)).ToList();
        YieldNote = $"빨강 = {_yieldWarn:0} % 미만 (임시 기준, 설정 Ui:YieldWarnPct)";

        // 설비 상태 시간
        EquipTitle = $"설비 상태 시간 ({r.EquipWindowSec / 60:0}분)";
        EquipRows = r.EquipTimes.Select(e => new EquipRow(e.Name, e.RunSec, e.IdleSec, e.DownSec)).ToList();

        // 자동 보류(SPC)
        SpcLines = r.Spc.Count == 0 ? ["아직 없음"]
            : r.Spc.Select(s => $"{s.At:HH:mm:ss}  {s.Text}  → " + (s.DurationSec is double d ? $"{d:0} s 뒤 해제" : "(걸려 있음)")).ToList();
    }

    public string SpcRule => "가짜 라인: 같은 다이 위치 불량 3연속이면 ▲ 경고 (운전 계속). 공급 보류로 할지는 TODO(R1·R6)";
    public string WebNote => "자세한 분석·엑셀은 Flask 관리 웹(R6)";
}
