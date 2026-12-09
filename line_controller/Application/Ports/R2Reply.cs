using System.Text.Json.Serialization;

namespace LineController;

internal sealed record R2Reply(
    string? CmdId, string? Type, string? Status, string? Reason, string? Belt, bool? PulseOutput,
    bool? ExitPassed, bool? ExitBlocked, bool? PusherOutput, string? ReturnState,
    bool? MainPulseOutput, bool? AuxPulseOutput, string? ActiveCmdId, string? Fault,
    string? TargetCmdId, string? TargetStatus, string? LotNo = null, int? RecipeId = null, int? RecipeVersion = null,
    bool? AuxLoadOccupied = null, long? NgExitCount = null, bool? NgExitBlocked = null,
    [property: JsonPropertyName("belt_speed_mm_s")] double? BeltSpeedMmPerSecond = null,
    string? ClampState = null, string? ClampBasis = null, string? ClampActiveCmdId = null,
    bool? StopPressed = null, bool? StopLocked = null, string? StopToken = null, int? Stop = null,
    string? PusherPosition = null, string? PositionBasis = null, string? LcdSessionId = null)
{
    [JsonIgnore]
    public bool RecipeStatusReported { get; init; }

    // R1이 수신한 포트 연결 번호다. 펌웨어 메시지 형식과 관계없다.
    [JsonIgnore]
    public long? UsbSession { get; init; }

    public bool FeederReady => ExitBlocked == false && PusherOutput == false &&
        ReturnState is "CONFIRMED" or "ESTIMATED" && ActiveCmdId is null && Fault is null;

    public void RequireBelt(string name, bool pulseOutput)
    {
        if (Belt != name || PulseOutput != pulseOutput)
            throw new InvalidDataException($"R2의 {name} 벨트 펄스 출력 {pulseOutput} 상태를 확인하지 못했습니다.");
    }
}
