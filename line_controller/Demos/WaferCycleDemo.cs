using Moble.LineContracts;

namespace LineController;

internal static class WaferCycleDemo
{
    private const string CameraSession = "cam1-demo";
    private const string SlotId = "A1";
    private const int NormalDisc = 2;
    private const double TargetAngle = 0;

    public static int Run()
    {
        try
        {
            RunNormal();
            RunMismatchedNumber();
            RunUnconfirmedSlot();
            RunTwoWafers();
            RejectWaferDemo.Run();
            RecoveryWaferDemo.Run();
            Console.WriteLine("모의 시험 12건 통과");
            return 0;
        }
        catch (InvalidOperationException error)
        {
            Console.Error.WriteLine($"모의 시험 실패 · {error.Message}");
            return 1;
        }
    }

    private static void RunTwoWafers()
    {
        Console.WriteLine("4. 정상 원판 두 장 순차 적재");
        var line = new SequentialWaferController("demo-seq");
        var firstSlot = new LoadingSlot("A1");
        var secondSlot = new LoadingSlot("A2");
        SingleWaferCycle? RequestFeed(LoadingSlot slot, bool ready = true) =>
            line.TryRequestNextFeed(true, ready, CameraSession, 10, slot);

        var first = RequestFeed(firstSlot) ?? throw new InvalidOperationException("첫 FEED가 생성돼야 합니다.");
        Console.WriteLine($"  [R1 → 모의 R2] 첫 FEED · {first.FeedCmdId}");
        first.ReportFeedDone(first.FeedCmdId, true, false, PusherReturn.Estimated);
        ReportInspectionAndArrival(first, NormalDisc);
        var firstPickup = RequestPickup(first);

        first.ReportRobotReturned(firstPickup.CmdId);
        first.ReportLoadingVerification(firstPickup.CmdId, "A1", SlotObservation.Unknown, SlotAngle.Unknown);
        Check(RequestFeed(secondSlot) is null && firstSlot.State == LoadingSlotState.Reserved,
            "앞 장 점유 미확인 상태에서 두 번째 투입을 요청하면 안 됩니다.");
        Console.WriteLine("  [R1] 첫 장 A1 점유 미확인 · 두 번째 FEED 보류");

        first.ReportLoadingVerification(firstPickup.CmdId, "A1", SlotObservation.Occupied, SlotAngle.Ok);
        Check(first.LoadingCompleted && RequestFeed(secondSlot, ready: false) is null,
            "앞 장이 끝나도 공급기가 준비될 때까지 기다려야 합니다.");
        Check(RequestFeed(firstSlot) is null, "이미 점유된 칸을 다음 원판의 목표로 사용하면 안 됩니다.");
        Console.WriteLine("  [R1] 02번 A1 적재 완료 · R2 공급 준비 확인 후 다음 투입");

        var second = RequestFeed(secondSlot) ?? throw new InvalidOperationException("두 번째 FEED가 생성돼야 합니다.");
        Check(second.FeedCmdId != first.FeedCmdId && RequestFeed(secondSlot) is null,
            "두 번째 FEED는 새 ID로 한 번만 생성돼야 합니다.");
        Console.WriteLine($"  [R1 → 모의 R2] 두 번째 FEED · {second.FeedCmdId}");

        second.ReportFeedDone(first.FeedCmdId, true, false, PusherReturn.Estimated);
        second.ReportInspection(first.Inspection!);
        second.ReportArrival(first.Arrival!);
        Check(!second.FeedCompleted && second.Inspection is null && second.Arrival is null,
            "첫 장의 늦은 공급·검사·도착 보고가 두 번째 장에 반영됐습니다.");
        Console.WriteLine("  [R1] 첫 장의 늦은 공급·검사·도착 보고 제외");

        second.ReportFeedDone(second.FeedCmdId, true, false, PusherReturn.Estimated);
        second.ReportInspection(new WaferInspection("cam1-demo-12", CameraSession, 12, 3, InspectionVerdict.Ok));
        second.ReportArrival(new WaferArrival("cam3-demo-2", 3));
        second.ReportSlotState("A2", SlotObservation.Empty, true);
        var secondPickup = RequestPickup(second);
        Check(secondPickup.CmdId != firstPickup.CmdId && secondPickup.Slot == "A2", "두 번째 픽업의 새 ID와 칸을 확인합니다.");
        second.ReportLoadingVerification(secondPickup.CmdId, "A2", SlotObservation.Occupied, SlotAngle.Ok);
        second.ReportRobotReturned(secondPickup.CmdId);
        Check(second.LoadingCompleted && secondSlot.State == LoadingSlotState.Occupied &&
            firstSlot.State == LoadingSlotState.Occupied, "두 원판은 A1과 A2에 각각 적재돼야 합니다.");
        Console.WriteLine("  [R1] 03번 A2 적재 완료 · 02번 A1 점유 유지");
    }

    private static void RunNormal()
    {
        var slot = new LoadingSlot(SlotId);
        var cycle = new SingleWaferCycle("demo-1", CameraSession, 10, slot);
        Console.WriteLine("1. 02번 원판 정상 적재");
        StartFeed(cycle);
        cycle.ReportFeedExit(cycle.FeedCmdId);
        Check(cycle.ExitPassed && !cycle.FeedCompleted, "IR 통과만으로 공급을 완료하면 안 됩니다.");
        Console.WriteLine($"  [모의 R2 → R1] 출구 IR 통과 · {cycle.FeedCmdId}");

        cycle.ReportFeedDone(cycle.FeedCmdId, true, false, PusherReturn.Estimated);
        Check(cycle.FeedCompleted && cycle.ReturnState == PusherReturn.Estimated, "공급 완료와 추정 복귀가 기록돼야 합니다.");
        Console.WriteLine("  [모의 R2 → R1] FEED DONE · 밀대 출력 꺼짐 · 복귀 추정");

        cycle.ReportInspection(new WaferInspection("cam1-old", CameraSession, 10, 3, InspectionVerdict.Ok));
        Check(cycle.Inspection is null, "투입 전 검사 결과가 연결됐습니다.");
        ReportInspectionAndArrival(cycle, NormalDisc);
        Console.WriteLine("  [모의 R3 → R1] INSPECTED · 02번 OK");
        Console.WriteLine("  [모의 R4 → R1] STATION_ARRIVED · 02번 / SLOT_STATE · A1 비어 있음");

        var pickup = RequestPickup(cycle);
        Console.WriteLine($"  [R1 → 모의 R4] PICK_OK · {pickup.CmdId} · {pickup.ArrivalId} · {pickup.Slot}");
        cycle.ReportRobotReturned(pickup.CmdId);
        Check(!cycle.LoadingCompleted && slot.State == LoadingSlotState.Reserved, "로봇 복귀만으로 적재를 완료하면 안 됩니다.");
        Console.WriteLine("  [모의 R4 → R1] DONE · 로봇 복귀 / A1 예약 유지");
        cycle.ReportLoadingVerification("old-pick", SlotId, SlotObservation.Occupied, SlotAngle.Ok);
        cycle.ReportLoadingVerification(pickup.CmdId, "B1", SlotObservation.Occupied, SlotAngle.Ok);
        Check(!cycle.LoadingCompleted && slot.State == LoadingSlotState.Reserved, "다른 명령이나 칸의 점유를 반영하면 안 됩니다.");
        cycle.ReportLoadingVerification(pickup.CmdId, SlotId, SlotObservation.Occupied, SlotAngle.Ok);
        Check(cycle.LoadingCompleted && slot.State == LoadingSlotState.Occupied, "점유와 복귀가 모두 확인된 뒤 적재를 완료해야 합니다.");
        Console.WriteLine("  [R1] SLOT_VERIFIED 확인 · 02번 적재 완료 / A1 점유");
    }

    private static void RunMismatchedNumber()
    {
        var slot = new LoadingSlot(SlotId);
        var cycle = new SingleWaferCycle("demo-2", CameraSession, 10, slot);
        Console.WriteLine("2. CAM1은 02번, CAM3는 03번 보고");
        StartFeed(cycle);
        cycle.ReportFeedDone(cycle.FeedCmdId, true, false, PusherReturn.Estimated);
        ReportInspectionAndArrival(cycle, 3);
        Check(cycle.TryRequestPickup(RunState.Running, TargetAngle) == PickupDecision.IdentityUnconfirmed &&
            cycle.Pickup is null && slot.State == LoadingSlotState.Empty, "번호가 다르면 픽업과 예약을 보류해야 합니다.");
        Console.WriteLine("  [R1] 번호 불일치 · PICK_OK 보류 / A1 미예약");
    }

    private static void RunUnconfirmedSlot()
    {
        var slot = new LoadingSlot(SlotId);
        var cycle = new SingleWaferCycle("demo-3", CameraSession, 10, slot);
        Console.WriteLine("3. 점유 미확인 후 CAM3 재확인");
        StartFeed(cycle);
        ReportInspectionAndArrival(cycle, NormalDisc);
        Check(cycle.TryRequestPickup(RunState.Running, TargetAngle) == PickupDecision.WaitingForInput,
            "검사와 도착이 먼저 와도 R2 공급 완료를 기다려야 합니다.");
        cycle.ReportFeedDone("old-feed", true, false, PusherReturn.Estimated);
        Check(!cycle.FeedCompleted, "다른 작업의 공급 완료가 반영됐습니다.");
        cycle.ReportFeedDone(cycle.FeedCmdId, true, true, PusherReturn.Unknown);
        Check(!cycle.FeedCompleted, "밀대 출력과 복귀 상태가 준비되지 않았습니다.");
        cycle.ReportFeedDone(cycle.FeedCmdId, true, false, PusherReturn.Estimated);
        cycle.ReportSlotState(SlotId, SlotObservation.Empty, false);
        Check(cycle.TryRequestPickup(RunState.Running, TargetAngle) == PickupDecision.SlotUnavailable,
            "팔레트가 없으면 빈 칸을 사용할 수 없습니다.");
        cycle.ReportSlotState(SlotId, SlotObservation.Empty, true);
        var pickup = RequestPickup(cycle);
        cycle.ReportLoadingVerification(pickup.CmdId, SlotId, SlotObservation.Unknown, SlotAngle.Unknown);
        Check(!cycle.LoadingCompleted && slot.State == LoadingSlotState.Reserved, "시야가 가려지면 예약이 유지돼야 합니다.");
        Console.WriteLine("  [모의 R4 → R1] 점유 미확인 · A1 예약 유지");
        cycle.ReportLoadingVerification(pickup.CmdId, SlotId, SlotObservation.Occupied, SlotAngle.Ng);
        Check(!cycle.LoadingCompleted && slot.State == LoadingSlotState.Reserved, "점유가 먼저 오면 로봇 복귀를 기다려야 합니다.");
        cycle.ReportRobotReturned(pickup.CmdId);
        Check(cycle.LoadingCompleted && slot.Angle == SlotAngle.Ng, "재확인 후 적재와 별도 각도 결과가 남아야 합니다.");
        Console.WriteLine("  [R1] 점유 재확인·로봇 복귀 · 02번 적재 완료 / 각도 이상 기록");
    }

    private static void StartFeed(SingleWaferCycle cycle)
    {
        Check(!cycle.TryRequestFeed(RunState.Idle, false, true), "정지 상태에서 공급이 요청됐습니다.");
        Check(!cycle.TryRequestFeed(RunState.Running, true, false), "공급기 미준비 상태에서 공급이 요청됐습니다.");
        Check(cycle.TryRequestFeed(RunState.Running, true, true), "공급 요청이 생성돼야 합니다.");
        Check(!cycle.TryRequestFeed(RunState.Running, true, true), "공급 요청이 중복 생성됐습니다.");
        Console.WriteLine($"  [R1 → 모의 R2] FEED · {cycle.FeedCmdId}");
    }

    private static void ReportInspectionAndArrival(SingleWaferCycle cycle, int arrivedDisc)
    {
        cycle.ReportInspection(new WaferInspection("cam1-demo-11", CameraSession, 11, NormalDisc, InspectionVerdict.Ok));
        cycle.ReportArrival(new WaferArrival("cam3-demo-1", arrivedDisc));
        cycle.ReportSlotState(SlotId, SlotObservation.Empty, true);
    }

    private static PickupRequest RequestPickup(SingleWaferCycle cycle)
    {
        Check(cycle.TryRequestPickup(RunState.Running, TargetAngle) == PickupDecision.Requested, "PICK_OK 요청이 생성돼야 합니다.");
        Check(cycle.TryRequestPickup(RunState.Running, TargetAngle) == PickupDecision.AlreadyRequested, "PICK_OK가 중복 생성됐습니다.");
        return cycle.Pickup!;
    }

    internal static void Check(bool condition, string reason)
    {
        if (!condition)
            throw new InvalidOperationException(reason);
    }
}
