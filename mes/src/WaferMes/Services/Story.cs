namespace WaferMes.Services;

/// <summary>"7번 원판 어떻게 됐어?"에 대한 한 문장 답</summary>
public static class Story
{
    public static string Of(DiscDto d)
    {
        var t = d.InspectedAt is { Length: >= 19 } s ? s[11..19] : "";
        var head = $"{d.Disc}번 원판" + (d.Pass > 1 ? $" ({d.Pass}번째 통과)" : "");
        var judge = d.Result switch
        {
            "OK" => $"{t} 검사 OK",
            DiscResult.None => "검사 기록 없음",
            "NG" => $"{t} 검사 NG({string.Join(", ", d.Dies.Where(x => x.Status == "NG").Select(x => $"{x.Die} {Names.DefectKo.GetValueOrDefault(x.Type ?? "", x.Type ?? "불량")}"))})",
            _ => $"{t} 판정 불가(UNKNOWN, {d.UnknownReason ?? "-"})",
        };
        var tail = new List<string>();
        var marks = d.Marks.Where(m => !m.Skipped).ToList();
        if (marks.Count > 0)
        {
            var ver = marks.Count(m => m.Inside.HasValue);
            tail.Add($"마킹 {marks.Count}점" + (ver > 0 ? $"(확인 {marks.Count(m => m.Inside == true)}/{ver} 다이 안)" : ""));
        }
        if (d.Marks.Any(m => m.Skipped)) tail.Add("마킹 생략");
        var where = d.State switch
        {
            DiscState.InPallet => $"팔레트 {d.Pallet} {d.Slot}번 칸에 적재" + (d.NotchErrDeg is { } e ? $"(노치 오차 {e:+0.0;-0.0}°)" : ""),
            DiscState.Shipped => $"팔레트 {d.Pallet} {d.Slot}번 칸에 실려 AGV로 반출됨",
            DiscState.InBin => "NG 수거함에 있음",
            DiscState.Removed => "작업자가 라인에서 뺌",
            DiscState.Lost => "유실(알림 없이 빠짐)로 기록됨",
            _ => $"지금 '{DiscState.LabelOf(d.State)}' 단계 진행 중",
        };
        var done = d.FinishedAt is { Length: >= 19 } f ? $" ({f[11..19]})" : "";
        var hold = d.OnHold ? " · SPC 보류 대상" : "";
        return $"{head}: {judge} → " + (tail.Count > 0 ? string.Join(" → ", tail) + " → " : "") + where + done + hold + ".";
    }
}
