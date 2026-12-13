namespace WpfHmi.Core.Models;

/// <summary>수동 점검 [자세 이동]에서 고를 자세 하나: 화면에는 한글 이름, 보내는 값은 R4 자세 ID.</summary>
public sealed record PoseChoice(string Id, string Name);

/// <summary>
/// R4 로봇 자세 ID와 한글 이름.
/// ID는 R4 r1_session.py가 수동 ROBOT_MOVE_POSE로 허용하는 것만 (12-12 실물에서 가상 이름은 "Unverified pose"로 거부됨).
/// </summary>
public static class RobotPoseNames
{
    /// <summary>R4가 허용하는 자세 ID (화면 순서): 대기 → 받침 → NG 벨트 → 팔레트 A 1~4칸 → B 1~4칸.</summary>
    public static readonly string[] R4Ids =
    [
        "CENTER", "PICK_ABOVE", "NG_ABOVE",
        "A1_ABOVE", "A2_ABOVE", "A3_ABOVE", "A4_ABOVE",
        "B1_ABOVE", "B2_ABOVE", "B3_ABOVE", "B4_ABOVE",
    ];

    /// <summary>자세 ID → 한글 이름. 모르는 ID는 ID 그대로.</summary>
    public static string DisplayName(string id) => id switch
    {
        "CENTER" => "대기 자세",
        "PICK_ABOVE" => "받침 위",
        "NG_ABOVE" => "NG 벨트 위",
        { Length: 8 } when id[0] is 'A' or 'B' && id[1] is >= '1' and <= '4' && id.EndsWith("_ABOVE", StringComparison.Ordinal)
            => $"팔레트 {id[0]} {id[1]}번 칸 위",
        _ => id,
    };

    public static PoseChoice Choice(string id) => new(id, DisplayName(id));
}
