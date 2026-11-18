using System.Text.Json;

namespace WpfHmi.Core.Mes.Http;

// ============================================================================
// R6 MES REST 응답 모양 그대로 (snake_case JSON ↔ 이 이름, MesMapper.Json).
// 근거: mes/src/WaferMes/Services/Dto.cs · Api.cs (11-18 main). 시각은 문자열 그대로 받아 MesMapper가 바꾼다.
// MES DTO가 공용 contracts로 옮겨지면 이 사본은 지운다 (결정사항 미정: MES Contracts.cs 통합 여부, R1·R6).
// ============================================================================

/// <summary>GET /api/discs 한 줄 · /api/discs/{no}의 disc (MES DiscDto).</summary>
public sealed record MesDisc(
    long Id, int? Disc, int Pass, long? LotId, string? Result, string? UnknownReason, string? State, string? StateLabel,
    double? AngleDeg, string? Pallet, int? Slot, double? NotchErrDeg, bool OnHold, string? InspectedAt, string? FinishedAt,
    List<MesDie>? Dies, List<MesMark>? Marks, string? RunId = null, bool? SlotAngleOk = null, bool BinEstimated = false);

public sealed record MesDie(string Die, string? Status, string? Type, double? XMm, double? YMm, double? AreaMm2);

public sealed record MesMark(string Die, double? XMm, double? YMm, bool? Inside, double? ErrMm, bool Skipped);

/// <summary>GET /api/discs/{no} — "7번 원판 어떻게 됐어?".</summary>
public sealed record MesDiscDetail(
    bool Ok, string? Story, MesDisc? Disc, string? Lot, List<MesTimeline>? Timeline, List<MesPass>? History, string? Msg = null);

public sealed record MesTimeline(string? Ts, string? Name, string? Label, string? Equip, JsonElement? Payload);

public sealed record MesPass(long Id, string? RunId, int Pass, string? Result, string? State, string? StateLabel, string? InspectedAt);

/// <summary>GET /api/alarms 한 줄 (MES AlarmDto).</summary>
public sealed record MesAlarm(
    long Id, string Code, string? Name, string? Level, string? Source, string? Equip, int? Disc, string? Message,
    string? RaisedAt, string? AckedAt, string? AckedBy, string? ClearedAt, double? DurationS);

/// <summary>GET /api/lots 한 줄. recipe = 로트 시작 때 고정한 레시피 사본.</summary>
public sealed record MesLot(long Id, string LotNo, string? Status, JsonElement? Recipe, string? StartedAt, string? EndedAt);

/// <summary>GET /api/health. received = MES가 받은 메시지 수 (늘면 새 기록).</summary>
public sealed record MesHealth(bool Mqtt, bool Db, long Received, string? Time);
