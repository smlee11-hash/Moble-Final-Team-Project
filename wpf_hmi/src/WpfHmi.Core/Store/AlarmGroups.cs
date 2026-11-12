using WpfHmi.Core.Models;

namespace WpfHmi.Core.Store;

/// <summary>
/// 화면에 보이는 알람 묶음 하나. ■ 알람은 하나씩(원인을 하나하나 처리), ▲ 경고는 같은 코드끼리 하나로.
/// 30분 오래 돌리기에서 경고 96개가 쌓인 것을 보고 정함 (11-12). 기록(알람 이력)은 한 건씩 그대로.
/// </summary>
public sealed record AlarmGroup(string Key, IReadOnlyList<ActiveAlarm> Items)
{
    /// <summary>가장 최근 것 (제목·내용·원판은 이것으로 보임).</summary>
    public ActiveAlarm Latest => Items[0];
    public ActiveAlarm First => Items[^1];
    public int Count => Items.Count;
    public AlarmLevel Level => Latest.Level;

    /// <summary>묶음 열쇠: 알람 = 알람 번호, 경고 = "W:" + 코드.</summary>
    public static string KeyOf(ActiveAlarm a) => a.Level == AlarmLevel.Alarm ? a.AlarmId : "W:" + a.Code;

    /// <summary>알람이 먼저, 그다음 최근 순. 묶음 안도 최근 순.</summary>
    public static IReadOnlyList<AlarmGroup> Make(IEnumerable<ActiveAlarm> active)
        => active
            .GroupBy(KeyOf)
            .Select(g => new AlarmGroup(g.Key, g.OrderByDescending(a => a.Ts).ToList()))
            .OrderByDescending(g => g.Level)
            .ThenByDescending(g => g.Latest.Ts)
            .ToList();
}
