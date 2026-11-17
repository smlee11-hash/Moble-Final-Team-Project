using System.Diagnostics;
using System.Text.Json;
using Moble.LineContracts;

namespace LineController;

internal sealed partial class IntegratedLine
{
    private static readonly Dictionary<string, string> StateReplyTopics = new()
    {
        ["line/r3/reply"] = "r3", ["line/r4/reply"] = "r4", ["line/r5/reply"] = "r5", ["mes/line/reply"] = "mes",
    };

    private void ReportDevice(string topic, JsonElement body)
    {
        if (StateReplyTopics.TryGetValue(topic, out string? device) && _polls.TryGetValue(device, out var poll)
            && poll.Id == body.Str("cmdId") && body.Str("status") != "ACK")
        {
            _polls.Remove(device);
            ReportReady(device, body, poll.Sent);
            return;
        }
        if (topic == "mes/line/event/result")
        {
            if (body.Str("eventId") is { } eventId)
            {
                // R6의 DB 저장 완료 응답만 재전송 대기 파일을 지운다. 일반 저장 실패는 기존 재전송을 유지한다.
                if (body.Str("type") == "EVENT_SAVED")
                    pendingMes.Confirm(eventId);
                else if (body.Str("type") == "EVENT_CONFLICT" && pendingMes.HoldConflict(eventId))
                    log.Write("mes-event-conflict", new { eventId, reason = body.Str("reason") ?? "동일 이벤트 ID에 다른 본문이 이미 저장됐습니다." });
            }
            return;
        }
        if (topic == "mes/line/reply")
        {
            ReportSwap(body);
            return;
        }
        if (topic == "line/r4/event" && body.Str("type") == "SLOT_STATE")
        {
            if (body.Str("slot") is { } slot && _slots.ContainsKey(slot))
            {
                _camEmptySlots.Remove(slot);
                if (!_blockedDocks.Contains(slot[..1]) && body.IsTrue("palletPresent") && body.Str("state") == "EMPTY")
                    _camEmptySlots[slot] = DateTimeOffset.UtcNow.AddSeconds(7);
                if (Wafer is { } candidate)
                    candidate.ReportSlotState(slot, IsCamSlotEmpty(slot) ? SlotObservation.Empty : SlotObservation.Unknown,
                        body.IsTrue("palletPresent"));
            }
            return;
        }
        if (Wafer is not { Completed: false } wafer)
            return;
        if (topic == "line/r3/event")
            ReportInspection(wafer, body);
        else if (topic is "line/r4/event" or "line/r4/reply")
            ReportRobot(wafer, body);
        else if (topic is "line/r5/event" or "line/r5/reply")
            ReportMark(wafer, body);
    }

    private void ReportReady(string device, JsonElement body, long requestTimestamp)
    {
        var receivedAt = DateTimeOffset.UtcNow;
        _linkObservations[device] = (receivedAt, (int)Stopwatch.GetElapsedTime(requestTimestamp).TotalMilliseconds);
        _devicesReported.Add(device);
        bool ready = device == "mes" ? body.IsTrue("mesOnline") : body.IsTrue("ready");
        if (!ready)
            _readyUntil.Remove(device);
        else
            _readyUntil[device] = receivedAt + DeviceReplyLifetime;
        switch (device)
        {
            case "r3":
                string? session = body.Str("sessionId");
                if (ready && _cam1Session is not null && _cam1Session != session && Wafer is { Completed: false })
                    _readyUntil.Remove(device);
                _cam1Session = session;
                _lastPassSeq = body.Int("lastPassSeq") ?? -1;
                _cam1ZoneEmpty = ready && body.IsTrue("zoneEmpty");
                if (_cam1Session is null || _lastPassSeq < 0)
                    _readyUntil.Remove(device);
                break;
            case "r4" when !ready:
                _camEmptySlots.Clear();
                break;
            case "r5":
                _penClear = ready && body.IsTrue("penClear");
                _loadPositionClear = ready && body.IsTrue("loadPositionClear");
                break;
            case "mes":
                _agvStatus = body.Str("agvState");
                _agvIdle = ready && _agvStatus == "IDLE";
                _mesWritable = ready && body.IsTrue("dbWritable");
                break;
        }
    }

    private void ReportInspection(SingleWaferCycle wafer, JsonElement body)
    {
        if (body.Str("type") is not ("INSPECTED" or "INSPECT_FAIL") || body.Str("inspectionId") is not { } id ||
            body.Str("sessionId") is not { } session || body.Int("passSeq") is not int sequence)
            return;

        var verdict = body.Str("type") == "INSPECT_FAIL" ? InspectionVerdict.Unknown : body.Str("verdict") switch
        {
            "OK" => InspectionVerdict.Ok,
            "NG" => InspectionVerdict.Ng,
            _ => InspectionVerdict.Unknown,
        };
        var defects = new List<MarkTarget>();
        if (body.TryGetProperty("defects", out var array) && array.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in array.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object && item.Str("die") is { } die &&
                    item.TryGetProperty("markMm", out var point) && point.ValueKind == JsonValueKind.Object &&
                    Number(point, "x") is double x && Number(point, "y") is double y)
                    defects.Add(new MarkTarget(die, x, y));
            }
        }
        wafer.ReportInspection(new WaferInspection(id, session, sequence, body.Int("discNo"),
            verdict, body.Str("markFrame"), defects));
        if (wafer.Inspection?.Id == id && _inspectionRecorded != wafer.CycleId)
        {
            _inspectionRecorded = wafer.CycleId;
            _cycleProgress = DateTimeOffset.UtcNow;
            RecordMes("INSPECTION_RESULT", wafer, body.Clone());
        }
    }

    private void ReportRobot(SingleWaferCycle wafer, JsonElement body)
    {
        string? id = body.Str("cmdId");
        switch (body.Str("type"))
        {
            case "STATION_ARRIVED" when body.Str("arrivalId") is { } arrivalId:
                bool newArrival = wafer.Arrival is null;
                wafer.ReportArrival(new WaferArrival(arrivalId, body.Int("discNo")));
                if (newArrival && wafer.Arrival is not null)
                    _cycleProgress = DateTimeOffset.UtcNow;
                break;
            case "SLOT_VERIFIED" when id is not null && body.Str("slot") is { } slot:
                var state = body.Str("state") switch
                {
                    "OCCUPIED" => SlotObservation.Occupied, "EMPTY" => SlotObservation.Empty, _ => SlotObservation.Unknown,
                };
                var angle = body.Str("angleResult") switch
                {
                    "OK" => SlotAngle.Ok, "NG" => SlotAngle.Ng, _ => SlotAngle.Unknown,
                };
                wafer.ReportLoadingVerification(id, slot, state, angle);
                break;
            case "RELEASED" when id is not null:
                wafer.Reject?.ReportRobotHandoff(id, released: true);
                break;
            case "CLEAR_AUX" when id is not null:
                wafer.Reject?.ReportRobotHandoff(id, clearAux: true);
                break;
        }
        if (id is not null && (id == wafer.Pickup?.CmdId || id == wafer.Reject?.Pickup.CmdId))
        {
            if (body.Str("status") == "ERR")
            {
                wafer.ReportPickupFailed(id);
                throw new InvalidOperationException($"R4 이송 실패 · {body.Str("reason") ?? id}");
            }
            if (body.Str("status") == "DONE")
                wafer.ReportRobotReturned(id);
        }
    }

    private void ReportMark(SingleWaferCycle wafer, JsonElement body)
    {
        if (wafer.Reject is not { } reject)
            return;
        string? id = body.Str("cmdId");
        string? arrivalId = body.Str("arrivalId");
        switch (body.Str("type"))
        {
            case "AUX_AT_MARK" when arrivalId is not null:
                bool firstArrival = reject.MarkArrivalId is null;
                reject.ReportAtMark(arrivalId, body.Int("discNo"));
                if (firstArrival && reject.MarkArrivalId is not null)
                    EmitEvent("PLACED", wafer.Inspection?.DiscNo ?? wafer.Arrival?.DiscNo, to: "보조 벨트");
                break;
            case "AUX_DISC_STOPPED" when id is not null && arrivalId is not null:
                reject.ReportDiscStopped(id, arrivalId, body.IsTrue("stopped"));
                break;
            case "PEN_CLEAR" when id is not null:
                reject.ReportMarkProgress(id, penClear: true);
                break;
            case "MARK_VERIFIED" when id is not null && body.TryGetProperty("results", out var results) &&
                results.ValueKind == JsonValueKind.Array:
                var observations = new Dictionary<string, MarkObservation>();
                foreach (var item in results.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object && item.Str("die") is { } die)
                        observations[die] = item.Str("result") switch
                        {
                            "OK" => MarkObservation.Ok, "MISSING" => MarkObservation.Missing,
                            "OUTSIDE" => MarkObservation.Outside, _ => MarkObservation.Unknown,
                        };
                }
                reject.ReportMarkVerification(id, observations);
                break;
            case "AUX_DISCHARGED" when arrivalId is not null:
                reject.ReportDischarge(arrivalId, binConfirmed: true);
                break;
            case "AUX_EMPTY" when arrivalId is not null:
                reject.ReportDischarge(arrivalId, beltEmpty: true);
                break;
        }
        if (id is null || reject.ActiveMarkId != id)
            return;
        if (body.Str("status") == "ERR")
            throw new InvalidOperationException($"R5 마킹 실패 · {body.Str("reason") ?? id}");
        if (body.Str("status") == "DONE")
            reject.ReportMarkProgress(id, done: true);
    }

    private void AdvanceWafer(SingleWaferCycle wafer, CancellationToken token)
    {
        // 수신 순서가 바뀌어도 기존 공정 객체가 명령 ID와 확인값을 대조한 뒤 한 번만 명령을 만든다.
        foreach (string slot in _slots.Keys)
            wafer.ReportSlotState(slot, IsCamSlotEmpty(slot) ? SlotObservation.Empty : SlotObservation.Unknown, true);
        if (wafer.TryRequestPickup(_state, 0) == PickupDecision.Requested && wafer.Pickup is { } pick)
        {
            _cycleProgress = DateTimeOffset.UtcNow;
            Send("line/r4/cmd", new { pick.CmdId, cmd = "PICK_OK", pick.ArrivalId, pick.Slot, pick.TargetAngleDeg });
        }

        if (wafer.Reject is null && wafer.TryRequestRejectPickup(_state, !_auxOn, _loadPositionClear, _penClear) is { } rejectPick)
        {
            _cycleProgress = DateTimeOffset.UtcNow;
            Send("line/r4/cmd", new { rejectPick.Pickup.CmdId, cmd = "PICK_NG", rejectPick.Pickup.ArrivalId });
        }
        if (wafer.Reject is not { } reject)
            return;

        if (reject.TryStartTransfer(_penClear) is { } transfer)
            StepAux(reject, transfer, true, token);
        if (reject.TryStopAtMark() is { } stop)
            StepAux(reject, stop, false, token);
        if (reject.TryCheckDiscStopped() is { } check)
            Send("line/r5/cmd", new { cmdId = check, cmd = "CHECK_DISC_STOP", arrivalId = reject.MarkArrivalId });
        if (reject.TryRequestMark() is { } mark)
        {
            _cycleProgress = DateTimeOffset.UtcNow;
            EmitEvent("MARK_START", mark.DiscNo, "마킹 요청");
            Send("line/r5/cmd", new { mark.CmdId, cmd = "MARK", mark.ArrivalId, mark.DiscNo, mark.MarkFrame,
                targets = mark.Targets.Select(t => new { t.Die, markMm = new { t.X, t.Y } }).ToArray() });
        }
        if (reject.Outcome is MarkOutcome.Ok or MarkOutcome.Failed && _markRecorded != wafer.CycleId)
        {
            _markRecorded = wafer.CycleId;
            EmitEvent("MARK_DONE", wafer.Inspection?.DiscNo, reject.Outcome == MarkOutcome.Ok ? "마킹 성공" : "마킹 실패");
            foreach (var (die, observation) in reject.VerifiedDies)
                RecordMes("MARK_RESULT", wafer, new { markRequestId = observation.CmdId, die,
                    result = observation.Result.ToString().ToUpperInvariant(), source = "CAM2" }, die);
        }
        if (reject.TryStartDischarge() is { } discharge)
            StepAux(reject, discharge, true, token);
        if (reject.TryStopAfterDischarge() is { } discharged)
            StepAux(reject, discharged, false, token);
    }

    private void StepAux(RejectWaferCycle reject, string id, bool run, CancellationToken token)
    {
        Belt("AUX", run, id, token);
        reject.ReportBeltOutput(id, run);
        _cycleProgress = DateTimeOffset.UtcNow;
    }

    private void RecordMes(string type, SingleWaferCycle wafer, object detail, string? eventPart = null)
    {
        string eventId = eventPart is null ? $"{wafer.CycleId}-{type}" : $"{wafer.CycleId}-{type}-{eventPart}";
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(detail, LineMessageJson.Options));
        var record = new Dictionary<string, object?>
        {
            ["event"] = type, ["eventId"] = eventId, ["runId"] = _runId, ["cycleId"] = wafer.CycleId,
            ["discNo"] = wafer.Inspection?.DiscNo ?? wafer.Arrival?.DiscNo, ["ts"] = DateTimeOffset.UtcNow,
        };
        foreach (var field in document.RootElement.EnumerateObject())
            record.TryAdd(field.Name, field.Value.Clone());
        // R6가 처음 발행과 재전송을 같은 저장 건으로 판단하도록 ID와 본문을 그대로 보관한다.
        var entry = pendingMes.Save(eventId, JsonSerializer.SerializeToElement(record, LineMessageJson.Options));
        entry.LastSent = DateTimeOffset.UtcNow;
        Send("line/mes/event", entry.Body);
    }

    private void RequestSwaps()
    {
        if (!Ready("mes") || !_agvIdle || _swapJobs.Count != 0 || Wafer is { Completed: false })
            return;
        foreach (string dock in new[] { "A", "B" })
        {
            if (_blockedDocks.Contains(dock) || !_slots.Values.Where(s => s.SlotId.StartsWith(dock, StringComparison.Ordinal))
                .All(s => s.State == LoadingSlotState.Occupied))
                continue;
            string id = NewId();
            _blockedDocks.Add(dock);
            _swapJobs[dock] = id;
            _swapStarted[dock] = DateTimeOffset.UtcNow;
            foreach (string slot in _slots.Keys.Where(name => name.StartsWith(dock, StringComparison.Ordinal)))
                _camEmptySlots.Remove(slot);
            Send("line/mes/cmd", new { cmd = "SWAP_REQUEST", jobId = id, dock });
            break;
        }
    }

    private void ReportSwap(JsonElement body)
    {
        if (body.Str("dock") is not { } dock || !_swapJobs.TryGetValue(dock, out string? id) || id != body.Str("jobId"))
            return;

        if (body.Str("type") == "SWAP_DONE" && body.IsTrue("fullRemoved") && body.IsTrue("emptyPlaced"))
        {
            _swapJobs.Remove(dock);
            _swapStarted.Remove(dock);
            _blockedDocks.Remove(dock);
            foreach (string slot in _slots.Keys.Where(name => name.StartsWith(dock, StringComparison.Ordinal)).ToArray())
                _slots[slot] = new LoadingSlot(slot);
            EmitEvent("AGV_SWAP", detail: "빈 팔레트 배치 완료", to: dock);
        }
        else if (body.Str("type") is "SWAP_ERR" or "SWAP_DONE")
        {
            _swapStarted.Remove(dock);
            log.Write("swap-unconfirmed", new { dock, jobId = id });
        }
    }

    private static double? Number(JsonElement body, string name) =>
        body.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out double value)
            ? value : null;
}
