namespace WpfHmi.Core.Options;

/// <summary>
/// appsettings.json "Fake" 섹션 — 가짜 라인 시나리오 값.
/// 숫자는 화면설계·신호표 시뮬 값을 시작값으로 둔 것이며 **실물값이 아니다**.
/// </summary>
public sealed class FakeOptions
{
    public const string Section = "Fake";

    /// <summary>0이면 매번 다른 흐름, 0이 아니면 같은 흐름 재현.</summary>
    public int Seed { get; set; }

    /// <summary>시뮬 한 걸음 (ms).</summary>
    public int TickMs { get; set; } = 100;

    /// <summary>시간 배속 (1 = 실제 속도).</summary>
    public double SpeedFactor { get; set; } = 1.0;

    public string Recipe { get; set; } = "WAFER-8MM";
    public int RecipeVersion { get; set; } = 3;
    public string Lot { get; set; } = "L-FAKE-01";

    // ---- 기구 (시작값) ----
    public double MainBeltMmPerSec { get; set; } = 50;
    public double MainBeltLengthMm { get; set; } = 500;  // 공급 → 게이트
    public double Cam1AtMm { get; set; } = 180;
    public double AuxBeltSec { get; set; } = 2.5;        // 보조 벨트 한 구간 이동 시간
    public int MagazineCount { get; set; } = 15;
    public int BinMax { get; set; } = 16;                // 신호표 시뮬 16, [실물 후 채움]
    public int PalletSlots { get; set; } = 4;
    public int SpareStart { get; set; } = 2;
    public double TargetPerMin { get; set; } = 3.0;      // OEE 성능 기준 (임시)

    // ---- 확률 ----
    public double ProbOk { get; set; } = 0.70;
    public double ProbNg { get; set; } = 0.22;           // 나머지 = 판정 불가
    public double ProbStationDelay { get; set; } = 0.06;
    public double ProbStationFail { get; set; } = 0.01;
    public double ProbPickRetry { get; set; } = 0.03;     // 집기 1회 실패(▲ 재시도)
    public double ProbPickFail { get; set; } = 0.15;      // 재시도도 실패할 확률(■ PICK_FAIL)
    public double ProbIdMismatch { get; set; } = 0.02;
    public double ProbFeedJam { get; set; } = 0.01;

    /// <summary>수동 점검 자세 목록. 기본은 dev/robot_teach/data/poses.yaml 이름(가상 예시, 실물 티칭 전). TODO(R4)</summary>
    public string[] RobotPoses { get; set; } = [];

    /// <summary>가짜 MES 레시피 파일 (실행 파일 폴더 기준). 화면설계 예시 값.</summary>
    public string RecipeFile { get; set; } = "fake_recipes.json";

    /// <summary>빨리 보기: 시작부터 수거함 거의 가득, 팔레트 A 3/4.</summary>
    public bool FastScenario { get; set; }
}
