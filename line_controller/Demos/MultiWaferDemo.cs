using Moble.LineContracts;

namespace LineController;

internal static class MultiWaferDemo
{
    private const string CameraSession = "multi-cam1";
    private static readonly WaferLot Lot = new("DEMO-LOT", 1);

    public static int Run()
    {
        try
        {
            VerifyOverlappingCycles();
            Console.WriteLine("여러 원판 추적 1단계 모의 시험 통과");
            return 0;
        }
        catch (InvalidOperationException error)
        {
            Console.Error.WriteLine($"여러 원판 추적 모의 시험 실패 · {error.Message}");
            return 1;
        }
    }

    private static void VerifyOverlappingCycles()
    {
        Console.WriteLine("1번 마킹 중 2번 투입·검사·적재");
        var tracker = new ActiveWaferTracker("multi-demo");
        var firstSlot = new LoadingSlot("A1");
        var first = Require(tracker.TryRegisterFeed(RunState.Running, true, true, CameraSession, 0, firstSlot, Lot),
            "첫 원판 추적이 시작돼야 합니다.");
        first.ReportFeedDone(first.FeedCmdId, true, false, PusherReturn.Estimated);
        first.ReportInspection(new WaferInspection("cam1-1", CameraSession, 1, 1, InspectionVerdict.Ng,
            "sticker-v0.2", [new MarkTarget("D2", 5.25, 5.25)]));
        first.ReportArrival(new WaferArrival("cam3-1", 1));
        var reject = Require(first.TryRequestRejectPickup(RunState.Running, true, true, true), "1번 NG 이송을 요청해야 합니다.");

        // 모의 R4가 원판 놓기와 구역 이탈을 보고하고, 모의 R2·CAM2가 보조 벨트와 원판 정지를 보고한다.
        reject.ReportRobotHandoff(reject.Pickup.CmdId, released: true, clearAux: true);
        string transfer = Require(reject.TryStartTransfer(penClear: true), "1번을 마킹 위치로 이송해야 합니다.");
        reject.ReportBeltOutput(transfer, true);
        const string markArrival = "cam2-1";
        reject.ReportAtMark(markArrival, 1);
        string markStop = Require(reject.TryStopAtMark(), "마킹 위치에서 보조 벨트를 정지해야 합니다.");
        reject.ReportBeltOutput(markStop, false);
        string stopCheck = Require(reject.TryCheckDiscStopped(), "CAM2에서 원판 정지를 확인해야 합니다.");
        reject.ReportDiscStopped(stopCheck, markArrival, true);
        var mark = Require(reject.TryRequestMark(), "1번의 마킹을 요청해야 합니다.");
        Check(reject.IsMarking && !tracker.TryCloseCompleted(first.CycleId), "마킹 중인 원판은 계속 추적해야 합니다.");
        Console.WriteLine($"  {first.CycleId} · 1번 NG 마킹 진행 중");

        // 이번 단계는 모의 장비가 두 번째 투입을 허용한 상황이다. 각 카메라 보고는 시험에서 해당 처리 건을 지정한다.
        var secondSlot = new LoadingSlot("A2");
        var second = Require(tracker.TryRegisterFeed(RunState.Running, true, true, CameraSession, 1, secondSlot, Lot),
            "첫 원판을 마킹하면서 두 번째 원판을 등록할 수 있어야 합니다.");
        Check(tracker.Count == 2 && first.CycleId != second.CycleId, "두 원판의 처리 건이 따로 있어야 합니다.");
        second.ReportFeedDone(first.FeedCmdId, true, false, PusherReturn.Estimated);
        Check(!second.FeedCompleted, "1번의 늦은 공급 응답을 2번에 반영하면 안 됩니다.");
        var inspected = Require(tracker.FindInProgress(second.CycleId), "2번 처리 건을 찾을 수 있어야 합니다.");
        inspected.ReportFeedDone(second.FeedCmdId, true, false, PusherReturn.Estimated);
        inspected.ReportInspection(new WaferInspection("cam1-2", CameraSession, 2, 2, InspectionVerdict.Ok));
        inspected.ReportArrival(new WaferArrival("cam3-2", 2));
        Check(first.Inspection?.DiscNo == 1 && inspected.Inspection?.DiscNo == 2 && reject.IsMarking,
            "2번 검사 결과가 1번의 검사나 마킹 상태를 덮어쓰면 안 됩니다.");
        Console.WriteLine($"  {second.CycleId} · 2번 투입·OK 검사 완료 · 동시 추적 {tracker.Count}장");

        inspected.ReportSlotState("A2", SlotObservation.Empty, palletPresent: true);
        Check(inspected.TryRequestPickup(RunState.Running, 0) == PickupDecision.Requested, "2번 정상 적재를 요청해야 합니다.");
        var pickup = Require(inspected.Pickup, "2번 적재 명령을 확인할 수 있어야 합니다.");
        inspected.ReportRobotReturned(pickup.CmdId);
        inspected.ReportLoadingVerification(pickup.CmdId, "A2", SlotObservation.Occupied, SlotAngle.Ok);
        Check(tracker.TryCloseCompleted(second.CycleId) && tracker.FindInProgress(second.CycleId) is null &&
            tracker.FindInProgress(first.CycleId) == first && reject.IsMarking && tracker.Count == 1,
            "2번이 먼저 완료돼도 1번 마킹 추적은 유지돼야 합니다.");
        Console.WriteLine("  2번 A2 적재 완료 · 1번 마킹 추적 유지");

        reject.ReportMarkVerification(mark.CmdId, new Dictionary<string, MarkObservation> { ["D2"] = MarkObservation.Ok });
        reject.ReportMarkProgress(mark.CmdId, done: true, penClear: true);
        string discharge = Require(reject.TryStartDischarge(), "1번을 수거 위치로 이송해야 합니다.");
        reject.ReportBeltOutput(discharge, true);
        reject.ReportDischarge(markArrival, binConfirmed: true, beltEmpty: true);
        string dischargeStop = Require(reject.TryStopAfterDischarge(), "수거 후 보조 벨트를 정지해야 합니다.");
        reject.ReportBeltOutput(dischargeStop, false);
        Check(tracker.TryCloseCompleted(first.CycleId) && tracker.Count == 0 &&
            tracker.FindInProgress(first.CycleId) is null && !tracker.TryCloseCompleted(first.CycleId),
            "두 원판이 모두 완료된 뒤에는 늦은 응답이나 중복 완료를 적용하지 않아야 합니다.");
        Console.WriteLine("  1번 마킹·수거 완료 · 동시 추적 0장");
    }

    private static T Require<T>(T? value, string message) where T : class =>
        value ?? throw new InvalidOperationException(message);

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
