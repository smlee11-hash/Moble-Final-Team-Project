namespace WpfHmi.Core.Models;

/// <summary>알람·경고 코드 한 종류의 화면 문구.</summary>
/// <param name="NeedsDiscRemoved">조치에 "원판 뺌" 신호가 필요한가 (③ 알람 카드에 버튼).</param>
/// <param name="FixSignal">조치에 쓰는 작업자 신호 (예: BIN_EMPTIED). 없으면 null.</param>
/// <param name="ReplacesR1Text">
/// R1이 보내는 범용 제목("라인 운전 보류")·조치 대신 이 제목·조치를 화면에 씀 (R1 내용 줄 detail은 그대로).
/// R1 실제 코드 중 전용 문구를 정한 것만 (12-02 #103).
/// </param>
public sealed record AlarmInfo(string Code, AlarmLevel Level, string Title, string Fix, bool NeedsDiscRemoved = false, string? FixSignal = null,
    bool ReplacesR1Text = false);

/// <summary>
/// 코드 → 제목·조치 문구. 기준: 7단계_상태기계_v0.1 1절(알람 11·경고), 신호표 v0.3 8절(조치), 계획서 9-3.
/// 코드 이름이 없는 것은 임시 이름 + TODO(R1).
/// </summary>
public static class AlarmCatalog
{
    private static readonly Dictionary<string, AlarmInfo> Map = new AlarmInfo[]
    {
        // ■ 알람 (공급·게이트·로봇 새 작업 멈춤, 확인 필요)
        new("FEED_JAM", AlarmLevel.Alarm, "공급 걸림", "출구에 걸린 원판을 빼고 확인 (검사 전이라 원판 뺌 신호는 필요 없음)"),
        new("EXIT_STUCK", AlarmLevel.Alarm, "출구 센서 계속 막힘", "출구 원판을 빼고 확인"),
        new("CAM1_STALE", AlarmLevel.Alarm, "카메라1 영상 없음", "USB 연결 확인 → 영상이 들어오면 확인. 그동안 지나간 원판은 판정 불가"),
        new("GATE_PASS", AlarmLevel.Alarm, "게이트 통과 실패", "원판을 게이트 뒤로 밀어 보냄 → 닫힌 뒤 [확인] (손으로 뺐다면 오른쪽 [원판 뺌])", NeedsDiscRemoved: true),
        new("STATION_ARRIVE_FAIL", AlarmLevel.Alarm, "받침 도착 실패", "걸린 원판을 뺀 뒤 오른쪽 [원판 뺌] → [확인]", NeedsDiscRemoved: true),
        new("PICK_FAIL", AlarmLevel.Alarm, "로봇 집기 2회 실패", "받침의 원판을 뺀 뒤 오른쪽 [원판 뺌] → [확인]", NeedsDiscRemoved: true),
        new("PLOTTER_FAULT", AlarmLevel.Alarm, "마킹 중 플로터 멈춤", "펜 올림 확인 → 리셋·원점 → 확인 (남은 다이만 다시 찍음)"),
        new("MARK_CAL", AlarmLevel.Alarm, "점 3장 연속 다이 밖", "시험지에 점 찍고 보정 다시 → 확인"),
        new("BIN_FULL", AlarmLevel.Alarm, "보조 벨트 수거함 가득", "수거함을 비운 뒤 오른쪽 [수거함 비움] → [확인]", FixSignal: Cmds.BinEmptied),
        new("COMM_LOST", AlarmLevel.Alarm, "통신 끊김", "선·전원 확인 → 다시 연결되면 확인. 로봇이 원판을 든 채면 위치부터 확인"),
        new("ESTOP", AlarmLevel.Alarm, "비상정지 해제됨", "라인 위 원판·로봇·플로터 위치를 확인한 뒤 확인 → 일시정지 상태로 돌아감"), // TODO(R1): 코드 이름
        new("CAM2_NOT_FOUND", AlarmLevel.Alarm, "카메라2가 원판을 못 찾음", "보조 벨트 위 원판 위치 확인 후 확인"), // TODO(R1): 코드 이름

        // ■ R1 실제 코드 — 전용 제목·조치 (R1 #103 line_controller/Application/IntegratedDevices.cs 10·12행 문자열 그대로)
        //  · AUX_MARK_ARRIVAL_TIMEOUT: AUX_RUN DONE 뒤 10초 안에 CAM2 마킹 위치 도착 없음 → R1이 보조 벨트 먼저 정지 (문제 R1-28)
        //  · R5_UNHEALTHY: R5 최신 상태 healthy:false 또는 마킹 명령 ERR (문제 R1-30, 예전엔 ACTIVE_RECIPE_UNCONFIRMED로 보였음)
        new("AUX_MARK_ARRIVAL_TIMEOUT", AlarmLevel.Alarm, "CAM2 마킹 위치 미도착",
            "보조 벨트 정지 확인 → 원판 위치 확인 후 제거 → 오른쪽 [원판 뺌]", ReplacesR1Text: true),
        new("R5_UNHEALTHY", AlarmLevel.Alarm, "마킹 장치(CAM2·플로터) 이상",
            "펜이 올라가 대기 위치인지 확인 → CAM2 프로그램에서 R1 자동 운전 다시 켜기", ReplacesR1Text: true),
        //  · AUX_CLAMP_UNCONFIRMED: NG 고정부 위치 불명 (부팅 직후·닫힘·열림 실패, R1 #114 IntegratedAuxClamp.cs 8행, H-016-R7-1)
        new(AuxClampCodes.Unconfirmed, AlarmLevel.Alarm, "NG 고정부 위치 확인 필요",
            "막대 주변 손·공구·걸린 원판 확인 → 운전 화면 [복구 확인]으로 고정부 열기 승인 (원판을 뺐으면 [원판 뺌])", ReplacesR1Text: true),

        // ▲ 경고 (기록하고 운전 계속)
        new("STATION_DELAY", AlarmLevel.Warn, "받침 도착 지연", "계속 반복되면 받침 표면·벨트 끝 높이 확인 (R2)"), // TODO(R1): 코드 이름
        new("ID_MISMATCH", AlarmLevel.Warn, "원판 번호 불일치", "그 원판은 판정 불가로 처리됨. 반복되면 CAM3 번호 읽기 확인 (R4)"),
        new("DISC_LOST", AlarmLevel.Warn, "원판 사라짐", "대기열 앞 원판이 알림 없이 빠짐. 라인 위 원판 확인"),
        new("CAM3_STALE", AlarmLevel.Warn, "카메라3 영상 끊김", "게이트·로봇 대기 중. 복구되면 자동 재개"),
        new("PICK_RETRY", AlarmLevel.Warn, "집기 실패 1회", "자동 재시도함"), // TODO(R1): 코드 이름
        new("MARK_MEASURE_RETRY", AlarmLevel.Warn, "마킹 기준 마크 인식 실패", "재촬영 / 2회 실패면 마킹 생략"), // TODO(R1)
        new("MARK_OUTSIDE", AlarmLevel.Warn, "점이 다이 밖", "기록됨. 3장 연속이면 보정 알람"), // TODO(R1)
        new("SPC_ALARM", AlarmLevel.Warn, "같은 다이 위치 불량 연속", "스티커·검사 조건 확인. 공급 보류 여부는 TODO(R1·R6)"),
        new("NOTCH_ERROR", AlarmLevel.Warn, "노치 방향 오차 ±10° 초과", "적재 칸 확인 (R4)"), // TODO(R1)
        new("MAG_EMPTY", AlarmLevel.Warn, "매거진 비었음", "원판을 채운 뒤 오른쪽 [매거진 보충]", FixSignal: Cmds.MagRefilled),
        new("NO_SPARE", AlarmLevel.Warn, "예비 빈 팔레트 없음", "빈 팔레트를 예비 자리에 놓은 뒤 오른쪽 [빈 팔레트 반납]", FixSignal: Cmds.PalletReturned),
    }.ToDictionary(a => a.Code);

    public static IReadOnlyCollection<AlarmInfo> All => Map.Values;

    /// <summary>R1 범용 제목·조치 대신 쓸 전용 문구가 있는 코드면 그 정보, 아니면 null.</summary>
    public static AlarmInfo? ReplacementFor(string code)
        => Map.TryGetValue(code, out var info) && info.ReplacesR1Text ? info : null;

    /// <summary>모르는 코드는 코드 그대로 제목으로 (지어내지 않음).</summary>
    public static AlarmInfo Get(string code)
        => Map.TryGetValue(code, out var info) ? info : new AlarmInfo(code, AlarmLevel.Alarm, code, "-");
}
