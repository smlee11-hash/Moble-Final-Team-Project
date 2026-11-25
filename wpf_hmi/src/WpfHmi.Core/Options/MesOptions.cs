namespace WpfHmi.Core.Options;

/// <summary>
/// 지난 기록(MES) 조회 설정 (appsettings.json "Mes"). 라인(Line:Mode)과 따로 고른다.
/// fake = 가짜 MES(이번 실행 동안 받은 라인 메시지), http = R6 MES REST (W-8).
/// </summary>
public sealed class MesOptions
{
    public const string Section = "Mes";

    /// <summary>"fake"(기본) 또는 "http".</summary>
    public string Mode { get; set; } = "fake";

    /// <summary>MES 주소. 기본은 이 PC(run_mes.bat). 팀 MES 주소는 미정 / 담당 R6 확인 → appsettings.Local.json.</summary>
    public string BaseUrl { get; set; } = "http://127.0.0.1:5000";

    /// <summary>요청 하나의 시간 제한.</summary>
    public double TimeoutSec { get; set; } = 3;

    /// <summary>MES 상태(/api/health) 확인 간격. 새 기록이 있으면 보고 있는 화면을 다시 조회.</summary>
    public double PollSec { get; set; } = 5;

    /// <summary>① 운전 화면 KPI(수율·처리량·OEE) 조회 간격. 실패·Mes:TimeoutSec 넘김은 "미확인".</summary>
    public double KpiPollSec { get; set; } = 5;

    public bool IsHttp => string.Equals(Mode, "http", StringComparison.OrdinalIgnoreCase);
}
