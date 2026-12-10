using CommunityToolkit.Mvvm.ComponentModel;
using WpfHmi.Core.Models;
using WpfHmi.Core.Store;

namespace WpfHmi.App.ViewModels;

/// <summary>지표 칸 하나 (투입·OK·NG …).</summary>
public sealed partial class KpiTile(string label, string unit = "") : ObservableObject
{
    public string Label { get; } = label;
    public string Unit { get; } = unit;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShownUnit))]
    private string _value = "-";

    /// <summary>값이 미확인이면 단위를 숨김 ("미확인 %"가 되지 않게).</summary>
    public string ShownUnit => Value == DisplayText.UnknownText ? "" : Unit;
    [ObservableProperty] private Tone _tone = Tone.Neutral;
}

/// <summary>웨이퍼 맵 다이 한 칸. Row·Col: D1 왼쪽 위 → D2 오른쪽 위 → D3 오른쪽 아래 → D4 왼쪽 아래.</summary>
/// <param name="DotX">불량 위치 점 (칸 안 0~100, 없으면 null).</param>
public sealed record DieCell(string Name, string StateText, Tone Tone, int Row, int Col, double? DotX = null, double? DotY = null)
{
    /// <summary>
    /// 불량 위치(mm) → 칸 안 좌표. 칸 하나 = 실제 다이 한 개(8.5 mm, 스티커 v0.2 — <see cref="StickerGeometry"/>).
    /// 스티커 중심 기준, x 오른쪽 +, y 위쪽 +. 다이 밖(간격·테두리) 값은 칸 끝으로.
    /// TODO(R3): 검사 서비스가 보내는 위치 기준(원점·방향·단위)을 합의하면 여기만 고친다.
    /// </summary>
    public bool HasDot => DotX is not null;
    public double DotLeft => (DotX ?? 0) - 13;   // 점 지름 26 (캔버스 100 기준)
    public double DotTop => (DotY ?? 0) - 13;

    public static (double X, double Y)? ToCell(int row, int col, double? xMm, double? yMm)
    {
        if (xMm is not double x || yMm is not double y) return null;
        const double half = StickerGeometry.DieMm / 2;
        var left = (col == 0 ? -StickerGeometry.DieCenterMm : StickerGeometry.DieCenterMm) - half;
        var top = (row == 0 ? StickerGeometry.DieCenterMm : -StickerGeometry.DieCenterMm) + half;
        return (Math.Clamp((x - left) / StickerGeometry.DieMm, 0, 1) * 100,
                Math.Clamp((top - y) / StickerGeometry.DieMm, 0, 1) * 100);
    }

    public static IReadOnlyList<DieCell> From(InspectionRecord? r)
    {
        (int, int) Pos(string n) => n switch { "D1" => (0, 0), "D2" => (0, 1), "D3" => (1, 1), _ => (1, 0) };
        // 화면 칸 순서(UniformGrid): 왼쪽 위 D1, 오른쪽 위 D2, 왼쪽 아래 D4, 오른쪽 아래 D3
        IEnumerable<DieCell> cells = r is null || r.Dies.Count == 0
            ? new[] { "D1", "D2", "D3", "D4" }.Select(n => new DieCell(n, r is null ? "" : "?", Tone.Neutral, Pos(n).Item1, Pos(n).Item2))
            : r.Dies.Select(d =>
            {
                var (row, col) = Pos(d.Name);
                var dot = d.State == DieState.Normal ? null : ToCell(row, col, d.XMm, d.YMm);
                return new DieCell(d.Name, EventText.Of(d.State), d.State == DieState.Normal ? Tone.Ok : Tone.Alarm, row, col, dot?.X, dot?.Y);
            });
        return cells.OrderBy(c => c.Row).ThenBy(c => c.Col).ToList();
    }
}

/// <summary>라인 상태도의 원판 동그라미 하나.</summary>
public sealed record DiscDot(int No, double X, double Y, InspectResult? Result)
{
    public string Label => $"{No:00}";
    /// <summary>마우스를 올리면: 번호 · 결과 (line/discs의 result 생략 = 결과 미정).</summary>
    public string Tip => $"#{No:00} · " + (Result is { } r ? EventText.Of(r) : "결과 미정");
}

/// <summary>팔레트 칸 하나 (상태도). 번호가 없는 칸 = R1이 확인한 적재 번호 없음.</summary>
/// <param name="Unknown">H-020-R7-1: CAM3 칸 점유 미확인 (빈 칸과 구분, "?" 표시).</param>
/// <param name="TipText">칸 설명 (slotStates가 있을 때). 없으면 예전 번호 기준 설명.</param>
/// <param name="RefreshPending">정상 이송 중 새 실측을 기다리는 칸.</param>
public sealed record SlotCell(string Text, bool Filled, double X, double Y, bool Unknown = false, string? TipText = null,
    bool RefreshPending = false)
{
    public string Tip => TipText ?? (Filled ? $"#{Text} 적재" : "확인된 번호 없음");
}

/// <summary>
/// 상태도 좌표 (캔버스 940 × 290). 원판 위치 → 좌표만 여기서 정한다. LineDiagram.xaml의 도형 위치와 맞춘다.
/// </summary>
public static class DiagramLayout
{
    public const double Width = 940, Height = 290;
    public const double BeltY = 100, AuxY = 232;
    public const double BeltStartX = 118, GateWaitX = 636, GateX = 658, StationX = 790;
    public const double AuxStartX = 740, AuxEndX = 290;
    public const double RobotX = 880, RobotY = 74;
    public const double SlotX = 760, SlotPitch = 42, SlotAY = 168, SlotBY = 242;

    public static (double X, double Y) Of(DiscPosition d) => d.Location switch
    {
        DiscLocation.MainBelt => (BeltStartX + d.Pos * (GateWaitX - BeltStartX), BeltY),
        DiscLocation.Gate => (GateWaitX, BeltY),
        DiscLocation.InFlight => (GateX + 18 + d.Pos * (StationX - GateX - 18), BeltY),
        DiscLocation.Station => (StationX, BeltY),
        DiscLocation.Robot => (RobotX, RobotY),
        DiscLocation.AuxBelt => (AuxStartX - d.Pos * (AuxStartX - AuxEndX), AuxY),
        _ => (0, 0),
    };
}
