using System.Diagnostics;
using System.Text;
using LineController;

var processUptime = Stopwatch.StartNew();
Console.OutputEncoding = Encoding.UTF8;

if (args is ["--r2-demo"])
    return R2SerialDemo.Run();
if (args is ["--r2-status", var statusPort])
    return await R2SerialBench.RunAsync(R2SerialBench.Mode.Status, statusPort);
if (args is ["--r2-status", var queryPort, var previousId])
    return await R2SerialBench.RunAsync(R2SerialBench.Mode.Status, queryPort, previousId);
if (args is ["--r2-main-belt", var beltPort])
    return await R2SerialBench.RunAsync(R2SerialBench.Mode.MainBelt, beltPort);
if (args is ["--r2-feed", var feedPort])
    return await R2SerialBench.RunAsync(R2SerialBench.Mode.Feed, feedPort);

if (args is ["--wafer-demo"])
    return WaferCycleDemo.Run();

if (args is ["--multi-wafer-demo"])
    return MultiWaferDemo.Run();

if (args is ["--line-multi"] or ["--line-multi", _])
    return await IntegratedLineEntry.RunAsync(args.Length == 2 ? args[1] : null, processUptime, allowConcurrentFeed: true);

if (args is ["--line"] or ["--line", _])
    return await IntegratedLineEntry.RunAsync(args.Length == 2 ? args[1] : null, processUptime);

if (args is ["--slot-demo"])
{
    var slot = new LoadingSlot("A1");
    const string cmdId = "r4-demo-1";
    // 실제 R4 대신 로봇 복귀와 CAM3 관측을 차례대로 넣어 예약이 유지되는지 확인한다.
    slot.TryReserve(cmdId);
    slot.ReportRobotReturned(cmdId);
    slot.ReportCameraObservation(cmdId, "A1", SlotObservation.Unknown, SlotAngle.Unknown);
    Console.WriteLine($"[모의 R4] A1 확인 불가 · {slot.State}");
    slot.ReportCameraObservation(cmdId, "A1", SlotObservation.Occupied, SlotAngle.Ng);
    Console.WriteLine($"[모의 R4] A1 적재 확인 · {slot.State}, 각도 {slot.Angle}");
    return 0;
}

if (!args.SequenceEqual(new[] { "--feed-demo" }))
{
    if (args.Length != 0)
    {
        Console.Error.WriteLine("사용법: 기본 실행은 MQTT 운전 시작 시험, --feed-demo는 투입, --slot-demo는 칸 상태, --wafer-demo는 원판 한 장 모의 시험입니다.");
        Console.Error.WriteLine("R2 USB 시험: --r2-demo, --r2-status COM번호 [이전 요청 ID], --r2-main-belt COM번호, --r2-feed COM번호");
        Console.Error.WriteLine("MQTT 통합 초안: --line [COM번호]");
        Console.Error.WriteLine("여러 원판 추적 모의 시험: --multi-wafer-demo");
        Console.Error.WriteLine("여러 장 통합 초안: --line-multi [COM번호] (COM 생략 시 이 PC의 시험 브로커에서 모의 운전)");
        return 2;
    }

    using var stop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        stop.Cancel();
    };

    try
    {
        var settings = RunSettings.Load();
        var belt = new SimulatedMainBelt(settings.R2Ready, settings.R2StartSucceeds);
        var session = new MqttRunSession(settings, new RunController(belt), processUptime);
        Console.WriteLine("R1 2단계 · MQTT 운전 시작 시험 (모의 R2, 종료 Ctrl+C)");
        await session.RunAsync(stop.Token);
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested)
    {
        Console.WriteLine("R1 시험을 종료합니다.");
    }
    catch (Exception error)
    {
        Console.Error.WriteLine($"R1 시험을 계속할 수 없습니다. {error.Message}");
        return 1;
    }

    return 0;
}

Console.WriteLine("R1 1단계 · 투입 판단 모의 시험");
Console.WriteLine();

// 실제 장비 대신 시험용 상태를 직접 넣는다. 운전 여부는 R1이 관리하고,
// 받침이 비었는지와 로봇이 픽업 구역을 벗어났는지는 R4가 알려주는 값이다.
var readyInputs = new FeedInputs(
    AutomaticRunning: true,
    PickupStationEmpty: true,
    RobotClear: true,
    WaferInTransit: false);

var normalController = new FeedController();
var feedCount = 0;

RunScenario("1. 정상 투입", normalController, readyInputs);
RunScenario("2. 첫 투입 요청 직후, 센서는 여전히 비어 있음", normalController, readyInputs);

// 앞 시험의 투입 예약이 없는 새 상태에서, 받침에 원판이 남은 경우만 확인한다.
var failedPickupController = new FeedController();
RunScenario(
    "3. 픽업 실패로 원판이 받침에 남음",
    failedPickupController,
    readyInputs with { PickupStationEmpty = false });

Console.WriteLine($"콘솔에 출력한 FEED 수: {feedCount}");
return 0;

void RunScenario(string title, FeedController controller, FeedInputs inputs)
{
    Console.WriteLine(title);

    FeedDecision decision = controller.Evaluate(inputs);
    if (decision == FeedDecision.SendFeed)
    {
        feedCount++;
        // FEED는 R2 공급기에 원판 한 장을 요청하는 명령이다. 지금은 콘솔에만 출력한다.
        Console.WriteLine($"  [모의 출력] FEED #{feedCount}");
        return;
    }

    string reason = decision switch
    {
        FeedDecision.AutomaticStopped => "자동 운전이 중지됨",
        FeedDecision.PickupStationUnavailable => "받침이 비어 있음을 확인하지 못함",
        FeedDecision.RobotInPickupArea => "로봇의 픽업 구역 이탈을 확인하지 못함",
        FeedDecision.FeedAlreadyReserved => "투입을 이미 요청했거나 원판이 이동 중",
        _ => throw new InvalidOperationException($"처리하지 않은 투입 판단: {decision}"),
    };

    Console.WriteLine($"  투입 보류 — {reason}");
}
