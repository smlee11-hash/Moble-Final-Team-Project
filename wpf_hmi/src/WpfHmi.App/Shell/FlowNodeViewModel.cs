using CommunityToolkit.Mvvm.ComponentModel;
using WpfHmi.Core.Models;
using WpfHmi.Core.Store;

namespace WpfHmi.App.Shell;

/// <summary>
/// 공정 흐름 띠 한 칸: 이름(고정) + 설비 지금 상태(LineStore의 EquipItem, 바로 갱신).
/// W3 (11-30 A4·1-1·2-4): 칸이 좁아 "R4 로봇…"처럼 잘림 → 칸 전체 툴팁 + 클릭하면 아래 상세(전체 문구·마지막 갱신·할 일).
/// </summary>
public sealed partial class FlowNodeViewModel : ObservableObject
{
    public FlowNodeViewModel(FlowStation station, EquipItem equip)
    {
        Station = station;
        Equip = equip;
        Equip.PropertyChanged += (_, _) => Refresh();
    }

    public FlowStation Station { get; }
    public EquipItem Equip { get; }
    public string Name => Station.Name;
    public bool ArrowBefore => Station.ArrowBefore;

    /// <summary>클릭해서 아래 상세를 보고 있는 칸 (ShellViewModel이 하나만 켬).</summary>
    [ObservableProperty] private bool _isOpen;

    /// <summary>상세 전체 문구 (잘리지 않게 여러 줄).</summary>
    public string FullStatus => Equip.DisplayStatus;

    /// <summary>마지막 갱신 시각 (받은 적 없으면 "받은 기록 없음"). 끊긴 뒤에는 이전 기록 시각.</summary>
    public string UpdatedText => Equip.UpdatedAt is { } t
        ? (Equip.Received ? $"마지막 갱신 {t:HH:mm:ss}" : $"마지막으로 받은 시각 {t:HH:mm:ss} (지금은 미확인)")
        : "받은 기록 없음";

    /// <summary>할 일 한 줄 (설비 상태 기준 — 자세한 조치는 알람 화면).</summary>
    public string TodoText => !Equip.Received ? "R1 연결과 이 장비의 상태 발행을 확인"
        : Equip.State switch
        {
            EquipState.Down => NoAlarmReason?.Invoke() ?? "알람 화면에서 원인·조치 확인 → 고친 뒤 [확인]",
            EquipState.Warn => "경고 내용 확인 (알람 화면) · 운전은 계속됨",
            _ => "할 일 없음",
        };

    /// <summary>R7-24: 알람이 없을 때 빨간 칸에 보일 실제 사유 (ShellViewModel이 넣어 줌). null = 알람 있음.</summary>
    public Func<string?>? NoAlarmReason { get; init; }

    /// <summary>운전 보류·거부·알람이 바뀌면 다시 그림.</summary>
    public void RefreshReason() => Refresh();

    /// <summary>칸에 마우스를 올리면 보이는 글 (이름 · 전체 문구 · 갱신 시각 · 클릭 안내).</summary>
    public string ToolTipText => $"{Name} · {FullStatus}\n{UpdatedText}\n누르면 아래에 상세";

    private void Refresh()
    {
        OnPropertyChanged(nameof(FullStatus));
        OnPropertyChanged(nameof(UpdatedText));
        OnPropertyChanged(nameof(TodoText));
        OnPropertyChanged(nameof(ToolTipText));
    }
}
