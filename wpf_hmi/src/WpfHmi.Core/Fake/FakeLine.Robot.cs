using WpfHmi.Core.Models;

namespace WpfHmi.Core.Fake;

public sealed partial class FakeLine
{
    // 로봇 한 사이클 (s): 집기 1.0 → 받침 이탈 1.5 → 놓기 3.5 → 대기 자세 4.5
    private const double GripAt = 1.0, ClearAt = 1.5, PlaceAt = 3.5, HomeAt = 4.5;

    private void StepRobot(double dt)
    {
        if (_robot is null)
        {
            TryStartPick();
            return;
        }
        var job = _robot;
        if (job.Failed) return;
        job.T += dt;

        if (job.T >= GripAt && job.Disc.Location == DiscLocation.Station)
        {
            // 들어 올린 뒤 CAM3로 받침 빈 것 확인 → 집기 실패 처리 (신호표 4-5)
            bool miss;
            if (!job.Retried)
            {
                var forced = Arm("PICK_FAIL");   // 오류 넣기: 두 번 다 실패 → 알람
                miss = forced || Arm("PICK_RETRY") || _rng.NextDouble() < _o.ProbPickRetry;
                if (miss)
                {
                    job.Retried = true;
                    job.MissAgain = forced || _rng.NextDouble() < _o.ProbPickFail;
                    job.T = 0;
                    Raise("PICK_RETRY", $"원판 #{job.Disc.No:00} 받침에 그대로 → 대기 자세 후 1회 재시도", job.Disc.No);
                    return;
                }
            }
            else if (job.MissAgain)
            {
                job.Failed = true;
                Raise("PICK_FAIL", $"집기 2회 실패 — 원판 #{job.Disc.No:00}가 받침에 그대로", job.Disc.No);
                return;
            }
            job.Disc.Location = DiscLocation.Robot;
        }
        if (job.T >= ClearAt && !job.ClearedStation && job.Disc.Location == DiscLocation.Robot)
        {
            job.ClearedStation = true;
            _station = null;
        }
        if (job.T >= PlaceAt && !job.Placed)
        {
            job.Placed = true;
            var d = job.Disc;
            if (job.Dock is { } dock)
            {
                dock.Slots[job.Slot] = d.No;
                Discs.Remove(d);
                _finished.Enqueue(_t);
                var wrist = Math.Round(-(d.Inspection?.AngleDeg ?? 0), 1);
                Emit("PLACED", d.No, to: $"팔레트 {dock.Name}-{job.Slot + 1}", detail: $"손목 {wrist:+0.0;−0.0}°");
                if (dock.Filled == dock.Slots.Length)
                {
                    dock.State = "FULL";
                    Emit("PALLET_FULL", detail: $"팔레트 {dock.Name} 가득 ({dock.Filled}/{dock.Slots.Length}) → AGV 호출");
                }
                _palletsDirty = true;
            }
            else
            {
                d.Location = DiscLocation.AuxBelt;
                d.Pos = 0;
                _aux = d;
                _auxPhase = AuxPhase.ToMark;
                _auxLeft = _o.AuxBeltSec;
                Emit("PLACED", d.No, to: "보조 벨트", detail: "PICK_NG");
            }
        }
        if (job.T >= HomeAt) _robot = null;
    }

    private void TryStartPick()
    {
        // 인터록 ③④: 알람 없음 · 측정 완료 · (OK) 빈칸 / (NG) 보조 벨트 빔·정지 + 수거함 여유
        if (_station is null || _stationMeasure > 0 || !CanMoveOn) return;
        var d = _station;
        if (d.Result == InspectResult.Ok)
        {
            var dock = Docks.FirstOrDefault(x => x.State == "LOADING" && x.Filled < x.Slots.Length);
            if (dock is null) return;
            var slot = Array.FindIndex(dock.Slots, s => s is null);
            _robot = new RobotJob(d, dock, slot);
        }
        else
        {
            if (_aux is not null || Bin >= _o.BinMax) return;
            _robot = new RobotJob(d, null, -1);
        }
    }

    private void StepAux(double dt)
    {
        if (_aux is null || _plotterStopped) return;
        var d = _aux;
        switch (_auxPhase)
        {
            case AuxPhase.ToMark:
                _auxLeft -= dt;
                d.Pos = 0.5 * (1 - Math.Max(0, _auxLeft) / _o.AuxBeltSec);
                if (_auxLeft > 0) return;
                var bad = d.Inspection?.Dies.Where(x => x.State != DieState.Normal).ToList() ?? [];
                if (d.Result == InspectResult.Ng && bad.Count > 0)
                {
                    _auxPhase = AuxPhase.Marking;
                    _auxLeft = 0.5 + 1.5 * bad.Count + 0.5;
                    _auxMarkingDie = string.Join(",", bad.Select(x => x.Name));
                    Emit("MARK_START", d.No, detail: $"{_auxMarkingDie} 점 찍기 시작 (CAM2 보정 {Offset()}, {Offset()} mm)");
                }
                else
                {
                    _auxPhase = AuxPhase.ToBin;   // 판정 불가: 마킹 없이 바로 배출
                    _auxLeft = _o.AuxBeltSec;
                }
                return;
            case AuxPhase.Marking:
                _auxLeft -= dt;
                if (_auxLeft > 0) return;
                Emit("MARK_DONE", d.No, detail: $"{_auxMarkingDie} 마킹 확인 완료");
                _auxMarkingDie = null;
                _auxPhase = AuxPhase.ToBin;
                _auxLeft = _o.AuxBeltSec;
                return;
            case AuxPhase.ToBin:
                _auxLeft -= dt;
                d.Pos = 0.5 + 0.5 * (1 - Math.Max(0, _auxLeft) / _o.AuxBeltSec);
                if (_auxLeft > 0) return;
                Discs.Remove(d);
                _aux = null;
                Bin++;
                _finished.Enqueue(_t);
                Emit("BINNED", d.No, detail: $"{Bin}/{_o.BinMax}");
                _palletsDirty = true;
                if (Bin >= _o.BinMax)
                    Raise("BIN_FULL", $"마킹 끝난 NG 원판을 더 보낼 수 없음 ({Bin}/{_o.BinMax}) → 로봇 NG 작업 멈춤");
                return;
        }
    }

    private string Offset()
    {
        var v = Math.Round(_rng.NextDouble() * 1.0 - 0.5, 1);
        return v.ToString("+0.0;−0.0");
    }

    // ===================== 설비 상태 (흐름 띠) =====================

    private IEnumerable<EquipStatus> EquipSnapshot()
    {
        var comm = _t < _commLostUntil;
        yield return new("feeder",
            Has("FEED_JAM") ? EquipState.Down : Magazine == 0 ? EquipState.Warn : _feedTimer >= 0 ? EquipState.Run : EquipState.Idle,
            Has("FEED_JAM") ? "■ 공급 걸림" : comm ? "■ 통신 끊김" : Magazine == 0 ? "▲ 매거진 비었음" : _feedTimer >= 0 ? $"공급 중 · 매거진 {Magazine}장"
            : _feederPushed ? $"밀대 전진 · 매거진 {Magazine}장" : $"매거진 {Magazine}장");
        var onCam = Discs.FirstOrDefault(d => d.Location == DiscLocation.MainBelt);
        var lastInsp = Discs.Where(d => d.Inspection is not null).Select(d => d.Inspection!).LastOrDefault();
        yield return new("cam1",
            _t < _cam1StaleUntil ? EquipState.Down : EquipState.Idle,
            _t < _cam1StaleUntil ? "■ 영상 없음" : onCam is { Result: null } ? $"#{onCam.No:00} 대기" : lastInsp is not null ? $"#{lastInsp.Disc:00} {ResultText(lastInsp.Result)} {lastInsp.ProcMs}ms" : "대기");
        var gateWait = Discs.FirstOrDefault(d => d.Location == DiscLocation.Gate);
        yield return new("gate", EquipState.Idle,
            _gateManualOpen ? "열림 (수동)" : _flight is not null && !_flightStuck && _flight.Pos < 0.3 ? "열림" : gateWait is not null ? $"닫힘 · #{gateWait.No:00}" : "닫힘");
        var stationAlarm = Has("STATION_ARRIVE_FAIL");
        var stationWarn = Alarms.Any(a => a.Code == "STATION_DELAY");
        yield return new("station",
            stationAlarm ? EquipState.Down : stationWarn ? EquipState.Warn : EquipState.Idle,
            stationAlarm ? $"■ 도착 실패 #{_flight?.No:00}" : _station is not null ? $"#{_station.No:00} {(_stationMeasure > 0 ? "측정 중" : ResultText(_station.Result))}" + (stationWarn ? " ▲" : "")
            : _flight is not null ? $"#{_flight.No:00} 오는 중" : stationWarn ? "▲ 도착 지연" : "비어 있음");
        var robotState = Has("PICK_FAIL") ? EquipState.Down : Has("PICK_RETRY") ? EquipState.Warn : _robot is not null ? EquipState.Run : EquipState.Idle;
        yield return new("robot", robotState,
            Has("PICK_FAIL") ? "■ 집기 실패" : _robot is null ? RobotPoseNames.DisplayName(RobotPose) + (_gripperOpen ? "" : " · 잡음")
            : _robot.Dock is { } dk ? $"적재 #{_robot.Disc.No:00}→{dk.Name}-{_robot.Slot + 1}" : $"NG 이송 #{_robot.Disc.No:00}");
        yield return new("pallets", Has("NO_SPARE") ? EquipState.Warn : EquipState.Idle,
            string.Join(" · ", Docks.Select(d => d.State == "SWAPPING" ? $"{d.Name} 교환 중" : $"{d.Name} {d.Filled}/{d.Slots.Length}")));
        yield return new("marking",
            Has("PLOTTER_FAULT") || Has("MARK_CAL") ? EquipState.Down : _aux is not null ? EquipState.Run : EquipState.Idle,
            Has("PLOTTER_FAULT") ? "■ 플로터 멈춤" : Has("MARK_CAL") ? "■ 보정 필요" : _aux is null ? "비어 있음"
            : _auxPhase == AuxPhase.Marking ? $"#{_aux.No:00} 마킹 중"
            : _auxPhase == AuxPhase.ToMark ? $"#{_aux.No:00} 마킹 위치로" : $"#{_aux.No:00} 수거함으로");
        yield return new("bin", Bin >= _o.BinMax ? EquipState.Down : Bin >= _o.BinMax - 2 ? EquipState.Warn : EquipState.Idle,
            Bin >= _o.BinMax ? $"■ 가득 {Bin}/{_o.BinMax}" : $"{Bin} / {_o.BinMax}");
        yield return new("agv", _swapping is not null ? EquipState.Run : Has("NO_SPARE") ? EquipState.Warn : EquipState.Idle,
            _swapping is not null ? $"도크 {_swapping.Name} 교환 중" : Has("NO_SPARE") ? $"▲ 예비 없음" : $"대기 · 예비 {Spare}");
    }

    private static string ResultText(InspectResult? r) => r switch
    {
        InspectResult.Ok => "OK",
        InspectResult.Ng => "NG",
        InspectResult.Unknown => "판정 불가",
        _ => "검사 전",
    };
}
