namespace WpfHmi.Core.Store;

/// <summary>
/// R7-26 (R1-35, #145 Codex 리뷰) · R7-31 (#145 후속): WPF가 고정부 알람에 보낸 열기 승인(CONFIRM_AUX_CLAMP_OPEN)을
/// cmdId별로 경로(작업자 펜 확인 / 자동)와 결과(DONE·ERR·미확인)까지 기록한다. 운전 화면(보냄)과 알람 카드([원판 뺌] 잠금)가 같이 본다.
/// 판정 (같은 알람·같은 처리 건의 기록만):
/// ① DONE으로 끝난 승인이 있으면 결과가 마지막으로 도착한 DONE의 경로 — 펜이면 잠금, 자동이면 잠그지 않음 (늦은 DONE 반영).
/// ② DONE이 없으면 거부(ERR)되지 않은 펜 승인이 하나라도 있으면 잠금 (보냄·처리 중·결과 미확인 포함).
/// 다른 경로로 다시 승인한 것만으로는 앞 기록을 지우지 않는다. 기록된 알람은 R1이 AUX_CLAMP_REMOVAL_REQUIRED를 보낼 때만
/// [원판 뺌]을 연다 (판정은 AlarmCardViewModel).
/// 버림: 알람이 사라지거나 처리 건이 바뀜 · MQTT·R1 연결이 바뀜.
/// </summary>
public sealed class ClampPenApprovals
{
    private sealed class Request(string? cycleId, bool pen, SentCommand cmd)
    {
        public string? CycleId { get; } = cycleId;
        public bool Pen { get; } = pen;
        public SentCommand Cmd { get; } = cmd;
        /// <summary>DONE이 도착한 순서 (0 = 아직 아님).</summary>
        public long DoneOrder { get; set; }
    }

    private readonly Dictionary<string, List<Request>> _byAlarm = new(StringComparer.Ordinal);
    private long _doneSeq;

    public ClampPenApprovals(LineStore? store = null)
    {
        if (store is null) return;
        store.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(LineStore.Connection) or nameof(LineStore.LineControllerOnline)) Clear();
        };
        store.AlarmsChanged += () =>
        {
            var changed = false;
            foreach (var id in _byAlarm.Keys.ToList())
            {
                var list = _byAlarm[id];
                changed |= list.RemoveAll(r => !store.ActiveAlarms.Any(a => a.AlarmId == id && a.CycleId == r.CycleId)) > 0;
                if (list.Count == 0) _byAlarm.Remove(id);
            }
            if (changed) Changed?.Invoke();
        };
    }

    /// <summary>기록·결과가 바뀜 → 알람 카드가 [원판 뺌] 잠금을 다시 계산.</summary>
    public event Action? Changed;

    /// <summary>작업자 펜 확인 경로의 승인을 보냄 (송신 직전, penParkConfirmed:"true").</summary>
    public void RecordPen(string alarmId, string? cycleId, SentCommand cmd) => Record(alarmId, cycleId, pen: true, cmd);

    /// <summary>펜 확인 없이 열기 승인을 보냄 (자동 경로). 앞의 펜 기록은 지우지 않음 (R7-31).</summary>
    public void RecordAutomatic(string alarmId, string? cycleId, SentCommand cmd) => Record(alarmId, cycleId, pen: false, cmd);

    private void Record(string alarmId, string? cycleId, bool pen, SentCommand cmd)
    {
        if (!_byAlarm.TryGetValue(alarmId, out var list)) _byAlarm[alarmId] = list = [];
        var req = new Request(cycleId, pen, cmd);
        if (cmd.Done) req.DoneOrder = ++_doneSeq;
        list.Add(req);
        cmd.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not (nameof(SentCommand.Done) or nameof(SentCommand.Failed) or nameof(SentCommand.Unconfirmed))) return;
            if (cmd.Done && req.DoneOrder == 0) req.DoneOrder = ++_doneSeq;
            Changed?.Invoke();
        };
        Changed?.Invoke();
    }

    public bool IsPenApproved(string alarmId, string? cycleId)
    {
        if (!_byAlarm.TryGetValue(alarmId, out var list)) return false;
        var mine = list.Where(r => r.CycleId == cycleId).ToList();
        var lastDone = mine.Where(r => r.Cmd.Done).MaxBy(r => r.DoneOrder);
        if (lastDone is not null) return lastDone.Pen;
        return mine.Any(r => r.Pen && !r.Cmd.Failed);   // 고정부 승인은 접수 응답 없음 대신 결과 조회 → Failed = 거부(ERR)
    }

    private void Clear()
    {
        if (_byAlarm.Count == 0) return;
        _byAlarm.Clear();
        Changed?.Invoke();
    }
}
