namespace WpfHmi.Core.Store;

/// <summary>
/// 원판 뺌(DISC_REMOVED) 진행·결과를 화면끼리 같이 기억 (W1 맵 탭 · W18·W24 알람 카드).
/// 같은 처리 건(cycleId)이면 맵 탭에서 보냈든 알람 카드에서 보냈든 보내는 중 잠금·"제거 확인됨"을 같이 쓴다.
/// cycleId가 없으면 화면마다 따로(대신 쓰는 키) — 원판 번호는 로트마다 다시 쓰여 화면끼리 묶지 않음.
/// CommandService 하나에 하나 (앱에서 한 개).
/// </summary>
public sealed class DiscRemovals
{
    private readonly HashSet<string> _removed = [];
    private readonly HashSet<string> _busy = [];

    /// <summary>보내는 중·제거 확인됨이 바뀜 → 화면이 버튼 잠금을 다시 계산.</summary>
    public event Action? Changed;

    /// <summary>기억 키: cycleId가 있으면 "cycle:{cycleId}"(화면끼리 공유), 없으면 화면이 준 대신 키.</summary>
    public static string Key(string? cycleId, string fallback)
        => string.IsNullOrWhiteSpace(cycleId) ? fallback : "cycle:" + cycleId.Trim();

    /// <summary>보낼 인자: cycleId가 있으면 cycleId만, 없을 때만 disc. 둘 다 없으면 null (보내지 않음).</summary>
    public static Dictionary<string, string>? Args(string? cycleId, int? disc)
        => !string.IsNullOrWhiteSpace(cycleId) ? new Dictionary<string, string> { ["cycleId"] = cycleId.Trim() }
            : disc is int n ? new Dictionary<string, string> { ["disc"] = n.ToString() } : null;

    public bool IsRemoved(string key) => _removed.Contains(key);
    public bool IsBusy(string key) => _busy.Contains(key);

    /// <summary>보낸 DISC_REMOVED를 지켜봄: 끝날 때까지 보내는 중, DONE이면 제거 확인됨으로 기억 (거부·응답 없음이면 다시 보낼 수 있음).</summary>
    public void Track(string key, SentCommand sent)
    {
        _busy.Add(key);
        var handled = false;
        sent.PropertyChanged += (_, e) =>
        {
            if (handled || e.PropertyName != nameof(SentCommand.IsFinal) || !sent.IsFinal) return;
            handled = true;
            _busy.Remove(key);
            if (sent.Done) _removed.Add(key);
            Changed?.Invoke();
        };
        Changed?.Invoke();
    }
}
