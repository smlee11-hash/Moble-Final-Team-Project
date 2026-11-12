namespace WpfHmi.Core.Models;

/// <summary>수동 점검 동작 하나 (MANUAL 명령의 device·action). value가 필요한 동작은 NeedsValue.</summary>
public sealed record ManualAction(string Device, string Action, string Label, bool NeedsValue = false);

/// <summary>
/// 수동 동작 목록 — 데이터목록 초안 2절 MANUAL 표 기준. TODO(R1): 신호표의 장치 명령과 1:1로 맞는지 확인.
/// </summary>
public static class ManualActions
{
    public static IReadOnlyList<ManualAction> All { get; } =
    [
        new("feeder", "push", "밀대 전진"),
        new("feeder", "retract", "밀대 복귀"),
        new("feeder", "feed", "한 장 공급 (FEED)"),
        new("mainbelt", "run", "주 벨트 운전"),
        new("mainbelt", "stop", "주 벨트 정지"),
        new("mainbelt", "speed", "벨트 속도 바꾸기", NeedsValue: true),
        new("gate", "open", "게이트 열기"),
        new("gate", "close", "게이트 닫기"),
        new("auxbelt", "toMark", "보조 벨트 → 마킹 위치"),
        new("auxbelt", "toBin", "보조 벨트 → 수거함"),
        new("robot", "home", "대기 자세로"),
        new("robot", "gripper", "그리퍼 열기/닫기"),
        new("robot", "movePose", "자세 이동", NeedsValue: true),
        new("plotter", "home", "원점 잡기"),
        new("plotter", "park", "대기 위치"),
        new("plotter", "pen", "펜 올림/내림"),
        new("plotter", "testDot", "시험 점 찍기"),
        new("agv", "swapA", "도크 A 교환"),
        new("agv", "swapB", "도크 B 교환"),
        new("cam1", "snapTest", "한 장 찍어 판정해 보기 (CAM1)"),
    ];

    public static string Label(string? device, string? action)
        => All.FirstOrDefault(a => a.Device == device && a.Action == action)?.Label ?? $"{device} · {action}";
}
