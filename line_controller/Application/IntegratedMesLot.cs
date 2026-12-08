using System.Text.Json;
using Moble.LineContracts;

namespace LineController;

internal sealed partial class IntegratedLine
{
    public const string MesLotTopic = "mes/lot";
    private MesLot? _latestMesLot;
    private MesLot? _appliedLot;
    private MesLot? _reservedLot;
    private string? _nextLotNumber;
    private bool _receivedMesLot;
    private bool _allowAutomaticLotUpdate;

    private sealed record MesLot(string Number, string RecipeName, int RecipeVersion, JsonElement Recipe);

    private bool LotChangePending => _appliedLot is { } applied
        ? !SameLotRecipe(_latestMesLot, applied)
        : _latestMesLot is not null;

    private void ReceiveMesLot(JsonElement body)
    {
        if (!TryReadMesLot(body, out var lot))
        {
            log.Write("mes-lot-invalid", new { reason = "MES 로트 번호 또는 레시피 형식이 올바르지 않습니다." });
            return;
        }
        _activeRecipeMesObserved = true;

        // MES 새 규격의 next_lot을 우선한다. 명시적 null은 예약 취소이므로 예전 next로 되돌아가지 않는다.
        bool hasNext = body.TryGetProperty("next_lot", out var next) || body.TryGetProperty("next", out next);
        string? nextLotNumber = hasNext && next.ValueKind == JsonValueKind.Object
            ? next.Str("lot_no")
            : null;
        _reservedLot = nextLotNumber is not null && TryReadMesLot(next, out var reserved, "PENDING") ? reserved : null;
        if (string.IsNullOrWhiteSpace(nextLotNumber))
            nextLotNumber = null;
        bool nextLotChanged = _nextLotNumber != nextLotNumber;
        _nextLotNumber = nextLotNumber;

        bool activeLotApplied = false;
        // MES가 실제 보고한 설정과 R1이 적용한 사본을 따로 유지해 착수 완료 때 레시피까지 대조한다.
        bool activeLotChanged = lot is null ? _latestMesLot is not null : !SameLotRecipe(_latestMesLot, lot);
        if (activeLotChanged)
        {
            // 초기 활성 로트와 이전 MES 형식은 기존 방식으로 읽는다. 새 형식의 로트 교체는 착수 응답과 대조한다.
            _allowAutomaticLotUpdate = !_receivedMesLot || !hasNext || lot is null;
            _latestMesLot = lot;
            if (_lotRecovery is { } recovery && !SameLotRecipe(lot, recovery.Activation.Lot))
                recovery.MesConfirmedAt = null;
            activeLotApplied = ApplyMesLotIfStopped();
            if (!activeLotApplied && LotChangePending && _lotStart is null)
            {
                // 진행 중인 원판을 끝까지 처리한다. 새 공급은 막고 작업자의 비우기 요청을 기다린다.
                EmitEvent("ALARM", detail: "MES 로트가 변경됐습니다. 현재 원판을 처리한 뒤 비우기를 실행하세요.",
                    level: AlarmLevel.Warn);
            }
        }
        _receivedMesLot = true;
        ObserveCounterLot();

        if (!UpdateLotStartFromMes() && (activeLotApplied || nextLotChanged))
            PublishState();
    }

    private bool ApplyMesLotIfStopped()
    {
        if (!_allowAutomaticLotUpdate || _lotRecipeUnconfirmed || !LotChangePending ||
            _state is not (RunState.Idle or RunState.Paused) ||
            _mainStopRequired || _auxStopRequired || _activeRobotCommand is not null || HasActiveWafer)
            return false;

        SetAppliedMesLot(_latestMesLot);
        return true;
    }

    private void SetAppliedMesLot(MesLot? lot)
    {
        _activeRecipeRepair = null;
        _appliedLot = lot;
        // 일시정지 뒤에도 로트가 바뀌면 다음 RUN은 새 생산 회차로 기록한다.
        _runId = null;
        log.Write("mes-lot-applied", new { lot = _appliedLot?.Number, recipe = _appliedLot?.RecipeName });
    }

    private static bool TryReadMesLot(JsonElement body, out MesLot? lot, string status = "RUN")
    {
        lot = null;
        if (!body.TryGetProperty("lot_no", out var number))
            return false;

        // MES는 로트 종료 시 lot_no가 null인 상태를 유지 메시지로 발행한다.
        if (number.ValueKind == JsonValueKind.Null)
            return true;

        if (number.ValueKind != JsonValueKind.String || number.GetString() is not { } lotNumber ||
            string.IsNullOrWhiteSpace(lotNumber) ||
            body.Str("status") != status || !body.TryGetProperty("recipe", out var recipe) ||
            recipe.ValueKind != JsonValueKind.Object || recipe.Str("name") is not { } name ||
            string.IsNullOrWhiteSpace(name) || recipe.Int("version") is not int version || version <= 0)
            return false;

        // 검사·마킹 실행본에 전달할 수 있도록 MES가 고정한 전체 설정도 함께 보관한다.
        lot = new MesLot(lotNumber, name, version, recipe.Clone());
        return true;
    }
}
