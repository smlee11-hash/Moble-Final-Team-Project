namespace WpfHmi.Core.Models;

/// <summary>수동 점검 동작 하나 (MANUAL 명령의 device·action). value가 필요한 동작은 NeedsValue.</summary>
public sealed record ManualAction(string Device, string Action, string Label, bool NeedsValue = false);

/// <summary>
/// 수동 동작 목록 — R1 #147(2cc299c) docs/협의/2026-11-24_수동점검/회신_R1_2026-12-07.md 표 + 팀장 결정(12-07).
/// 게이트 열기·닫기와 보조 벨트 toMark·toBin은 삭제 (R1이 거부). 보조 벨트 속도 없음.
/// 그리퍼(OPEN/CLOSED)·펜(UP/DOWN)은 목표값을 args.value로 명시. 자세 이동 value = R4 자세 ID.
/// 한 장 공급·주 벨트 운전/정지·CAM1 촬영은 R1 기존 처리(IntegratedOperatorService) 그대로.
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
        new("auxbelt", "clampOpen", "고정부 열기"),
        new("auxbelt", "clampClose", "고정부 닫기"),
        new("auxbelt", "run", "보조 벨트 운전"),
        new("auxbelt", "stop", "보조 벨트 정지"),
        new("robot", "home", "대기 자세로"),
        new("robot", "gripper", "그리퍼", NeedsValue: true),
        new("robot", "movePose", "자세 이동", NeedsValue: true),
        new("plotter", "home", "원점 잡기"),
        new("plotter", "park", "대기 위치"),
        new("plotter", "pen", "펜", NeedsValue: true),
        new("plotter", "testDot", "시험 점 찍기"),
        new("agv", "swapA", "도크 A 교환"),
        new("agv", "swapB", "도크 B 교환"),
        new("cam1", "snapTest", "한 장 찍어 판정해 보기 (CAM1)"),
    ];

    /// <summary>목표값 문구 (그리퍼·펜). 없으면 값 그대로.</summary>
    public static string ValueLabel(string device, string action, string value) => (device, action, value) switch
    {
        ("robot", "gripper", "OPEN") => "열기",
        ("robot", "gripper", "CLOSED") => "닫기",
        ("plotter", "pen", "UP") => "올림",
        ("plotter", "pen", "DOWN") => "내림",
        _ => value,
    };

    public static string Label(string? device, string? action)
        => All.FirstOrDefault(a => a.Device == device && a.Action == action)?.Label ?? $"{device} · {action}";
}
