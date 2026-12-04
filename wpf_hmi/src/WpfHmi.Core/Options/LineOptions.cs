using WpfHmi.Core.Models;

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

    /// <summary>
    /// 보낸 뒤 ACK(R1이 접수함)를 기다리는 시간. 넘으면 "응답 없음".
    /// R1·R7 11-17 정함: 3 s (첫 시험 실측 1 s 미만, 모의 R2).
    /// </summary>
    public double AckTimeoutSec { get; set; } = 3;

    /// <summary>
    /// 보낸 뒤 완료(DONE·ERR)를 기다리는 시간 (명령 이름별, 없으면 "Default"). 넘으면 "결과 확인 중".
    /// R1·R7 11-17 정함: RUN 5 (벨트 켜짐·RUNNING), DRAIN 5 (DRAINING 진입, 비우기 끝은 DRAIN_DONE 이벤트),
    /// PAUSE 60 (원판 처리·벨트 정지 확인), 기본 5.
    /// TODO(R1): RUN·PAUSE는 실물 R2 연결 뒤 다시 잼 (R2 시리얼 응답 대기 기본 15 s 구간).
    /// CONFIRM_AUX_CLAMP_OPEN 10 (H-016-R7-1 R1 확정: 송신부터 10 s, R2 고정부 동작 3 s + 완료 확인).
    /// </summary>
    public Dictionary<string, double> DoneTimeoutSec { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Default"] = 5,
        ["RUN"] = 5,
        ["PAUSE"] = 60,
        ["DRAIN"] = 5,
        [Cmds.ConfirmAuxClampOpen] = 10,
    };

    /// <summary>
    /// START_LOT: ACK를 받은 시각부터 완료(DONE)를 기다리는 시간. ACK 대기는 <see cref="AckTimeoutSec"/> 그대로.
    /// R1·R7 11-19 정함: 30 s (장비·MES 실측 후 조정). DoneTimeoutSec와 따로 둔다 — 보낸 시각이 아니라 ACK 시각부터 셈.
    /// </summary>
    public double StartLotDoneAfterAckSec { get; set; } = 30;

    /// <summary>
    /// 착수(START_LOT) 기능을 켤지. 비우면(null) 가짜 라인(Mode=fake)일 때만 켬.
    /// 실물 R1에는 아직 착수 처리·실패 뒤 복구 신호가 없어 진짜 라인(MQTT)에서는 기본으로 끔 (PR #29 점검 11-19).
    /// 꺼지면 [착수]·[결과 다시 확인]을 끄고 START_LOT을 보내지 않는다.
    /// </summary>
    public bool? StartLotEnabled { get; set; }

    /// <summary>
    /// R1 신규 line/state 필드(runHold·restartRecovery·mesStorage·drainCompleted)와 line/alarm acknowledged를 화면에 표시할지 (A단계, 읽기 전용).
    /// 기본 false = 지금 화면 그대로. 필드가 있는지로 새 R1을 판단하지 않고 이 스위치로만 켠다 (R1 #43 병합·새 R1 배포 뒤 켬).
    /// 버튼 조건([운전 시작]·[착수])은 이 값과 상관없이 그대로 (B단계에서 정함).
    /// </summary>
    public bool R1StateV2 { get; set; }

    /// <summary>실제로 착수를 쓰는지 (StartLotEnabled, 없으면 가짜 라인이면 true).</summary>
    public bool StartLotOn => StartLotEnabled ?? IsFake;

    /// <summary>
    /// 수동 점검 주 벨트 속도 허용 범위 (mm/s, 정수). 결정사항 11-25 "주 벨트 속도 허용 범위": 10~60 mm/s 정수
    /// (H-001 R1 재회신 #63). WPF는 입력에서 거르고, R1은 명령에서, R2는 적용 직전에 다시 검증한다.
    /// </summary>
    public int MainBeltSpeedMin { get; set; } = 10;
    public int MainBeltSpeedMax { get; set; } = 60;

    public double DoneTimeoutFor(string cmd) =>
        DoneTimeoutSec.TryGetValue(cmd, out var s) ? s : DoneTimeoutSec.TryGetValue("Default", out var d) ? d : 5;

    /// <summary>수동 점검 "자세 이동" 목록. 지금은 dev/robot_teach/data/poses.yaml 이름(가상 예시). TODO(R4): 로봇 서비스가 목록을 보내게</summary>
    public string[] RobotPoses { get; set; } = [];

    public bool IsFake => string.Equals(Mode, "fake", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// W25 (R7-16): WPF를 다시 켰을 때 결과를 못 받은 명령을 조회하는 기간(분). 이보다 오래된 기록은 조회하지 않고 지운다.
    /// 10분은 R7 임시값 — R1이 결과를 얼마나 기억하는지는 미정 / 담당 R1 확인 (H-009-R7-1 질문 3).
    /// </summary>
    public double CommandJournalMaxAgeMin { get; set; } = 10;

    /// <summary>보낸 명령 기록 수 (파일, 넘으면 오래된 것부터 지움).</summary>
    public int CommandJournalMaxEntries { get; set; } = 50;
}
