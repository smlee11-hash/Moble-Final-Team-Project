using System.Text.Json;

namespace LineController;

internal sealed partial class IntegratedLine
{
    private const string MesDiscCommandTopic = "mes/line/cmd";
    private const string MesDiscResultTopic = "line/mes/cmd/result";
    private readonly Dictionary<string, MesDiscReply> _mesDiscReplies = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _holdsWaitingForCompletion = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string RunId, int DiscNo)> _finishedDiscs = new(StringComparer.Ordinal);
    private DiscHold? _discHold;

    private sealed record DiscHold(string CmdId, string CycleId, int DiscNo);
    private sealed record MesDiscReply(string CmdId, string Result, string? Reason);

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
        var candidates = new[] { Wafer, _auxiliaryWafer }.OfType<SingleWaferCycle>()
            .Where(wafer => !wafer.Completed &&
                (wafer.Arrival?.DiscNo ?? wafer.Inspection?.DiscNo) == disc &&
                (cycleId is null ? runId is not null && runId == _runId
                    : wafer.CycleId == cycleId && (runId is null || runId == _runId)))
            .ToArray();
        bool finished = cycleId is null
            ? runId is not null && _finishedDiscs.Values.Contains((runId, disc))
            : _finishedDiscs.TryGetValue(cycleId, out var recorded) &&
                recorded.DiscNo == disc && (runId is null || recorded.RunId == runId);
        if (finished && candidates.Length == 0)
        {
            ReplyMesDisc(id, "ALREADY_FINISHED");
            return;
        }

        if (finished || candidates is not [var wafer] ||
            (wafer.Inspection?.DiscNo is int inspected && inspected != disc))
        {
            ReplyMesDisc(id, "ERR", "요청한 원판 처리 건을 확인할 수 없습니다. 처리 건 번호와 원판 번호를 확인하세요.");
            return;
        }

        if (wafer.Pickup is not null || wafer.Reject is not null)
        {
            // 물리적으로 경로를 바꿀 수 있는 지점과 재검 위치가 확인되기 전에는 기존 이송을 끝까지 진행한다.
            _holdsWaitingForCompletion.Add(id, wafer.CycleId);
            ReplyMesDisc(id, "IN_MOTION");
            return;
        }

        if (wafer.Arrival?.DiscNo != disc || _discHold is not null)
        {
            ReplyMesDisc(id, "ERR", "받침에 있는 원판 번호 또는 기존 보류 상태를 확인하세요.");
            return;
        }

        _discHold = new DiscHold(id, wafer.CycleId, disc);
        ReplyMesDisc(id, "HOLD_APPLIED");
    }

    private void ReleaseMesDisc(string id, string? holdId, string? cycleId, int disc)
    {
        // R6는 해제에 운전 ID 대신 원래 HOLD_DISC의 명령 ID를 담는다.
        if (_discHold is not { } hold || hold.CmdId != holdId || hold.DiscNo != disc ||
            (cycleId is not null && cycleId != hold.CycleId) ||
            Wafer is not { Completed: false } wafer || wafer.CycleId != hold.CycleId)
        {
            ReplyMesDisc(id, "ERR", "현재 적용된 원판 보류와 해제 요청이 일치하지 않습니다.");
            return;
        }

        _discHold = null;
        _cycleProgress = DateTimeOffset.UtcNow;
        // 기존 운전 상태와 픽업 조건으로 다음 동작을 판단한다. 여기서 운전을 시작하지 않는다.
        ReplyMesDisc(id, "DONE");
    }

    private void CompleteMesDiscCommands(SingleWaferCycle completed)
    {
        if (_runId is { } runId && (completed.Arrival?.DiscNo ?? completed.Inspection?.DiscNo) is int disc)
            _finishedDiscs[completed.CycleId] = (runId, disc);

        foreach (string id in _holdsWaitingForCompletion
                     .Where(hold => hold.Value == completed.CycleId).Select(hold => hold.Key).ToArray())
        {
            _holdsWaitingForCompletion.Remove(id);
            RecordMes("SEPARATE_FAILED", completed, new
            {
                holdId = id, reason = "실물 재검 경로와 완료 확인 신호가 연결되지 않았습니다.",
            }, id);
            ReplyMesDisc(id, "ALREADY_FINISHED");
        }
    }

    private void ReplyMesDisc(string id, string result, string? reason = null)
    {
        var reply = new MesDiscReply(id, result, reason);
        _mesDiscReplies[id] = reply;
        Send(MesDiscResultTopic, reply);
    }
}
