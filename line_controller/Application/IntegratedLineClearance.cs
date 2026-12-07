using System.Diagnostics;
using System.Text.Json;
using Moble.LineContracts;

namespace LineController;

internal sealed partial class IntegratedLine
{
    private const string LineClearanceState = "line-clearance";
    private readonly Dictionary<string, string?> _unfinishedCycles = new(StringComparer.Ordinal);
    private bool _clearanceSaved;
    private bool _controlledStop;
    private JsonElement? _pendingOperatorRemoval;
    private RestartRecoveryStatus? _restartRecovery;
    private RestartRecoveryCheck? _lastRestartCheck;
    private bool _operatorConfirmedClear;
    private bool _stationOccupied;
    private bool _auxMarkOccupied;
    private string? _latestAuxArrivalId; // R1-41: CAM2가 마지막으로 점유·비움을 보고한 도착 ID.
    // R1-41: R5 STATE가 auxOccupied:null(모름)을 보냈다. 비움 근거로 쓰지 않고 복구·제거 확정을 보류한다.
    private bool _cam2OccupancyUnknown;
    private const string Cam2UnknownReason = "CAM2 점유를 확인할 수 없습니다. R5 영상 상태를 확인한 뒤 다시 확인하세요.";
    private bool _coverageKnown;
    private long _clearanceBoundary = Stopwatch.GetTimestamp();
    private long _r2ClearanceSample;
    private long _cam1ClearancePoll;
    private long _r5ClearancePoll;
    private long _stationEmptyAt;
    private long _auxEmptyAt;
    private bool _plotterParked;
    private string? _lastClearanceReason;

    private sealed record LineClearance(bool ConfirmedEmpty, bool CoverageKnown, string[] UnfinishedCycles,
        RestartRecoveryCheck? LastRestartCheck = null, Dictionary<string, string?>? LotNosByCycle = null,
        JsonElement? PendingOperatorRemoval = null);
    private sealed record RestartRecoveryCheck(string CmdId, string User, DateTimeOffset ConfirmedAt, string[] CycleIds,
        bool MesRemovalsPending = false, Dictionary<string, string?>? LotNosByCycle = null);

    public void RestoreLineClearance()
    {
        if (pendingMes.ReadLineState(LineClearanceState) is not { } saved)
            return;
        if (saved.ValueKind != JsonValueKind.Object || !saved.TryGetProperty("confirmedEmpty", out var flag) ||
            flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            saved.Deserialize<LineClearance>(LineMessageJson.Options) is not { UnfinishedCycles: { } cycles } clearance ||
            cycles.Any(string.IsNullOrWhiteSpace) || clearance.ConfirmedEmpty && (!clearance.CoverageKnown || cycles.Length != 0))
            throw new InvalidDataException("저장된 라인 비움·정지 기록을 읽을 수 없습니다.");

        _clearanceSaved = clearance.ConfirmedEmpty;
        _coverageKnown = clearance.CoverageKnown;
        // 이전 실행본의 비움 기록에는 처리 건 ID만 있다. 모르는 로트는 현재 로트로 채우지 않는다.
        foreach (string cycleId in cycles)
            _unfinishedCycles.TryAdd(cycleId, clearance.LotNosByCycle?.GetValueOrDefault(cycleId));
        _lastRestartCheck = clearance.LastRestartCheck;
        _pendingOperatorRemoval = clearance.PendingOperatorRemoval;
        if (_pendingOperatorRemoval is { } removal && (removal.ValueKind != JsonValueKind.Object ||
            removal.Str("event") != "DISC_REMOVED" || removal.Str("cycleId") is not { Length: > 0 } removedCycle ||
            _unfinishedCycles.ContainsKey(removedCycle) || removal.Str("eventId") != $"{removedCycle}-DISC_REMOVED"))
            throw new InvalidDataException("저장된 작업자 원판 제거 기록을 읽을 수 없습니다.");
        if (_unfinishedCycles.Count != 0)
            _restartRecovery = new(NewId(), _unfinishedCycles.Count);
        log.Write("line-clearance-restored", clearance);
    }

    private void SaveLineClearance(bool confirmedEmpty) => SaveLineClearance(confirmedEmpty, _pendingOperatorRemoval);

    private void SaveLineClearance(bool confirmedEmpty, JsonElement? pendingRemoval) => PersistLineClearance(new(confirmedEmpty,
        confirmedEmpty || _coverageKnown, _unfinishedCycles.Keys.Order(StringComparer.Ordinal).ToArray(),
        _lastRestartCheck, _unfinishedCycles, pendingRemoval));

    private void PersistLineClearance(LineClearance record)
    {
        pendingMes.SaveLineState(LineClearanceState, JsonSerializer.SerializeToElement(record, LineMessageJson.Options));
        _clearanceSaved = record.ConfirmedEmpty;
        _coverageKnown = record.CoverageKnown;
        _pendingOperatorRemoval = record.PendingOperatorRemoval;
    }

    private string? ConfirmRestartRecovery(LineCommand command, CancellationToken token, bool retractAttempted = false)
    {
        var firstLot = _restartRecovery is null ? _lotRecovery : null;
        var request = _restartRecovery ?? firstLot?.OperatorClearanceRequest;
        if (request is null || Argument(command, "recoveryId") != request.Id ||
            (firstLot is not null && !NeedsFirstLotClearance(firstLot)))
            return "최신 복구 확인 상태를 다시 확인하세요.";
        if (_pendingPusherRecovery is not null)
            return "이미 밀대 복귀를 확인하고 있습니다.";
        if (_clampMotion is not null)
            return "이미 고정부 열기 결과를 확인하고 있습니다.";
        // R1-39: 고정부에 원판이 낀 채 재시작했으면 작업자 승인으로 고정부 열기부터 허용한다(알람 중에도).
        if (Argument(command, "openClamp") == "true")
            return firstLot is null ? OpenClampForRestartRecovery(command, token)
                : "첫 착수 복구에서는 고정부 열기를 따로 승인하지 않습니다.";
        // R1-17·R1-39: 재시작 복구는 USB 단절 등으로 알람이 난 뒤에도 최신 정지 증거로 다시 확인할 수 있다.
        if (_state is not (RunState.Idle or RunState.Paused) && !(firstLot is null && _state == RunState.Alarm))
            return "라인을 정지한 뒤 복구를 확인하세요.";
        if (BeltStopHoldReason(!_mainOn && !_mainStopRequired, !_auxOn && !_auxStopRequired) is { } beltReason)
            return beltReason;
        if (_dockReservation?.GrantedRequestId is not null)
            return "AGV 도크 작업이 끝났는지 확인하세요.";
        if (HasActiveWafer)
            return "현재 추적 중인 원판의 위치를 확인하고 [원판 뺌]으로 조치하세요.";

        PollR2Equipment(token);
        if (firstLot is null)
        {
            // R1-17: 공급 고장 잠금은 정지·출구 비움·밀대 복귀를 확인한 뒤 여기서 해제한다.
            if (RestartFeedRecoveryReason(command, token, retractAttempted) is { } feedReason)
                return feedReason;
            if (_pendingPusherRecovery?.Command.CmdId == command.CmdId)
                return null; // 승인된 후퇴의 결과와 최신 STATE?를 확인한 뒤 같은 복구를 이어서 처리한다.
            if (RestartClampHoldReason() is { } clampReason)
                return clampReason;
        }
        if (LineClearanceHoldReason(operatorChecking: true) is { } reason)
            return reason;

        if (firstLot is not null)
        {
            if (_state != RunState.Idle)
                return "첫 착수 복구는 라인이 대기(IDLE) 상태일 때 확인할 수 있습니다.";
            if (_mode != ControlMode.Auto)
                return "첫 착수 복구 전에 자동 모드로 전환하세요.";
            if (_unfinishedCycles.Count != 0)
                return "기록에 남은 미완료 원판을 먼저 정리하세요.";
            if (!LineStoppedForRecipe())
                return "라인 상태가 바뀌었습니다. 최신 복구 상태를 다시 확인하세요.";

            // 작업자 확인은 이 착수 요청의 재전송에만 쓴다. 재시작 미완료 기록과 운전 보류는 그대로 둔다.
            firstLot.OperatorConfirmedEmpty = true;
            firstLot.OperatorClearanceRequest = null;
            _nextPoll = DateTimeOffset.MinValue;
            log.Write("first-lot-clearance-confirmed", new
            {
                recoveryId = request.Id, cmdId = command.CmdId, user = command.User,
                activationCmdId = firstLot.Activation.CmdId, lotNo = firstLot.Activation.Lot.Number,
            });
            EmitEvent("OPERATOR", detail: "첫 착수 현장 비움 확인 · MES 활성화 확인 대기", user: command.User);
            return null;
        }

        if (!SaveRestartRemovalEvents())
            return _localMesWriteError;

        // 실물 확인을 받은 복구 기록과 미완료 목록 해제를 같은 파일에 먼저 저장한다.
        var check = new RestartRecoveryCheck(command.CmdId!, command.User!, DateTimeOffset.UtcNow,
            _unfinishedCycles.Keys.Order(StringComparer.Ordinal).ToArray(), MesRemovalsPending: true,
            LotNosByCycle: new Dictionary<string, string?>(_unfinishedCycles, StringComparer.Ordinal));
        PersistLineClearance(new(true, true, [], check, PendingOperatorRemoval: _pendingOperatorRemoval));
        _lastRestartCheck = check;
        _unfinishedCycles.Clear();
        _restartRecovery = null;
        _operatorConfirmedClear = true;
        _nextPoll = DateTimeOffset.MinValue;
        log.Write("restart-recovery-confirmed", check);
        EmitEvent("OPERATOR", detail: $"재시작 복구 확인 · 미완료 {check.CycleIds.Length}건", user: command.User);
        return null;
    }

    private string? RestartFeedRecoveryReason(LineCommand command, CancellationToken token, bool retractAttempted)
    {
        // 장비 응답 없음·벨트 출력은 아래 비움 조건이 한 줄로 알려준다.
        // R1-17: UNO 리셋 뒤에는 fault 없이 복귀만 UNKNOWN일 수 있다. 둘을 따로 본다.
        if (_r2Observed is not { } supply || supply.Fault is null && supply.ReturnState != "UNKNOWN" ||
            supply.MainPulseOutput != false || supply.AuxPulseOutput != false)
            return null;
        if (supply.PusherOutput != false || supply.ActiveCmdId is not null)
            return "R2 밀대 동작이 끝났는지 확인하세요.";
        if (supply.ExitBlocked != false)
            return "R2 출구 IR에서 원판이 감지됩니다. 제거한 뒤 다시 확인하세요.";
        if (supply.ReturnState == "UNKNOWN")
        {
            if (retractAttempted)
                return "밀대 후퇴 결과를 확인하지 못했습니다. 밀대 주변을 확인한 뒤 다시 승인하세요.";
            if (Argument(command, "allowPusherRetract") != "true")
                return "밀대 복귀가 미확인입니다. 원판 제거와 손이 밀대 구역 밖인지 확인한 뒤 후퇴를 승인하세요.";
            StartPusherRecovery(command, token);
            return null;
        }
        return ConfirmFeedFaultCleared(supply, token);
    }

    private string? RestartClampHoldReason()
    {
        // CAM2가 원판을 보고 있는데 고정부가 열린 것으로 확인되지 않으면 먼저 열어야 원판을 뺄 수 있다.
        if (!_auxMarkOccupied || !UseAuxClamp || !_clampMustRecover && ClampAt(LatestClampState, "OPEN"))
            return null;
        return "CAM2 마킹 구역에 원판이 있고 NG 고정부가 닫혀 있거나 위치 미확인입니다. 고정부 먼저 열기를 승인하세요.";
    }

    private string? OpenClampForRestartRecovery(LineCommand command, CancellationToken token)
    {
        if (_state is not (RunState.Idle or RunState.Paused or RunState.Alarm))
            return "라인을 정지한 뒤 고정부 열기를 승인하세요.";
        if (_mainOn || _mainStopRequired)
            return "주 벨트를 정지하세요.";
        if (_auxOn || _auxStopRequired)
            return "보조 벨트를 정지하세요.";
        R2Reply state;
        try
        {
            state = ObserveR2(token, ClampStatusTimeout);
        }
        catch (Exception error) when (IsClampTransportError(error))
        {
            log.Write("restart-clamp-approval-unconfirmed", error.Message);
            return "R2 응답 없음 · USB 연결과 전원을 확인하세요.";
        }
        if (_dockReservation?.GrantedRequestId is not null || _dockPaused)
            return "AGV 도크 작업이 끝났는지 확인하세요.";
        // R1-39: 기존 고정부 열기 승인과 같은 안전 검사(벨트 출력, 알람 이후 R5 펜·R4 대기 재조회, 동작 없음)를 쓴다.
        var block = ReadClampRecoveryBlock(alarm: null, state);
        if (block is null)
            return null; // 이미 열림. 원판을 뺀 뒤 [복구 확인]으로 이어간다.
        if (block.Code != ClampOpenRequired)
            return block.Reason;
        BeginClampMotion(open: true, state, wafer: null, command.CmdId, token);
        log.Write("restart-clamp-open-approved", new { recoveryId = Argument(command, "recoveryId"), command.CmdId });
        EmitEvent("OPERATOR", detail: "재시작 복구 · 고정부 열기 승인", user: command.User);
        return null;
    }

    private bool SaveRestartRemovalEvents()
    {
        if (_lastRestartCheck is not { MesRemovalsPending: true } check)
            return true;
        try
        {
            foreach (string cycleId in check.CycleIds)
            {
                // MES는 cycleId로 처리 건을 찾고 투입 시 저장한 lotNo로 이력을 남긴다.
                // 구버전 복구나 로트 없는 시험 원판은 번호를 추정하지 않고 lotNo를 생략한다.
                // 전송 전에 로컬에 저장하고, 도중에 재시작해도 같은 이벤트 ID와 본문으로 이어서 처리한다.
                string eventId = $"{cycleId}-RECOVERY_DISC_REMOVED";
                pendingMes.SaveIfAbsent(eventId, JsonSerializer.SerializeToElement(new
                {
                    @event = "DISC_REMOVED", eventId, cycleId,
                    lotNo = check.LotNosByCycle?.GetValueOrDefault(cycleId), ts = check.ConfirmedAt, user = check.User,
                    detail = "재시작 복구 중 작업자 원판 제거 확인",
                }, LineMessageJson.Options));
            }
            var saved = check with { MesRemovalsPending = false };
            PersistLineClearance(new(_clearanceSaved, _coverageKnown,
                _unfinishedCycles.Keys.Order(StringComparer.Ordinal).ToArray(), saved, _unfinishedCycles, _pendingOperatorRemoval));
            _lastRestartCheck = saved;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _localMesWriteError = "재시작 복구의 원판 제거 기록을 로컬에 저장하지 못했습니다. 저장 공간과 쓰기 권한을 확인하세요.";
            log.Write("restart-removal-storage-failed", error.Message);
            return false;
        }
    }

    private bool SaveOperatorRemovalEvent(bool publishImmediately = false)
    {
        if (_pendingOperatorRemoval is not { } removal)
            return true;
        string eventId = removal.GetProperty("eventId").GetString()!;
        bool sendNow = publishImmediately && _mesWritable && Ready("mes") && !pendingMes.HasUnsent && !pendingMes.Contains(eventId);
        try
        {
            // R1-43: R1이 중간에 종료돼도 같은 ID·본문의 스풀 파일을 재사용한다.
            // 상태 파일에서 보관본을 지운 뒤에만 MES로 발행해 저장 확인 뒤 다시 복원되는 일을 막는다.
            if (sendNow)
                pendingMes.Save(eventId, removal, DateTimeOffset.UtcNow.AddSeconds(5));
            else
                pendingMes.SaveIfAbsent(eventId, removal);
            SaveLineClearance(_clearanceSaved, pendingRemoval: null);
            if (sendNow)
                Send("line/mes/event", removal);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _localMesWriteError = RemovalStorageReason;
            log.Write("operator-removal-journal-storage-failed", new { eventId, error = error.Message });
            return false;
        }
    }

    private void BeforeWaferMotion(string? newCycleId = null, string? lotNo = null)
    {
        // FEED 응답이 오기 전에 종료돼도 원판이 장비 안에 남을 수 있다. 명령보다 먼저 기록한다.
        bool added = newCycleId is not null && _unfinishedCycles.TryAdd(newCycleId, lotNo);
        if (_clearanceSaved || added)
            SaveLineClearance(false);
        // 자동·수동 운전에서 원판을 움직일 수 있는 명령을 보내기 전에 완료 표시를 지운다.
        _drainCompleted = false;
        _controlledStop = false;
        _operatorConfirmedClear = false;
        InvalidateFirstLotClearance();
        _clearanceBoundary = Stopwatch.GetTimestamp();
        _stationEmptyAt = _auxEmptyAt = 0;
    }

    private void RecordClearanceCompletion(SingleWaferCycle wafer)
    {
        // R4의 실제 적재 확인 또는 보조 벨트의 수거 완료까지 확인한 원판만 목록에서 뺀다.
        if ((wafer.LoadingCompleted || wafer.Reject?.Completed == true) && _unfinishedCycles.Remove(wafer.CycleId))
            SaveLineClearance(false);
    }

    private void ReportClearanceObservation(string topic, JsonElement body, long receivedAt)
    {
        switch (topic, body.Str("type"))
        {
            case ("line/r4/event", "STATION_EMPTY"):
                _stationEmptyAt = receivedAt;
                _stationOccupied = false;
                break;
            case ("line/r4/event", "STATION_ARRIVED"):
                _stationEmptyAt = 0;
                _stationOccupied = true;
                _operatorConfirmedClear = false;
                InvalidateFirstLotClearance();
                break;
            case ("line/r5/event", "AUX_EMPTY"):
                // R1-41: 지금 점유로 본 도착 건의 비움만 점유를 푼다. 다른 ID의 비움은 무시한다.
                if (_auxMarkOccupied && body.Str("arrivalId") != _latestAuxArrivalId)
                {
                    log.Write("aux-empty-ignored", new { arrivalId = body.Str("arrivalId"), occupiedBy = _latestAuxArrivalId });
                    break;
                }
                _auxEmptyAt = receivedAt;
                _auxMarkOccupied = false;
                _latestAuxArrivalId = body.Str("arrivalId");
                break;
            case ("line/r5/event", "AUX_AT_MARK"):
                _auxEmptyAt = 0;
                _auxMarkOccupied = true;
                _latestAuxArrivalId = body.Str("arrivalId");
                _operatorConfirmedClear = false;
                InvalidateFirstLotClearance();
                break;
            case ("line/r3/event", "INSPECTED"):
                _cam1ClearancePoll = 0;
                _operatorConfirmedClear = false;
                InvalidateFirstLotClearance();
                break;
        }

        // 착수 중 CAM2·CAM3 점유 보고를 받으면 즉시 실패로 확정한다. 뒤늦은 DONE으로 착수를 완료할 수 없다.
        // MES에 이미 요청했다면 FailLotStart가 기존 조회 정보를 남겨 실제 활성 로트를 대조할 수 있게 한다.
        if (_lotStart is not null && LotCameraOccupancyReason() is { } reason)
            FailLotStart(reason);
    }

    // R1-41: R5 STATE의 현재 CAM2 점유(auxOccupied·auxArrivalId)를 최신 관측으로 쓴다. 필드가 없으면 그대로 둔다.
    private void ObserveCam2Occupancy(JsonElement body, long receivedAt, bool operational)
    {
        if (!body.TryGetProperty("auxOccupied", out var occupied))
            return; // 필드가 없는 이전 R5: 이벤트 기준을 그대로 쓴다.
        // 펜을 작업자가 확인해도, R5 이상 이후의 점유 응답은 비움으로 확정할 수 없다.
        _cam2OccupancyUnknown = !operational || occupied.ValueKind is not (JsonValueKind.True or JsonValueKind.False);
        if (_cam2OccupancyUnknown)
            return;
        _auxMarkOccupied = occupied.ValueKind == JsonValueKind.True;
        _latestAuxArrivalId = body.Str("auxArrivalId");
        if (_auxMarkOccupied)
        {
            _auxEmptyAt = 0;
            _operatorConfirmedClear = false;
        }
        else
            _auxEmptyAt = receivedAt;
    }

    private string? LotCameraOccupancyReason() => (_auxMarkOccupied, _stationOccupied) switch
    {
        (true, _) => "CAM2 마킹 구역에 원판이 남아 있습니다.",
        (_, true) => "CAM3 픽업 받침에 원판이 남아 있습니다.",
        _ => null,
    };

    private string? LineClearanceHoldReason(bool operatorChecking = false)
    {
        if ((!operatorChecking && _unfinishedCycles.Count != 0) || HasActiveWafer)
            return "적재·수거가 확인되지 않은 원판의 위치를 확인하세요.";
        if (_state is not (RunState.Idle or RunState.Paused) && !(operatorChecking && _state == RunState.Alarm) ||
            _mainStopRequired || _auxStopRequired)
            return "라인이 정지 상태인지 확인하세요.";
        if (_r2ClearanceSample < _clearanceBoundary || Stopwatch.GetElapsedTime(_r2ClearanceSample) >= DeviceReplyLifetime ||
            _r2Observed is not { } supply)
            return "R2 공급·컨베이어의 최신 상태 응답을 확인하세요.";
        if (BeltStopHoldReason(supply.MainPulseOutput == false, supply.AuxPulseOutput == false) is { } beltReason)
            return beltReason;
        if (!supply.FeederReady)
            return supply.Fault is not null ? "R2 공급기 오류를 해제하세요." : "R2 공급기의 대기 상태를 확인하세요.";
        if (!RobotAtStandby || _robotState is not { } robot || robot.RequestedAt < _clearanceBoundary)
            return "R4 로봇의 대기 자세를 확인하세요.";
        if (_r5ClearancePoll < _clearanceBoundary || !Ready("r5"))
            return "R5 마킹 장비가 준비됐는지 확인하세요.";
        if (!_plotterParked)
            return "R5 펜의 대기 위치를 확인하세요.";
        if (Cam1ClearanceHoldReason() is { } cam1Reason)
            return cam1Reason;
        if (operatorChecking || _operatorConfirmedClear)
        {
            // 사각지대는 작업자가 확인한다. 장비가 보고한 점유는 현장 확인으로 덮지 않는다.
            if (_stationOccupied)
                return "CAM3 픽업 받침에서 원판이 감지됩니다. 제거한 뒤 다시 확인하세요.";
            // R5가 지금 "모름"을 보내면 예전 점유·비움 어느 쪽도 근거로 쓰지 않는다.
            if (_cam2OccupancyUnknown)
                return Cam2UnknownReason;
            if (_auxMarkOccupied)
                return "CAM2 마킹 구역에서 원판이 감지됩니다. 제거한 뒤 다시 확인하세요.";
            if (supply.AuxLoadOccupied == true)
                return "보조 벨트 투입부의 시작 IR에서 원판이 감지됩니다. 제거한 뒤 다시 확인하세요.";
            return null;
        }
        // 처리 순서를 기다린 이벤트가 정지 이후에 새로 도착한 것처럼 사용되지 않도록 MQTT 수신 시각으로 대조한다.
        if (_stationEmptyAt < _clearanceBoundary || _auxEmptyAt < _clearanceBoundary ||
            Stopwatch.GetElapsedTime(_stationEmptyAt) >= DeviceReplyLifetime || Stopwatch.GetElapsedTime(_auxEmptyAt) >= DeviceReplyLifetime)
            return "CAM3 픽업 받침과 보조 벨트의 비움 신호를 확인하세요.";
        if (!_coverageKnown && !_controlledStop)
            return "관측 지점 사이에 원판이 남아 있는지 확인할 기록이 없습니다.";
        return null;
    }

    private static string? BeltStopHoldReason(bool mainStopped, bool auxStopped) =>
        !mainStopped ? "주 벨트의 정지 상태를 확인하세요." :
        !auxStopped ? "보조 벨트의 정지 상태를 확인하세요." : null;

    private string? Cam1ClearanceHoldReason() =>
        _cam1ClearancePoll >= _clearanceBoundary && Stopwatch.GetElapsedTime(_cam1ClearancePoll) < DeviceReplyLifetime &&
        Ready("r3") && _cam1ZoneEmpty ? null : "CAM1 검사 구역 비움을 확인하세요.";

    private void UpdateLineClearance()
    {
        if (_state is not (RunState.Idle or RunState.Paused))
        {
            _lastClearanceReason = null;
            return;
        }

        var reason = LineClearanceHoldReason();
        if (reason is null && !_clearanceSaved)
            SaveLineClearance(true);
        if (reason == _lastClearanceReason)
            return;
        _lastClearanceReason = reason;
        log.Write("line-clearance", new { confirmed = reason is null, reason, unfinishedCycles = _unfinishedCycles.Count });
    }
}
