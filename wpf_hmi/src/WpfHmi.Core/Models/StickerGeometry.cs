namespace WpfHmi.Core.Models;

/// <summary>
/// 웨이퍼 모형 스티커 v0.2 치수 (기획/검사대상_웨이퍼시편/wafer_v02.py, 웨이퍼모형_구성도_v0.2.png).
/// 스티커 25 × 25 mm, 다이 2×2 · 한 변 8.5 mm · 간격 2 mm. 다이 중심 = 스티커 중심에서 ±5.25 mm.
/// 좌표: 스티커 중심 원점, x 오른쪽 +, y 위쪽 + (스크립트와 같음).
/// TODO(R3): 검사 서비스가 보내는 불량 위치의 원점·방향·단위를 합의하면 다시 확인.
/// </summary>
public static class StickerGeometry
{
    public const double StickerMm = 25.0;
    public const double DieMm = 8.5;
    public const double DieGapMm = 2.0;

    /// <summary>스티커 중심에서 다이 중심까지 (x, y 각각) = (8.5 + 2) / 2.</summary>
    public const double DieCenterMm = (DieMm + DieGapMm) / 2;

    /// <summary>다이 안쪽 가장자리(중심 쪽)까지 거리 = 1.0 mm.</summary>
    public const double DieInnerMm = DieCenterMm - DieMm / 2;

    /// <summary>다이 바깥 가장자리까지 거리 = 9.5 mm.</summary>
    public const double DieOuterMm = DieCenterMm + DieMm / 2;

    /// <summary>다이 이름 → 부호 (D1 왼쪽 위, D2 오른쪽 위, D3 오른쪽 아래, D4 왼쪽 아래).</summary>
    public static (int Sx, int Sy) Sign(string die) => die switch
    {
        "D1" => (-1, 1),
        "D2" => (1, 1),
        "D3" => (1, -1),
        _ => (-1, -1),
    };
}
