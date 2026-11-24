using System.Diagnostics;
using System.Text.Json;
using Moble.LineContracts;

namespace LineController;

internal sealed partial class IntegratedLine
{
    private LotRecovery? _lotRecovery;

    private sealed class LotRecovery(LotActivation activation)
    {
        public LotActivation Activation { get; } = activation;
        public long? MesConfirmedAt { get; set; }
        public bool MesConfirmed => MesConfirmedAt is not null;
        public string? MesError { get; set; }
        public long StartedAt { get; } = Stopwatch.GetTimestamp();
        public long? LastReplayAt { get; set; }
    }

    private void SendLotActivation(LotActivation activation) =>
        Send(MesLotActivateTopic, new
        {
            cmd = "ACTIVATE_LOT", cmdId = activation.CmdId, lotNo = activation.Lot.Number,
            recipeId = activation.Lot.Recipe.Int("id"), recipeVersion = activation.Lot.RecipeVersion,
        });

    private void PollLotRecovery()
    {
        if (_lotStart is not null || _lotRecovery is not { } recovery)
            return;

        if (recovery.MesError is not null)
            return;
        var lot = recovery.Activation.Lot;
        bool mesShowsTarget = SameLotRecipe(_latestMesLot, lot);
        if (recovery.MesConfirmedAt is not long confirmedAt)
        {
            // MES가 이미 전환했으면 저장된 결과를 다시 받는다. 첫 요청이 유실됐을 수 있으면
            // 기존 활성·대기 로트, 실제 적용값, 현장 비움이 일치할 때만 같은 요청을 재발행한다.
            if ((!mesShowsTarget && !CanReplayPendingLot(recovery)) ||
                (recovery.LastReplayAt is long last && Stopwatch.GetElapsedTime(last) < MesActivationTimeout))
                return;
            recovery.LastReplayAt = Stopwatch.GetTimestamp();
            SendLotActivation(recovery.Activation);
            log.Write("lot-activation-replayed", new { recovery.Activation.CmdId, lotNo = lot.Number, mesShowsTarget });
            return;
        }

        // MES 결과 뒤 새 STATE?로 R2·R3·R5의 현재 적용값을 확인한 뒤 작업자가 별도로 RUN한다.
        if (!mesShowsTarget || !LineStoppedForRecipe() ||
            !RecoveryRecipesMatch(lot, confirmedAt))
            return;
        ConfirmAppliedLot(lot);
        log.Write("lot-activation-recovered", new { recovery.Activation.CmdId, lotNo = lot.Number });
    }

    private bool MesStillHasPendingActivation(MesLot target) =>
        _receivedMesLot && SameLotRecipe(_reservedLot, target) &&
        (_appliedLot is { } previous ? SameLotRecipe(_latestMesLot, previous) : _latestMesLot is null);

    private bool CanReplayPendingLot(LotRecovery recovery) =>
        MesStillHasPendingActivation(recovery.Activation.Lot) && Ready("mes") && LineStoppedForRecipe() &&
        _dockReservation?.GrantedRequestId is null && !_stationOccupied && !_auxMarkOccupied &&
        _r2Observed?.AuxLoadOccupied != true && LineClearanceHoldReason() is null &&
        RecoveryRecipesMatch(recovery.Activation.Lot, recovery.StartedAt);

    private bool RecoveryRecipesMatch(MesLot lot, long since) =>
        Ready("r3") && Ready("r5") && RecipeDevices.All(device =>
            _recipeObservations.TryGetValue(device, out var sample) && sample.RequestedAt >= since &&
            ActiveRecipeState(device, lot) == AppliedRecipeState.Matched);

    private bool ReportLotRecovery(string id, JsonElement body)
    {
        if (_lotRecovery is not { } recovery || id != recovery.Activation.CmdId)
            return false;

        if (body.Str("status") == "ERR")
        {
            if (IsActivationRejection(body.Str("reason")) && !recovery.MesConfirmed &&
                !SameLotRecipe(_latestMesLot, recovery.Activation.Lot))
            {
                QueuePreviousRecipeRestore(recovery.Activation.Lot.Number);
                return true;
            }
            recovery.MesError = MesLotErrorMessage(body.Str("reason"));
        }
        else if (body.Str("status") == "DONE")
        {
            if (!MatchesActivationRecipe(recovery.Activation.Lot, body.Str("lotNo"), body.Int("recipeId"), body.Int("recipeVersion")))
                recovery.MesError = "MES가 다시 확인한 로트 또는 레시피가 저장된 착수 요청과 다릅니다.";
            else if (!recovery.MesConfirmed)
            {
                recovery.MesError = null;
                recovery.MesConfirmedAt = Stopwatch.GetTimestamp();
                _nextPoll = DateTimeOffset.MinValue;
            }
        }
        return true;
    }

    private static bool MatchesActivationRecipe(MesLot lot, string? lotNo, int? recipeId, int? version) =>
        lot.Number == lotNo && recipeId is > 0 && lot.Recipe.Int("id") == recipeId && lot.RecipeVersion == version;

    private void ConfirmAppliedLot(MesLot lot)
    {
        pendingMes.ClearLineState(LotRecipeHoldState);
        SetAppliedMesLot(lot);
        _lotRecovery = null;
        _lotRollback = null;
        _lotRecipeUnconfirmed = false;
        PublishState();
    }

    private string LotRecoveryReason()
    {
        const string hold = "새 로트의 장비 적용과 MES 활성화가 확인될 때까지 운전을 보류합니다.";
        if (_lotStart is { } start)
            return start.ActivationRequested
                ? $"{hold} MES 활성화 결과를 기다리고 있습니다."
                : $"{hold} 검사·마킹 장비의 적용 결과를 기다리고 있습니다.";
        if (_lotRollback is { } rollback)
            return rollback.Failure is { } failure
                ? $"운전을 보류합니다. {failure}"
                : $"운전을 보류합니다. 착수 실패 · {rollback.Lot.Number} 설정 복구 중입니다.";
        if (_lotRecovery is not { } recovery)
            return hold;
        if (recovery.MesError is { } error)
            return $"{hold} {error}";
        if (!SameLotRecipe(_latestMesLot, recovery.Activation.Lot))
            return MesStillHasPendingActivation(recovery.Activation.Lot)
                ? $"{hold} 기존 착수 요청 재확인 중입니다. R2·R3·R5의 현재 적용 레시피와 라인 비움을 확인하세요."
                : $"{hold} MES의 현재 로트와 대기 로트가 기존 요청과 일치하는지 확인하세요.";
        if (!recovery.MesConfirmed)
            return $"{hold} MES에서 기존 착수 요청의 결과를 기다리고 있습니다.";
        return $"{hold} R2·R3·R5의 현재 적용 레시피와 벨트 정지 상태를 확인하세요.";
    }
}
