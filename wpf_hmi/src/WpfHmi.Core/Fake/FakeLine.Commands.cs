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
            case "ESTOP":
                // 라인 옆 하드웨어 버튼을 누른 것처럼 (WPF에는 비상정지 버튼 없음)
                if (Run != RunState.EStop)
                {
                    SetRun(RunState.EStop);
                    Emit("OPERATOR", detail: "비상정지 버튼 눌림 — 모든 장치 정지");
                }
                break;
            case "ESTOP_RELEASE":
                // 해제(RESUME) 뒤에는 알람 상태 → 작업자가 라인 점검 후 [확인] → 일시정지 (신호표 2절, 상태기계 1절)
                if (Run == RunState.EStop)
                {
                    SetRun(RunState.Alarm);
                    _beforeAlarm = RunState.Paused;
                    Raise("ESTOP", "비상정지가 해제됨. 라인 위 원판·장치 위치를 확인한 뒤 확인");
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
        _out.Add(new AckMessage(new CommandAck(cmd.CmdId, AckStatus.Ack)));
        var reason = Execute(cmd);
        var final = reason is null
            ? new CommandAck(cmd.CmdId, AckStatus.Done)
            : new CommandAck(cmd.CmdId, AckStatus.Err, reason);
        _done[cmd.CmdId] = final;
        _pendingAcks.Add((_t + 0.3, final));     // 끝남/실패는 조금 뒤에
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
                SetRun(RunState.Running);
                return null;
            case Cmds.Pause:
                if (Run is not (RunState.Running or RunState.Draining)) return "운전 중이 아닙니다";
                SetRun(RunState.Paused);
                return null;
            case Cmds.Drain:
                if (Run is not (RunState.Running or RunState.Paused)) return "운전 또는 일시정지 중에만 비울 수 있습니다";
                SetRun(RunState.Draining);
                return null;
            case Cmds.AlarmAck:
            {
                var a = Alarms.FirstOrDefault(x => x.AlarmId == Arg(c, "alarmId"));
                if (a is null) return "이미 해제된 알람입니다";
                var why = CauseRemains(a);
                if (why is not null) return why;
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
            case Cmds.RecipeSelect:
                return SelectRecipe(c);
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
