using System.ComponentModel;
using WpfHmi.Core.Models;
using WpfHmi.Core.Sources;

namespace WpfHmi.Core.Store;

/// <summary>
/// 원판 뺌(DISC_REMOVED) 진행·결과를 화면끼리 같이 기억 (W1 맵 탭 · W18·W24 알람 카드).
/// 같은 처리 건(cycleId)이면 맵 탭에서 보냈든 알람 카드에서 보냈든 보내는 중 잠금·"제거 확인됨"을 같이 쓴다.
/// cycleId가 없으면 화면마다 따로(대신 쓰는 키) — 원판 번호는 로트마다 다시 쓰여 화면끼리 묶지 않음.
/// 지금 누를 수 없는 이유(W23)도 여기 한 곳에서 판정한다. CommandService 하나에 하나 (앱에서 한 개).
/// </summary>
public sealed class DiscRemovals
{
    private readonly HashSet<string> _removed = [];
    private readonly HashSet<string> _busy = [];
    private readonly LineStore? _store;

    public DiscRemovals(LineStore? store = null)
    {
        _store = store;
        if (store is null) return;
        store.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(LineStore.Connection) or nameof(LineStore.LineControllerOnline)) Changed?.Invoke();
        };
        foreach (var key in GateEquip.Select(g => g.Key))
            if (store.Equip.TryGetValue(key, out var item))
                item.PropertyChanged += OnEquipChanged;
    }

    private void OnEquipChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(EquipItem.State) or nameof(EquipItem.Status) or nameof(EquipItem.Received)) Changed?.Invoke();
    }

    /// <summary>보내는 중·제거 확인됨·누를 수 없는 이유가 바뀜 → 화면이 버튼 잠금을 다시 계산.</summary>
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

    /// <summary>
    /// 보낸 DISC_REMOVED를 지켜봄: 끝날 때까지 보내는 중, DONE이면 제거 확인됨으로 기억 (거부·응답 없음이면 다시 보낼 수 있음).
    /// 응답 없음·결과 미확인으로 먼저 끝난 뒤 같은 번호의 DONE이 늦게 와도(늦은 ACK·결과 조회 답) 제거 확인됨으로 잠근다 (#101 Codex 점검).
    /// </summary>
    public void Track(string key, SentCommand sent)
    {
        _busy.Add(key);
        var released = false;
        sent.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not (nameof(SentCommand.IsFinal) or nameof(SentCommand.Done))) return;
            var changed = false;
            if (!released && sent.IsFinal)
            {
                released = true;
                changed |= _busy.Remove(key);
            }
            if (sent.Done) changed |= _removed.Add(key);
            if (changed) Changed?.Invoke();
        };
        Changed?.Invoke();
    }

    // ===================== W23 (R7-17): 지금 누를 수 없는 이유 =====================
    // R1이 원판 뺌을 거부하는 조건 중 WPF가 R1 발행값으로 알 수 있는 것만 미리 막는다 (12-01 실물 거부 문구 기준).
    //  - "벨트·공급기 정지, 로봇 대기와 펜 대기 위치를 확인하세요." ← line/equip/robot DOWN, 벨트·공급기 RUN
    //  - 로봇 이송 중(PICK_OK 뒤 결과 대기) ← line/equip/robot RUN ("이송 작업 중")
    // 값을 아직 못 받았거나(상태 미확인) MQTT·R1이 끊기면 막지 않는다 — 최종 판정은 R1.
    // "이송 결과와 그리퍼·원판 위치를 먼저 확인하세요."는 R1 내부 판단(이송 결과 기록)이라 WPF는 알 수 없음 → 막지 않음.

    /// <summary>막는 데 보는 설비 (line/equip 키, 화면 이름).</summary>
    public static readonly (string Key, string Name)[] GateEquip =
        [("robot", "로봇"), ("mainbelt", "주 벨트"), ("feeder", "공급기"), ("auxbelt", "보조 벨트")];

    /// <summary>지금 원판 뺌을 누를 수 없는 이유 한 줄. null = 막지 않음 (보내면 R1이 판정).</summary>
    public string? BlockReason => BlockReasonOf(_store);

    public static string? BlockReasonOf(LineStore? store)
    {
        if (store is null || store.Connection != ConnectionState.Connected || store.LineControllerOnline == false) return null;
        if (store.Equip.TryGetValue("robot", out var robot) && robot.Received)
        {
            if (robot.State == EquipState.Run)
                return $"로봇 이송 중 ({robot.Status}) — 이송 결과를 기다리는 중";
            if (robot.State == EquipState.Down)
                return $"로봇이 대기 상태가 아님 ({Trim(robot.Status)}) — 로봇을 대기 자세로 돌린 뒤";
        }
        var moving = GateEquip.Skip(1)
            .Where(g => store.Equip.TryGetValue(g.Key, out var e) && e.Received && e.State == EquipState.Run)
            .Select(g => g.Name).ToList();
        return moving.Count > 0 ? $"{string.Join("·", moving)} 동작 중 — 멈춘 뒤" : null;
    }

    /// <summary>R1 상태 문구 앞의 "■ " 표시는 뺌.</summary>
    private static string Trim(string status) => status.TrimStart('■', '▲', ' ');
}
