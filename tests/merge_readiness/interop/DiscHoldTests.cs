using Xunit;

namespace MergeReadiness.Interop;

// H-003 (docs/협의/2026-11-21_통합점검/요청.md, R1-13) 기준.
// 이전 기대값(완료 원판에 새 재검 → ALREADY_FINISHED·회수 / MES 해제 즉시 ReleasedAt)은
// R1 운전 기준과 달라 아래 세 시험으로 대체했다.
public sealed class DiscHoldTests
{
    // 1-1. 이미 완료된 원판의 새 재검: MES가 완료 기록을 받기 전에 보낸 요청이 R1에 늦게 도착한 경우.
    [Fact]
    public async Task A_new_hold_for_a_completed_disc_is_rejected_and_leaves_no_hold_or_recovery_in_MES()
    {
        await using var line = new SimulatedLine();
        await line.StartAsync();
        await line.InspectDiscAsync();
        await line.ArriveAtPickupAsync();

        var pickup = await line.WaitAsync("line/r4/cmd", body => body.Text("cmd") == "PICK_OK");
        line.HoldMesInbox();   // R1의 DISC_COMPLETED가 MES에 아직 안 닿은 상태
        await CompletePickupAsync(line, pickup);
        await line.WaitAsync("line/mes/event", body => body.Text("event") == "DISC_COMPLETED");

        var holdCommand = await line.TryRequestHoldAsync();
        Assert.NotNull(holdCommand);
        await line.DeliverMesInboxAsync();
        var reply = await line.WaitAsync("line/mes/cmd/result", body => body.Text("cmdId") == holdCommand);

        Assert.Equal("ERR", reply.Text("result"));
        var hold = line.CurrentHold();
        Assert.StartsWith("ERR", hold.AckResult);
        Assert.NotNull(hold.ReleasedAt);           // 진행 중인 보류로 남지 않음
        Assert.Null(hold.Separation);              // 회수 대상 아님
        Assert.Null(hold.Location);
        Assert.False(line.CurrentDisc().OnHold);

        // 완료 기록을 받은 뒤에는 MES가 새 재검을 먼저 거절한다.
        Assert.Null(await line.TryRequestHoldAsync());
        Assert.Equal(1, line.HoldCount());
    }

    // 1-2. 처리 중 접수(IN_MOTION)한 원판이 그 뒤 적재를 마침 → 기존 요청 ID로 ALREADY_FINISHED, MES는 회수 위치 기록.
    [Fact]
    public async Task A_hold_accepted_in_motion_that_finishes_reports_ALREADY_FINISHED_with_the_recovery_location()
    {
        await using var line = new SimulatedLine();
        await line.StartAsync();
        await line.InspectDiscAsync();
        await line.ArriveAtPickupAsync();

        var pickup = await line.WaitAsync("line/r4/cmd", body => body.Text("cmd") == "PICK_OK");
        var holdCommand = await line.TryRequestHoldAsync();
        Assert.NotNull(holdCommand);
        var accepted = await line.WaitAsync("line/mes/cmd/result", body => body.Text("cmdId") == holdCommand);
        Assert.Equal("IN_MOTION", accepted.Text("result"));

        await CompletePickupAsync(line, pickup);
        var finished = await line.WaitAsync("line/mes/cmd/result",
            body => body.Text("cmdId") == holdCommand && body.Text("result") != "IN_MOTION");

        Assert.Equal("ALREADY_FINISHED", finished.Text("result"));
        var hold = line.CurrentHold();
        Assert.StartsWith("ALREADY_FINISHED", hold.AckResult);
        Assert.Equal("RECOVER", hold.Separation);
        Assert.False(string.IsNullOrWhiteSpace(hold.Location));
    }

    // 2. 보류 적용 전 해제는 거절되고 보류 유지. HOLD_APPLIED 뒤 새 해제의 DONE을 받은 뒤에만 DB 해제. 라인은 별도 RUN까지 정지.
    [Fact]
    public async Task A_release_before_HOLD_APPLIED_is_rejected_and_only_a_later_DONE_releases_while_the_line_waits_for_RUN()
    {
        await using var line = new SimulatedLine();
        await line.StartAsync();
        await line.InspectDiscAsync();

        // 원판이 아직 받침으로 가는 중: 접수(IN_MOTION) 뒤 정지 확인 전에 해제를 요청한다.
        var holdCommand = await line.TryRequestHoldAsync();
        Assert.NotNull(holdCommand);
        var accepted = await line.WaitAsync("line/mes/cmd/result", body => body.Text("cmdId") == holdCommand);
        Assert.Equal("IN_MOTION", accepted.Text("result"));

        var earlyRelease = await line.ReleaseHoldAsync();
        var rejected = await line.WaitAsync("line/mes/cmd/result", body => body.Text("cmdId") == earlyRelease);
        Assert.Equal("ERR", rejected.Text("result"));
        var hold = line.CurrentHold();
        Assert.Null(hold.ReleasedAt);
        Assert.Equal("ERR", hold.ReleaseAck);
        Assert.True(line.CurrentDisc().OnHold);

        // 보류는 계속 진행된다: 받침 도착 뒤 로봇에 집기 명령 없이 HOLD_APPLIED.
        await line.ArriveAtPickupAsync();
        var outcome = await line.WaitAsync((topic, body) =>
            (topic == "line/r4/cmd" && body.Text("cmd") == "PICK_OK") ||
            (topic == "line/mes/cmd/result" && body.Text("cmdId") == holdCommand && body.Text("result") == "HOLD_APPLIED"));
        Assert.True(outcome.Text("result") == "HOLD_APPLIED",
            $"보류 적용 전 해제 거절 뒤에도 보류가 유지돼야 합니다. 후속 메시지: {outcome.GetRawText()}");
        Assert.Equal("PAUSED", line.LastRun);

        // 새 해제 요청: DONE 전에는 DB 보류 유지, DONE 뒤에만 해제.
        var release = await line.ReleaseHoldAsync();
        Assert.NotEqual(earlyRelease, release);
        Assert.Null(line.CurrentHold().ReleasedAt);
        var done = await line.WaitAsync("line/mes/cmd/result", body => body.Text("cmdId") == release);
        Assert.Equal("DONE", done.Text("result"));
        Assert.NotNull(line.CurrentHold().ReleasedAt);
        Assert.False(line.CurrentDisc().OnHold);

        // 해제 DONE 뒤에도 라인은 정지. 별도 RUN 뒤에야 집기를 이어 간다.
        Assert.Equal("PAUSED", line.LastRun);
        int beforeRun = line.Seen.Count;
        await line.RunAsync("interop-resume");
        Assert.DoesNotContain(line.Seen.Take(beforeRun), m => m.Topic == "line/r4/cmd" && m.Body.Text("cmd") == "PICK_OK");
        await line.WaitAsync("line/r4/cmd", body => body.Text("cmd") == "PICK_OK");
    }

    private static async Task CompletePickupAsync(SimulatedLine line, System.Text.Json.JsonElement pickup)
    {
        await line.SendAsync("line/r4/event", new
        {
            type = "SLOT_VERIFIED",
            cmdId = pickup.Text("cmdId"),
            slot = pickup.Text("slot"),
            state = "OCCUPIED",
            angleResult = "OK",
        });
        await line.SendAsync("line/r4/reply", new { cmdId = pickup.Text("cmdId"), status = "DONE" });
    }
}
