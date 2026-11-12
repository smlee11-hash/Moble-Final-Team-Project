using WpfHmi.Core.Models;

namespace WpfHmi.Core.Store;

/// <summary>이벤트 기록 한 줄 (시각 · 구분 · 내용).</summary>
public sealed record EventRow(long Id, DateTime Ts, string Category, string Text, Tone Tone)
{
    /// <summary>화면 읽기 프로그램·UI 자동화가 읽는 이름.</summary>
    public override string ToString() => $"{Ts:HH:mm:ss} {Category} {Text}";
}

/// <summary>line/event → 화면 한 줄 문구. 문구는 여기 한 곳에서만 만든다.</summary>
public static class EventText
{
    public static string Disc(int? n) => n is int v ? $"#{v:00}" : "";

    public static string DieSummary(InspectionRecord r)
    {
        if (r.Result == InspectResult.Unknown) return r.FailReason ?? "판정 불가";
        var bad = r.Dies.Where(d => d.State != DieState.Normal).ToList();
        return bad.Count == 0
            ? $"다이 {r.Dies.Count}/{r.Dies.Count} 정상"
            : string.Join(", ", bad.Select(d => $"{d.Name} {Of(d.State)}"));
    }

    public static string Of(DieState s) => s switch
    {
        DieState.Normal => "정상",
        DieState.Open => "끊김",
        DieState.Bridge => "브리지",
        DieState.MissingPad => "패드누락",
        _ => "기타",
    };

    public static string Of(InspectResult r) => r switch
    {
        InspectResult.Ok => "OK",
        InspectResult.Ng => "NG",
        _ => "판정 불가",
    };

    public static EventRow ToRow(LineEvent e)
    {
        var d = Disc(e.Disc);
        var (cat, text, tone) = e.Type switch
        {
            "READY" => ("시스템", "시작 준비 완료 — 장치 응답 확인", Tone.Neutral),
            "DISC_FED" => ("공급", $"{d} 투입 (출구 IR 확인)", Tone.Neutral),
            "INSPECTED" or "INSPECT_FAIL" when e.Inspection is { } r
                => ("검사", $"{d} {Of(r.Result)} · {DieSummary(r)}", r.Result == InspectResult.Ok ? Tone.Neutral : Tone.Neutral),
            "PLACED" => ("로봇", e.To == "보조 벨트" ? $"{d} 받침 → 보조 벨트 (PICK_NG)" : $"{d} 집기 완료 → {e.To}, {e.Detail}", Tone.Neutral),
            "MARK_START" => ("마킹", $"{d} {e.Detail}", Tone.Neutral),
            "MARK_DONE" => ("마킹", $"{d} {e.Detail}", Tone.Neutral),
            "BINNED" => ("수거", $"{d} 수거함 ({e.Detail})", Tone.Neutral),
            "PALLET_FULL" => ("팔레트", e.Detail ?? "", Tone.Neutral),
            "AGV_SWAP" => ("AGV", e.Detail ?? "", Tone.Neutral),
            "ALARM" => (e.Level == AlarmLevel.Alarm ? "알람" : "경고", e.Detail ?? "", e.Level == AlarmLevel.Alarm ? Tone.Alarm : Tone.Warn),
            "ALARM_CLEARED" => ("확인", $"{e.Detail} — 해제", Tone.Neutral),
            "RUN_STATE" => ("운전", $"운전 상태 → {e.Detail}", Tone.Neutral),
            "DRAIN_DONE" => ("운전", "비우기 완료 — 라인 안 원판 0", Tone.Neutral),
            "DISC_REMOVED" => ("작업자", $"{d} 원판 뺌 → 대기열에서 삭제", Tone.Neutral),
            "OPERATOR" => ("작업자", e.Detail ?? "", Tone.Neutral),
            _ => (e.Type, $"{d} {e.Detail}".Trim(), Tone.Neutral),
        };
        return new EventRow(e.Id, e.Ts, cat, text, tone);
    }
}
