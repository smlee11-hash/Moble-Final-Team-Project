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

/// <summary>구간 수율 막대 하나. Min = 구간 길이 (분).</summary>
public sealed record YieldBar(string Time, double Pct, int Count, double Height, Tone Tone, int Min = 5)
{
    public string PctText => $"{Pct:0}";
    public string Tip => $"{Time} 부터 {Min}분 · 판정 {Count}장 · 수율 {Pct:0.0} %";
}

/// <summary>설비 상태 시간 한 줄 (가동·대기·고장 비율).</summary>
public sealed record EquipRow(string Name, double Run, double Idle, double Down)
{
    public string Tip => $"가동 {Fmt(Run)} · 대기 {Fmt(Idle)} · 고장·알람 {Fmt(Down)}";
    /// <summary>가동 비율 (MES 웹 대시보드 "n% 가동"과 같은 값).</summary>
    public string RunPctText => Run + Idle + Down <= 0 ? "-" : $"{100 * Run / (Run + Idle + Down):0} %";
    private static string Fmt(double s) => s >= 60 ? $"{(int)(s / 60)}분 {(int)(s % 60):00}초" : $"{s:0}초";
}

/// <summary>지표 칸 하나 (수율·UPH·MTTR …). 값이 없으면 "–".</summary>
public sealed record MetricItem(string Label, string Value, string Sub = "");

/// <summary>지난 로트 고르기 한 줄.</summary>
public sealed record LotChoice(LotSummary Lot)
{
    public string Text => $"{Lot.LotNo} · {Lot.Recipe} · {StatsViewModel.Period(Lot)} · 검사 {Lot.Inspected}장";
}

/// <summary>
/// ⑤ 통계·OEE: 로트 하나(이번 로트 / 지난 로트)의 OEE 3요소 · 지표(수율·UPH·택트·MTTR·MTBF·마킹·노치) · 불량 종류 ·
/// 다이 위치별 · 구간 수율 · 설비 상태 시간 · 자동 보류(SPC). 값은 MES (진짜: GET /api/kpi?lot=, 계산은 MES).
/// </summary>
public sealed partial class StatsViewModel : PageViewModel
{
    private readonly IMesClient _mes;
    private readonly double _yieldWarn;
    private readonly DispatcherTimer _timer;

    public StatsViewModel(IMesClient mes, IOptions<UiOptions> ui) : base("통계·OEE")
    {
        _mes = mes;
        _yieldWarn = ui.Value.YieldWarnPct;
        // 이번 로트를 보고 있는 동안 2초마다 새로 조회 (설비 상태 시간은 계속 흐르므로). 지난 로트는 바뀌지 않아 안 함
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _timer.Tick += (_, _) => { if (IsCurrentLot) _ = ReloadAsync(); };
    }

    protected override void OnSelectionChanged(bool selected)
    {
        if (selected) { _ = ReloadAsync(reloadLots: true); _timer.Start(); }
        else _timer.Stop();
    }

    // ---------- 범위: 이번 로트 / 지난 로트 ----------
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCurrentLot))]
    private bool _isPastLot;

    public bool IsCurrentLot { get => !IsPastLot; set { if (value) IsPastLot = false; } }

    partial void OnIsPastLotChanged(bool value) => _ = ReloadAsync(reloadLots: value);

    /// <summary>지난 로트 목록 (진행 중 로트는 뺌, 최근이 위).</summary>
    [ObservableProperty] private IReadOnlyList<LotChoice> _pastLots = [];

    [ObservableProperty] private LotChoice? _selectedPastLot;

    partial void OnSelectedPastLotChanged(LotChoice? value) { if (!_holdSelect && IsPastLot && value is not null) _ = ReloadAsync(); }

    // ---------- 카드 값 ----------
    [ObservableProperty] private string _lotText = "";
    [ObservableProperty] private string _oeeText = "-";

    /// <summary>OEE 큰 숫자 옆 단위: 값이 있으면 "%", 없으면 "데이터 없음" (W8).</summary>
    [ObservableProperty] private string _oeeUnit = "%";

    /// <summary>설비 상태 시간이 모두 0·없음이면 "— 데이터 없음 …", 아니면 빈 문자열 (W8).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEquipNote))]
    private string _equipNote = "";
    public bool HasEquipNote => EquipNote.Length > 0;

    public const string NoDataMark = "—";
    public const string NoDataText = "데이터 없음";
    [ObservableProperty] private IReadOnlyList<BarItem> _oeeParts = [];
    [ObservableProperty] private string _oeeNote = "";
    [ObservableProperty] private string _countText = "";
    [ObservableProperty] private IReadOnlyList<MetricItem> _metrics = [];
    [ObservableProperty] private string _defectTitle = "불량 종류";
    [ObservableProperty] private IReadOnlyList<BarItem> _defects = [];
    [ObservableProperty] private IReadOnlyList<DieHeat> _dies = [];
    [ObservableProperty] private string _dieNote = "";
    [ObservableProperty] private string _yieldTitle = "구간별 수율";
    [ObservableProperty] private IReadOnlyList<YieldBar> _yieldBars = [];
    [ObservableProperty] private string _yieldNote = "";
    [ObservableProperty] private IReadOnlyList<EquipRow> _equipRows = [];
    [ObservableProperty] private string _equipTitle = "설비 상태 시간";
    [ObservableProperty] private IReadOnlyList<string> _spcLines = [];
    [ObservableProperty] private string _spcRule = "";

    public const double YieldBarMax = 120;   // 막대 최대 높이 (px)

    public Task ReloadAsync() => ReloadAsync(false);

    /// <summary>reloadLots = 지난 로트 목록도 새로 (화면 열 때·지난 로트로 바꿀 때).</summary>
    public Task ReloadAsync(bool reloadLots) => TryMesAsync(async () =>
    {
        if (!IsPastLot)
        {
            Show(await _mes.GetKpiAsync());
            return;
        }
        if (reloadLots || PastLots.Count == 0)
        {
            var keep = SelectedPastLot?.Lot.Key;
            PastLots = (await _mes.GetLotsAsync()).Where(l => !l.Running).Select(l => new LotChoice(l)).ToList();
            // 고른 로트를 다시 고름 (없으면 가장 최근 지난 로트) — 이 대입이 다시 조회하지 않게 아래에서 직접 조회
            _holdSelect = true;
            SelectedPastLot = PastLots.FirstOrDefault(c => c.Lot.Key == keep) ?? PastLots.FirstOrDefault();
            _holdSelect = false;
        }
        if (SelectedPastLot is null) { ShowEmpty("지난 로트 없음"); return; }
        Show(await _mes.GetKpiAsync(SelectedPastLot.Lot.Key));
    });

    private bool _holdSelect;

    private void ShowEmpty(string text)
    {
        LotText = text;
        Show(new KpiReport(null, 0, 0, 0, 0, null, null, null, null, [], new Dictionary<string, int>(), [], 300, [], 0, true, []), keepLotText: true);
    }

    public void Show(KpiReport r) => Show(r, keepLotText: false);

    private void Show(KpiReport r, bool keepLotText)
    {
        if (!keepLotText)
            LotText = r.Lot is not { } lot ? "로트 없음 — 로트는 MES 웹에서 만듭니다"
                : $"로트 {lot.LotNo} · {lot.Recipe} · {Period(lot)}"
                  + (!IsPastLot && !lot.Running ? " · 진행 중인 로트가 없어 가장 최근 로트" : "");

        // W8: 값이 없으면 0 %가 아니라 "— 데이터 없음"
        OeeText = r.OeePct is double oee ? $"{oee:0}" : NoDataMark;
        OeeUnit = r.OeePct is null ? NoDataText : "%";
        static BarItem Part(string label, double? v)
            => new(label, v is double x ? $"{x:0} %" : NoDataMark + " " + NoDataText, v ?? 0, 100, Tone.Neutral);
        OeeParts =
        [
            Part("가용률 (멈추지 않은 시간)", r.AvailPct),
            Part("성능 (목표 속도 대비)", r.PerfPct),
            Part("품질 (판정 가능 비율)", r.QualPct),
        ];
        OeeNote = r.Extra is { } ox
            ? $"MES 계산 · 가용률 기준: {ox.OeeBasis ?? "-"}" + (ox.IdealCycleSec is double ic ? $" · 이상 사이클 {ic:0.#} s (레시피)" : "")
            : "계산 주체(라인 컨트롤러 / MES)는 TODO(R1·R6)";
        CountText = $"판정 {r.Inspected}장 · OK {r.Ok} · NG {r.Ng} · 판정 불가 {r.Unknown}";
        Metrics = MetricsOf(r);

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

        // 구간 수율 (최근 12칸)
        var min = Math.Max(1, (int)Math.Round(r.BucketSec / 60));
        YieldTitle = $"구간별 수율 ({min}분 간격)";
        YieldBars = r.YieldBuckets.TakeLast(12)
            .Select(b => new YieldBar($"{b.Start:HH:mm}", b.YieldPct, b.Inspected, Math.Max(2, b.YieldPct / 100 * YieldBarMax),
                b.YieldPct < _yieldWarn ? Tone.Alarm : Tone.Neutral, min)).ToList();
        YieldNote = (r.YieldBuckets.Count == 0 ? "아직 판정한 원판 없음 · " : "")
            + $"빨강 = {_yieldWarn:0} % 미만 (임시 기준, 설정 Ui:YieldWarnPct)";

        // 설비 상태 시간
        EquipTitle = r.EquipWholeLot ? $"설비 상태 시간 (로트 전체 {Dur(r.EquipWindowSec)})" : $"설비 상태 시간 (최근 {r.EquipWindowSec / 60:0}분)";
        EquipRows = r.EquipTimes.Select(e => new EquipRow(e.Name, e.RunSec, e.IdleSec, e.DownSec)).ToList();
        EquipNote = EquipRows.All(e => e.Run + e.Idle + e.Down <= 0) ? NoDataMark + " " + NoDataText + " (설비 상태 기록 없음)" : "";

        // 자동 보류(SPC)
        SpcLines = r.Spc.Count == 0 ? ["아직 없음"]
            : r.Spc.Select(s => $"{s.At:HH:mm:ss}  {s.Text}  → " + (s.DurationSec is double d ? $"{d:0} s 뒤 해제" : "(걸려 있음)")).ToList();
        SpcRule = r.Extra is { } x
            ? $"SPC 경고 {x.SpcWarns}회 · 같은 다이 위치 3연속 NG면 경고만, 공급 계속 (11-17 결정). 보류·해제는 MES 웹"
            : "가짜 라인: 같은 다이 위치 불량 3연속이면 ▲ 경고 (운전 계속). 보류·해제는 MES 웹";
    }

    /// <summary>지표 칸 (W-8 4절 b·c·d). 가짜 MES는 수율만.</summary>
    private static IReadOnlyList<MetricItem> MetricsOf(KpiReport r)
    {
        if (r.Extra is not { } x)
            return
            [
                new("수율", r.Inspected == 0 ? "–" : $"{100.0 * r.Ok / r.Inspected:0.0} %", "OK ÷ 판정"),
                new("UPH · MTTR · 마킹 정확도", "–", "진짜 MES 연결 때 (Mes:Mode=http)"),
            ];
        string N(double? v, string f, string unit = "") => v is double d ? d.ToString(f) + unit : "–";
        return
        [
            new("수율", N(x.YieldRate * 100, "0.0", " %"), "OK ÷ 검사"),
            new("UPH", N(x.Uph, "0"), $"택트 {N(x.TaktSec, "0.0", " s")} · 리드 {N(x.LeadSec, "0.0", " s")}"),
            new("정지", $"{x.Stops}회", $"정지 시간 {Dur(x.DowntimeSec)}"),
            new("MTTR", Dur(x.MttrSec), "평균 복구 시간"),
            new("MTBF", Dur(x.MtbfSec), "평균 고장 간격"),
            new("마킹 점 다이 안", N(x.MarkInsideRate * 100, "0", " %"), $"확인 {x.MarkVerified}점 · 평균 오차 {N(x.MarkMeanErrMm, "0.00", " mm")}"),
            new("노치 평균 오차", N(x.NotchMeanDeg, "0.0", "°"), $"최대 {N(x.NotchMaxDeg, "0.0", "°")}"),
        ];
    }

    /// <summary>초 → "1분 5초" / "35초" (MES 웹과 같은 모양). 없으면 "–".</summary>
    public static string Dur(double? sec)
    {
        if (sec is not double s) return "–";
        var r = (int)Math.Round(s);
        return r >= 60 ? $"{r / 60}분 {r % 60}초" : $"{r}초";
    }

    /// <summary>로트 기간 글 ("진행 중 (13:58~)" / "끝남 (11-18 11:42~11:44)").</summary>
    public static string Period(LotSummary l)
        => l.Running ? $"진행 중 ({l.StartedAt:HH:mm}~)"
            : $"끝남 ({l.StartedAt:MM-dd HH:mm}~{(l.EndedAt is DateTime e ? e.ToString("HH:mm") : "")})";

    public string WebNote => "로트·레시피·보류는 MES 웹(R6) · 엑셀도 MES 웹";
}
