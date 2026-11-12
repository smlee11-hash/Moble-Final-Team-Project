namespace WpfHmi.App.Infrastructure;

/// <summary>appsettings.json "Ui" 섹션.</summary>
public sealed class UiOptions
{
    public const string Section = "Ui";

    /// <summary>true면 최대화로 시작 (현장 PC). 화면이 기본 창(1440×900)보다 작으면 자동으로 최대화.</summary>
    public bool StartMaximized { get; set; }

    /// <summary>⑤ 5분 수율 막대를 빨강으로 강조하는 기준(%). 임시 값 — 목표 수율은 팀이 정함.</summary>
    public double YieldWarnPct { get; set; } = 70;
}

/// <summary>appsettings.json "Log" 섹션.</summary>
public sealed class LogOptions
{
    public const string Section = "Log";

    /// <summary>로그 폴더. 비우면 실행 파일 옆 logs. run_hmi_fake.bat은 wpf_hmi\logs로 넘김.</summary>
    public string Dir { get; set; } = "";
}
