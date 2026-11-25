using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using WpfHmi.Core.Models;
using WpfHmi.Core.Store;

namespace WpfHmi.App.ViewModels;

/// <summary>R1 상태 한 줄 (글·색).</summary>
public sealed record StatusLine(string Text, Tone Tone);

/// <summary>
/// ① 운전 화면의 "R1 상태" 칸 — R1 신규 line/state 필드를 **읽기 전용**으로 보여 준다 (A단계, Line:R1StateV2).
/// 운전 보류(R1-03) · 재시작 복구 대기(R1-02) · MES 저장 상태(R1-06). 버튼 조건은 바꾸지 않는다 (B단계).
/// R1 끊김·MQTT 끊김·재접속 뒤 새 line/state 전에는 모두 미확인 (LineStore.R1ExtrasKnown).
/// </summary>
public sealed partial class R1StatusPanel : ObservableObject
{
    private readonly LineStore _store;
    private bool _delayedShown;   // MES 저장 지연 경고는 켜질 때 한 번만 기록

    public R1StatusPanel(LineStore store, bool enabled)
    {
        _store = store;
        Enabled = enabled;
        if (!enabled) return;   // 꺼져 있으면 아무것도 보지 않음 (지금 화면 그대로)
        store.PropertyChanged += OnStoreChanged;
        Update();
    }

    /// <summary>Line:R1StateV2. false면 칸 자체를 숨김.</summary>
    public bool Enabled { get; }

    [ObservableProperty] private StatusLine _hold = new("보류 상태 미확인", Tone.Neutral);
    [ObservableProperty] private string _recovery = "";
    [ObservableProperty] private IReadOnlyList<StatusLine> _storage = [new("저장 상태 미확인", Tone.Neutral)];

    public bool HasRecovery => Recovery.Length > 0;
    partial void OnRecoveryChanged(string value) => OnPropertyChanged(nameof(HasRecovery));

    private void OnStoreChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(LineStore.R1Extras) or nameof(LineStore.R1ExtrasKnown)) Update();
    }

    private void Update()
    {
        var x = _store.R1Extras;
        var known = _store.R1ExtrasKnown;
        var (holdText, holdTone) = DisplayText.RunHold(x, known);
        Hold = new StatusLine(holdText, holdTone);
        Recovery = DisplayText.RestartRecovery(x, known);
        Storage = DisplayText.MesStorage(x, known).Select(l => new StatusLine(l.Text, l.Tone)).ToList();

        // MES 저장 지연: 켜질 때 경고 한 번 (건수가 바뀌면 위 줄만 갱신). 꺼지면 다음에 다시 켜질 때 또 알림
        var delayed = known && x.MesStorage?.Delayed == true;
        if (delayed && !_delayedShown)
            _store.AddNote("저장", $"▲ MES 저장 지연 · 로컬 보관 {x.MesStorage!.PendingCount?.ToString() ?? "?"}건 (R1)", Tone.Warn);
        if (known) _delayedShown = delayed;
    }
}
