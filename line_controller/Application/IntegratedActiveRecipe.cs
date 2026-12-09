using System.Diagnostics;
using System.Text.Json;
using Moble.LineContracts;

namespace LineController;

internal sealed partial class IntegratedLine
{
    private enum AppliedRecipeState { NoResponse, NotReady, MissingFields, Unapplied, Mismatch, Matched }
    private static readonly string[] RecipeDevices = ["r2", "r3", "r5"];
    private readonly Dictionary<string, RecipeObservation> _recipeObservations = new(StringComparer.Ordinal);
    private ActiveRecipeRepair? _activeRecipeRepair;
    private bool _activeRecipeMesObserved;

    private sealed record RecipeObservation(long RequestedAt, AppliedRecipeState? ReportIssue, string? LotNo, int? RecipeId, int? Version);
    private sealed record RecipeApplyRequest(string? CmdId, long SentAt);

    private sealed class ActiveRecipeRepair(MesLot lot)
    {
        public MesLot Lot { get; } = lot;
        public long StartedAt { get; } = Stopwatch.GetTimestamp();
        public Dictionary<string, RecipeApplyRequest> Requests { get; } = new(StringComparer.Ordinal);
        public string? Failure { get; set; }
    }

    private bool ActiveRecipeApplying => _activeRecipeRepair is { Failure: null };

    private void ResetActiveRecipeObservations()
    {
        _recipeObservations.Clear();
        _activeRecipeMesObserved = false;
    }

    private void ReportActiveRecipeSnapshot(string device, JsonElement body, bool operational, long requestedAt)
    {
        if (device is not ("r3" or "r5"))
            return;
        bool hasRecipeFields =
            (body.TryGetProperty("lotNo", out var lot) && lot.ValueKind is JsonValueKind.String or JsonValueKind.Null) &&
            IsRecipeNumberOrNull(body, "recipeId") && IsRecipeNumberOrNull(body, "recipeVersion");
        // 정상 작업 중 ready:false는 장애가 아니다. 기존 운영 상태 판단을 그대로 사용해 응답의 사유만 구분한다.
        var issue = RecipeReportIssue(operational && body.Str("status") != "ERR", hasRecipeFields);
        _recipeObservations[device] = new(requestedAt, issue, body.Str("lotNo"), body.Int("recipeId"), body.Int("recipeVersion"));
    }

    private static AppliedRecipeState? RecipeReportIssue(bool operational, bool hasRecipeFields) =>
        !operational ? AppliedRecipeState.NotReady : !hasRecipeFields ? AppliedRecipeState.MissingFields : null;

    private static bool IsRecipeNumberOrNull(JsonElement body, string name) =>
        body.TryGetProperty(name, out var value) &&
        (value.ValueKind == JsonValueKind.Null || value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _));

    private AppliedRecipeState ActiveRecipeState(string device, MesLot lot)
    {
        if (!_recipeObservations.TryGetValue(device, out var sample) ||
            Stopwatch.GetElapsedTime(sample.RequestedAt) >= DeviceReplyLifetime ||
            (_activeRecipeRepair is { } repair && SameLotRecipe(repair.Lot, lot) &&
                repair.Requests.TryGetValue(device, out var request) && sample.RequestedAt < request.SentAt))
            return AppliedRecipeState.NoResponse;
        if (sample.ReportIssue is { } issue)
            return issue;
        if (sample is { LotNo: null, RecipeId: null, Version: null })
            return AppliedRecipeState.Unapplied;
        if (string.IsNullOrWhiteSpace(sample.LotNo) || sample.RecipeId is null or <= 0 || sample.Version is null or <= 0)
            return AppliedRecipeState.MissingFields;
        bool matchingSpeed = device != "r2" || _activeAlarm is not { Code: ClampAlarmCode } alarm ||
            _approvedClampAlarmId != alarm.AlarmId || _r2Observed?.BeltSpeedMmPerSecond == ReadDeviceRecipe(lot)?.BeltSpeed;
        return matchingSpeed && MatchesActivationRecipe(lot, sample.LotNo, sample.RecipeId, sample.Version)
            ? AppliedRecipeState.Matched : AppliedRecipeState.Mismatch;
    }

    private string? ActiveRecipeHoldReason()
    {
        if (!verifyActiveRecipes || _appliedLot is not { } lot)
            return null;
        if (!_activeRecipeMesObserved || ReadDeviceRecipe(lot) is null)
            return "MES 활성 로트의 레시피 사본을 확인할 때까지 운전을 보류합니다.";
        var problems = RecipeDevices.Select(device => (Device: device, State: ActiveRecipeState(device, lot)))
            .Where(item => item.State != AppliedRecipeState.Matched).ToArray();
        if (problems.Length == 0)
            return null;
        string details = string.Join(" · ", problems.Select(problem => $"{problem.Device.ToUpperInvariant()} {problem.State switch
        {
            AppliedRecipeState.Mismatch => "불일치",
            AppliedRecipeState.Unapplied => "미적용",
            AppliedRecipeState.NotReady => "미확인(장비 미준비)",
            AppliedRecipeState.MissingFields => "미확인(레시피 값 누락 또는 형식 오류)",
            _ => "미확인(최신 상태 응답 없음)",
        }}"));
        if (_activeRecipeRepair is { Failure: { } failure } repair && SameLotRecipe(repair.Lot, lot))
            return $"{failure} · {details}";
        string reason = $"활성 로트 {lot.Number} 레시피 확인 중 · {details}";
        if (_state is RunState.Idle or RunState.Paused &&
            problems.Any(problem => problem.State is AppliedRecipeState.Mismatch or AppliedRecipeState.Unapplied) &&
            LineClearanceHoldReason() is { } clearance)
            return $"{reason} · {clearance}";
        return reason;
    }

    private void CheckActiveRecipeTimeout()
    {
        if (_activeRecipeRepair is { Failure: null } repair &&
            Stopwatch.GetElapsedTime(repair.StartedAt) >= RecipeRestoreTimeout)
            FailActiveRecipeRepair(repair, "레시피를 재적용한 뒤 30초 안에 실제 적용값을 확인하지 못했습니다.");
    }

    private void PollActiveRecipe(CancellationToken token)
    {
        if (!verifyActiveRecipes || _lotStartClearance is not null || _lotRecipeUnconfirmed || _appliedLot is not { } lot ||
            !_activeRecipeMesObserved || !SameLotRecipe(_latestMesLot, lot) || ReadDeviceRecipe(lot) is not { } recipe)
            return;
        if (_activeRecipeRepair is { } prior && !SameLotRecipe(prior.Lot, lot))
            _activeRecipeRepair = null;
        if (RecipeDevices.All(device => ActiveRecipeState(device, lot) == AppliedRecipeState.Matched))
        {
            if (_activeRecipeRepair is not null)
                log.Write("active-recipe-confirmed", new { lotNo = lot.Number, recipeVersion = lot.RecipeVersion });
            _activeRecipeRepair = null;
            return;
        }
        if (!Ready("mes") || _mode != ControlMode.Auto ||
            _activeRecipeRepair?.Failure is not null)
            return;

        bool lineClear = LineClearanceHoldReason() is null;
        bool clampR2Ready = _activeAlarm is { } alarm && CanRepairClampRecipe(alarm, lot);
        foreach (string device in RecipeDevices)
        {
            // 고정부 복구는 작업자가 해당 원판을 제거하고 장비를 정지한 뒤 재부팅한 R2의 설정만 먼저 확인한다.
            if ((!lineClear && !(device == "r2" && clampR2Ready)) ||
                _activeRecipeRepair?.Requests.ContainsKey(device) == true ||
                ActiveRecipeState(device, lot) is not (AppliedRecipeState.Mismatch or AppliedRecipeState.Unapplied))
                continue;
            var repair = _activeRecipeRepair ??= new ActiveRecipeRepair(lot);
            string? cmdId = device == "r2" ? null : NewId();
            // 조회 요청 시각이 이 명령보다 앞서면 재적용을 확인하는 근거로 쓰지 않는다.
            repair.Requests.Add(device, new RecipeApplyRequest(cmdId, Stopwatch.GetTimestamp()));
            log.Write("active-recipe-apply", new { device, lotNo = lot.Number, recipeId = recipe.Id, recipeVersion = lot.RecipeVersion });
            if (cmdId is not null)
                ApplyCameraRecipe(device, lot, recipe, cmdId);
            else
                ApplyActiveR2Recipe(repair, recipe, token);
            CheckActiveRecipeTimeout();
            if (repair.Failure is not null)
                return;
        }
    }

    private void ApplyActiveR2Recipe(ActiveRecipeRepair repair, DeviceRecipe recipe, CancellationToken token)
    {
        var lot = repair.Lot;
        var remaining = RecipeRestoreTimeout - Stopwatch.GetElapsedTime(repair.StartedAt);
        if (remaining <= TimeSpan.Zero)
            return;
        try
        {
            if (!r2.TryApplyRecipe(lot.Number, recipe.Id, lot.RecipeVersion, recipe.BeltSpeed, token, remaining))
                FailActiveRecipeRepair(repair, "R2 레시피 적용 결과가 요청과 다릅니다.");
        }
        catch (TimeoutException error)
        {
            // DONE이 유실됐어도 다음 최신 STATE?가 일치하면 실제 적용을 확인할 수 있다.
            log.Write("active-recipe-r2-reply-unconfirmed", error.Message);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException or InvalidDataException)
        {
            FailActiveRecipeRepair(repair, $"R2 레시피 재적용 실패 · {error.Message}");
        }
    }

    private bool ReportActiveRecipeApply(string topic, string id, JsonElement body)
    {
        string? device = topic switch { "line/r3/reply" => "r3", "line/r5/reply" => "r5", _ => null };
        if (device is null || _activeRecipeRepair is not { } repair ||
            !repair.Requests.TryGetValue(device, out var request) || request.CmdId != id)
            return false;
        var status = body.Str("status");
        if (status == "ERR")
            FailActiveRecipeRepair(repair, $"{device.ToUpperInvariant()} 레시피 재적용 실패 · {body.Str("reason") ?? "사유 미확인"}");
        else if (status == "DONE" &&
            !MatchesActivationRecipe(repair.Lot, body.Str("lotNo"), body.Int("recipeId"), body.Int("recipeVersion")))
            FailActiveRecipeRepair(repair, $"{device.ToUpperInvariant()} 레시피 재적용 응답이 요청과 다릅니다.");
        return true;
    }

    private void FailActiveRecipeRepair(ActiveRecipeRepair repair, string reason)
    {
        repair.Failure = reason;
        log.Write("active-recipe-unconfirmed", new { lotNo = repair.Lot.Number, reason });
    }

    private void RecordFinishedDuringDeviceStop()
    {
        // 정지 요청 전에 지시한 로봇 이송의 완료는 계속 받는다. 새 픽업과 마킹 명령은 발행하지 않는다.
        RecordFinishedPallet();
        if (_auxiliaryWafer is { Completed: true } auxiliary)
        {
            RecordWaferCompletion(auxiliary);
            ReleaseAuxiliaryHead(auxiliary);
        }
        // R1-40: 저장 대기 중인 작업자 제거 건은 자동 완료로 기록하지 않는다(제거 확정 경로가 기록).
        if (Wafer is { Completed: true } completed && _activeRecorded != completed.CycleId &&
            !_removalAwaitingStorage.ContainsKey(completed.CycleId))
        {
            _activeRecorded = completed.CycleId;
            RecordWaferCompletion(completed);
        }
    }
}
