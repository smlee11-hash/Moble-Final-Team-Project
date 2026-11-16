using Moble.LineContracts;
using static LineController.WaferCycleDemo;

namespace LineController;

internal static class RecoveryWaferDemo
{
    private const string Cam1 = "cam1-recovery";
    private static readonly WaferArrival Arrival = new("arrival-02", 2);

    public static void Run()
    {
        TestFeedResponseLoss();
        TestCameraRecovery();
        TestPickupFailure();
        TestDrain();
        TestDrainCancellation();
    }

    private static void TestFeedResponseLoss()
    {
        Console.WriteLine("8. R2 ACK·DONE 유실 및 USB 재연결");
        var line = new SequentialWaferController("recover-feed");
        var wafer = Feed(line);
        var handled = new HashSet<string>(StringComparer.Ordinal);
        int physicalFeeds = 0;
        void SimulateR2Feed(string cmdId)
        {
            if (handled.Add(cmdId))
                physicalFeeds++;
        }

        TimeSpan ackTimeout = TimeSpan.FromMilliseconds(200);
        TimeSpan doneTimeout = TimeSpan.FromSeconds(2);
        var monitor = new FeedResponseMonitor(wafer, TimeSpan.Zero, ackTimeout, doneTimeout, true);
        SimulateR2Feed(wafer.FeedCmdId);
        monitor.ReportAck("old-feed", TimeSpan.Zero);
        Check(monitor.CheckTimeout(ackTimeout, true) == FeedTimeoutAction.ResendSameId, "ACK 유실에 같은 ID를 한 번 재전송해야 합니다.");
        SimulateR2Feed(wafer.FeedCmdId);
        Check(physicalFeeds == 1, "같은 FEED가 두 번 실행됐습니다.");
        monitor.ReportAck(wafer.FeedCmdId, ackTimeout);
        monitor.ReportAck(wafer.FeedCmdId, doneTimeout);
        PreparePickup(wafer);
        Check(wafer.TryRequestPickup(line.State, 0) == PickupDecision.WaitingForInput && NextFeed(line) is null,
            "공급 완료 확인 전에 픽업이나 다음 공급을 시작했습니다.");
        Check(monitor.CheckTimeout(ackTimeout + doneTimeout, true) == FeedTimeoutAction.QueryStatus &&
            monitor.CheckTimeout(ackTimeout + doneTimeout, true) == FeedTimeoutAction.Wait, "DONE 유실에는 기존 결과를 한 번 조회해야 합니다.");
        wafer.ReportFeedDone("old-feed", true, false, PusherReturn.Estimated);
        Check(!wafer.FeedCompleted, "다른 ID의 조회 결과를 수용했습니다.");
        wafer.ReportFeedDone(wafer.FeedCmdId, true, false, PusherReturn.Estimated);
        Check(wafer.TryRequestPickup(line.State, 0) == PickupDecision.Requested, "조회로 공급 완료를 확인한 뒤 픽업할 수 있어야 합니다.");

        var interrupted = Feed(new SequentialWaferController("usb-lost"));
        var reconnect = new FeedResponseMonitor(interrupted, TimeSpan.Zero, ackTimeout, doneTimeout, true);
        Check(reconnect.CheckTimeout(ackTimeout, false) == FeedTimeoutAction.Wait &&
            reconnect.CheckTimeout(ackTimeout, true) == FeedTimeoutAction.QueryStatus, "USB 재연결 후 FEED를 재전송했습니다.");
        var noDedup = new FeedResponseMonitor(interrupted, TimeSpan.Zero, ackTimeout, doneTimeout, false);
        Check(noDedup.CheckTimeout(ackTimeout, true) == FeedTimeoutAction.QueryStatus, "중복 차단을 지원하지 않는 R2로 재전송하면 안 됩니다.");
        Console.WriteLine("  [R1] 같은 ID 재전송 1회 / 모의 공급 동작 1회 · DONE 유실과 재연결은 기존 결과 조회");
    }

    private static void TestCameraRecovery()
    {
        Console.WriteLine("9. CAM1 단절 후 기존 원판 대조");
        var line = new SequentialWaferController("recover-cam");
        var wafer = Feed(line);
        wafer.ReportFeedDone(wafer.FeedCmdId, true, false, PusherReturn.Estimated);
        PreparePickup(wafer);
        line.ReportCam1Ready(false);
        Check(!line.TryReconcileInspection(Arrival) && wafer.TryRequestPickup(line.State, 0) == PickupDecision.WaitingForInput,
            "CAM1 단절 상태에서 픽업을 허용했습니다.");
        line.ReportCam1Ready(true);
        Check(NextFeed(line) is null && !line.TryReconcileInspection(Arrival with { DiscNo = 3 }),
            "재접속이나 번호 불일치만으로 원판을 확정했습니다.");
        Check(line.TryReconcileInspection(Arrival) &&
            wafer.TryRequestPickup(line.State, 0) == PickupDecision.SlotUnavailable,
            "재대조 뒤에는 CAM3의 최신 빈 칸 보고를 기다려야 합니다.");
        wafer.ReportSlotState("A1", SlotObservation.Empty, true);
        CompletePickup(wafer, line);
        Check(NextFeed(line) is not null, "기존 원판 적재 이후에는 다음 장을 투입할 수 있어야 합니다.");

        var missed = new SequentialWaferController("missed-inspection");
        var uninspected = Feed(missed);
        uninspected.ReportFeedDone(uninspected.FeedCmdId, true, false, PusherReturn.Estimated);
        missed.ReportCam1Ready(false);
        uninspected.ReportArrival(Arrival);
        missed.ReportCam1Ready(true);
        Check(!missed.TryReconcileInspection(Arrival) && NextFeed(missed) is null, "검사 이력이 없는 원판을 안전 확인 없이 건너뛰었습니다.");
        Check(uninspected.TryConfirmRemovalAfterCam1Loss() && NextFeed(missed) is not null,
            "작업자가 미검사 원판을 찾아 제거한 뒤 다음 장을 허용해야 합니다.");
        Console.WriteLine("  [R1] 재접속 후 02번 재대조·빈 칸 확인 · 검사 누락 건은 제거 확인 후 진행");
    }

    private static void TestPickupFailure()
    {
        Console.WriteLine("10. R4 픽업 실패 후 원판 제거와 예약 복구");
        var line = new SequentialWaferController("recover-pick");
        var slot = new LoadingSlot("A1");
        var wafer = Feed(line, slot);
        wafer.ReportFeedDone(wafer.FeedCmdId, true, false, PusherReturn.Estimated);
        PreparePickup(wafer);
        Check(wafer.TryRequestPickup(line.State, 0) == PickupDecision.Requested, "픽업 요청이 필요합니다.");
        string cmdId = wafer.Pickup!.CmdId;
        wafer.ReportLoadingVerification(cmdId, "A1", SlotObservation.Empty, SlotAngle.Unknown);
        wafer.ReportPickupFailed(cmdId);
        Check(!wafer.TryConfirmRemovalAfterPickupFailure(cmdId, true, true, true), "실패 전 빈 칸 보고로 예약을 해제했습니다.");
        wafer.ReportRobotReturned(cmdId);
        wafer.ReportLoadingVerification(cmdId, "A1", SlotObservation.Occupied, SlotAngle.Ok);
        Check(!wafer.Completed && NextFeed(line) is null && slot.State == LoadingSlotState.Reserved,
            "픽업 실패 뒤 적재 완료를 기록하거나 예약을 풀었습니다.");
        wafer.ReportLoadingVerification(cmdId, "A1", SlotObservation.Empty, SlotAngle.Unknown);
        Check(!wafer.TryConfirmRemovalAfterPickupFailure(cmdId, true, true, false) &&
            !wafer.TryConfirmRemovalAfterPickupFailure(cmdId, false, true, true) &&
            !wafer.TryConfirmRemovalAfterPickupFailure(cmdId, true, false, true), "실물 확인이 부족한데 예약을 해제했습니다.");
        Check(wafer.TryConfirmRemovalAfterPickupFailure(cmdId, true, true, true) &&
            wafer.Removed && !wafer.LoadingCompleted && slot.State == LoadingSlotState.Empty && NextFeed(line, slot) is not null,
            "빈 칸·로봇 이탈·빈 그리퍼·원판 제거 확인 이후 예약을 복구해야 합니다.");
        Console.WriteLine("  [R1] A1 예약 유지 → 로봇·원판·슬롯 확인 후 예약 해제 및 다음 투입");
    }

    private static void TestDrain()
    {
        Console.WriteLine("11. DRAIN · 기존 원판만 처리하고 정지");
        var line = new SequentialWaferController("drain");
        var wafer = Feed(line);
        Check(line.TryBeginDrain() && NextFeed(line) is null && line.TryRequestDrainStop(true) is null,
            "비우는 중 새로 투입하거나 기존 작업을 기다리지 않고 정지했습니다.");
        wafer.ReportFeedDone(wafer.FeedCmdId, true, false, PusherReturn.Estimated);
        PreparePickup(wafer);
        CompletePickup(wafer, line);
        Check(NextFeed(line) is null && line.TryRequestDrainStop(false) is null,
            "비우는 중 추가 공급을 하거나 보조 벨트 정지 확인 없이 메인 벨트를 정지했습니다.");
        string stopId = line.TryRequestDrainStop(true) ?? throw new InvalidOperationException("MAIN_STOP 요청이 필요합니다.");
        Check(line.TryRequestDrainStop(true) is null &&
            line.ReportDrainStop("old-stop", false) == DrainStopResult.Ignored &&
            line.ReportDrainStop(stopId, true) == DrainStopResult.Ignored, "중복 정지 요청 또는 잘못된 정지 확인을 처리했습니다.");
        Check(line.ReportDrainStop(stopId, false) == DrainStopResult.Drained && line.State == RunState.Idle &&
            line.ReportDrainStop(stopId, false) == DrainStopResult.Ignored && NextFeed(line) is null,
            "실제 정지 확인 뒤에만 비우기를 한 번 완료해야 합니다.");
        Console.WriteLine("  [R1] 새 FEED 보류 · 기존 적재 완료 · MAIN_STOP 확인 → DRAIN_DONE / IDLE");
    }

    private static void TestDrainCancellation()
    {
        Console.WriteLine("12. 비우는 중 RUN · 정지 요청 전후 재개");
        var line = new SequentialWaferController("cancel-drain");
        var wafer = Feed(line);
        Check(line.TryBeginDrain() && !line.TryCancelDrain(false) && line.TryCancelDrain(true) &&
            line.State == RunState.Running && NextFeed(line) is null, "비우기를 취소해도 기존 원판 추적은 유지해야 합니다.");
        wafer.ReportFeedDone(wafer.FeedCmdId, true, false, PusherReturn.Estimated);
        PreparePickup(wafer);
        CompletePickup(wafer, line);
        Check(line.TryBeginDrain(), "두 번째 DRAIN 요청이 필요합니다.");
        string stopId = line.TryRequestDrainStop(true) ?? throw new InvalidOperationException("MAIN_STOP 요청이 필요합니다.");
        Check(line.TryCancelDrain(true) && line.State == RunState.Draining && !line.ConfirmMainRestart(true),
            "정지 결과가 오기 전에 재시작을 완료하면 안 됩니다.");
        Check(line.ReportDrainStop(stopId, false) == DrainStopResult.RestartRequired &&
            NextFeed(line) is null && !line.ConfirmMainRestart(false) && line.ConfirmMainRestart(true) &&
            line.State == RunState.Running && NextFeed(line) is not null, "정지 확인 뒤 메인 구동이 확인돼야 재개할 수 있습니다.");
        Console.WriteLine("  [R1] 정지 요청 전에는 기존 원판을 이어서 처리 · 정지 요청 후에는 정지·재구동 확인 · DRAIN_DONE 없음");
    }

    private static SingleWaferCycle Feed(SequentialWaferController line, LoadingSlot? slot = null) =>
        line.TryRequestNextFeed(true, true, Cam1, 10, slot ?? new LoadingSlot("A1"))
        ?? throw new InvalidOperationException("첫 FEED 요청이 필요합니다.");

    private static SingleWaferCycle? NextFeed(SequentialWaferController line, LoadingSlot? slot = null) =>
        line.TryRequestNextFeed(true, true, Cam1, 11, slot ?? new LoadingSlot("A2"));

    private static void PreparePickup(SingleWaferCycle wafer)
    {
        wafer.ReportInspection(new WaferInspection("cam1-11", Cam1, 11, 2, InspectionVerdict.Ok));
        wafer.ReportArrival(Arrival);
        wafer.ReportSlotState("A1", SlotObservation.Empty, true);
    }

    private static void CompletePickup(SingleWaferCycle wafer, SequentialWaferController line)
    {
        Check(wafer.TryRequestPickup(line.State, 0) == PickupDecision.Requested, "기존 원판의 픽업이 가능해야 합니다.");
        string cmdId = wafer.Pickup!.CmdId;
        wafer.ReportRobotReturned(cmdId);
        wafer.ReportLoadingVerification(cmdId, "A1", SlotObservation.Occupied, SlotAngle.Ok);
        Check(wafer.LoadingCompleted, "기존 원판의 적재가 완료돼야 합니다.");
    }
}
