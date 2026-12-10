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
    private readonly Dictionary<string, PalletSlotObservation[]> _lastObservedSlots = [];
    private readonly Dictionary<string, PalletInfo> _palletsBeforeSwap = [];
    private PalletsInfo? _palletsWhileR4Unavailable;

    private enum R4Observation { Current, WaitingForUnknown, WaitingForMeasurement }

    private sealed class PalletSlotObservation
    {
        public SlotCell? LastMeasured { get; set; }
        public bool KeepDuringTransfer { get; set; }
        public R4Observation R4 { get; set; }
    }

    private void OnPalletEquipmentChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(EquipItem.Received) or nameof(EquipItem.State) or nameof(EquipItem.Status))
            UpdatePallets();
    }

    private void OnPalletSwap(string dock)
    {
        _lastObservedSlots.Remove(dock);
        if (_store.Pallets?.Pallets.FirstOrDefault(p => p.Dock == dock) is { } previous)
            _palletsBeforeSwap.TryAdd(dock, previous);
        UpdatePallets();
    }

    private void UpdatePallets()
    {
        var r4Unavailable = _store.Links.Any(l => l.Owner == "R4" && l.Connected == false)
            || _store.Equip["cam3"] is { Received: true, State: EquipState.Down };
        if (r4Unavailable) _palletsWhileR4Unavailable = _store.Pallets;
        if (_store.Pallets is not { } pallets) return;

        var known = _store.PalletsKnown;
        if (!known) _lastObservedSlots.Clear();
        var canReadReport = known && !r4Unavailable && !ReferenceEquals(pallets, _palletsWhileR4Unavailable);
        var canWait = known && CanWaitForPalletObservation();
        var transferring = canWait && IsRobotTransferring();
        var cells = new List<SlotCell>();
        (PalletAText, PalletAStatus) = AddPalletRow(pallets, "A", canReadReport, r4Unavailable, canWait, transferring, cells);
        (PalletBText, PalletBStatus) = AddPalletRow(pallets, "B", canReadReport, r4Unavailable, canWait, transferring, cells);
        if (!Slots.SequenceEqual(cells)) Slots = cells;

        BinText = pallets.Bin is int bin && pallets.BinMax is int max ? $"{bin} / {max}" : DisplayText.UnknownText;
        SpareText = _store.PalletsKnown && pallets.Spare is int spare
            ? $"교체용 빈 팔레트 {spare}개" : $"교체용 빈 팔레트 {DisplayText.UnknownText}";
    }

    private bool CanWaitForPalletObservation()
    {
        if (!_store.R1ExtrasKnown || _store.State is not { Mode: ControlMode.Auto, Run: RunState.Running or RunState.Draining })
            return false;

        var robot = _store.Equip["robot"];
        return robot is not { Received: true, State: EquipState.Down or EquipState.Warn }
            and not { Received: true, Status: "로봇 수동 점검 중" };
    }

    private bool IsRobotTransferring()
    {
        var robot = _store.Equip["robot"];
        // R1은 같은 주기에 line/discs → line/pallets → line/equip을 발행한다.
        return robot is { Received: true, State: EquipState.Run, Status: "이송 작업 중" }
            || (_store.DiscsReceived && _store.Discs.Any(d => d.Location == DiscLocation.Robot));
    }

    private bool WaitingForReplacement(PalletInfo pallet)
    {
        if (!_palletsBeforeSwap.TryGetValue(pallet.Dock, out var previous)) return false;

        // R1은 교체가 끝난 도크의 적재 번호를 비운다. 기존 번호가 그대로인 보고는 계속 대기한다.
        if (ReferenceEquals(previous, pallet) || (previous.Slots.Any(n => n is not null) && previous.Slots.SequenceEqual(pallet.Slots)))
            return true;
        if (pallet.SlotStates is { } states && states.All(s => s == SlotState.Unknown)) return true;
        _palletsBeforeSwap.Remove(pallet.Dock);
        return false;
    }

    private (string Title, string Status) AddPalletRow(PalletsInfo pallets, string dock, bool canReadReport,
        bool r4Unavailable, bool canWait, bool transferring, List<SlotCell> cells)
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
        if (swapping) _palletsBeforeSwap.TryAdd(dock, pallet);
        var valid = !swapping && pallet.SlotStatesValid && (states is null || states.Count == count)
            && (canReadReport ? !WaitingForReplacement(pallet) : !_palletsBeforeSwap.ContainsKey(dock));
        PalletSlotObservation[]? observed = null;
        if (_store.PalletsKnown && valid && states is not null)
        {
            if (!_lastObservedSlots.TryGetValue(dock, out observed) || observed.Length != count)
                _lastObservedSlots[dock] = observed = Enumerable.Range(0, count).Select(_ => new PalletSlotObservation()).ToArray();
        }
        else if (_store.PalletsKnown && valid && _lastObservedSlots.TryGetValue(dock, out var cached) &&
            cached.Length == count && (r4Unavailable || cached.Any(slot => slot.R4 != R4Observation.Current)))
            observed = cached;    // 구형 보고의 적재 번호만으로는 CAM3 복구를 확인할 수 없다.
        else
            _lastObservedSlots.Remove(dock);

        var keepLast = canWait && pallet.State is "LOADING" or "FULL";
        // 팔레트 보고가 로봇 복귀보다 먼저 도착해도 이송 중에는 기존 실측을 표시한다.
        var showMeasurement = canReadReport && valid && !(keepLast && transferring && observed is not null);
        var top = dock == "A" ? DiagramLayout.SlotAY : DiagramLayout.SlotBY;
        var row = new SlotCell[count];
        for (var i = 0; i < count; i++)
        {
            var x = DiagramLayout.SlotX + i * DiagramLayout.SlotPitch;
            var no = pallet.Slots[i];
            var reported = valid ? states?[i] : null;
            var observation = observed?[i];
            if (observation is not null)
                UpdateR4Observation(observation, reported, r4Unavailable, showMeasurement);
            var waitingForR4 = observation?.R4 is R4Observation.WaitingForUnknown or R4Observation.WaitingForMeasurement;
            var state = showMeasurement && !waitingForR4
                ? reported ?? (no is null ? SlotState.Empty : SlotState.Occupied)
                : SlotState.Unknown;
            var cell = state switch
            {
                SlotState.Occupied => new SlotCell(no is int n ? $"{n:00}" : "", true, x, top,
                    TipText: states is null ? null : no is int m ? $"#{m:00} 적재 (CAM3 점유)" : "번호 없는 점유 (CAM3 점유 · R1 적재 기록 없음)"),
                SlotState.Empty => new SlotCell("", false, x, top, TipText: states is null ? null : "비움 (CAM3)"),
                _ => new SlotCell("?", false, x, top, Unknown: true, TipText: "칸 점유 미확인"),
            };
            if (observation is not null)
            {
                if (!cell.Unknown && reported is not null)
                {
                    observation.LastMeasured = cell;
                    observation.KeepDuringTransfer = true;
                }
                else if (cell.Unknown && observation.LastMeasured is { } last && (waitingForR4 ||
                    (keepLast && observation.KeepDuringTransfer && (transferring || last.RefreshPending))))
                {
                    cell = last.RefreshPending ? last : last with { RefreshPending = true, TipText = $"{last.Tip} · 갱신 대기" };
                    observation.LastMeasured = cell;
                }
                else observation.KeepDuringTransfer = false;
            }
            row[i] = cell;
        }
        cells.AddRange(row);

        if (canReadReport && swapping) return (title, "교환 중 · 미확인");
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

    private static void UpdateR4Observation(PalletSlotObservation observation, SlotState? reported, bool unavailable,
        bool canUseMeasurement)
    {
        // R1은 연결이 끊긴 칸을 UNKNOWN으로 발행하고, CAM3 실측이 돌아오면 점유/비움을 다시 발행한다.
        if (unavailable && (observation.R4 == R4Observation.Current || reported is SlotState.Empty or SlotState.Occupied))
            observation.R4 = R4Observation.WaitingForUnknown;

        if (observation.R4 == R4Observation.Current) return;
        if (reported == SlotState.Unknown)
            observation.R4 = R4Observation.WaitingForMeasurement;
        else if (canUseMeasurement && observation.R4 == R4Observation.WaitingForMeasurement &&
            reported is SlotState.Empty or SlotState.Occupied)
            observation.R4 = R4Observation.Current;
    }
}
