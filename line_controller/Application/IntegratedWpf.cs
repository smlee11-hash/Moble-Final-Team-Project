using System.Diagnostics;
using Moble.LineContracts;

namespace LineController;

internal sealed partial class IntegratedLine
{
    private readonly Dictionary<string, EquipmentStatus> _publishedEquipment = new(StringComparer.Ordinal);
    private readonly HashSet<string> _devicesReported = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (DateTimeOffset SeenAt, int LatencyMs)> _linkObservations = new(StringComparer.Ordinal);
    private R2Reply? _r2Observed;
    private SlotAngle _lastLoadAngle;
    private bool _binConfirmed;
    private string? _agvStatus;

    private void PollR2Equipment(CancellationToken token)
    {
        try
        {
            // 화면용 조회가 작업자 명령 처리를 오래 막지 않도록 동작 명령보다 짧게 기다린다.
            ObserveR2(token, TimeSpan.FromMilliseconds(500));
        }
        catch (Exception error) when (error is IOException or TimeoutException or InvalidOperationException
            or UnauthorizedAccessException or InvalidDataException)
        {
            log.Write("r2-state-unavailable", error.Message);
        }
    }

    private R2Reply ObserveR2(CancellationToken token, TimeSpan? timeout = null)
    {
        var elapsed = Stopwatch.StartNew();
        // 이전 확인값은 장애 뒤 남는 시각으로만 사용한다. 새 조회 실패를 연결로 표시하지 않는다.
        _r2Observed = null;
        var reply = r2.State(token, timeout);
        _linkObservations["r2"] = (DateTimeOffset.UtcNow, (int)elapsed.ElapsedMilliseconds);
        return _r2Observed = reply;
    }

    public LineLinkStatus[] DeviceLinks()
    {
        var now = DateTimeOffset.UtcNow;
        return
        [
            DeviceLink("r2", "아두이노 (공급·벨트·게이트)", "R2", r2Address, now, _r2Observed is not null),
            DeviceLink("r3", "검사 서비스 (CAM1)", "R3", "MQTT", now),
            DeviceLink("r4", "로봇 서비스 (myCobot·CAM3)", "R4", "MQTT", now),
            DeviceLink("r5", "마킹 서비스 (플로터·CAM2)", "R5", "MQTT", now),
            DeviceLink("mes", "MES 서버", "R6", "MQTT", now),
        ];
    }

    private LineLinkStatus DeviceLink(string key, string name, string owner, string address, DateTimeOffset now,
        bool allowConnected = true)
    {
        if (!_linkObservations.TryGetValue(key, out var observation))
            return new(name, owner, address, false);

        bool connected = allowConnected && now - observation.SeenAt < DeviceReplyLifetime;
        return new(name, owner, address, connected, connected ? observation.LatencyMs : null, observation.SeenAt);
    }

    private void RecordBeltEquipment(string belt, bool? output)
    {
        if (_r2Observed is { } snapshot)
            _r2Observed = belt == "MAIN" ? snapshot with { MainPulseOutput = output } : snapshot with { AuxPulseOutput = output };
    }

    private void PublishEquipment()
    {
        var r2State = _r2Observed;
        var feeder = r2State switch
        {
            null => new EquipmentStatus(EquipmentState.Down, "■ 응답 없음"),
            { Fault: not null } => new EquipmentStatus(EquipmentState.Down, "■ 공급 오류"),
            { PusherOutput: true } => new EquipmentStatus(EquipmentState.Run, "밀대 출력 켜짐"),
            { FeederReady: true } => new EquipmentStatus(EquipmentState.Idle, "공급 대기"),
            _ => new EquipmentStatus(EquipmentState.Idle, "준비 미확인"),
        };
        var wafer = Wafer;
        bool marking = MarkingWafer?.Reject?.IsMarking == true;
        var robotFault = RobotFault();

        SetEquipment("feeder", feeder);
        SetEquipment("mainbelt", BeltStatus(r2State?.MainPulseOutput));
        SetEquipment("auxbelt", BeltStatus(r2State?.AuxPulseOutput));
        SetEquipment("gate", new(EquipmentState.Idle, "상태 미연동"));
        SetEquipment("cam1", DeviceStatus("r3", Operational("r3") && !_cam1ZoneEmpty, "검사 구역 점유", "검사 대기"));
        SetEquipment("cam3", RobotEquipment(robotFault, false, "", "관측 대기"));
        SetEquipment("station", RobotEquipment(robotFault, wafer is { Completed: false, Arrival: not null, Pickup: null, Reject: null },
            "원판 도착 확인", "관측 대기"));
        SetEquipment("robot", RobotEquipment(robotFault, _activeRobotCommand is not null, "이송 작업 중",
            CanRequestRobotPickup ? "이송 대기" : "새 이송 준비 대기"));
        SetEquipment("pallets", robotFault is not null ? RobotEquipment(robotFault, false, "", "관측 대기")
            : _blockedDocks.Count > 0 ? new(EquipmentState.Run, "교체 처리 중")
            : _lastLoadAngle == SlotAngle.Ng ? new(EquipmentState.Warn, "▲ 방향 이상")
            : new(EquipmentState.Idle, _camEmptySlots.Keys.Any(IsCamSlotEmpty) ? "빈 칸 확인" : "빈 칸 미확인"));
        SetEquipment("cam2", DeviceStatus("r5", false, "", "관측 대기"));
        SetEquipment("marking", DeviceStatus("r5", marking, "마킹 작업 중", "마킹 대기"));
        SetEquipment("plotter", DeviceStatus("r5", marking, "마킹 작업 중", _penClear ? "펜 대기 확인" : "펜 위치 미확인"));
        SetEquipment("bin", new(EquipmentState.Idle, _binConfirmed ? "수거 이력 있음" : "수거 미확인"));
        SetEquipment("agv", AgvEquipment());
    }

    private EquipmentStatus AgvEquipment()
    {
        if (!Ready("mes"))
            return DeviceStatus("mes", false, "", "상태 미확인");
        if (_swapDelayDetail is { } delay)
            return new(EquipmentState.Warn, delay);
        if (_swapJobs.Count > _swapStarted.Count)
            return new(EquipmentState.Warn, "▲ 교체 미확인");
        if (_swapJobs.Count > 0 || _agvStatus == "BUSY")
            return new(EquipmentState.Run, "운반 작업 중");
        return new(EquipmentState.Idle, _agvIdle ? "운반 대기" : "상태 미확인");
    }

    private EquipmentStatus DeviceStatus(string device, bool working, string activity, string waiting)
    {
        if (!Operational(device))
            return _devicesReported.Contains(device) ? new(EquipmentState.Down, "■ 준비 미확인") : new(EquipmentState.Idle, "상태 미확인");
        return working ? new(EquipmentState.Run, activity) : new(EquipmentState.Idle, waiting);
    }

    private EquipmentStatus RobotEquipment((string Code, string Reason)? fault, bool working, string activity, string waiting)
    {
        if (fault is { } problem)
            return _devicesReported.Contains("r4") ? new(EquipmentState.Down, $"■ {problem.Reason}")
                : new(EquipmentState.Idle, "상태 미확인");
        return working ? new(EquipmentState.Run, activity) : new(EquipmentState.Idle, waiting);
    }

    private static EquipmentStatus BeltStatus(bool? pulseOutput) => pulseOutput switch
    {
        true => new(EquipmentState.Run, "펄스 출력 켜짐"),
        false => new(EquipmentState.Idle, "펄스 출력 꺼짐"),
        null => new(EquipmentState.Down, "■ 출력 미확인"),
    };

    private void SetEquipment(string device, EquipmentStatus status)
    {
        if (_publishedEquipment.GetValueOrDefault(device) == status)
            return;
        _publishedEquipment[device] = status;
        Send(LineTopics.EquipmentPrefix + device, status, retain: true);
    }
}
