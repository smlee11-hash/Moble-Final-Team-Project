using Xunit;

namespace MergeReadiness.Interop;

public sealed class DiscHoldTests
{
    [Fact]
    public async Task A_hold_on_a_completed_disc_gives_MES_its_recovery_location()
    {
        await using var line = new SimulatedLine();
        await line.StartAsync();
        await line.InspectDiscAsync();
        await line.ArriveAtPickupAsync();

        var pickup = await line.WaitAsync("line/r4/cmd", body => body.Text("cmd") == "PICK_OK");
        await line.SendAsync("line/r4/event", new
        {
            type = "SLOT_VERIFIED",
            cmdId = pickup.Text("cmdId"),
            slot = pickup.Text("slot"),
            state = "OCCUPIED",
            angleResult = "OK",
        });
        await line.SendAsync("line/r4/reply", new { cmdId = pickup.Text("cmdId"), status = "DONE" });
        await line.WaitAsync("line/mes/event", body => body.Text("event") == "DISC_COMPLETED");

        var holdCommand = await line.RequestHoldAsync();
        await line.WaitAsync("line/mes/cmd/result", body => body.Text("cmdId") == holdCommand);

        var hold = line.CurrentHold();
        Assert.Equal("ALREADY_FINISHED", hold.AckResult);
        Assert.Equal("RECOVER", hold.Separation);
        Assert.False(string.IsNullOrWhiteSpace(hold.Location));
    }

    [Fact]
    public async Task A_hold_released_by_MES_does_not_pause_the_line_later()
    {
        await using var line = new SimulatedLine();
        await line.StartAsync();
        await line.InspectDiscAsync();

        // The wafer is still travelling to the pickup. MES lets the operator release this request now.
        var holdCommand = await line.RequestHoldAsync();
        await line.WaitAsync("line/mes/cmd/result", body => body.Text("cmdId") == holdCommand);
        var releaseCommand = await line.ReleaseHoldAsync();
        var release = await line.WaitAsync("line/mes/cmd/result", body => body.Text("cmdId") == releaseCommand);
        Assert.NotNull(line.CurrentHold().ReleasedAt);

        await line.ArriveAtPickupAsync();
        var outcome = await line.WaitAsync((topic, body) =>
            (topic == "line/r4/cmd" && body.Text("cmd") == "PICK_OK") ||
            (topic == "line/mes/cmd/result" && body.Text("cmdId") == holdCommand && body.Text("result") == "HOLD_APPLIED"));

        Assert.True(outcome.Text("cmd") == "PICK_OK",
            $"MES가 보류를 해제한 뒤에도 R1이 보류를 적용했습니다. 해제 응답: {release.GetRawText()} · 후속 메시지: {outcome.GetRawText()}");
    }
}
