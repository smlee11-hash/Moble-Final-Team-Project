namespace WaferMes;

/// <summary>appsettings.json 의 "Mes" 구역. 이 PC 값은 appsettings.json 에서 바꾼다.</summary>
public sealed class MesOptions
{
    public MqttOptions Mqtt { get; set; } = new();
    public DatabaseOptions Database { get; set; } = new();
    public LineOptions Line { get; set; } = new();
    public RuleOptions Rules { get; set; } = new();
    public AgvOptions Agv { get; set; } = new();
    public CompatOptions Compat { get; set; } = new();
    public double KpiPublishIntervalS { get; set; } = 1.0;
    /// <summary>가짜 장치 시험(run_fake_line) 때만 true. true일 때만 열리는 것:
    /// 로트 '시험: 바로 적용', MES 웹·자동 배차(A/B 도크로 직접 보내는 교환) — R1 도크 허가가 연결될 때까지 (R7 PR #24 검토 2026-11-19)</summary>
    public bool TestMode { get; set; } = false;
}

/// <summary>R1↔R6 연동규격 초안으로 토픽·필드 이름을 바꾼 뒤에도, 예전 이름을 쓰는 쪽과 시험할 수 있게</summary>
public sealed class CompatOptions
{
    /// <summary>true면 응답·명령을 예전 토픽(mes/reply, line/cmd)에도 같이 보냄. 받는 쪽은 항상 예전·새 토픽 둘 다 구독</summary>
    public bool LegacyTopics { get; set; } = true;
    /// <summary>true면 배차 프로그램이 SWAP_* 응답을 예전 토픽(mes/line/reply)에도 같이 보냄.
    /// R1 회신(2026-11-19 실물 재검·도크 허가): 교체는 기존 line/mes/cmd · mes/line/reply 를 계속 씀 → true 유지</summary>
    public bool SwapOnMesTopic { get; set; } = true;
}

public sealed class MqttOptions
{
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 1883;
    public string ClientId { get; set; } = "wafer-mes";
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>false면 브로커 없이 웹만 (DB 조회용)</summary>
    public bool Enabled { get; set; } = true;
}

public sealed class DatabaseOptions
{
    /// <summary>SQLite DB 파일 경로 (설치 필요 없음). 상대 경로면 실행 폴더 기준</summary>
    public string SqliteFile { get; set; } = "mes_dev.db";
}

public sealed class LineOptions
{
    public int PalletSlots { get; set; } = 4;
    public List<string> Pallets { get; set; } = ["P1", "P2", "P3", "P4"];
    /// <summary>도크 5곳 (상태기계 7절). LINE=로봇이 적재, SPARE=예비 빈 팔레트, OUT=반출</summary>
    public Dictionary<string, string> Docks { get; set; } = new()
    {
        ["A"] = "LINE", ["B"] = "LINE", ["S1"] = "SPARE", ["S2"] = "SPARE", ["OUT"] = "OUT",
    };
    public Dictionary<string, string> InitialPallets { get; set; } = new()
    {
        ["A"] = "P1", ["B"] = "P2", ["S1"] = "P3", ["S2"] = "P4",
    };
    public int BinMax { get; set; } = 16;
    public List<string> Dies { get; set; } = ["D1", "D2", "D3", "D4"];

    public string OutDock => Docks.FirstOrDefault(d => d.Value == "OUT").Key ?? "OUT";
    public IEnumerable<string> SpareDocks => Docks.Where(d => d.Value == "SPARE").Select(d => d.Key);
    public string? Kind(string? dock) => dock != null && Docks.TryGetValue(dock, out var k) ? k : null;
}

public sealed class RuleOptions
{
    /// <summary>같은 다이 위치 N장 연속 불량 → 공급 보류</summary>
    public int SpcConsecutiveNg { get; set; } = 3;
    /// <summary>같은 다이 연속 불량 때 전체 공급 보류(HOLD_FEED)를 자동으로 보낼지. 연속 불량 정책 확정 전까지 false(경고만)</summary>
    public bool SpcAutoHold { get; set; } = false;
    public double NotchWarnDeg { get; set; } = 10.0;
    /// <summary>OEE 성능 계산용 이상 사이클 (로트 레시피 값이 우선)</summary>
    public double IdealCycleS { get; set; } = 12.0;
}

public sealed class AgvOptions
{
    /// <summary>ACK 없으면 같은 번호로 1회 재전송 → 또 없으면 알람</summary>
    public double AckTimeoutS { get; set; } = 3.0;
    public double TaskTimeoutS { get; set; } = 180.0;
    /// <summary>true: 라인의 PALLET_FULL만 보고 MES가 바로 배차 (예전 방식).
    /// false(기본): R1이 로봇 구역 이탈을 확인한 뒤 보내는 SWAP_REQUEST로 배차 (R1↔R6 운전 설계)</summary>
    public bool AutoDispatch { get; set; } = false;
    /// <summary>false면 AGV 미연동 → STATE? 에 NOT_CONFIGURED</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>agv/state가 이 시간(s) 넘게 안 오면 STATE? 에 UNKNOWN</summary>
    public double StateStaleS { get; set; } = 30.0;
    /// <summary>true면 AGV를 A/B 도크로 보내기 전에 R1 도크 사용 허가(DOCK_ACCESS_REQUEST → granted:true)를 받음</summary>
    public bool DockPermitRequired { get; set; } = true;
    /// <summary>도크 허가 응답이 없거나 거절되면 이 시간(s) 뒤 새 요청 ID로 다시 요청</summary>
    public double DockRetryS { get; set; } = 5.0;
    /// <summary>빈 팔레트를 도크에 내려놓은(DROPPED) 뒤 이 시간(s) 안에 DONE(이탈선 도착)이 없으면 R1에 DELAYED(AGV_EXIT_TIMEOUT). 시험 뒤 조정</summary>
    public double ExitTimeoutS { get; set; } = 20.0;
    /// <summary>작업 중 재개: agv/state가 이 시간(s) 안에 받은 것이어야 차량 jobId·lastStep 대조를 믿음</summary>
    public double ResumeStateMaxAgeS { get; set; } = 30.0;
    /// <summary>H자 AGV 시험판의 같은 쪽 도크 사용. A=OUT1/S1, B=OUT2/S2.</summary>
    public bool UseV4Docks { get; set; }
}
