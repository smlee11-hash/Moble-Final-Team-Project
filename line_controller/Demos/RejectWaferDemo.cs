using Moble.LineContracts;

namespace LineController;

internal static class RejectWaferDemo
{
    private const string ArrivalId = "cam2-demo-1";
    private const string CameraSessionId = "cam1-demo";
    private static readonly MarkTarget D2 = new("D2", 5.25, 5.25);

    public static void Run()
    {
        RunNg(MarkObservation.Ok);
        RunUnknown();
        Console.WriteLine("7. 마킹 확인과 누락 다이 1회 재시도");
        RunNg(MarkObservation.Missing);
        RunNg(MarkObservation.Outside);
    }

    private static void RunNg(MarkObservation result)
    {
        if (result == MarkObservation.Ok)
            Console.WriteLine("5. NG 05번 D2 마킹 후 수거");
        else
            Console.WriteLine(result == MarkObservation.Missing ? "  D2 점 누락" : "  D2 네모 박스 밖에 점이 찍힘");

        var (cycle, reject, line) = Prepare(InspectionVerdict.Ng, 5);
        string transfer = StartTransfer(reject);
        reject.ReportAtMark(ArrivalId, 5);
        Require(reject.TryStopAtMark() is null, "R2 가동 응답 전에는 정지를 요청하면 안 됩니다.");
        reject.ReportBeltOutput(transfer, true);
        string stop = Require(reject.TryStopAtMark(), "마킹 위치의 AUX_STOP이 필요합니다.");
        Console.WriteLine($"  [R1 → 모의 R2] AUX_STOP · {stop}");
        Require(reject.TryCheckDiscStopped() is null && reject.TryRequestMark() is null, "벨트 정지 응답 전에 마킹을 준비하면 안 됩니다.");
        reject.ReportBeltOutput(stop, false);
        string check = Require(reject.TryCheckDiscStopped(), "CAM2 원판 정지 확인 요청이 필요합니다.");
        reject.ReportDiscStopped(check, ArrivalId, false);
        Require(reject.TryRequestMark() is null, "원판이 실제로 멈추기 전에는 마킹하면 안 됩니다.");
        reject.ReportDiscStopped(check, ArrivalId, true);

        var mark = Require(reject.TryRequestMark(), "마킹 요청이 필요합니다.");
        Require(mark.DiscNo == 5 && mark.MarkFrame == "sticker-v0.2" && mark.Targets.SequenceEqual([D2]),
            "CAM1에서 보낸 D2 좌표가 그대로 전달돼야 합니다.");
        Console.WriteLine($"  [R1 → 모의 R5] MARK · D2 ({D2.X}, {D2.Y}) mm · {mark.CmdId}");
        VerifyMark(reject, mark, result);

        if (result == MarkObservation.Missing)
        {
            var retry = Require(reject.TryRequestMark(), "누락 다이 한 번 재요청이 필요합니다.");
            Require(retry.CmdId != mark.CmdId && retry.Targets.SequenceEqual([D2]), "새 ID로 누락 다이만 다시 요청해야 합니다.");
            Console.WriteLine($"  [R1 → 모의 R5] MARK 재요청 1회 · D2 · {retry.CmdId}");
            reject.ReportMarkProgress(mark.CmdId, done: true, penClear: true);
            VerifyMark(reject, retry, MarkObservation.Missing);
            Require(reject.TryRequestMark() is null, "누락 마킹은 한 번만 재요청할 수 있습니다.");
        }

        Require(reject.Outcome == (result == MarkObservation.Ok ? MarkOutcome.Ok : MarkOutcome.Failed),
            "점의 위치와 재시도 결과에 맞는 판정을 남겨야 합니다.");
        Console.WriteLine($"  [R1] 마킹 결과 {reject.Outcome} · 펜 이탈 확인");
        string discharge = Require(reject.TryStartDischarge(), "펜 이탈 뒤 AUX_RUN 배출 요청이 필요합니다.");
        FinishDischarge(cycle, reject, line, discharge);
    }

    private static void RunUnknown()
    {
        Console.WriteLine("6. 판정 불가 원판 마킹 없이 수거");
        var (cycle, reject, line) = Prepare(InspectionVerdict.Unknown, null);
        string transfer = StartTransfer(reject);
        reject.ReportBeltOutput(transfer, true);
        reject.ReportAtMark(ArrivalId, null);
        Require(reject.TryRequestMark() is null && reject.TryStopAtMark() is null && reject.Outcome == MarkOutcome.Skipped,
            "판정 불가 원판에는 마킹을 요청하면 안 됩니다.");
        Console.WriteLine("  [R1] MARK 생략 · 보조 벨트로 수거 위치까지 이동");
        FinishDischarge(cycle, reject, line, transfer);
    }

    private static (SingleWaferCycle Cycle, RejectWaferCycle Reject, SequentialWaferController Line) Prepare(
        InspectionVerdict verdict, int? discNo)
    {
        var line = new SequentialWaferController("reject-demo");
        var cycle = Require(line.TryRequestNextFeed(
            true, true, CameraSessionId, 10, new LoadingSlot("A1")), "FEED가 필요합니다.");
        cycle.ReportFeedDone(cycle.FeedCmdId, true, false, PusherReturn.Estimated);
        var inspection = verdict == InspectionVerdict.Ng
            ? new WaferInspection("cam1-11", CameraSessionId, 11, discNo, verdict, "sticker-v0.2", [D2])
            : new WaferInspection("cam1-11", CameraSessionId, 11, discNo, verdict);
        cycle.ReportInspection(inspection);
        cycle.ReportArrival(new WaferArrival("cam3-11", discNo));
        Require(cycle.TryRequestPickup(RunState.Running, 0) != PickupDecision.Requested, "NG·판정 불가는 정상 적재할 수 없습니다.");
        Require(cycle.TryRequestRejectPickup(RunState.Running, false, true, true) is null, "보조 벨트가 움직이는 동안 원판을 놓으면 안 됩니다.");
        var reject = Require(cycle.TryRequestRejectPickup(RunState.Running, true, true, true), "PICK_NG가 필요합니다.");
        Console.WriteLine($"  [R1 → 모의 R4] PICK_NG · {reject.Pickup.CmdId}");
        return (cycle, reject, line);
    }

    private static string StartTransfer(RejectWaferCycle reject)
    {
        reject.ReportRobotHandoff(reject.Pickup.CmdId, released: true);
        reject.ReportRobotHandoff("old-pick", clearAux: true);
        Require(reject.TryStartTransfer(penClear: true) is null, "같은 이송 명령의 로봇 이탈을 기다려야 합니다.");
        reject.ReportRobotHandoff(reject.Pickup.CmdId, clearAux: true);
        Require(reject.TryStartTransfer(penClear: false) is null, "펜이 작업 구역에 있으면 벨트를 가동하면 안 됩니다.");
        string transfer = Require(reject.TryStartTransfer(penClear: true), "로봇과 펜 이탈 뒤 AUX_RUN이 필요합니다.");
        Console.WriteLine($"  [R1 → 모의 R2] AUX_RUN · {transfer}");
        return transfer;
    }

    private static void VerifyMark(RejectWaferCycle reject, MarkRequest mark, MarkObservation result)
    {
        reject.ReportMarkVerification(mark.CmdId, new Dictionary<string, MarkObservation> { ["D2"] = result });
        reject.ReportMarkProgress(mark.CmdId, done: true);
        Require(reject.TryStartDischarge() is null && reject.TryRequestMark() is null, "PEN_CLEAR 전에 배출하거나 다시 마킹하면 안 됩니다.");
        if (result == MarkObservation.Ok)
        {
            reject.ReportMarkVerification(mark.CmdId, new Dictionary<string, MarkObservation> { ["D2"] = MarkObservation.Unknown });
            reject.ReportMarkProgress(mark.CmdId, penClear: true);
            Require(reject.TryStartDischarge() is null && reject.TryRequestMark() is null,
                "점 위치를 확인하지 못하면 배출과 재마킹을 보류해야 합니다.");
            reject.ReportMarkVerification(mark.CmdId, new Dictionary<string, MarkObservation> { ["D2"] = result });
            return;
        }
        reject.ReportMarkProgress(mark.CmdId, penClear: true);
    }

    private static void FinishDischarge(
        SingleWaferCycle cycle, RejectWaferCycle reject, SequentialWaferController line, string beltRun)
    {
        reject.ReportBeltOutput(beltRun, true);
        reject.ReportDischarge(ArrivalId);
        reject.ReportDischarge("old-arrival", binConfirmed: true, beltEmpty: true);
        Require(reject.TryStopAfterDischarge() is null, "구역 이탈만으로 수거가 완료되면 안 됩니다.");
        reject.ReportDischarge(ArrivalId, binConfirmed: true);
        Require(reject.TryStopAfterDischarge() is null, "보조 벨트 비움을 기다려야 합니다.");
        reject.ReportDischarge(ArrivalId, beltEmpty: true);
        string stop = Require(reject.TryStopAfterDischarge(), "수거 후 AUX_STOP이 필요합니다.");
        Require(!cycle.Completed && line.TryRequestNextFeed(
            true, true, CameraSessionId, 11, new LoadingSlot("A2")) is null,
            "보조 벨트 정지 확인 전에 다음 장을 공급하면 안 됩니다.");
        reject.ReportBeltOutput(stop, false);
        Require(cycle.Completed && line.TryRequestNextFeed(
            true, true, CameraSessionId, 11, new LoadingSlot("A2")) is not null,
            "수거·비움·정지 확인 뒤 다음 장을 공급할 수 있어야 합니다.");
        Console.WriteLine("  [R1] 수거 위치·벨트 비움·정지 확인 · 처리 완료 / 다음 FEED 허용");
    }

    private static T Require<T>(T? value, string message) where T : class =>
        value ?? throw new InvalidOperationException(message);

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
