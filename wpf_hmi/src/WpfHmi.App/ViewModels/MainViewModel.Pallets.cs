using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using WpfHmi.Core.Models;
using WpfHmi.Core.Store;

namespace WpfHmi.App.ViewModels;

public sealed partial class MainViewModel
{
    [ObservableProperty] private IReadOnlyList<SlotCell> _slots = [];
    [ObservableProperty] private string _palletAText = "팔레트 A";
    [ObservableProperty] private string _palletBText = "팔레트 B";
    [ObservableProperty] private string _palletAStatus = "적재 미확인";
    [ObservableProperty] private string _palletBStatus = "적재 미확인";
    [ObservableProperty] private string _binText = "-";
    [ObservableProperty] private string _spareText = $"교체용 빈 팔레트 {DisplayText.UnknownText}";

    // 칸의 마지막 CAM3 실측은 상태도에만 쓴다. R1에서 받은 모델이나 명령 판단에는 반영하지 않는다.
    private readonly Dictionary<string, SlotCell?[]> _lastObservedSlots = [];
    private readonly Dictionary<string, PalletInfo> _beforeSwap = [];
    private PalletsInfo? _palletsAtR4Loss;
    private bool _r4Unavailable;

    private void OnPalletEquipmentChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(EquipItem.Received) or nameof(EquipItem.State) or nameof(EquipItem.Status))
            UpdatePallets();
    }

    private void OnPalletSwap(string dock)
    {
        _lastObservedSlots.Remove(dock);
        if (_store.Pallets?.Pallets.FirstOrDefault(x => x.Dock == dock) is { } previous)
            _beforeSwap[dock] = previous;
        UpdatePallets();
    }

    private void UpdatePallets()
    {
        if (_store.Pallets is not { } pallets) return;

        var r4Unavailable = _store.Links.Any(l => l.Owner == "R4" && l.Connected == false)
            || _store.Equip["cam3"] is { Received: true, State: EquipState.Down };
        if (r4Unavailable && !_r4Unavailable) _palletsAtR4Loss = pallets;
        _r4Unavailable = r4Unavailable;

        var known = _store.PalletsKnown && !r4Unavailable && !ReferenceEquals(pallets, _palletsAtR4Loss);
        if (!known) _lastObservedSlots.Clear();
        var transferring = known && IsNormalPalletTransfer();
        var cells = new List<SlotCell>();
        (PalletAText, PalletAStatus) = AddPalletRow(pallets, "A", known, transferring, cells);
        (PalletBText, PalletBStatus) = AddPalletRow(pallets, "B", known, transferring, cells);
        if (!Slots.SequenceEqual(cells)) Slots = cells;

        BinText = pallets.Bin is int bin && pallets.BinMax is int max ? $"{bin} / {max}" : DisplayText.UnknownText;
        SpareText = _store.PalletsKnown && pallets.Spare is int spare
            ? $"교체용 빈 팔레트 {spare}개" : $"교체용 빈 팔레트 {DisplayText.UnknownText}";
    }

    private bool IsNormalPalletTransfer()
    {
        if (!_store.R1ExtrasKnown || _store.State is not { Mode: ControlMode.Auto, Run: RunState.Running or RunState.Draining })
            return false;

        var robot = _store.Equip["robot"];
        if (robot is { Received: true, State: EquipState.Down or EquipState.Warn }
            or { Received: true, Status: "로봇 수동 점검 중" })
            return false;

        // R1은 같은 주기에 line/discs → line/pallets → line/equip을 발행한다.
        return robot is { Received: true, State: EquipState.Run, Status: "이송 작업 중" }
            || (_store.DiscsReceived && _store.Discs.Any(d => d.Location == DiscLocation.Robot));
    }

    private (string Title, string Status) AddPalletRow(PalletsInfo pallets, string dock, bool known, bool transferring,
        List<SlotCell> cells)
    {
        var title = $"팔레트 {dock}";
        var pallet = pallets.Pallets.FirstOrDefault(x => x.Dock == dock);
        if (pallet is null)
        {
            _lastObservedSlots.Remove(dock);
            return (title, "적재 미확인");
        }

        var count = pallet.Slots.Count;
        var states = pallet.SlotStates;
        var swapping = pallet.State == "SWAPPING";
        var visible = known && !swapping && !ReferenceEquals(pallet, _beforeSwap.GetValueOrDefault(dock))
            && pallet.SlotStatesValid && (states is null || states.Count == count);
        SlotCell?[]? observed = null;
        if (visible && states is not null)
        {
            if (!_lastObservedSlots.TryGetValue(dock, out observed) || observed.Length != count)
                _lastObservedSlots[dock] = observed = new SlotCell?[count];
        }
        else
            _lastObservedSlots.Remove(dock);

        var keepLast = transferring && pallet.State is "LOADING" or "FULL";
        var top = dock == "A" ? DiagramLayout.SlotAY : DiagramLayout.SlotBY;
        var row = new SlotCell[count];
        for (var i = 0; i < count; i++)
        {
            var x = DiagramLayout.SlotX + i * DiagramLayout.SlotPitch;
            var no = pallet.Slots[i];
            var state = visible ? states?[i] ?? (no is null ? SlotState.Empty : SlotState.Occupied) : SlotState.Unknown;
            var cell = state switch
            {
                SlotState.Occupied => new SlotCell(no is int n ? $"{n:00}" : "", true, x, top,
                    TipText: states is null ? null : no is int m ? $"#{m:00} 적재 (CAM3 점유)" : "번호 없는 점유 (CAM3 점유 · R1 적재 기록 없음)"),
                SlotState.Empty => new SlotCell("", false, x, top, TipText: states is null ? null : "비움 (CAM3)"),
                _ => new SlotCell("?", false, x, top, Unknown: true, TipText: "칸 점유 미확인"),
            };
            if (observed is not null)
            {
                if (!cell.Unknown) observed[i] = cell;
                else if (keepLast && observed[i] is { } last)
                    cell = last with { RefreshPending = true, TipText = $"{last.Tip} · 갱신 대기" };
                else observed[i] = null;
            }
            row[i] = cell;
        }
        cells.AddRange(row);

        if (known && swapping) return (title, "교환 중 · 미확인");
        var unknown = row.Count(c => c.Unknown);
        if (unknown == count) return (title, "적재 미확인");

        var occupied = row.Count(c => c.Filled);
        var unnumbered = row.Count(c => c.Filled && c.Text.Length == 0);
        var waiting = row.Any(c => c.RefreshPending);
        var notes = new List<string>(3);
        if (unknown > 0) notes.Add(waiting ? $"미확인 {unknown}" : $"{unknown}칸 미확인");
        if (unnumbered > 0) notes.Add(waiting || unknown > 0 ? $"번호 없음 {unnumbered}칸" : $"번호 없는 점유 {unnumbered}칸");
        if (waiting) notes.Add("갱신 대기");
        var status = notes.Count > 0 ? string.Join(" · ", notes)
            : pallet.State switch { "FULL" => "가득", "LOADING" => "적재 중", _ => "" };
        return ($"{title} {occupied}/{count}", status);
    }
}
