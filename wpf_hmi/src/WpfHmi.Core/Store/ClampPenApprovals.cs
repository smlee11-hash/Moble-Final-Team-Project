namespace WpfHmi.Core.Store;

/// <summary>
/// R7-26 (R1-35, #145 Codex 리뷰): WPF가 고정부 알람에 작업자 펜 승인(CONFIRM_AUX_CLAMP_OPEN + penParkConfirmed:"true")을
/// 보낸 기록. 운전 화면(보냄)과 알람 카드([원판 뺌] 잠금)가 같이 본다. CommandService 하나에 하나.
/// 기록된 알람은 중간 조건(OPEN_REQUIRED·RECOVERY_PENDING·조건 없음)이 와도 [원판 뺌]을 잠그고,
/// R1이 AUX_CLAMP_REMOVAL_REQUIRED를 보낼 때만 연다 (판정은 AlarmCardViewModel).
/// 버림: 알람이 사라지거나 처리 건이 바뀜 · MQTT·R1 연결이 바뀜 · 같은 알람에 펜 확인 없이 열기 승인을 다시 보냄(자동 경로).
/// </summary>
public sealed class ClampPenApprovals
{
    private readonly Dictionary<string, string?> _cycleByAlarm = new(StringComparer.Ordinal);

    public ClampPenApprovals(LineStore? store = null)
    {
        if (store is null) return;
        store.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(LineStore.Connection) or nameof(LineStore.LineControllerOnline)) Clear();
        };
        store.AlarmsChanged += () =>
        {
            var gone = _cycleByAlarm.Where(p => !store.ActiveAlarms.Any(a => a.AlarmId == p.Key && a.CycleId == p.Value))
                .Select(p => p.Key).ToList();
            foreach (var id in gone) _cycleByAlarm.Remove(id);
            if (gone.Count > 0) Changed?.Invoke();
        };
    }

    /// <summary>기록이 바뀜 → 알람 카드가 [원판 뺌] 잠금을 다시 계산.</summary>
    public event Action? Changed;

    /// <summary>작업자 펜 승인을 보냄 (송신 직전).</summary>
    public void RecordPen(string alarmId, string? cycleId)
    {
        _cycleByAlarm[alarmId] = cycleId;
        Changed?.Invoke();
    }

    /// <summary>같은 알람에 펜 확인 없이 열기 승인을 보냄 → R1이 자동 경로로 열므로 기록을 버림.</summary>
    public void RecordAutomatic(string alarmId)
    {
        if (_cycleByAlarm.Remove(alarmId)) Changed?.Invoke();
    }

    public bool IsPenApproved(string alarmId, string? cycleId)
        => _cycleByAlarm.TryGetValue(alarmId, out var cycle) && cycle == cycleId;

    private void Clear()
    {
        if (_cycleByAlarm.Count == 0) return;
        _cycleByAlarm.Clear();
        Changed?.Invoke();
    }
}
