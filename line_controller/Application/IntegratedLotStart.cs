using System.Diagnostics;
using System.Text.Json;
using Moble.LineContracts;

namespace LineController;

internal sealed partial class IntegratedLine
{
    private static readonly TimeSpan LotStartTimeout = TimeSpan.FromSeconds(30);
    private LotStart? _lotStart;
    private bool _lotRecipeUnconfirmed;

    private sealed class LotStart(string commandId, MesLot lot, int recipeId, string r3Id, string r5Id,
        long startedAt)
    {
        public string CommandId { get; } = commandId;
        public MesLot Lot { get; } = lot;
        public int RecipeId { get; } = recipeId;
        public string? R3Id { get; set; } = r3Id;
        public string? R5Id { get; set; } = r5Id;
        public bool ActivationRequested { get; set; }
        public bool MesConfirmed { get; set; }
        public long StartedAt { get; } = startedAt;
    }

    private void StartLot(string id, string? lotNumber, CancellationToken token)
    {
        if (_lotStart is not null)
        {
            Reply(id, AckStatus.Err, "다른 로트의 착수를 확인 중입니다.");
            return;
        }
        if (_state != RunState.Idle || _mainOn || _auxOn || _mainStopRequired || _auxStopRequired ||
            _activeRobotCommand is not null || HasActiveWafer)
        {
            Reply(id, AckStatus.Err, "기존 원판을 모두 처리하고 벨트가 멈춘 뒤 착수하세요.");
            return;
        }
        if (_nextLotNumber is null || _nextLotNumber == _latestMesLot?.Number)
        {
            Reply(id, AckStatus.Err, "MES에서 다음 로트를 예약해 주세요.");
            return;
        }
        if (_nextLotNumber != lotNumber)
        {
            Reply(id, AckStatus.Err, "화면의 다음 로트 번호를 확인해 주세요.");
            return;
        }
        if (_reservedLot is not { } lot)
        {
            Reply(id, AckStatus.Err, "MES에 예약된 다음 로트의 레시피를 확인해 주세요.");
            return;
        }
        if (lot.Recipe.Int("id") is not int recipeId || recipeId <= 0 ||
            !lot.Recipe.TryGetProperty("belt_speed_mm_s", out var speed) || speed.ValueKind != JsonValueKind.Number ||
            !speed.TryGetDouble(out double beltSpeed) || !double.IsFinite(beltSpeed) || beltSpeed <= 0 ||
            !lot.Recipe.TryGetProperty("params", out var parameters) || parameters.ValueKind != JsonValueKind.Object ||
            !parameters.TryGetProperty("inspect", out var inspect) || inspect.ValueKind != JsonValueKind.Object ||
            parameters.Str("marking") is not { Length: > 0 } marking)
        {
            Reply(id, AckStatus.Err, "대기 로트의 벨트 속도·검사·마킹 설정을 확인하세요.");
            return;
        }

        var observed = ObserveR2(token);
        if (observed.MainPulseOutput != false || observed.AuxPulseOutput != false || !observed.FeederReady)
        {
            Reply(id, AckStatus.Err, "R2의 벨트 정지와 공급기 대기 상태를 확인하세요.");
            return;
        }
        // 응답이 유실돼도 장비에 설정이 반영됐을 수 있으므로, 송신 전부터 RUN을 보류한다.
        _lotRecipeUnconfirmed = true;
        long startedAt = Stopwatch.GetTimestamp();
        if (!r2.TryApplyRecipe(lot.Number, recipeId, lot.RecipeVersion, beltSpeed, token))
        {
            Reply(id, AckStatus.Err, "R2의 대기 로트 또는 레시피 버전과 벨트 속도 적용을 확인해 주세요.");
            return;
        }

        // R2 적용 뒤에도 CAM1·CAM2의 같은 요청 ID와 설정 버전을 확인해야 MES에 활성화를 요청한다.
        string r3Id = NewId(), r5Id = NewId();
        _lotStart = new LotStart(id, lot, recipeId, r3Id, r5Id, startedAt);
        log.Write("r2-recipe-applied", new { lotNo = lot.Number, recipeVersion = lot.RecipeVersion, beltSpeed, connection = r2Address });
        Send("line/r3/cmd", new { cmdId = r3Id, cmd = "APPLY_RECIPE", lotNo = lot.Number,
            recipeId, recipeVersion = lot.RecipeVersion, @params = new { inspect } });
        Send("line/r5/cmd", new { cmdId = r5Id, cmd = "APPLY_RECIPE", lotNo = lot.Number,
            recipeId, recipeVersion = lot.RecipeVersion, @params = new { marking } });
    }

    private bool ReportLotStart(string topic, JsonElement body)
    {
        if (_lotStart is not { } start || body.Str("cmdId") is not { } id)
            return false;

        if (topic == "mes/line/reply" && start.ActivationRequested && id == start.CommandId)
        {
            if (body.Str("type") == "LOT_ERR")
            {
                // R6 응답의 원래 코드와 예약 번호는 진단에 남기고, WPF에는 작업자가 확인할 내용을 보낸다.
                string? mesReason = body.Str("reason");
                log.Write("mes-lot-activate-error", new
                {
                    cmdId = id, lotNo = start.Lot.Number, reason = mesReason, pendingLotNo = body.Str("pendingLotNo"),
                });
                FailLotStart(MesLotErrorMessage(mesReason));
            }
            else if (body.Str("type") == "LOT_ACTIVATED")
            {
                if (body.Str("lotNo") != start.Lot.Number || body.Int("recipeVersion") != start.Lot.RecipeVersion)
                    FailLotStart("MES가 확인한 로트 번호 또는 레시피 버전이 착수 요청과 다릅니다.");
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
                start.ActivationRequested = true;
                Send("line/mes/cmd", new { cmd = "LOT_ACTIVATE", cmdId = start.CommandId, lotNo = start.Lot.Number });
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

    private bool UpdateLotStartFromMes()
    {
        if (_lotStart is not { } start)
            return false;
        if (!start.ActivationRequested && !SameLotVersion(_reservedLot, start.Lot))
        {
            FailLotStart("장비 레시피를 적용하는 동안 대기 로트가 변경되거나 취소됐습니다.");
            return false;
        }
        return TryCompleteLotStart(start);
    }

    private bool TryCompleteLotStart(LotStart start)
    {
        // MES의 성공 응답과 유지 메시지 순서가 달라도 두 근거를 모두 확인한 뒤 현재 로트를 바꾼다.
        if (!start.MesConfirmed || !SameLotVersion(_latestMesLot, start.Lot))
            return false;

        SetAppliedMesLot(start.Lot);
        _lotStart = null;
        _lotRecipeUnconfirmed = false;
        Send(LineTopics.State, State, retain: true);
        Reply(start.CommandId, AckStatus.Done);
        return true;
    }

    private static bool SameLotVersion(MesLot? actual, MesLot expected) =>
        actual is not null && actual.Number == expected.Number && actual.RecipeVersion == expected.RecipeVersion;

    private void CheckLotStartTimeout()
    {
        if (_lotStart is { } start && Stopwatch.GetElapsedTime(start.StartedAt) >= LotStartTimeout)
        {
            string waiting = start.ActivationRequested ? "MES 로트 활성화" : "R3·R5 레시피 적용";
            FailLotStart($"{waiting}를 제한 시간 안에 확인하지 못했습니다.");
        }
    }

    private void FailLotStart(string reason)
    {
        string id = _lotStart!.CommandId;
        _lotStart = null;
        // 일부 장비가 새 설정을 이미 적용했을 수 있으므로 확인된 착수까지 RUN을 막는다.
        Reply(id, AckStatus.Err, reason);
    }
}
