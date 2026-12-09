using System.Text.Json;
using System.Diagnostics;
using Moble.LineContracts;

namespace LineController;

internal sealed partial class IntegratedLine
{
    private const string MesDiscCommandTopic = "mes/line/cmd";
    private const string MesDiscResultTopic = "line/mes/cmd/result";
    private readonly Dictionary<string, MesDiscReply> _mesDiscReplies = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string RunId, int DiscNo)> _finishedDiscs = new(StringComparer.Ordinal);
    private DiscHold? _discHold;

    private enum RecheckPoint { Pickup, AuxEntry, Mark, Destination }
    private sealed record DiscHold(string CmdId, SingleWaferCycle Wafer, int DiscNo, RecheckPoint Point)
    {
        public string CycleId => Wafer.CycleId;
        public long RequestedAt { get; } = Stopwatch.GetTimestamp();
        public bool Applied { get; set; }
    }
    private sealed record MesDiscReply(string CmdId, string Result, string? Reason, string? HoldPoint);

    private void HandleMesDiscCommand(JsonElement body)
    {
        string? command = body.Str("cmd");
        string? id = body.Str("cmdId") ?? body.Str("id");
        if (command is not ("HOLD_DISC" or "RELEASE_DISC") || string.IsNullOrWhiteSpace(id))
            return;

        // MES가 같은 명령을 다시 보내면 기존 응답만 되돌려준다. 원판을 다시 보류하거나 해제하지 않는다.
        if (_mesDiscReplies.TryGetValue(id, out var previous))
        {
            Send(MesDiscResultTopic, previous);
            return;
        }

        if (command == "HOLD_DISC" && (_r1ConnectionId is null || body.Str("r1ConnectionId") != _r1ConnectionId))
        {
            ReplyMesDisc(id, "ERR", "현재 R1 연결에서 생성한 재검 요청인지 확인할 수 없습니다.");
            return;
        }

        if (body.Int("discNo") is not int disc)
        {
            ReplyMesDisc(id, "ERR", "원판 번호가 필요합니다.");
            return;
        }

        string? cycleId = body.Str("cycleId");
        if (body.TryGetProperty("cycleId", out var suppliedCycle) && suppliedCycle.ValueKind != JsonValueKind.Null &&
            string.IsNullOrWhiteSpace(cycleId))
        {
            ReplyMesDisc(id, "ERR", "원판 처리 건 번호를 확인하세요.");
            return;
        }

        if (command == "HOLD_DISC")
            HoldMesDisc(id, cycleId, body.Str("runId"), disc);
        else
            ReleaseMesDisc(id, body.Str("holdId"), cycleId, disc);
    }

    private void HoldMesDisc(string id, string? cycleId, string? runId, int disc)
    {
        // MES의 cycleId로 한 번의 투입을 식별한다. 이전 형식은 같은 번호의 과거 작업과 현재 작업을 구분할 수 있을 때만 적용한다.
        var candidates = ActiveWafers
            .Where(wafer => (wafer.Arrival?.DiscNo ?? wafer.Inspection?.DiscNo) == disc &&
                (cycleId is null ? runId is not null && runId == _runId
                    : wafer.CycleId == cycleId && (runId is null || runId == _runId)))
            .ToArray();
        bool finished = cycleId is null
            ? runId is not null && _finishedDiscs.Values.Contains((runId, disc))
            : _finishedDiscs.TryGetValue(cycleId, out var recorded) &&
                recorded.DiscNo == disc && (runId is null || recorded.RunId == runId);
        if (finished && candidates.Length == 0)
        {
            // 새 재검 요청은 진행 중인 원판에만 적용한다. 이미 접수한 건이 이송을 끝냈을 때의 응답은 기존 흐름에서 보낸다.
            ReplyMesDisc(id, "ERR", "이미 처리가 끝난 원판입니다. 현재 처리 중인 원판만 재검할 수 있습니다.");
            return;
        }

        if (finished || candidates is not [var wafer] ||
            (wafer.Inspection?.DiscNo is int inspected && inspected != disc))
        {
            ReplyMesDisc(id, "ERR", "현재 처리 중인 원판을 한 건으로 확인할 수 없습니다. 처리 건 번호와 원판 번호를 확인하세요.");
            return;
        }

        if (_discHold is not null || _state != RunState.Running || _drainPaused || _mode != ControlMode.Auto)
        {
            ReplyMesDisc(id, "ERR", "자동 운전 상태 또는 진행 중인 재검 요청을 확인하세요.");
            return;
        }

        if (RearNg is not null)
        {
            ReplyMesDisc(id, "ERR", "보조 벨트에 두 원판이 처리 중입니다. 앞 원판 수거 뒤 재검을 요청하세요.");
            return;
        }

        var point = wafer.Reject is { } reject
            ? reject.AtAuxEntry ? RecheckPoint.AuxEntry
                : reject.IsDischarging || reject.Outcome == MarkOutcome.Skipped ? RecheckPoint.Destination
                : RecheckPoint.Mark
            : wafer.Pickup is not null ? RecheckPoint.Destination : RecheckPoint.Pickup;
        _discHold = new(id, wafer, disc, point);
        _nextPoll = DateTimeOffset.MinValue;
        ReplyMesDisc(id, "IN_MOTION", holdPoint: RecheckPointName(point));
    }

    private void ReleaseMesDisc(string id, string? holdId, string? cycleId, int disc)
    {
        bool recovering = _state == RunState.Alarm && _activeAlarm is { } alarm && SupportsAutomaticAlarmClear(alarm.Code);
        // R6는 해제에 운전 ID 대신 원래 HOLD_DISC의 명령 ID를 담는다.
        if (_discHold is not { Applied: true } hold || hold.CmdId != holdId || hold.DiscNo != disc ||
            (cycleId is not null && cycleId != hold.CycleId) || _state != RunState.Paused && !recovering)
        {
            ReplyMesDisc(id, "ERR", "현재 적용된 원판 보류와 해제 요청이 일치하지 않습니다.");
            return;
        }

        _discHold = null;
        // 장비는 정지 상태를 유지한다. WPF의 별도 RUN에서 기존 처리 건을 이어간다.
        ReplyMesDisc(id, "DONE");
    }

    private void CompleteMesDiscCommands(SingleWaferCycle completed)
    {
        if (_runId is { } runId && (completed.Arrival?.DiscNo ?? completed.Inspection?.DiscNo) is int disc)
            _finishedDiscs[completed.CycleId] = (runId, disc);

    }

    private void ReplyMesDisc(string id, string result, string? reason = null, string? holdPoint = null)
    {
        var reply = new MesDiscReply(id, result, reason, holdPoint);
        _mesDiscReplies[id] = reply;
        Send(MesDiscResultTopic, reply);
    }
}
