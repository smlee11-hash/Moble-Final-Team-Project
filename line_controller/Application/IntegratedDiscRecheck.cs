using System.Diagnostics;
using Moble.LineContracts;

namespace LineController;

internal sealed partial class IntegratedLine
{
    private bool _resumeAfterRecheck;
    private SingleWaferCycle? _recheckAtAuxEntry;

    private static string RecheckPointName(RecheckPoint point) => point switch
    {
        RecheckPoint.Pickup => "PICKUP",
        RecheckPoint.AuxEntry => "AUX_ENTRY",
        RecheckPoint.Mark => "MARK",
        _ => "DESTINATION",
    };

    private static string RecheckLocation(RecheckPoint point) => point switch
    {
        RecheckPoint.Pickup => "픽업 받침",
        RecheckPoint.AuxEntry => "보조 벨트 투입부",
        RecheckPoint.Mark => "마킹 위치",
        _ => "기존 적재·수거 위치",
    };

    private void AdvanceDiscRecheck(DiscHold hold, CancellationToken token)
    {
        if (Stopwatch.GetElapsedTime(hold.RequestedAt) > WaferProgressTimeout)
        {
            string reason = $"재검 정지 위치 또는 장비 대기 미확인 · {RecheckLocation(hold.Point)}";
            Alarm(reason, token, "RECHECK_STOP_UNCONFIRMED");
            return;
        }

        // 대상의 받침 도착에 필요한 주 벨트만 유지한다. 앞뒤 원판은 따로 움직일 수 없다.
        bool atPickup = hold.Wafer is { FeedCompleted: true, IdentityAmbiguous: false } && hold.Wafer.Arrival?.DiscNo == hold.DiscNo;
        if ((hold.Point != RecheckPoint.Pickup || atPickup) && _mainOn)
        {
            Belt("MAIN", false, NewId(), token);
            _nextPoll = DateTimeOffset.MinValue;
        }

        AdvanceForRecheck(_auxiliaryWafer, hold, token);
        if (_state == RunState.Alarm)
            return;
        RecordFinishedPallet();
        AdvanceForRecheck(Wafer, hold, token);
        if (_state == RunState.Alarm)
            return;

        bool positioned = hold.Point switch
        {
            RecheckPoint.Pickup => atPickup,
            RecheckPoint.AuxEntry => hold.Wafer.Reject is { AtAuxEntry: true, RobotHandoffComplete: true, EntryWasClear: true } &&
                _r2Observed?.AuxLoadOccupied == true && _r2ClearanceSample >= _robotCommandChangedAt,
            RecheckPoint.Mark => hold.Wafer.Reject is { MarkParked: true },
            _ => hold.Wafer.Completed,
        };
        if (!positioned || _mainOn || _auxOn || _mainStopRequired || _auxStopRequired ||
            !RobotAtStandby || !_plotterParked || !Ready("r5") || _r5ClearancePoll < _markRequestedAt ||
            _localMesWriteError is not null ||
            _dockReservation?.GrantedRequestId is not null ||
            _r2Observed is not { FeederReady: true, MainPulseOutput: false, AuxPulseOutput: false } ||
            _r2ClearanceSample < hold.RequestedAt || Stopwatch.GetElapsedTime(_r2ClearanceSample) >= DeviceReplyLifetime)
            return;

        _resumeAfterRecheck = true;
        _drainCompleted = false;
        _controlledStop = true;
        _clearanceBoundary = Stopwatch.GetTimestamp();
        hold.Applied = true;
        if (hold.Point == RecheckPoint.AuxEntry)
            _recheckAtAuxEntry = hold.Wafer;
        if (hold.Point == RecheckPoint.Destination)
            _discHold = null;
        SetState(RunState.Paused);

        string location = RecheckLocation(hold.Point);
        log.Write("disc-recheck-stopped", new { hold.CmdId, hold.CycleId, hold.DiscNo, location });
        ReplyMesDisc(hold.CmdId, hold.Point == RecheckPoint.Destination ? "ALREADY_FINISHED" : "HOLD_APPLIED",
            holdPoint: RecheckPointName(hold.Point));
    }

    private void AdvanceForRecheck(SingleWaferCycle? wafer, DiscHold hold, CancellationToken token)
    {
        if (wafer is null)
            return;
        if (!wafer.Completed)
        {
            // 로봇 신규 이송과 투입부 출발은 보류한다. 이미 움직이는 보조 벨트는 기존 정지 조건까지 진행한다.
            // 대상이 이미 마킹 구간에 들어간 경우에는 기존 마킹 절차와 펜 복귀까지 허용한다.
            AdvanceWafer(wafer, token, allowPickup: false, allowAuxTransfer: false,
                allowMark: wafer == hold.Wafer && hold.Point == RecheckPoint.Mark, allowDischarge: false);
        }
        if (!wafer.Completed)
            return;
        if (wafer == _auxiliaryWafer)
        {
            RecordWaferCompletion(wafer);
            ReleaseAuxiliaryHead(wafer);
        }
        else if (_activeRecorded != wafer.CycleId)
        {
            _activeRecorded = wafer.CycleId;
            RecordWaferCompletion(wafer);
        }
    }

    private string? RecheckHoldReason() => _discHold is { } hold
        ? $"재검 {(hold.Applied ? "보류" : "정지 확인 중")} · {hold.DiscNo}번 · {RecheckLocation(hold.Point)}"
        : null;

    private void FailPendingDiscRecheck(string reason)
    {
        if (_discHold is not { Applied: false } hold)
            return;
        _discHold = null;
        ReplyMesDisc(hold.CmdId, "ERR", reason, RecheckPointName(hold.Point));
    }
}
