namespace WpfHmi.Core.Options;

/// <summary>appsettings.json "Dev" 섹션 — 연동 시험용 개발 기능. 평소에는 모두 꺼 둔다.</summary>
public sealed class DevOptions
{
    public const string Section = "Dev";

    /// <summary>
    /// true면 Ctrl+Shift+D = 마지막 명령을 같은 cmdId·같은 본문으로 다시 보냄 (R1 첫 시험 3번: 중복 요청).
    /// R1은 기존 결과만 다시 보내고 장비를 다시 움직이지 않아야 한다. 켜는 법: run_hmi.bat --Dev:AllowResend=true
    /// </summary>
    public bool AllowResend { get; set; }
}
