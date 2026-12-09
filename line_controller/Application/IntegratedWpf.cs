using System.Diagnostics;
using Moble.LineContracts;

namespace LineController;

internal sealed partial class IntegratedLine
{
    private readonly Dictionary<string, EquipmentStatus> _publishedEquipment = new(StringComparer.Ordinal);
    private DiscPosition[] _publishedDiscPositions = [];
    private LinePallets? _publishedPallets;
    private readonly HashSet<string> _devicesReported = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (DateTimeOffset SeenAt, int LatencyMs)> _linkObservations = new(StringComparer.Ordinal);
    private R2Reply? _r2Observed;
    private bool _r2UsbUnavailable;
    private const string R2UsbAlarmCode = "R2_USB_UNAVAILABLE";
    private const string R2UsbUnavailableReason = "R2 USB 시리얼 통신을 사용할 수 없습니다. 벨트와 밀대의 정지 상태를 현장에서 확인하세요.";
    private SlotAngle _lastLoadAngle;
    private bool _binConfirmed;
    private string? _agvStatus;

    private void PollR2Equipment(CancellationToken token, bool alarmOnDisconnect = true)
    {
        try
        {
            // 화면용 조회가 작업자 명령 처리를 오래 막지 않도록 동작 명령보다 짧게 기다린다.
            var state = ObserveR2(token, TimeSpan.FromMilliseconds(500));
            if (_r2UsbUnavailable && alarmOnDisconnect)
                ConfirmR2AfterReconnect(state);
            else if (CurrentSoftwareStop is not null)
                _r2UsbUnavailable = false; // 연결 표시는 복구하되 정지 잠금은 상세 응답으로 별도 대조한다.
        }
        catch (Exception error) when (error is IOException or TimeoutException or InvalidOperationException
            or UnauthorizedAccessException or InvalidDataException)
        {
            InterruptNgExitWatch();
            log.Write("r2-state-unavailable", error.Message);
            if (r2.TransportConnected is false)
            {
                _r2UsbUnavailable = true;
                if (alarmOnDisconnect && _state is not RunState.EStop && _activeAlarm is null)
                    Alarm(R2UsbUnavailableReason, token, R2UsbAlarmCode);
            }
        }
    }

    private void ConfirmR2AfterReconnect(R2Reply state)
    {
        // USB를 다시 열었다는 사실만으로는 정지로 판단하지 않는다. R2가 보고한 각 벨트 출력을 사용한다.
        _r2UsbUnavailable = false;
        if (state.MainPulseOutput == false)
            _mainOn = _mainStopRequired = false;
        else if (state.MainPulseOutput == true)
            _mainOn = _mainStopRequired = true;
        if (state.AuxPulseOutput == false)
            _auxOn = _auxStopRequired = false;
        else if (state.AuxPulseOutput == true)
            _auxOn = _auxStopRequired = true;

        log.Write("r2-usb-state-restored", new { state.MainPulseOutput, state.AuxPulseOutput, state.PusherOutput, state.Fault });
        StopOutputs();
    }

    private void ReportFeedFailure(Exception error, CancellationToken token)
    {
        if (error is R2DisconnectedException)
        {
            _r2UsbUnavailable = true;
            _r2Observed = null;
            _recipeObservations.Remove("r2");
            log.Write("r2-state-unavailable", error.Message);
        }

        // 공급 건에 연결된 기존 현장 조치 버튼은 유지하고 USB 원인은 알람과 연결 표시로 전한다.
        Alarm(error is R2DisconnectedException ? R2UsbUnavailableReason : error.Message, token, "R2_FEED_FAULT");
    }

    private R2Reply ObserveR2(CancellationToken token, TimeSpan? timeout = null)
    {
        var elapsed = Stopwatch.StartNew();
        // 이전 확인값은 장애 뒤 남는 시각으로만 사용한다. 새 조회 실패를 연결로 표시하지 않는다.
        _r2Observed = null;
        _recipeObservations.Remove("r2");
        long requestedAt = Stopwatch.GetTimestamp();
        var reply = r2.State(token, timeout);
        ObserveSoftwareStopSignal(reply);
        _clampReported |= reply.ClampState is not null;
        if (_mainStopUnconfirmed && reply.MainPulseOutput == false)
        {
            ConfirmBeltStopped("MAIN");
            log.Write("r2-stop-confirmed-by-state", new { belt = "MAIN", reply.CmdId });
        }
        if (_auxStopUnconfirmed && reply.AuxPulseOutput == false)
        {
            ConfirmBeltStopped("AUX");
            log.Write("r2-stop-confirmed-by-state", new { belt = "AUX", reply.CmdId });
        }
        if (reply.MainPulseOutput == true || reply.AuxPulseOutput == true || reply.AuxLoadOccupied == true)
            InvalidateFirstLotClearance();
        _r2ClearanceSample = requestedAt;
        _linkObservations["r2"] = (DateTimeOffset.UtcNow, (int)elapsed.ElapsedMilliseconds);
        ObserveNgExit(reply);
        _recipeObservations["r2"] = new(requestedAt, RecipeReportIssue(reply.Fault is null, reply.RecipeStatusReported),
            reply.LotNo, reply.RecipeId, reply.RecipeVersion);
        return _r2Observed = reply;
    }

    public LineLinkStatus[] DeviceLinks()
    {
        var now = DateTimeOffset.UtcNow;
        return
        [
            DeviceLink("r2", "아두이노 (공급·벨트·게이트)", "R2", r2Address, now,
                _r2Observed is not null && !_r2UsbUnavailable && r2.TransportConnected is not false),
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

    public DiscPosition[] InitialDiscPositionsForPublish() => _publishedDiscPositions = CurrentDiscPositions();

    private void PublishDiscPositions()
    {
        var positions = CurrentDiscPositions();
        if (positions.SequenceEqual(_publishedDiscPositions))
            return;

        _publishedDiscPositions = positions;
        Send(LineTopics.Discs, positions, retain: true);
    }

    public LinePallets InitialPalletsForPublish() => _publishedPallets = CurrentPallets();

    private void PublishPallets()
    {
        var snapshot = CurrentPallets();
        if (_publishedPallets is { } previous && snapshot.Spare == previous.Spare &&
            snapshot.Pallets.Zip(previous.Pallets).All(pair =>
                pair.First.State == pair.Second.State && pair.First.Slots.SequenceEqual(pair.Second.Slots) &&
                (pair.First.SlotStates ?? []).SequenceEqual(pair.Second.SlotStates ?? [])))
            return;

        _publishedPallets = snapshot;
        Send(LineTopics.Pallets, snapshot, retain: true);
    }

    private LinePallets CurrentPallets() => new([PalletAt("A"), PalletAt("B")],
        Ready("mes") ? _mesAvailableSpare : null);

    private LineDockPallet PalletAt(string dock)
    {
        // 슬롯 번호 순서에 맞춰 발행한다. R4 복귀와 CAM3 점유가 확인된 칸에만 원판 번호가 들어간다.
        var slots = _slots.Values.Where(slot => slot.SlotId.StartsWith(dock, StringComparison.Ordinal))
            .OrderBy(slot => slot.SlotId, StringComparer.Ordinal).ToArray();
        var state = _blockedDocks.Contains(dock) ? LineDockPalletState.Swapping
            : slots.All(slot => slot.State == LoadingSlotState.Occupied) ? LineDockPalletState.Full : LineDockPalletState.Loading;
        var observations = slots.Select(slot => CamSlotState(slot.SlotId) switch
        {
            SlotObservation.Empty => LinePalletSlotState.Empty,
            SlotObservation.Occupied => LinePalletSlotState.Occupied,
            _ => LinePalletSlotState.Unknown,
        }).ToArray();
        return new(dock, slots.Select(slot => slot.DiscNo).ToArray(), state, observations);
    }

    private DiscPosition[] CurrentDiscPositions()
    {
        // WPF가 다시 연결되면 아직 처리 중인 모든 원판의 위치를 같은 목록에서 복원한다.
        return ActiveWafers.Select(DiscPositionFor).OfType<DiscPosition>().ToArray();
    }

    private DiscPosition? DiscPositionFor(SingleWaferCycle? wafer)
    {
        if (wafer is not { Completed: false })
            return null;

        int? arrived = wafer.Arrival?.DiscNo;
        int? inspected = wafer.Inspection?.DiscNo;
        // WPF v0.2는 정수 번호를 요구한다. 번호를 읽을 때까지는 화면용 임시 번호를 만들지 않는다.
        if ((arrived ?? inspected) is not int number)
            return null;

        DiscResult? result = null;
        if (!wafer.IdentityAmbiguous && (arrived is null || inspected is null || arrived == inspected))
        {
            result = wafer.Inspection?.Verdict switch
            {
                InspectionVerdict.Ok when inspected is not null => DiscResult.Ok,
                InspectionVerdict.Ng when inspected is not null => DiscResult.Ng,
                InspectionVerdict.Unknown => DiscResult.Unknown,
                _ => null,
            };
        }

        // CAM1과 CAM2가 원판을 본 지점은 각 벨트의 화면 중앙으로 표시한다.
        // 픽업 받침과 로봇은 고정 아이콘 위치를 쓰며 장비 신호 사이의 이동 좌표는 계산하지 않는다.
        if (wafer.Reject?.MarkArrivalId is not null)
            return new(number, DiscLocation.AuxBelt,
                wafer == _auxiliaryWafer && wafer.Reject.IsDischarging && RearNg?.Reject?.MarkArrivalId is not null ? 1 : 0.5, result);
        // 재검 때는 로봇 이탈과 R2 시작 IR을 확인한 뒤 보조 벨트 입구에 원판을 세운다.
        if (wafer == _recheckAtAuxEntry || (allowConcurrentFeed && wafer.Reject?.RobotHandoffComplete == true))
            return new(number, DiscLocation.AuxBelt, 0, result);
        if (wafer.RobotTransferObserved)
            return new(number, DiscLocation.Robot, 0, result);
        if (wafer.Arrival is not null)
            return new(number, DiscLocation.Station, 0, result);
        return new(number, DiscLocation.MainBelt, 0.5, result);
    }

    private void PublishEquipment()
    {
        var r2State = _r2Observed;
        var feeder = r2State switch
        {
            null when _r2UsbUnavailable => new EquipmentStatus(EquipmentState.Down, "■ USB 시리얼 통신 끊김"),
            null => new EquipmentStatus(EquipmentState.Down, "■ 응답 없음"),
            { Fault: not null } => new EquipmentStatus(EquipmentState.Down, "■ 공급 오류"),
            { PusherOutput: true } => new EquipmentStatus(EquipmentState.Run, "밀대 출력 켜짐"),
            { FeederReady: true } => new EquipmentStatus(EquipmentState.Idle, "공급 대기"),
            _ => new EquipmentStatus(EquipmentState.Idle, "준비 미확인"),
        };
        var wafer = Wafer;
        bool marking = MarkingWafer?.Reject?.IsMarking == true;
        bool manualRobot = _manualDeviceCommand is { Device: "r4" };
        bool manualPlotter = _manualDeviceCommand is { Device: "r5" };
        var robotFault = RobotFault();

        SetEquipment("feeder", feeder);
        SetEquipment("mainbelt", BeltStatus(r2State?.MainPulseOutput));
        SetEquipment("auxbelt", BeltStatus(r2State?.AuxPulseOutput));
        SetEquipment("gate", new(EquipmentState.Idle, "상태 미연동"));
        SetEquipment("cam1", DeviceStatus("r3", Operational("r3") && !_cam1ZoneEmpty, "검사 구역 점유", "검사 대기"));
        SetEquipment("cam3", RobotEquipment(robotFault, false, "", "관측 대기"));
        SetEquipment("station", RobotEquipment(robotFault, wafer is { Completed: false, Arrival: not null, Pickup: null, Reject: null },
            "원판 도착 확인", "관측 대기"));
        // R1-42: 알람 뒤 센서로 로봇 정지(대기·빈 그리퍼)를 확인했으면 이송 결과가 미확정이어도 "이송 중"으로 보내지 않는다.
        // WPF는 RUN일 때만 [원판 뺌]을 잠그고, 실제 제거 조건은 R1의 CheckRecoveryRemoval이 판정한다.
        SetEquipment("robot", _robotRecovery is { Status: not "RUNNING" } && RecoveryRobotParked
            ? new EquipmentStatus(EquipmentState.Idle, "정지 확인 · 이송 결과 미확정")
            : RobotEquipment(robotFault, _activeRobotCommand is not null || manualRobot, manualRobot ? "로봇 수동 점검 중" : "이송 작업 중",
                CanRequestRobotPickup ? "이송 대기" : "새 이송 준비 대기"));
        SetEquipment("pallets", robotFault is not null ? RobotEquipment(robotFault, false, "", "관측 대기")
            : _blockedDocks.Count > 0 ? new(EquipmentState.Run, "교체 처리 중")
            : _lastLoadAngle == SlotAngle.Ng ? new(EquipmentState.Warn, "▲ 방향 이상")
            : new(EquipmentState.Idle, _camSlots.Keys.Any(IsCamSlotEmpty) ? "빈 칸 확인" : "빈 칸 미확인"));
        SetEquipment("cam2", DeviceStatus("r5", false, "", "관측 대기"));
        SetEquipment("marking", DeviceStatus("r5", marking, "마킹 작업 중", "마킹 대기"));
        SetEquipment("plotter", DeviceStatus("r5", marking || manualPlotter, manualPlotter ? "플로터 수동 점검 중" : "마킹 작업 중",
            _penClear ? "펜 대기 확인" : "펜 위치 미확인"));
        SetEquipment("bin", new(EquipmentState.Idle, _binEmptyReported ? "작업자 비움 확인" : _binConfirmed ? "수거 이력 있음" : "수거 미확인"));
        SetEquipment("agv", AgvEquipment());
    }

    private EquipmentStatus AgvEquipment()
    {
        if (_dockReservation is { } restored)
        {
            if (_restoredSwapTimedOut)
                return new(EquipmentState.Warn, $"▲ {restored.Dock} 도크 교체 상태 미확인");
            if (_restoredSwapQuery is not null)
                return new(EquipmentState.Idle, $"{restored.Dock} 도크 교체 상태 확인 중");
        }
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
