using System.Text.Json;
using Moble.LineContracts;

namespace LineController;

internal sealed partial class IntegratedLine
{
    private LotRecovery? _lotRecovery;

    private sealed class LotRecovery(LotActivation activation)
    {
        public LotActivation Activation { get; } = activation;
        public bool MesConfirmed { get; set; }
        public string? MesError { get; set; }
        public bool R2Matches { get; set; }
        public HashSet<string> MatchingDevices { get; } = new(StringComparer.Ordinal);

        public void ForgetConfirmation()
        {
            MesConfirmed = false;
            R2Matches = false;
            MatchingDevices.Clear();
        }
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

        var lot = recovery.Activation.Lot;
        recovery.MatchingDevices.Clear();
        recovery.R2Matches = false;
        if (!SameLotRecipe(_latestMesLot, lot))
            return;
        if (recovery.MesError is not null)
            return;
        if (!recovery.MesConfirmed)
        {
            // MES가 같은 로트를 이미 활성 상태로 보고했을 때만 기존 요청의 저장 결과를 다시 받는다.
            // 대기 로트에는 요청을 재발행하지 않아 복구 중에 새 로트가 활성화되지 않는다.
            SendLotActivation(recovery.Activation);
            return;
        }

        // 이 회차 R2 STATE? 응답으로 기존 레시피와 두 벨트의 정지를 다시 확인한다.
        recovery.R2Matches = _r2Observed is { MainPulseOutput: false, AuxPulseOutput: false, Fault: null } r2State &&
            MatchesActivationRecipe(lot, r2State.LotNo, r2State.RecipeId, r2State.RecipeVersion);
    }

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
                recovery.MesConfirmed = true;
                _nextPoll = DateTimeOffset.MinValue;
            }
        }
        return true;
    }

    private void ReportLotRecoveryRecipe(string device, JsonElement body, bool ready)
    {
        if (device is not ("r3" or "r5") ||
            _lotRecovery is not { MesConfirmed: true, MesError: null } recovery ||
            !SameLotRecipe(_latestMesLot, recovery.Activation.Lot))
            return;

        // R3·R5는 최신 STATE? 응답에 실제 적용값을 보고해야 한다. 적용 당시 DONE이나 누락값으로 통과시키지 않는다.
        var lot = recovery.Activation.Lot;
        if (ready && body.Str("status") != "ERR" &&
            MatchesActivationRecipe(lot, body.Str("lotNo"), body.Int("recipeId"), body.Int("recipeVersion")))
            recovery.MatchingDevices.Add(device);
        if (!recovery.R2Matches || recovery.MatchingDevices.Count != 2 || _state != RunState.Idle ||
            _mainOn || _auxOn || _mainStopRequired || _auxStopRequired || _activeRobotCommand is not null || HasActiveWafer)
            return;

        ConfirmAppliedLot(lot);
        // 최초 착수 응답 이력은 유지한다. 복구는 현재 로트만 갱신하며, 새 RUN은 작업자가 요청한다.
        log.Write("lot-activation-recovered", new { recovery.Activation.CmdId, lotNo = lot.Number });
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
        if (!SameLotRecipe(_latestMesLot, recovery.Activation.Lot))
            return $"{hold} MES의 현재 로트를 확인하세요.";
        if (recovery.MesError is { } error)
            return $"{hold} {error}";
        if (!recovery.MesConfirmed)
            return $"{hold} MES에서 기존 착수 요청의 결과를 기다리고 있습니다.";
        return $"{hold} R2·R3·R5의 현재 적용 레시피와 벨트 정지 상태를 확인하세요.";
    }
}
