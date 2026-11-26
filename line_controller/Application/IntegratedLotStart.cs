using System.Diagnostics;
using System.Text.Json;
using Moble.LineContracts;

namespace LineController;

internal sealed partial class IntegratedLine
{
    private const string MesLotActivateTopic = "line/mes/lot/activate";
    private const string MesLotActivateResultTopic = "mes/line/lot/activate/result";
    private const string LotRecipeHoldState = "lot-recipe-hold";
    private const int MinimumMainBeltSpeed = 10;
    private const int MaximumMainBeltSpeed = 60;
    private static readonly string MainBeltSpeedInputReason =
        $"주 벨트 속도는 {MinimumMainBeltSpeed}~{MaximumMainBeltSpeed} mm/s 범위의 정수로 입력하세요.";
    private static readonly TimeSpan LotStartTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan MesActivationTimeout = TimeSpan.FromSeconds(10);
    private const string LotStartCheckingCam1 = "착수 전 CAM1 검사 구역 비움을 확인 중입니다.";
    private (string CommandId, string PollId, MesLot Lot, long RequestedAt)? _lotStartClearance;
    private LotStart? _lotStart;
    private bool _lotRecipeUnconfirmed;

    private sealed record LotRecipeHold(string TargetLotNo, MesLot? LastAppliedLot, LotActivation? Activation = null,
        bool RestorePrevious = false);
    private sealed record LotActivation(string CmdId, MesLot Lot);

    private void SaveLotRecipeHold(string targetLotNo, LotActivation? activation = null, bool restorePrevious = false) =>
        pendingMes.SaveLineState(LotRecipeHoldState, JsonSerializer.SerializeToElement(
            new LotRecipeHold(targetLotNo, _appliedLot, activation, restorePrevious), LineMessageJson.Options));

    public void RestoreLotRecipeHold()
    {
        if (pendingMes.ReadLineState(LotRecipeHoldState) is not { } saved)
            return;
        if (saved.Deserialize<LotRecipeHold>(LineMessageJson.Options) is not { TargetLotNo.Length: > 0 } hold)
            throw new InvalidDataException("저장된 레시피 운전 보류 상태를 확인할 수 없습니다.");
        if (hold.Activation is { } attempt && (string.IsNullOrWhiteSpace(attempt.CmdId) ||
            attempt.Lot is not { } target || target.Number != hold.TargetLotNo ||
            target.Recipe.ValueKind != JsonValueKind.Object || target.Recipe.Int("id") is not > 0 || target.RecipeVersion <= 0))
            throw new InvalidDataException("저장된 MES 활성화 요청을 확인할 수 없습니다.");

        // R1이 재시작돼도 장비에 적용된 값은 남아 있을 수 있다. MES 유지 메시지만으로는 RUN을 허용하지 않는다.
        _lotRecipeUnconfirmed = true;
        _appliedLot = hold.LastAppliedLot;
        if (hold.Activation is { } activation)
            _lotRecovery = new(activation);
        else if (hold.RestorePrevious)
            SchedulePreviousRecipeRestore(hold.TargetLotNo);
        log.Write("lot-recipe-hold-restored", new { targetLotNo = hold.TargetLotNo, lastAppliedLot = _appliedLot?.Number });
    }

    private sealed class LotStart(string commandId, MesLot lot, int recipeId, string r3Id, string r5Id,
        long startedAt)
    {
        public string CommandId { get; } = commandId;
        public MesLot Lot { get; } = lot;
        public int RecipeId { get; } = recipeId;
        public string? R3Id { get; set; } = r3Id;
        public string? R5Id { get; set; } = r5Id;
        public long? ActivationSentAt { get; set; }
        public bool ActivationRequested => ActivationSentAt is not null;
        public bool MesConfirmed { get; set; }
        public long StartedAt { get; } = startedAt;
    }

    private string? StartLotBlockReason(bool includeR2 = true)
    {
        if (_lotStartClearance is not null)
            return LotStartCheckingCam1;
        if (_lotStart is not null || ActiveRecipeApplying)
            return "다른 로트의 착수를 확인 중입니다.";
        if (_lotRecovery is not null || _lotRollback is { Failure: null })
            return LotRecoveryReason();
        if (_mode != ControlMode.Auto || _state != RunState.Idle || _mainOn || _auxOn || _mainStopRequired || _auxStopRequired ||
            _activeRobotCommand is not null || HasActiveWafer || _unfinishedCycles.Count != 0)
            return "기존 원판을 모두 처리하고 벨트가 멈춘 뒤 착수하세요.";
        if (_nextLotNumber is null || _nextLotNumber == _latestMesLot?.Number)
            return "MES에서 다음 로트를 예약해 주세요.";
        if (_reservedLot is not { } lot)
            return "MES에 예약된 다음 로트의 레시피를 확인해 주세요.";
        if (ReadMainBeltSpeed(lot) is null)
            return MainBeltSpeedInputReason;
        if (ReadDeviceRecipe(lot) is null)
            return "대기 로트의 벨트 속도·검사·마킹 설정을 확인하세요.";
        // CAM2·CAM3가 보고한 원판도 비워야 한다. 화면 표시와 레시피 적용 직전에 같은 조건을 확인한다.
        if (_auxMarkOccupied)
            return "CAM2 마킹 구역에 원판이 남아 있습니다.";
        if (_stationOccupied)
            return "CAM3 픽업 받침에 원판이 남아 있습니다.";
        if (Cam1ClearanceHoldReason() is { } cam1Reason)
            return cam1Reason;
        if (includeR2 && (Stopwatch.GetElapsedTime(_r2ClearanceSample) >= DeviceReplyLifetime ||
            !CanStartLotWithR2(_r2Observed)))
            return "R2의 벨트 정지와 공급기 대기 상태를 확인하세요.";
        return null;
    }

    private static bool CanStartLotWithR2(R2Reply? state) =>
        state is { MainPulseOutput: false, AuxPulseOutput: false, FeederReady: true };

    private void StartLot(string id, string? lotNumber)
    {
        // 화면과 같은 비움 기준을 쓴다. 착수 요청 전에 받은 응답으로 설정을 바꾸지 않도록 CAM1에 다시 묻는다.
        string? reason = StartLotBlockReason(includeR2: false);
        if (reason is null && _nextLotNumber != lotNumber)
            reason = "화면의 다음 로트 번호를 확인해 주세요.";
        if (reason is not null)
        {
            Reply(id, AckStatus.Err, reason);
            return;
        }

        long requestedAt = Stopwatch.GetTimestamp();
        _lotStartClearance = (id, RequestDeviceState("r3"), _reservedLot!, requestedAt);
    }

    private void ExpireLotStartClearance()
    {
        if (_lotStartClearance is not { } check || Stopwatch.GetElapsedTime(check.RequestedAt) < DeviceReplyLifetime)
            return;
        _lotStartClearance = null;
        if (_polls.TryGetValue("r3", out var poll) && poll.Id == check.PollId)
            _polls.Remove("r3");
        Reply(check.CommandId, AckStatus.Err, "CAM1의 착수 전 비움 응답을 확인하지 못했습니다.");
    }

    private void ConfirmLotStartClearance(string pollId, CancellationToken token)
    {
        ExpireLotStartClearance();
        if (_lotStartClearance is not { } check || check.PollId != pollId)
            return;
        _lotStartClearance = null;

        string? reason = StartLotBlockReason(includeR2: false);
        if (reason is null && !SameLotRecipe(_reservedLot, check.Lot))
            reason = "비움을 확인하는 동안 MES 대기 로트 또는 레시피가 변경됐습니다.";
        if (reason is not null)
        {
            Reply(check.CommandId, AckStatus.Err, reason);
            return;
        }

        try
        {
            ObserveR2(token);
            if (StartLotBlockReason() is { } latestReason)
            {
                Reply(check.CommandId, AckStatus.Err, latestReason);
                return;
            }
            ApplyLotStart(check.CommandId, check.Lot, token);
        }
        catch (Exception error) when (error is IOException or TimeoutException or InvalidDataException or InvalidOperationException
            or UnauthorizedAccessException)
        {
            Reply(check.CommandId, AckStatus.Err, error.Message);
            Alarm(error.Message, token);
        }
    }

    private void ApplyLotStart(string id, MesLot lot, CancellationToken token)
    {
        var recipe = ReadDeviceRecipe(lot)!;
        // 응답을 못 받거나 R1이 종료돼도 장비가 이미 적용했을 수 있다. 첫 장비에 보내기 전에 운전 보류를 저장한다.
        SaveLotRecipeHold(lot.Number, restorePrevious: true);
        _lotRecovery = null;
        _lotRollback = null;
        _lotRecipeUnconfirmed = true;
        string r3Id = NewId(), r5Id = NewId();
        _lotStart = new LotStart(id, lot, recipe.Id, r3Id, r5Id, Stopwatch.GetTimestamp());
        if (!TryApplyR2Recipe(lot, recipe, token, LotStartTimeout - Stopwatch.GetElapsedTime(_lotStart.StartedAt)))
        {
            if (!CheckLotStartTimeout())
                FailLotStart("R2의 대기 로트 또는 레시피 버전과 벨트 속도 적용을 확인해 주세요.");
            return;
        }

        // R2 적용 뒤에도 CAM1·CAM2의 같은 요청 ID와 설정 버전을 확인해야 MES에 활성화를 요청한다.
        if (!CheckLotStartTimeout())
            ApplyCameraRecipes(lot, recipe, r3Id, r5Id);
    }

    private sealed record DeviceRecipe(int Id, int BeltSpeed, JsonElement Inspect, string Marking);

    private static bool IsSupportedMainBeltSpeed(decimal speed) =>
        speed is >= MinimumMainBeltSpeed and <= MaximumMainBeltSpeed && speed == decimal.Truncate(speed);

    // MES 레시피는 JSON 숫자를 보낸다. 32.0처럼 정수와 같은 값은 보존하고 32.5는 거절한다.
    private static int? ReadMainBeltSpeed(MesLot lot) =>
        lot.Recipe.TryGetProperty("belt_speed_mm_s", out var speed) && speed.ValueKind == JsonValueKind.Number &&
        speed.TryGetDecimal(out decimal value) && IsSupportedMainBeltSpeed(value) ? (int)value : null;

    private static DeviceRecipe? ReadDeviceRecipe(MesLot lot) =>
        lot.Recipe.Int("id") is int id && id > 0 &&
        ReadMainBeltSpeed(lot) is int beltSpeed &&
        lot.Recipe.TryGetProperty("params", out var parameters) && parameters.ValueKind == JsonValueKind.Object &&
        parameters.TryGetProperty("inspect", out var inspect) && inspect.ValueKind == JsonValueKind.Object &&
        parameters.Str("marking") is { Length: > 0 } marking
            ? new DeviceRecipe(id, beltSpeed, inspect, marking) : null;

    private bool TryApplyR2Recipe(MesLot lot, DeviceRecipe recipe, CancellationToken token, TimeSpan remaining)
    {
        try
        {
            if (remaining <= TimeSpan.Zero || !r2.TryApplyRecipe(lot.Number, recipe.Id, lot.RecipeVersion,
                    recipe.BeltSpeed, token, remaining))
                return false;
            log.Write("r2-recipe-applied", new { lotNo = lot.Number, recipeVersion = lot.RecipeVersion,
                beltSpeed = recipe.BeltSpeed, connection = r2Address });
            return true;
        }
        catch (Exception error) when (error is IOException or TimeoutException or InvalidOperationException
            or UnauthorizedAccessException or InvalidDataException)
        {
            log.Write("r2-recipe-unconfirmed", new { lotNo = lot.Number, reason = error.Message });
            return false;
        }
    }

    private void ApplyCameraRecipes(MesLot lot, DeviceRecipe recipe, string r3Id, string r5Id)
    {
        ApplyCameraRecipe("r3", lot, recipe, r3Id);
        ApplyCameraRecipe("r5", lot, recipe, r5Id);
    }

    private void ApplyCameraRecipe(string device, MesLot lot, DeviceRecipe recipe, string cmdId)
    {
        object parameters = device == "r3" ? new { inspect = recipe.Inspect } : new { marking = recipe.Marking };
        Send($"line/{device}/cmd", new { cmdId, cmd = "APPLY_RECIPE", lotNo = lot.Number,
            recipeId = recipe.Id, recipeVersion = lot.RecipeVersion, @params = parameters });
    }

    private bool ReportLotStart(string topic, JsonElement body)
    {
        if (body.Str("cmdId") is not { } id)
            return false;
        CheckLotStartTimeout();
        if (ReportPreviousRecipeRestore(topic, id, body) || ReportActiveRecipeApply(topic, id, body))
            return true;
        if (_lotStart is not { } start)
            return topic == MesLotActivateResultTopic && ReportLotRecovery(id, body);

        if (topic == MesLotActivateResultTopic && start.ActivationRequested && id == start.CommandId)
        {
            if (body.Str("status") == "ERR")
            {
                // R6 응답의 원래 코드와 예약 번호는 진단에 남기고, WPF에는 작업자가 확인할 내용을 보낸다.
                string? mesReason = body.Str("reason");
                log.Write("mes-lot-activate-error", new
                {
                    cmdId = id, lotNo = start.Lot.Number, reason = mesReason, pendingLotNo = body.Str("pendingLotNo"),
                });
                FailLotStart(MesLotErrorMessage(mesReason),
                    activationRejected: !start.MesConfirmed && IsActivationRejection(mesReason));
            }
            else if (body.Str("status") == "DONE")
            {
                if (body.Str("lotNo") != start.Lot.Number || body.Int("recipeId") != start.RecipeId ||
                    body.Int("recipeVersion") != start.Lot.RecipeVersion)
                    FailLotStart("MES가 확인한 로트 번호 또는 레시피 ID·버전이 착수 요청과 다릅니다.");
                else
                {
                    start.MesConfirmed = true;
                    TryCompleteLotStart(start);
                }
            }
            else
                return false;
            return true;
        }

        bool inspection = topic == "line/r3/reply" && id == start.R3Id;
        if (!inspection && !(topic == "line/r5/reply" && id == start.R5Id))
            return false;

        string device = inspection ? "R3 검사" : "R5 마킹";
        string? status = body.Str("status");
        if (status == "ERR")
            FailLotStart($"{device} 레시피 적용 실패 · {body.Str("reason") ?? "사유 미확인"}");
        else if (status == "DONE")
        {
            if (body.Str("lotNo") != start.Lot.Number || body.Int("recipeId") != start.RecipeId ||
                body.Int("recipeVersion") != start.Lot.RecipeVersion)
            {
                FailLotStart($"{device}가 확인한 로트 또는 레시피가 착수 요청과 다릅니다.");
                return true;
            }

            if (inspection) start.R3Id = null;
            else start.R5Id = null;
            if (start.R3Id is null && start.R5Id is null)
            {
                // MES가 DB를 갱신한 직후 R1이 종료돼도 동일한 요청 ID와 설정으로 결과를 대조한다.
                var activation = new LotActivation(start.CommandId, start.Lot);
                SaveLotRecipeHold(start.Lot.Number, activation);
                _lotRecovery = new(activation);
                start.ActivationSentAt = Stopwatch.GetTimestamp();
                SendLotActivation(activation);
            }
        }

        return true;
    }

    private static string MesLotErrorMessage(string? reason) => reason switch
    {
        "NO_PENDING_LOT" => "MES에 대기 로트가 없습니다. 다음 로트를 예약한 뒤 다시 착수해 주세요.",
        "LOT_MISMATCH" => "MES의 대기 로트 번호가 바뀌었습니다. 화면의 다음 로트 번호를 확인해 주세요.",
        "RECIPE_MISMATCH" or "RECIPE_VERSION_MISMATCH" =>
            "MES의 대기 레시피가 착수할 때의 설정과 다릅니다. MES에서 대기 레시피를 확인해 주세요.",
        "MISSING_FIELD" => "MES 활성화 요청 정보가 부족합니다. 담당자에게 착수 실패를 알려 주세요.",
        "CMD_ID_CONFLICT" => "MES에 착수 요청 번호가 다른 내용으로 등록돼 있습니다. 담당자에게 착수 실패를 알려 주세요.",
        _ => "MES에서 새 로트를 활성화하지 못했습니다. MES의 대기 로트와 레시피를 확인해 주세요.",
    };

    private static bool IsActivationRejection(string? reason) =>
        reason is "NO_PENDING_LOT" or "LOT_MISMATCH" or "RECIPE_MISMATCH" or "RECIPE_VERSION_MISMATCH"
            or "MISSING_FIELD" or "UNKNOWN_CMD";

    private bool UpdateLotStartFromMes()
    {
        if (CheckLotStartTimeout())
            return false;
        if (_lotStart is not { } start)
            return false;
        if (!start.ActivationRequested && !SameLotRecipe(_reservedLot, start.Lot))
        {
            FailLotStart("장비 레시피를 적용하는 동안 대기 로트가 변경되거나 취소됐습니다.");
            return false;
        }
        return TryCompleteLotStart(start);
    }

    private bool TryCompleteLotStart(LotStart start)
    {
        // MES의 성공 응답과 유지 메시지 순서가 달라도 두 근거를 모두 확인한 뒤 현재 로트를 바꾼다.
        if (!start.MesConfirmed || !SameLotRecipe(_latestMesLot, start.Lot))
            return false;

        _lotStart = null;
        ConfirmAppliedLot(start.Lot);
        Reply(start.CommandId, AckStatus.Done);
        return true;
    }

    private static bool SameLotRecipe(MesLot? actual, MesLot expected) =>
        actual is not null && actual.Number == expected.Number && actual.RecipeVersion == expected.RecipeVersion &&
        actual.Recipe.Int("id") == expected.Recipe.Int("id");

    private bool CheckLotStartTimeout()
    {
        if (_lotStart is not { } start)
            return false;
        bool wholeExpired = Stopwatch.GetElapsedTime(start.StartedAt) >= LotStartTimeout;
        bool mesExpired = start.ActivationSentAt is long sentAt && Stopwatch.GetElapsedTime(sentAt) >= MesActivationTimeout;
        if (!wholeExpired && !mesExpired)
            return false;
        FailLotStart(start.ActivationRequested
            ? "MES 활성화 결과 미확인 · 기존 착수 요청과 현재 로트를 확인 중입니다."
            : "장비 레시피 적용을 착수 제한 시간 안에 확인하지 못했습니다.");
        return true;
    }

    private void FailLotStart(string reason, bool activationRejected = false)
    {
        var start = _lotStart!;
        _lotStart = null;
        if (!start.ActivationRequested || activationRejected)
            QueuePreviousRecipeRestore(start.Lot.Number);
        // 일부 장비가 새 설정을 이미 적용했을 수 있으므로 확인된 착수까지 RUN을 막는다.
        Reply(start.CommandId, AckStatus.Err, reason);
    }
}
