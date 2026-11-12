namespace WpfHmi.Core.Options;

/// <summary>appsettings.json "Line" 섹션.</summary>
public sealed class LineOptions
{
    public const string Section = "Line";

    /// <summary>"fake" = 가짜 라인, "mqtt" = 라인 컨트롤러.</summary>
    public string Mode { get; set; } = "fake";

    public string Operator { get; set; } = "";

    /// <summary>TODO(R1): 브로커 주소 확정.</summary>
    public string BrokerHost { get; set; } = "";
    public int BrokerPort { get; set; } = 1883;

    /// <summary>TODO(R6): MES REST 주소 확정.</summary>
    public string MesBaseUrl { get; set; } = "";

    /// <summary>명령 응답(ACK·DONE·ERR)을 기다리는 시간. 넘으면 "응답 없음" 경고.</summary>
    public double CmdTimeoutSec { get; set; } = 3;

    /// <summary>수동 점검 "자세 이동" 목록. 지금은 dev/robot_teach/data/poses.yaml 이름(가상 예시). TODO(R4): 로봇 서비스가 목록을 보내게</summary>
    public string[] RobotPoses { get; set; } = [];

    public bool IsFake => string.Equals(Mode, "fake", StringComparison.OrdinalIgnoreCase);
}
