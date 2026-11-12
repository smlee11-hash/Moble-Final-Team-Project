using WpfHmi.Core.Models;
using WpfHmi.Core.Store;

namespace WpfHmi.App.Shell;

/// <summary>공정 흐름 띠 한 칸: 이름(고정) + 설비 지금 상태(LineStore의 EquipItem, 바로 갱신).</summary>
public sealed class FlowNodeViewModel(FlowStation station, EquipItem equip)
{
    public FlowStation Station { get; } = station;
    public EquipItem Equip { get; } = equip;
    public string Name => Station.Name;
    public bool ArrowBefore => Station.ArrowBefore;
}
