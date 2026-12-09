using WaferMes.Data;

namespace WaferMes.Services;

// REST·MQTT로 내보내는 모양 (JSON 이름은 snake_case로 자동 변환: StateLabel → state_label)

public sealed record DieDto(string Die, string Status, string? Type, double? XMm, double? YMm, double? AreaMm2);
public sealed record MarkDto(string Die, double? XMm, double? YMm, bool? Inside, double? ErrMm, bool Skipped);

public sealed record DiscDto(
    long Id, int? Disc, int Pass, long? LotId, string Result, string? UnknownReason, string State, string StateLabel,
    double? AngleDeg, string? Pallet, int? Slot, double? NotchErrDeg, bool OnHold, string? InspectedAt, string? FinishedAt,
    List<DieDto> Dies, List<MarkDto> Marks, string? RunId = null, bool? SlotAngleOk = null, bool BinEstimated = false,
    string? CycleId = null, int? RecipeVersion = null, string? LotCheck = null);

public sealed record AlarmDto(
    long Id, string Code, string Name, string Level, string Source, string? Equip, int? Disc, string? Message,
    string? RaisedAt, string? AckedAt, string? AckedBy, string? ClearedAt, double? DurationS);

public sealed record LotDto(
    long Id, string LotNo, string Status, int? PlannedQty, int Fed, string? Operator, object? Recipe,
    string? StartedAt, string? EndedAt);

public sealed record SlotDto(int? Disc, long DiscId, double? NotchErrDeg, string PlacedAt);
public sealed record PalletDto(string Code, string? Dock, string Status, int Trips, List<SlotDto?> Slots, int Filled);
public sealed record DockDto(string Dock, string Kind, PalletDto? Pallet);
public sealed record AgvTaskDto(
    string CmdId, string Dock, string? Full, string? Spare, string Status, string? Step, string Trigger, int Retries,
    string? Error, string CreatedAt, string? DoneAt, bool RecoveryPending);
public sealed record PalletMapDto(List<DockDto> Docks, List<PalletDto> Moving, List<AgvTaskDto> Tasks, int SlotsPerPallet);

public sealed record OpResult(bool Ok, string? Msg = null)
{
    public static OpResult Fail(string m) => new(false, m);
}

public static class Fmt
{
    public static string Iso(DateTime d) => d.ToString("yyyy-MM-dd'T'HH:mm:ss");
    public static string? Iso(DateTime? d) => d.HasValue ? Iso(d.Value) : null;
    public static string IsoMs(DateTime d) => d.ToString("yyyy-MM-dd'T'HH:mm:ss.fff");

    public static AlarmDto Alarm(Alarm a, DateTime now)
    {
        var dur = ((a.ClearedAt ?? now) - a.RaisedAt).TotalSeconds;
        return new(a.Id, a.Code, Names.AlarmName(a.Code), a.Level, a.Source, a.Equip, a.DiscNo, a.Message,
            Iso(a.RaisedAt), Iso(a.AckedAt), a.AckedBy, Iso(a.ClearedAt), Math.Round(dur, 1));
    }

    public static LotDto Lot(Lot l) => new(l.Id, l.LotNo, l.Status, l.PlannedQty, l.FedCount, l.Operator,
        Json.Node(l.RecipeSnapshot), Iso(l.StartedAt), Iso(l.EndedAt));
}
