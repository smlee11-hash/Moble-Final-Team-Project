namespace WpfHmi.Core.Options;

/// <summary>appsettings.json "Line" 섹션.</summary>
public sealed class LineOptions
{
    public const string Section = "Line";

    /// <summary>"fake" = 가짜 라인, "mqtt" = 라인 컨트롤러.</summary>
    public string Mode { get; set; } = "fake";

    public string Operator { get; set; } = "";

    /// <summary>MQTT 브로커 (R6 제공, R1 회신 11-16·11-17: 192.168.0.153:1883, 로그인 없음).</summary>
    public string BrokerHost { get; set; } = "";
    public int BrokerPort { get; set; } = 1883;

    /// <summary>끊기면 1 → 2 → 4 … 이 초까지 늘려 가며 다시 연결. 임시 값.</summary>
    public double ReconnectMaxSec { get; set; } = 10;

    /// <summary>TODO(R6): MES REST 주소 확정.</summary>
    public string MesBaseUrl { get; set; } = "";

    /// <summary>보낸 뒤 ACK(받음)를 기다리는 시간. 넘으면 "응답 없음". TODO(R1): 연동 시험의 실제 응답 시간으로 정함 (R1 예시 1 s).</summary>
    public double AckTimeoutSec { get; set; } = 1;

    /// <summary>
    /// 보낸 뒤 완료(DONE·ERR)를 기다리는 시간 (명령 이름별, 없으면 "Default"). 넘으면 "결과 확인 중".
    /// PAUSE는 진행 중인 원판을 처리한 뒤 멈추므로 길게 (R1 11-17: 초기값 60 s). TODO(R1): 실제 응답 시간으로 정함.
    /// </summary>
    public Dictionary<string, double> DoneTimeoutSec { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Default"] = 3,
        ["RUN"] = 3,
        ["PAUSE"] = 60,
        ["DRAIN"] = 3,
    };

    public double DoneTimeoutFor(string cmd) =>
        DoneTimeoutSec.TryGetValue(cmd, out var s) ? s : DoneTimeoutSec.TryGetValue("Default", out var d) ? d : 3;

    /// <summary>수동 점검 "자세 이동" 목록. 지금은 dev/robot_teach/data/poses.yaml 이름(가상 예시). TODO(R4): 로봇 서비스가 목록을 보내게</summary>
    public string[] RobotPoses { get; set; } = [];

    public bool IsFake => string.Equals(Mode, "fake", StringComparison.OrdinalIgnoreCase);
}
