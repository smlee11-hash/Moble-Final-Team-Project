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

    /// <summary>
    /// W14: 수동 점검 주 벨트 속도 허용 범위 (mm/s, 정수). 결정사항 11-25 "10~60 mm/s 정수" — 화면(LineOptions.MainBeltSpeedMin/Max)과 같은 값.
    /// </summary>
    public int ManualSpeedMin { get; set; } = 10;
    public int ManualSpeedMax { get; set; } = 60;

    /// <summary>시간 배속 (1 = 실제 속도).</summary>
    public double SpeedFactor { get; set; } = 1.0;

    public string Recipe { get; set; } = "WAFER-8MM";
    public int RecipeVersion { get; set; } = 3;
    public string Lot { get; set; } = "L-FAKE-01";

    // ---- 대기 로트·착수 (11-19, 가짜 MES 예약 흉내) ----
    /// <summary>시작할 때 대기 로트 (비면 없음). 실행 중에는 Ctrl+Shift+L 넣기 / Ctrl+Shift+K 빼기.</summary>
    public string NextLot { get; set; } = "";
    /// <summary>대기 로트의 레시피 — 착수하면 이 이름·버전이 그대로 현재 레시피가 됨.</summary>
    public string NextRecipe { get; set; } = "WAFER-8MM";
    public int NextRecipeVersion { get; set; } = 4;
    /// <summary>START_LOT을 받고 로트를 바꾸기까지 (s).</summary>
    public double StartLotApplySec { get; set; } = 2;
    /// <summary>
    /// 착수 시험용 응답 방식: StateFirst(기본, line/state 먼저 → DONE) / DoneFirst(DONE 먼저 → line/state) /
    /// NoReply(응답·기록 없음) / Err(거부) / AckLate(ACK를 6 s 뒤에).
    /// </summary>
    public string StartLotMode { get; set; } = "StateFirst";

    // ---- R1 신규 상태 시험 (A단계: WPF Line:R1StateV2 표시 확인용). 기본은 모두 끔 = 지금 가짜 라인 그대로 ----
    /// <summary>line/state runHold: "" 생략(기본) / "on" 사유 있음 / "on-noreason" 사유 없음 / "off".</summary>
    public string R1RunHold { get; set; } = "";
    /// <summary>line/state restartRecovery 미완료 건수 (0 = 생략).</summary>
    public int R1RestartRecovery { get; set; }
    /// <summary>line/state mesStorage: "" 객체 없음(기본) / "normal" / "delayed"(128건·충돌 1) / "feedhold".</summary>
    public string R1MesStorage { get; set; } = "";
    /// <summary>line/state drainCompleted를 보냄 (비우기 끝 IDLE에서 true, 다른 상태로 바뀌면 false).</summary>
    public bool R1DrainCompleted { get; set; }
    /// <summary>
    /// line/state startLotAllowed·startLotBlockReason: "" 생략(기본) / "auto" IDLE + 대기 로트면 true, 아니면 false + 사유 /
    /// "block" false + 사유 / "block-noreason" false, 사유 없음. 문구는 시험용(실제 사유는 R1이 보냄).
    /// </summary>
    public string R1StartLot { get; set; } = "";
    /// <summary>line/pallets spare: "" 지금 예비 수(기본) / "zero" 0 / "omit" 생략.</summary>
    public string R1Spare { get; set; } = "";
    /// <summary>line/counters에 수율·처리량·OEE도 보냄 (false = R1처럼 input·ok·ng·unknown만).</summary>
    public bool CountersKpi { get; set; } = true;
    /// <summary>ALARM_ACK: 원인이 남아도 DONE + acknowledged:true로 목록에 둠 (R1-04 방식). false = 지금처럼 거부.</summary>
    public bool R1AlarmAckKeeps { get; set; }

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

    /// <summary>가짜 로봇이 받는 자세 ID. 기본 = R4가 허용하는 ID (화면 목록 Line:RobotPoses와 같게 App에서 맞춤).</summary>
    public string[] RobotPoses { get; set; } = [.. Models.RobotPoseNames.R4Ids];

    /// <summary>가짜 MES 레시피 파일 (실행 파일 폴더 기준). 화면설계 예시 값.</summary>
    public string RecipeFile { get; set; } = "fake_recipes.json";

    /// <summary>빨리 보기: 시작부터 수거함 거의 가득, 팔레트 A 3/4.</summary>
    public bool FastScenario { get; set; }
}
