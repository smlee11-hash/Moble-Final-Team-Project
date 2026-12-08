using WpfHmi.Core.Models;

namespace WpfHmi.Core.Fake;

public sealed partial class FakeLine
{
    /// <summary>오류 넣기로 일으킬 수 있는 코드 (개발용 단축키 순서).</summary>
    public static IReadOnlyList<string> InjectableFaults { get; } =
    [
        "STATION_DELAY", "STATION_ARRIVE_FAIL", "PICK_RETRY", "PICK_FAIL", "BIN_FULL",
        "FEED_JAM", "CAM1_STALE", "COMM_LOST", "PLOTTER_FAULT", "ID_MISMATCH", "SPC_ALARM", "MARK_CAL",
    ];

    /// <summary>오류 넣기 (신호표 8-7절). 다음 해당 동작에서 일어나거나 바로 일어난다.</summary>
    public IReadOnlyList<LineMessage> Inject(string code)
    {
        switch (code)
        {
            case "STATION_DELAY" or "STATION_ARRIVE_FAIL" or "PICK_RETRY" or "PICK_FAIL" or "FEED_JAM" or "ID_MISMATCH":
                _armed.Add(code);        // 다음 원판에서
                break;
            case "BIN_FULL":
                Bin = Math.Max(Bin, _o.BinMax - 1);  // 다음 NG 수거 때 가득
                _palletsDirty = true;
                break;
            case "CAM1_STALE":
                _cam1StaleUntil = _t + 4;
                Raise(code, "4 s 동안 새 영상 없음 → 공급 정지, 그동안 지나간 원판은 판정 불가");
                break;
            case "COMM_LOST":
                _commLostUntil = _t + 5;
                Raise(code, "아두이노 — ACK 재전송 후에도 응답 없음 (5 s 뒤 복구)");
                break;
            case "PLOTTER_FAULT":
                _plotterStopped = _aux is not null;
                Raise(code, "GRBL 응답 없음 (error) — 원판은 보조 벨트에 둔 채 대기");
                break;
            case "SPC_ALARM":
                Raise(code, "D2 위치 불량 3연속 (오류 넣기)");
                break;
            case "MARK_CAL":
                Raise(code, "점 3장 연속 다이 밖 (오류 넣기)");
                break;
            case ReserveNextLot:
                Reserve();
                break;
            case CancelNextLot:
                CancelReserve();
                break;
            case "ESTOP":
                // 라인 옆 하드웨어 버튼을 누른 것처럼 (WPF에는 비상정지 버튼 없음)
                if (Run != RunState.EStop)
                {
                    FailPause("비상정지로 일시정지가 중단됐습니다");
                    _estopCheckUntil = -1;
                    SetRun(RunState.EStop);
                    Emit("OPERATOR", detail: "비상정지 버튼 눌림 — 모든 장치 정지");
                }
                break;
            case "ESTOP_RELEASE":
                // R1 11-17 ④: 해제해도 점검하는 동안은 ESTOP 유지, 해제 사실은 이벤트로.
                // 점검이 끝나면 원판이 남았으면 PAUSED, 비었으면 IDLE → 작업자의 운전 요청을 기다림.
                // TODO(R1): 점검 이벤트 type 이름 (정해질 때까지 OPERATOR)
                if (Run == RunState.EStop && _estopCheckUntil < 0)
                {
                    _estopCheckUntil = _t + EStopCheckSec;
                    Emit("OPERATOR", detail: "비상정지 해제 · 장비 상태 확인 중");
                }
                break;
        }
        return Flush();
    }

    /// <summary>명령 처리 (신호표: 번호 → ACK → DONE/ERR, 같은 번호는 다시 실행하지 않음).</summary>
    public IReadOnlyList<LineMessage> Handle(LineCommand cmd)
    {
        if (_done.TryGetValue(cmd.CmdId, out var previous))
        {
            _out.Add(new AckMessage(previous));   // 같은 번호 → 이전 결과만
            return Flush();
        }
        if (cmd.Cmd == Cmds.StartLot) return HandleStartLot(cmd);   // ACK·완료 시점이 따로 (FakeLine.Lot.cs)
        _out.Add(new AckMessage(new CommandAck(cmd.CmdId, AckStatus.Ack)));
        _manualResult = null;
        var reason = Execute(cmd);
        if (reason is null && cmd.Cmd == Cmds.Pause)
        {
            // R1과 같게: 완료(DONE)는 라인이 비어 PAUSED가 될 때 보낸다 (StepDrain)
            _pauseCmdId = cmd.CmdId;
            _done[cmd.CmdId] = new CommandAck(cmd.CmdId, AckStatus.Ack);
            return Flush();
        }
        var final = reason is null
            ? new CommandAck(cmd.CmdId, AckStatus.Done, Result: _manualResult)
            : new CommandAck(cmd.CmdId, AckStatus.Err, reason);
        _done[cmd.CmdId] = final;
        _pendingAcks.Add((_t + 0.3, final));     // 끝남/실패는 조금 뒤에
        return Flush();
    }

    /// <summary>line/state 다시 보내기 (WPF의 line/state 다시 받기 — MQTT에서는 유지 발행된 최신 값).</summary>
    public IReadOnlyList<LineMessage> RefreshState()
    {
        _stateDirty = true;
        return Flush();
    }

    /// <summary>결과 조회 (R1과 같게): 기록이 있으면 그 응답, 없으면 found=false. 명령은 다시 실행하지 않는다.</summary>
    public IReadOnlyList<LineMessage> QueryResult(string cmdId)
    {
        var previous = _done.GetValueOrDefault(cmdId);
        _out.Add(new ResultMessage(new CommandResult(cmdId, previous is not null, previous?.Status, previous?.Reason)));
        return Flush();
    }

    private string? Arg(LineCommand c, string key) => c.Args is not null && c.Args.TryGetValue(key, out var v) ? v : null;

    /// <summary>실행하고, 거부면 이유(한국어)를 돌려준다.</summary>
    private string? Execute(LineCommand c)
    {
        switch (c.Cmd)
        {
            case Cmds.Run:
                if (Run == RunState.Alarm) return "알람을 먼저 확인하세요";
                if (Run == RunState.Booting) return "시작 준비 중입니다";
                if (Run == RunState.EStop) return "비상정지 해제가 먼저입니다";
                if (Mode == ControlMode.Manual) return "수동 모드입니다. 자동으로 바꾼 뒤 운전하세요";
                if (_pauseCmdId is not null) return "일시정지 처리 중입니다. 정지된 뒤 다시 운전하세요";
                // 비우는 중 운전 = 비우기 취소, DRAIN_DONE은 보내지 않음 (R1 11-16 ③)
                SetRun(RunState.Running);
                return null;
            case Cmds.Pause:
                // R1 11-17 ②: 공급을 멈추고(DRAINING) 진행 중인 원판을 처리한 뒤 PAUSED + DONE
                if (_pauseCmdId is not null) return "이미 일시정지 처리 중입니다";
                if (Run is not (RunState.Running or RunState.Draining)) return "운전 중이 아닙니다";
                SetRun(RunState.Draining);
                return null;
            case Cmds.Drain:
                // R1 11-17 ①: 비우기는 운전 중에만
                if (Run != RunState.Running) return "운전 중에만 비울 수 있습니다";
                SetRun(RunState.Draining);
                return null;
            case Cmds.AlarmAck:
            {
                var a = Alarms.FirstOrDefault(x => x.AlarmId == Arg(c, "alarmId"));
                if (a is null) return "이미 해제된 알람입니다";
                var why = CauseRemains(a);
                if (why is not null)
                {
                    if (!_o.R1AlarmAckKeeps) return why;
                    // R1-04 방식: 확인은 DONE, 원인이 남은 동안 목록에 두고 acknowledged:true
                    var i = Alarms.IndexOf(a);
                    Alarms[i] = a with { Acknowledged = true };
                    _alarmsDirty = true;
                    return null;
                }
                ClearAlarm(a, c.User);
                return null;
            }
            case Cmds.DiscRemoved:
            {
                if (!int.TryParse(Arg(c, "disc"), out var no)) return "원판 번호가 없습니다";
                var d = Discs.FirstOrDefault(x => x.No == no);
                if (d is null) return $"#{no:00} 원판은 라인에 없습니다";
                RemoveDisc(d);
                Emit("DISC_REMOVED", no, user: c.User);
                return null;
            }
            case Cmds.MagRefilled:
                Magazine = _o.MagazineCount;
                Emit("OPERATOR", detail: $"매거진 보충 ({Magazine}장)");
                foreach (var a in Alarms.Where(x => x.Code == "MAG_EMPTY").ToList()) ClearAlarm(a, "자동 (매거진 보충)");
                _stateDirty = true;
                return null;
            case Cmds.BinEmptied:
                Bin = 0;
                _palletsDirty = true;
                Emit("OPERATOR", detail: "수거함 비움 (0개)");
                return null;
            case Cmds.PalletReturned:
                Spare++;
                _palletsDirty = true;
                Emit("OPERATOR", detail: $"빈 팔레트 반납 (예비 {Spare})");
                return null;
            case Cmds.SetMode:
                if (Arg(c, "mode") == "MANUAL")
                {
                    if (Run is not (RunState.Paused or RunState.Idle)) return "일시정지 또는 정지 가능 상태에서만 수동으로 바꿀 수 있습니다";
                    Mode = ControlMode.Manual;
                }
                else Mode = ControlMode.Auto;
                _stateDirty = true;
                Emit("OPERATOR", detail: $"조작 모드 → {DisplayText.Of(Mode)}");
                return null;
            case Cmds.Manual:
                return ExecuteManual(c);
            default:
                return $"모르는 명령입니다 ({c.Cmd})";
        }
    }

    /// <summary>작업자가 손으로 뺀 원판을 대기열·예약에서 지움 (신호표 4-4-1).</summary>
    private void RemoveDisc(Disc d)
    {
        Discs.Remove(d);
        if (ReferenceEquals(_flight, d)) { _flight = null; _flightStuck = false; }
        if (ReferenceEquals(_station, d)) _station = null;
        if (_robot is not null && ReferenceEquals(_robot.Disc, d)) _robot = null;
        if (ReferenceEquals(_aux, d)) { _aux = null; _auxMarkingDie = null; }
    }
}
