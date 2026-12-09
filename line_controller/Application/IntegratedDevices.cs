using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Moble.LineContracts;

namespace LineController;

internal sealed partial class IntegratedLine
{
    private const string R5UnhealthyAlarm = "R5_UNHEALTHY";
    private const string R5UnhealthyReason = "R5 마킹 장치 이상 · CAM2와 플로터의 상태를 확인하세요.";
    private const string AuxMarkArrivalTimeoutAlarm = "AUX_MARK_ARRIVAL_TIMEOUT";
    private static readonly TimeSpan AuxMarkArrivalLimit = TimeSpan.FromSeconds(10);
    private DateTimeOffset _r5UnhealthyUntil;
    private (string CycleId, long StartedAt)? _auxMarkArrivalWait;

    private bool R5Unhealthy => _r5UnhealthyUntil > DateTimeOffset.UtcNow;

    private static readonly Dictionary<string, string> StateReplyTopics = new()
    {
        ["line/r3/reply"] = "r3", ["line/r4/reply"] = "r4", ["line/r5/reply"] = "r5", ["mes/line/reply"] = "mes",
    };

    private void ReportDevice(string topic, JsonElement body, long receivedAt, CancellationToken token)
    {
        if (ReportSoftwareStopReply(topic, body, receivedAt))
            return;
        bool softwareStopped = CurrentSoftwareStop is not null;
        if (!softwareStopped && ReportManualDeviceReply(topic, body, receivedAt))
            return;
        if (topic == "line/r3/reply" && ReportSnapTest(body))
            return;
        if (!softwareStopped && topic == "line/r4/reply" && body.Str("type") == "RESULT")
        {
            ReportRobotRecovery(body, receivedAt, token);
            return;
        }
        if (!softwareStopped && ReportLotStart(topic, body))
            return;
        ReportClearanceObservation(topic, body, receivedAt);
        if (StateReplyTopics.TryGetValue(topic, out string? device) && _polls.TryGetValue(device, out var poll)
            && poll.Id == body.Str("cmdId") && body.Str("status") != "ACK"
            && receivedAt >= poll.Sent && Stopwatch.GetElapsedTime(poll.Sent, receivedAt) < DeviceReplyLifetime
            && (device != "r4" || body.Str("type") == "STATE"))
        {
            _polls.Remove(device);
            ReportReady(device, body, poll.Sent, receivedAt);
            if (softwareStopped)
                ReportSoftwareStopState(device, body, poll.Sent, receivedAt);
            if (!softwareStopped && device == "r3")
                ConfirmLotStartClearance(poll.Id, token);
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
            ReportSwap(body, receivedAt);
            return;
        }
        if (softwareStopped)
            return;
        if (topic == "line/r4/event" && body.Str("type") == "SLOT_STATE")
        {
            if (body.Str("slot") is { } slot && _slots.ContainsKey(slot))
            {
                _camSlots.Remove(slot);
                if ((!_blockedDocks.Contains(slot[..1]) ||
                    _dockReservation is { HeldBeforeDispatch: true } held && held.Dock == slot[..1]) &&
                    body.IsTrue("palletPresent"))
                {
                    // CAM3의 같은 칸 관측을 화면에 쓰고, 신선한 EMPTY만 실제 적재 후보로 사용한다.
                    var state = body.Str("state") switch
                    {
                        "EMPTY" => SlotObservation.Empty,
                        "OCCUPIED" => SlotObservation.Occupied,
                        _ => SlotObservation.Unknown,
                    };
                    if (state != SlotObservation.Unknown)
                        _camSlots[slot] = (state, DateTimeOffset.UtcNow + DeviceReplyLifetime);
                }
                if (_nextSlotDuringTransfer?.SlotId == slot &&
                    (body.Str("state") == "OCCUPIED" || body.TryGetProperty("palletPresent", out var present) &&
                        present.ValueKind == JsonValueKind.False))
                    _nextSlotDuringTransfer = null;
                if (Wafer is { } candidate)
                    candidate.ReportSlotState(slot, !_blockedDocks.Contains(slot[..1]) && IsCamSlotEmpty(slot)
                        ? SlotObservation.Empty : SlotObservation.Unknown,
                        body.IsTrue("palletPresent"));
                ObserveRecoverySlot(slot, body, receivedAt);
            }
            return;
        }
        if (topic is "line/r4/event" or "line/r4/reply" && ObserveRecoveredRobotCommand(body))
            return;
        if (topic is "line/r4/event" or "line/r4/reply" &&
            body.Str("cmdId") is { } robotId && robotId == _activeRobotCommand)
        {
            if (body.Str("status") == "ERR")
            {
                var wafer = WaferForRobotCommand(robotId);
                wafer?.ReportPickupFailed(robotId);
                if (wafer?.Reject is not null)
                    _robotRecovery = new(wafer, robotId) { Status = "ERR" };
                SetRobotCommand(null);
                _nextPoll = DateTimeOffset.MinValue;
                Alarm($"R4 이송 실패 · {body.Str("reason") ?? robotId}", token, "R4_PICK_FAILED", affectedWafer: wafer);
                return;
            }
            if (body.Str("status") == "DONE")
            {
                // #139 연동: 원 명령 DONE이 칸 검증보다 먼저 와도 이송 ID를 보관해 검증이 끝날 때까지 지켜본다.
                if (WaferForRobotCommand(robotId) is { Pickup: { } placed } placedWafer && placed.CmdId == robotId &&
                    !placedWafer.LoadingCompleted)
                    _slotVerifyWait = new(placedWafer, robotId, Stopwatch.GetTimestamp());
                // 보완: PICK_NG도 원 DONE 뒤 RELEASED·CLEAR_AUX가 없으면 같은 방식으로 인계를 조회한다.
                else if (WaferForRobotCommand(robotId) is { Reject: { RobotHandoffComplete: false } } handedWafer)
                    _slotVerifyWait = new(handedWafer, robotId, Stopwatch.GetTimestamp());
                SetRobotCommand(null);
            }
        }
        // CAM2·플로터 보고는 보조 벨트의 원판에 연결한다. CAM1·CAM3 보고는 주 벨트의 원판에 연결한다.
        if (topic is "line/r5/event" or "line/r5/reply")
        {
            var target = body.Str("type") is "AUX_DISCHARGED" or "AUX_EMPTY" && body.Str("arrivalId") is { } arrivalId
                ? ActiveWafers.FirstOrDefault(wafer => wafer.Reject?.MarkArrivalId == arrivalId)
                : MarkingWafer;
            if (target is { Completed: false })
                ReportMark(target, body, receivedAt, token);
            return;
        }
        if (topic == "line/r3/event" && Wafer is { Completed: false } main)
        {
            if (body.Str("type") is "INSPECTED" or "INSPECT_FAIL" && !CheckCameraProgress(main, receivedAt, token) &&
                _activeAlarm?.Code is not (Cam1ResultUnconfirmed or StationArrivalUnconfirmed or WaferIdentityMismatch or "COMM_LOST"))
                ReportInspection(main, body, receivedAt);
            else if (body.Str("type") is "INSPECTED" or "INSPECT_FAIL")
                log.Write("inspection-not-applied", new { main.CycleId, body });
        }
        else if (topic is "line/r4/event" or "line/r4/reply")
        {
            // 받침 도착은 주 벨트 원판에, 로봇 결과는 명령 ID를 가진 원판에 연결한다.
            var target = body.Str("type") == "STATION_ARRIVED" ? Wafer : WaferForRobotCommand(body.Str("cmdId"));
            if (body.Str("type") == "STATION_ARRIVED" && (target is null ||
                CheckCameraProgress(target, receivedAt, token) ||
                _activeAlarm?.Code is Cam1ResultUnconfirmed or StationArrivalUnconfirmed or WaferIdentityMismatch or "COMM_LOST"))
                return;
            if (target is { Completed: false })
                ReportRobot(target, body, token);
        }
    }

    private void ReportReady(string device, JsonElement body, long requestTimestamp, long receivedTimestamp)
    {
        var receivedAt = DateTimeOffset.UtcNow;
        _linkObservations[device] = (receivedAt, (int)Stopwatch.GetElapsedTime(requestTimestamp).TotalMilliseconds);
        _devicesReported.Add(device);
        if (device == "r4")
        {
            ReportRobotState(body, requestTimestamp, receivedAt, receivedTimestamp);
            return;
        }
        bool ready = device == "mes" ? body.IsTrue("mesOnline") : body.IsTrue("ready");
        // 기존 R3·R5 실행본은 ready만 보낸다. healthy가 있으면 정상 작업 중의 ready:false를 장애로 보지 않는다.
        bool operational = device is "r3" or "r5" && body.TryGetProperty("healthy", out var health)
            ? health.ValueKind == JsonValueKind.True
            : ready;
        switch (device)
        {
            case "r3":
                _cam1ClearancePoll = body.Str("status") == "ERR" ? 0 : requestTimestamp;
                string? session = body.Str("sessionId");
                int passSeq = body.Int("lastPassSeq") ?? -1;
                if (session is null || passSeq < 0 ||
                    (_cam1Session is not null && _cam1Session != session && Wafer is { Completed: false }))
                    operational = false;
                else
                {
                    _cam1Session = session;
                    _lastPassSeq = passSeq;
                }
                _cam1ZoneEmpty = ready && operational && body.IsTrue("zoneEmpty");
                if (ready && operational && body.TryGetProperty("zoneEmpty", out var empty) &&
                    empty.ValueKind == JsonValueKind.False)
                    InvalidateFirstLotClearance();
                break;
            case "r5":
                // 실제 R5 이상 보고를 연결 만료, 작업 중 ready:false, 레시피 미확인과 구분한다.
                _r5UnhealthyUntil = body.TryGetProperty("healthy", out var r5Health) && r5Health.ValueKind == JsonValueKind.False
                    ? receivedAt + DeviceReplyLifetime : default;
                _r5ClearancePoll = body.Str("status") == "ERR" ? 0 : requestTimestamp;
                bool markIdReported = body.TryGetProperty("activeCmdId", out var activeMark);
                _r5ReportedNoActiveMark = _r5ClearancePoll != 0 && markIdReported && activeMark.ValueKind == JsonValueKind.Null;
                _plotterParked = ready && operational && body.IsTrue("penClear") &&
                    (!markIdReported || activeMark.ValueKind == JsonValueKind.Null);
                _r5RecoveryParked = _plotterParked && markIdReported && body.IsTrue("healthy");
                _penClear = operational && body.IsTrue("penClear");
                ObserveCam2Occupancy(body, requestTimestamp, operational);
                if (requestTimestamp >= _markRequestedAt && MarkingWafer?.Reject?.ActiveMarkId is { } expectedMark &&
                    body.Str("activeCmdId") is { } reportedMark && expectedMark != reportedMark)
                {
                    operational = false;
                    log.Write("r5-command-mismatch", new { expectedMark, reportedMark });
                }
                break;
            case "mes":
                _agvStatus = body.Str("agvState");
                _agvIdle = ready && _agvStatus == "IDLE";
                _mesWritable = ready && body.IsTrue("dbWritable");
                // R6가 계산한 교체 가능 수량만 사용한다. 0개와 응답 누락·미확인을 구분한다.
                _mesAvailableSpare = ready && body.Str("status") != "ERR" && body.Int("spare") is int spare && spare >= 0
                    ? spare : null;
                break;
        }
        if (ready && operational)
            _readyUntil[device] = receivedAt + DeviceReplyLifetime;
        else
            _readyUntil.Remove(device);
        if (operational)
            _operationalUntil[device] = receivedAt + DeviceReplyLifetime;
        else
            _operationalUntil.Remove(device);
        ReportPreviousRecipeSnapshot(device, body, ready && operational, requestTimestamp);
        ReportActiveRecipeSnapshot(device, body, operational, requestTimestamp);
    }

    private void ReportInspection(SingleWaferCycle wafer, JsonElement body, long receivedAt)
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
            verdict, body.Str("markFrame"), defects), receivedAt);
        if (wafer.Inspection?.Id == id && _inspectionRecorded != wafer.CycleId)
        {
            _inspectionRecorded = wafer.CycleId;
            _cycleProgress = DateTimeOffset.UtcNow;
            // CAM1이 밀대 복귀보다 먼저 검사할 수 있다. 공급 결과와 EXIT_IR을 기록한 뒤 검사 수량과 이력을 반영한다.
            if (_pendingFeed is { } feed && ReferenceEquals(feed.Wafer, wafer))
                feed.EarlyInspection = (body.Clone(), defects);
            else
                PublishInspection(wafer, body, defects);
        }
    }

    private void PublishInspection(SingleWaferCycle wafer, JsonElement body, IReadOnlyList<MarkTarget> defects)
    {
        var inspection = wafer.Inspection!;
        string result = inspection.Verdict.ToString().ToUpperInvariant();
        string type = inspection.Verdict == InspectionVerdict.Unknown ? "INSPECT_FAIL" : "INSPECTED";
        var dies = new Dictionary<string, string>(StringComparer.Ordinal);
        if (body.TryGetProperty("dies", out var states) && states.ValueKind == JsonValueKind.Object)
        {
            foreach (var field in states.EnumerateObject())
            {
                if (field.Name is ("D1" or "D2" or "D3" or "D4") && field.Value.ValueKind == JsonValueKind.String &&
                    field.Value.GetString() is ("OK" or "NG") && result != "UNKNOWN")
                    dies[field.Name] = field.Value.GetString()!;
            }
        }

        if (result == "NG")
        {
            foreach (var defect in defects.Where(defect => defect.IsValid))
                dies[defect.Die] = "NG";
        }

        var coords = defects.Where(defect => defect.IsValid).ToLookup(defect => defect.Die);
        var kinds = body.TryGetProperty("defects", out var input) && input.ValueKind == JsonValueKind.Array
            ? input.EnumerateArray().Where(defect => defect.ValueKind == JsonValueKind.Object).ToArray() : [];
        var reportedDies = dies.Select(pair => new
        {
            Die = pair.Key, State = pair.Value, Point = coords[pair.Key].FirstOrDefault(),
            Kind = kinds.FirstOrDefault(defect => defect.Str("die") == pair.Key) is { ValueKind: JsonValueKind.Object } defect
                ? defect.Str("type") : null,
        }).ToArray();
        string? reason = body.Str("reason");
        double? angle = Number(body, "angleDeg");
        int? procMs = body.Int("procMs");

        // MES는 name과 result로 검사 이력을 만들고, dies 배열에서 다이별 상태·결함을 저장한다.
        // 공정 이벤트 이름과 저장·재전송에 쓰는 이벤트 ID 형식은 유지한다.
        var mes = JsonNode.Parse(body.GetRawText())!.AsObject();
        mes["name"] = type;
        mes["result"] = result;
        mes["dies"] = JsonSerializer.SerializeToNode(reportedDies.Select(die => new
        {
            die = die.Die, status = die.State, type = die.Kind, x_mm = die.Point?.X, y_mm = die.Point?.Y,
        }), LineMessageJson.Options);
        RecordMes("INSPECTION_RESULT", wafer, mes);
        CountInspection(wafer, inspection.Verdict);

        // WPF는 검사 결과를 line/event의 inspection에 담아 표시한다. 미판독 번호는 만들어 넣지 않는다.
        var ts = DateTimeOffset.UtcNow;
        var wpf = inspection.DiscNo is int disc ? new
        {
            disc, ts, result, angleDeg = angle, procMs, failReason = reason,
            dies = reportedDies.Select(die => new
            {
                name = die.Die, state = die.State, xMm = die.Point?.X, yMm = die.Point?.Y,
            }).ToArray(),
        } : null;
        Send(LineTopics.Event, new { id = ++_eventId, ts, type, disc = inspection.DiscNo, inspection = wpf, detail = reason });
    }

    private void ReportRobot(SingleWaferCycle wafer, JsonElement body, CancellationToken token)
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
                ApplyPlacementVerification(wafer, id, slot, state, angle, token);
                break;
            case "RELEASED" when id is not null:
                wafer.Reject?.ReportRobotHandoff(id, released: true);
                break;
            case "CLEAR_AUX" when id is not null:
                wafer.Reject?.ReportRobotHandoff(id, clearAux: true);
                break;
        }
        if (id is not null && body.Str("status") == "DONE")
            wafer.ReportRobotReturned(id);
    }

    private void ReportMark(SingleWaferCycle wafer, JsonElement body, long receivedAt, CancellationToken token)
    {
        if (wafer.Reject is not { } reject)
            return;
        string? id = body.Str("cmdId");
        string? arrivalId = body.Str("arrivalId");
        switch (body.Str("type"))
        {
            case "AUX_AT_MARK" when arrivalId is not null:
                if (AuxMarkArrivalExpired(wafer, receivedAt))
                    break;
                bool firstArrival = reject.MarkArrivalId is null;
                if (firstArrival && _acceptedMarkArrivals.Contains(arrivalId))
                    break;
                reject.ReportAtMark(arrivalId, body.Int("discNo"));
                if (firstArrival && reject.MarkArrivalId is not null)
                {
                    _acceptedMarkArrivals.Add(arrivalId);
                    EmitEvent("PLACED", wafer.Inspection?.DiscNo ?? wafer.Arrival?.DiscNo, to: "보조 벨트");
                }
                break;
            case "AUX_DISC_STOPPED" when id is not null && arrivalId is not null:
                if (UseAuxClamp && reject.IsCurrentStopCheck(id, arrivalId) && !body.IsTrue("stopped"))
                {
                    Alarm(body.Str("reason") ?? "CAM2의 원판 정지를 확인하지 못했습니다.", token, ClampAlarmCode,
                        auxiliaryFirst: true, affectedWafer: wafer);
                    return;
                }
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
                    if (item.ValueKind != JsonValueKind.Object || item.Str("die") is not { } die)
                        continue;
                    MarkObservation? observation = item.Str("result") switch
                    {
                        "OK" => MarkObservation.Ok, "MISSING" => MarkObservation.Missing,
                        "OUTSIDE" => MarkObservation.Outside, "UNKNOWN" => MarkObservation.Unknown,
                        _ => null,
                    };
                    if (observation is { } result)
                        observations[die] = result;
                }
                reject.ReportMarkVerification(id, observations);
                break;
            case "AUX_DISCHARGED" when _state != RunState.Alarm && arrivalId is not null &&
                _ngExitWatch?.Wafer != wafer && !HasAuxiliaryPredecessor(wafer):
                // 수거 IR 상태가 없는 기존 실행본은 R5의 도착 ID로 수거 확인을 받는다.
                if (reject.ReportDischarge(arrivalId, binConfirmed: true))
                    RecordMes("AUX_DISCHARGED", wafer, new { });
                break;
            case "AUX_EMPTY" when _state != RunState.Alarm && arrivalId is not null &&
                _ngExitWatch?.Wafer != wafer && !HasAuxiliaryPredecessor(wafer):
                reject.ReportDischarge(arrivalId, beltEmpty: true);
                break;
        }
        if (id is null || reject.ActiveMarkId != id)
            return;
        if (body.Str("status") == "ERR")
            Alarm($"R5 마킹 장치 이상 · {body.Str("reason") ?? id}", token, R5UnhealthyAlarm, affectedWafer: wafer);
        if (body.Str("status") == "DONE")
            reject.ReportMarkProgress(id, done: true);
    }

    // 시작 IR과 펄스 출력은 R2의 유효한 상태 조회 결과로만 판단한다.
    private bool HasFreshAuxClearance => !_auxOn && !_auxStopRequired &&
        _r2Observed is { AuxLoadOccupied: false, AuxPulseOutput: false, Fault: null } &&
        _r2ClearanceSample != 0 && Stopwatch.GetElapsedTime(_r2ClearanceSample) < DeviceReplyLifetime;

    private void AdvanceWafer(SingleWaferCycle wafer, CancellationToken token, bool allowPickup = true,
        bool allowAuxTransfer = true, bool allowMark = true, bool allowDischarge = true)
    {
        // 수신 순서가 바뀌어도 기존 공정 객체가 명령 ID와 확인값을 대조한 뒤 한 번만 명령을 만든다.
        foreach (string slot in _slots.Keys)
            wafer.ReportSlotState(slot, IsCamSlotEmpty(slot) ? SlotObservation.Empty : SlotObservation.Unknown, true);
        // 뒤 NG를 놓는 동안의 R4 대기·R2 시작 IR 확인을 다음 로봇 이송으로 덮지 않는다.
        bool handoffWaiting = _auxiliaryWafer?.Reject?.MarkParked == true && RearNg is not null;
        if (allowPickup && !handoffWaiting && _palletWafer is null && CanRequestRobotPickup &&
            wafer.TryRequestPickup(_state, 0) == PickupDecision.Requested && wafer.Pickup is { } pick)
        {
            BeforeWaferMotion();
            _cycleProgress = DateTimeOffset.UtcNow;
            SetRobotCommand(pick.CmdId);
            Send("line/r4/cmd", new { pick.CmdId, cmd = "PICK_OK", pick.ArrivalId, pick.Slot, pick.TargetAngleDeg });
        }

        // 로봇이 내려놓는 자리는 R2 시작 IR이 본다. R5는 펜이 대기 위치에 있음을 확인한다.
        if (allowPickup && (_auxiliaryWafer is null || CanLoadRearNg(wafer)) && _palletWafer is null &&
            CanRequestRobotPickup && Ready("r5") && wafer.Reject is null &&
            wafer.TryRequestRejectPickup(_state, !_auxOn && !_auxStopRequired, HasFreshAuxClearance, _plotterParked)
                is { } rejectPick)
        {
            rejectPick.EntryWasClear = true;
            BeforeWaferMotion();
            _cycleProgress = DateTimeOffset.UtcNow;
            SetRobotCommand(rejectPick.Pickup.CmdId);
            Send("line/r4/cmd", new { rejectPick.Pickup.CmdId, cmd = "PICK_NG", rejectPick.Pickup.ArrivalId });
        }
        if (wafer.Reject is not { } reject)
            return;

        bool isRear = HasAuxiliaryPredecessor(wafer);
        if (allowAuxTransfer && !isRear && reject.TryStartTransfer(_penClear) is { } transfer)
        {
            // 판정 불가 원판은 마킹 정지 없이 이동한 벨트에서 바로 수거한다.
            if (reject.Outcome == MarkOutcome.Skipped && !WatchNgExit(wafer, token))
                return;
            StepAux(wafer, reject, transfer, true, token);
        }
        if (reject.TryStopAtMark() is { } stop)
            StepAux(wafer, reject, stop, false, token, requireStopReply: UseAuxClamp);
        if (reject.TryCheckDiscStopped(UseAuxClamp) is { } check)
        {
            RecordWaferProgress(wafer);
            Send("line/r5/cmd", new { cmdId = check, cmd = "CHECK_DISC_STOP", arrivalId = reject.MarkArrivalId });
        }
        if (allowMark && reject.TryBeginClampClose())
            MoveClampForWafer(wafer, open: false, token);
        if (allowMark && reject.RequiresClosedClampForMark &&
            (!ClampAt(LatestClampState, "CLOSED") || LatestClampState?.AuxPulseOutput != false))
            throw new ClampPositionException("마킹 전 고정부 닫힘과 보조 벨트 정지를 확인하지 못했습니다.");
        if (allowMark && Ready("r5") && reject.TryRequestMark() is { } mark)
        {
            RecordWaferProgress(wafer);
            _markRequestedAt = Stopwatch.GetTimestamp();
            EmitEvent("MARK_START", mark.DiscNo, "마킹 요청");
            Send("line/r5/cmd", new { mark.CmdId, cmd = "MARK", mark.ArrivalId, mark.DiscNo, mark.MarkFrame,
                targets = mark.Targets.Select(t => new { t.Die, markMm = new { t.X, t.Y } }).ToArray() });
        }
        if (reject.Outcome is MarkOutcome.Ok or MarkOutcome.Failed or MarkOutcome.Unverified && !reject.MarkResultRecorded)
        {
            // 앞뒤 NG가 번갈아 진행되어도 마킹 이력은 각 원판에 한 번만 기록한다.
            reject.MarkResultRecorded = true;
            EmitEvent("MARK_DONE", wafer.Inspection?.DiscNo, reject.OutcomeDetail);
            foreach (var (die, observation) in reject.VerifiedDies)
                RecordMes("MARK_RESULT", wafer, new { markRequestId = observation.CmdId, die,
                    result = observation.Result.ToString().ToUpperInvariant(), source = "CAM2" }, die);
        }
        if (_localMesWriteError is not null)
            return;
        if ((allowMark || allowDischarge) && reject.TryBeginClampOpen())
            MoveClampForWafer(wafer, open: true, token);
        if (allowDischarge && !TryAdvanceSharedDischarge(wafer, reject, isRear, token))
            return;
        if (!ConfirmNgExit(wafer, reject, token))
            return;
        if (wafer == _auxiliaryWafer && RearNg is not null)
            reject.CompleteSharedDischarge();
        if (reject.TryStopAfterDischarge() is { } discharged)
            StepAux(wafer, reject, discharged, false, token);
    }

    private void StepAux(SingleWaferCycle wafer, RejectWaferCycle reject, string id, bool run, CancellationToken token,
        bool requireStopReply = false)
    {
        Belt("AUX", run, id, token, requireStopReply);
        ConfirmAuxOutput(wafer, reject, id, run);
    }

    private void ConfirmAuxOutput(SingleWaferCycle wafer, RejectWaferCycle reject, string id, bool run)
    {
        reject.ReportBeltOutput(id, run);
        // R2의 AUX_RUN 완료로 출력이 확인된 때부터, 마킹하러 가는 원판에만 제한 시간을 적용한다.
        if (run && reject.AwaitingMarkArrival)
            _auxMarkArrivalWait = (wafer.CycleId, Stopwatch.GetTimestamp());
        else if (_auxMarkArrivalWait?.CycleId == wafer.CycleId)
            _auxMarkArrivalWait = null;
        RecordWaferProgress(wafer);
    }

    private bool AuxMarkArrivalExpired(SingleWaferCycle wafer, long timestamp) =>
        wafer.Reject?.AwaitingMarkArrival == true &&
        _auxMarkArrivalWait is { } wait && wait.CycleId == wafer.CycleId &&
        Stopwatch.GetElapsedTime(wait.StartedAt, timestamp) >= AuxMarkArrivalLimit;

    private void RecordMes(string type, SingleWaferCycle wafer, object detail, string? eventPart = null)
    {
        var record = CreateWaferMesRecord(type, wafer, detail, eventPart);
        StoreMesEvent(record.GetProperty("eventId").GetString()!, record);
    }

    private JsonElement CreateWaferMesRecord(string type, SingleWaferCycle wafer, object detail, string? eventPart = null)
    {
        var lot = wafer.Lot ?? throw new InvalidOperationException("MES에 보낼 원판의 투입 로트를 확인할 수 없습니다.");
        string eventId = eventPart is null ? $"{wafer.CycleId}-{type}" : $"{wafer.CycleId}-{type}-{eventPart}";
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(detail, LineMessageJson.Options));
        var record = new Dictionary<string, object?>
        {
            ["event"] = type, ["eventId"] = eventId, ["runId"] = _runId, ["cycleId"] = wafer.CycleId,
            ["lotNo"] = lot.Number, ["recipeVersion"] = lot.RecipeVersion,
            // 번호가 불일치한 건의 제거는 cycleId로 남긴다. 검사한 번호를 실제 제거한 번호로 단정하지 않는다.
            ["discNo"] = type == "EXIT_IR" || type is "DISC_REMOVED" or "DISC_COMPLETED" && wafer.HasConflictingDiscNumbers
                ? null : wafer.Inspection?.DiscNo ?? wafer.Arrival?.DiscNo,
            ["ts"] = DateTimeOffset.UtcNow,
        };
        foreach (var field in document.RootElement.EnumerateObject())
            record.TryAdd(field.Name, field.Value.Clone());
        // R6가 처음 발행과 재전송을 같은 저장 건으로 판단하도록 ID와 본문을 그대로 보관한다.
        return JsonSerializer.SerializeToElement(record, LineMessageJson.Options);
    }

    private void RecordAuxEmpty(SingleWaferCycle completed)
    {
        // 수거 확인과 별도로, 같은 벨트에 투입된 다른 원판이 없을 때만 라인 단위로 비움을 기록한다.
        if (HasOtherAuxiliaryWafer(completed))
            return;
        string eventId = $"{completed.CycleId}-AUX_EMPTY";
        StoreMesEvent(eventId, JsonSerializer.SerializeToElement(new
        {
            @event = "AUX_EMPTY", eventId, runId = _runId, lotNo = completed.Lot?.Number,
            recipeVersion = completed.Lot?.RecipeVersion, ts = DateTimeOffset.UtcNow,
        }, LineMessageJson.Options));
    }

    private bool HasOtherAuxiliaryWafer(SingleWaferCycle wafer) =>
        ActiveWafers.Any(other => other != wafer && other.Reject is { RobotHandoffComplete: true });

    private void RequestSwaps()
    {
        if (_dockReservation is { HeldBeforeDispatch: true } held)
        {
            // 정지 직전 첫 발행이 차단됐어도 같은 작업을 다시 알린다. 배차는 같은 jobId를 한 건으로 관리한다.
            if (!_heldSwapOffered && Ready("mes") && _agvIdle && CanReofferHeldSwap(held.Dock))
            {
                Send("line/mes/cmd", new { cmd = "SWAP_REQUEST", jobId = held.JobId, dock = held.Dock });
                _heldSwapOffered = true;
            }
            return;
        }
        if (!Ready("mes") || !_agvIdle || _swapJobs.Count != 0 || HasActiveWafer)
            return;
        foreach (string dock in new[] { "A", "B" })
        {
            if (_blockedDocks.Contains(dock) || !_slots.Values.Where(s => s.SlotId.StartsWith(dock, StringComparison.Ordinal))
                .All(s => s.State == LoadingSlotState.Occupied))
                continue;
            BeginDockSwap(new(NewId(), dock, null), "SWAP_REQUEST");
            break;
        }
    }

    private void ReportSwap(JsonElement body, long receivedAt)
    {
        if (body.Str("dock") is not { } dock || !_swapJobs.TryGetValue(dock, out string? id) ||
            id != (body.Str("jobId") ?? body.Str("swapId")))
            return;

        // 차량이 출발하지 않은 보류 건의 늦은 이전 작업 보고는 도크를 다시 점유시키지 않는다.
        if (_dockReservation is { HeldBeforeDispatch: true })
            return;
        string? type = body.Str("type");
        string? manualOperator = _dockReservation?.ManualOperatorId;
        if (type == "SWAP_PROGRESS")
        {
            string? stage = body.Str("stage");
            if (string.IsNullOrWhiteSpace(stage))
                return;

            if (_restoredSwapQuery is not null || _restoredSwapTimedOut)
            {
                // 같은 작업의 진행을 확인하면 정상 교체 감시로 돌아간다. 도크 예약은 완료를 확인할 때까지 유지한다.
                StopRestoredSwapQueries();
                _swapStarted[dock] = DateTimeOffset.UtcNow;
            }
            switch (stage)
            {
                case "PAUSED":
                    _dockPaused = true;
                    _dockPauseConfirmedAfterReconnect = _dockReconnectAt != 0 && receivedAt >= _dockReconnectAt;
                    break;
                case "DELAYED":
                    // R6 배차가 같은 교체 작업의 지연을 보고했다. 차량 이탈을 확인할 때까지 기존 도크 예약과 허가를 유지한다.
                    string? reason = body.Str("reason")?.Trim();
                    string detail = string.IsNullOrEmpty(reason)
                        ? $"▲ {dock} 도크 교체 지연"
                        : $"▲ {dock} 도크 교체 지연 · {reason}";
                    if (_swapDelayDetail != detail)
                    {
                        _swapDelayDetail = detail;
                        log.Write("swap-delayed", new { dock, jobId = id, reason, agvStep = body.Str("agvStep") });
                    }
                    break;
            }
            return;
        }
        if (type == "SWAP_DONE" && HasDockGrant(id, dock) &&
            body.IsTrue("fullRemoved") && body.IsTrue("emptyPlaced"))
        {
            // R6의 SWAP_DONE은 빈 팔레트를 내려놓고 차량이 공유 구역을 벗어난 뒤에만 발행한다.
            ConfirmSwap(dock);
            if (manualOperator is not null)
                CompleteManualSwap(manualOperator, null, JsonSerializer.SerializeToElement(new
                {
                    jobId = id, dock, fullRemoved = true, emptyPlaced = true, newPallet = body.Str("newPallet"),
                }, LineMessageJson.Options));
        }
        else if (type is "SWAP_ERR" or "SWAP_DONE")
        {
            if (manualOperator is not null && type == "SWAP_DONE")
            {
                log.Write("manual-swap-incomplete-done", new { dock, id });
                return; // 최신 허가와 반출·배치 확인을 갖춘 완료가 올 때까지 기존 교환 감시를 유지한다.
            }
            if (manualOperator is not null && type == "SWAP_ERR")
            {
                string? error = body.Str("reason");
                if (!HasDockGrant(id, dock) && error is "INVALID_DOCK" or "AGV_NOT_CONFIGURED" or "NO_PALLET_AT_DOCK")
                {
                    // 배차 전에 명시적으로 거절된 작업은 팔레트 상태를 바꾸지 않고 예약만 푼다.
                    ReleaseDockSwap(dock);
                    CompleteManualSwap(manualOperator, $"AGV 수동 교환 거절 · {error}");
                    return;
                }
                if (error != "UNKNOWN_JOB")
                    CompleteManualSwap(manualOperator, $"AGV 수동 교환 미완료 · {error ?? "실제 위치 확인 필요"}");
            }
            if (type == "SWAP_ERR" && body.Str("reason") is { } reason &&
                !string.IsNullOrWhiteSpace(reason) && reason != "UNKNOWN_JOB")
                StopRestoredSwapQueries();
            _swapStarted.Remove(dock);
            if (type == "SWAP_ERR")
                _swapDelayDetail = null;
            if (type == "SWAP_ERR" || HasDockGrant(id, dock))
                _dockPaused = true;
            log.Write("swap-unconfirmed", new { dock, jobId = id });
        }
    }

    private static double? Number(JsonElement body, string name) =>
        body.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out double value)
            ? value : null;
}
