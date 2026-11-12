namespace WpfHmi.Core.Models;

/// <summary>공정 흐름 띠의 칸 하나 (모든 화면 위에 고정).</summary>
/// <param name="Key">데이터 연결용 이름. TODO(R1): line/equip/{설비} 이름 확정 후 맞춤.</param>
/// <param name="Name">화면 이름.</param>
/// <param name="ArrowBefore">앞 칸과의 사이에 ▶ 표시 (OK/NG 갈림길은 화살표 없음).</param>
public sealed record FlowStation(string Key, string Name, bool ArrowBefore);

/// <summary>원판 한 장의 길(v03_2 그림) 순서. 화면 공정 흐름 띠의 기준.</summary>
public static class LineFlow
{
    public static IReadOnlyList<FlowStation> Stations { get; } =
    [
        new("feeder", "공급", false),
        new("cam1", "CAM1 검사", true),
        new("gate", "게이트", true),
        new("station", "받침", true),
        new("robot", "로봇", true),
        new("pallets", "OK · 팔레트", true),
        new("marking", "NG · 마킹", false), // 로봇에서 갈라지는 두 번째 길
        new("bin", "수거함", true),
        new("agv", "AGV", true),
    ];
}
