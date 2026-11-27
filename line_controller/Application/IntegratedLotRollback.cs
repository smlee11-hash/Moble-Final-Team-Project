using System.Diagnostics;
using System.Text.Json;
using Moble.LineContracts;

namespace LineController;

internal sealed partial class IntegratedLine
{
    private static readonly TimeSpan RecipeRestoreTimeout = TimeSpan.FromSeconds(30);
    private LotRollback? _lotRollback;

    private sealed class LotRollback(MesLot lot, DeviceRecipe recipe)
    {
        public MesLot Lot { get; } = lot;
        public DeviceRecipe Recipe { get; } = recipe;
        public long StartedAt { get; } = Stopwatch.GetTimestamp();
        public long? AppliedAt { get; set; }
        public string? R3Id { get; set; }
        public string? R5Id { get; set; }
        public bool R2Matches { get; set; }
        public HashSet<string> MatchingCameras { get; } = new(StringComparer.Ordinal);
        public string? Failure { get; set; }
    }

    private void QueuePreviousRecipeRestore(string failedLotNo)
    {
        SaveLotRecipeHold(failedLotNo, restorePrevious: true);
        _lotRecovery = null;
        SchedulePreviousRecipeRestore(failedLotNo);
    }

    private void SchedulePreviousRecipeRestore(string failedLotNo)
    {
        // 착수 전의 고정 사본에 실제 장비 설정이 모두 있을 때만 복구 명령을 만든다.
        if (_appliedLot is { } previous && ReadDeviceRecipe(previous) is { } recipe)
            _lotRollback = new(previous, recipe);
        else
            log.Write("lot-recipe-restore-unavailable", new { failedLotNo, previousLotNo = _appliedLot?.Number });
    }

    // 착수 실패 복구도 CAM2·CAM3에서 감지한 원판이 없어야 레시피 적용을 확정할 수 있다.
    private bool LineStoppedForRecipe() => _state == RunState.Idle && _mode == ControlMode.Auto &&
        !_mainOn && !_auxOn && !_mainStopRequired && !_auxStopRequired && _activeRobotCommand is null &&
        !HasActiveWafer && _unfinishedCycles.Count == 0 && LotCameraOccupancyReason() is null && _r2Observed is
            { MainPulseOutput: false, AuxPulseOutput: false, FeederReady: true, Fault: null };

    private void CheckPreviousRecipeRestoreTimeout()
    {
        if (_lotRollback is { Failure: null } rollback &&
            Stopwatch.GetElapsedTime(rollback.StartedAt) >= RecipeRestoreTimeout)
            FailPreviousRecipeRestore(rollback, "이전 로트 레시피 복구 결과 미확인");
    }

    private void PollPreviousRecipeRestore(CancellationToken token)
    {
        CheckPreviousRecipeRestoreTimeout();
        if (_lotRollback is not { Failure: null } rollback)
            return;

        rollback.MatchingCameras.Clear();
        rollback.R2Matches = false;
        if (!SameLotRecipe(_latestMesLot, rollback.Lot) || !Ready("mes") || !LineStoppedForRecipe())
            return;

        if (rollback.AppliedAt is not null)
        {
            var observed = _r2Observed!;
            rollback.R2Matches = MatchesActivationRecipe(rollback.Lot, observed.LotNo, observed.RecipeId, observed.RecipeVersion);
            return;
        }

        if (!TryApplyR2Recipe(rollback.Lot, rollback.Recipe, token,
                RecipeRestoreTimeout - Stopwatch.GetElapsedTime(rollback.StartedAt)))
        {
            FailPreviousRecipeRestore(rollback, "R2 이전 로트 레시피 적용 미확인");
            return;
        }

        CheckPreviousRecipeRestoreTimeout();
        if (rollback.Failure is not null)
            return;
        string r3Id = NewId(), r5Id = NewId();
        rollback.R3Id = r3Id;
        rollback.R5Id = r5Id;
        rollback.AppliedAt = Stopwatch.GetTimestamp();
        ApplyCameraRecipes(rollback.Lot, rollback.Recipe, r3Id, r5Id);
        log.Write("lot-recipe-restore-sent", new { lotNo = rollback.Lot.Number, recipeVersion = rollback.Lot.RecipeVersion });
    }

    private bool ReportPreviousRecipeRestore(string topic, string id, JsonElement body)
    {
        if (_lotRollback is not { Failure: null } rollback ||
            !(topic == "line/r3/reply" && id == rollback.R3Id || topic == "line/r5/reply" && id == rollback.R5Id))
            return false;

        string device = topic == "line/r3/reply" ? "R3" : "R5";
        if (body.Str("status") == "ERR")
            FailPreviousRecipeRestore(rollback, $"{device} 이전 로트 레시피 적용 실패 · {body.Str("reason") ?? "사유 미확인"}");
        else if (body.Str("status") == "DONE" &&
            !MatchesActivationRecipe(rollback.Lot, body.Str("lotNo"), body.Int("recipeId"), body.Int("recipeVersion")))
            FailPreviousRecipeRestore(rollback, $"{device} 복구 응답의 로트 또는 레시피가 요청과 다릅니다.");
        return true;
    }

    private void ReportPreviousRecipeSnapshot(string device, JsonElement body, bool ready, long requestedAt)
    {
        CheckPreviousRecipeRestoreTimeout();
        if (_lotRollback is not { Failure: null, AppliedAt: long appliedAt } rollback || requestedAt < appliedAt ||
            device is not ("r3" or "r5") || !ready || body.Str("status") == "ERR" ||
            !MatchesActivationRecipe(rollback.Lot, body.Str("lotNo"), body.Int("recipeId"), body.Int("recipeVersion")))
            return;

        // 기존 STATE?의 현재 적용값으로 확인한다. 적용 요청에 대한 ACK나 오래된 조회로는 운전 보류를 풀지 않는다.
        rollback.MatchingCameras.Add(device);
        if (!rollback.R2Matches || rollback.MatchingCameras.Count != 2 || !SameLotRecipe(_latestMesLot, rollback.Lot) ||
            !Ready("mes") || !LineStoppedForRecipe())
            return;

        ConfirmAppliedLot(rollback.Lot);
        log.Write("lot-recipe-restored", new { lotNo = rollback.Lot.Number, recipeVersion = rollback.Lot.RecipeVersion });
    }

    private void FailPreviousRecipeRestore(LotRollback rollback, string reason)
    {
        rollback.Failure = reason;
        log.Write("lot-recipe-restore-unconfirmed", new { lotNo = rollback.Lot.Number, reason });
    }
}
