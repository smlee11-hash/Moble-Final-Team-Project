namespace WpfHmi.Core.Models;

/// <summary>열거형 → 화면 한국어 문구·색 구분. 문구는 한 곳에서만 정한다.</summary>
public static class DisplayText
{
    public static string Of(RunState s) => s switch
    {
        RunState.Booting => "시작 준비",
        RunState.Running => "운전 중",
        RunState.Paused => "일시정지",
        RunState.Draining => DrainingText,
        RunState.Idle => "정지 가능",
        RunState.Alarm => "■ 알람",
        RunState.EStop => "■ " + SoftwareStopText,
        _ => s.ToString(),
    };

    /// <summary>H-018-R7-1: line/state.run ESTOP = 버튼 소프트웨어 운전 정지 (하드웨어 비상정지 아님).</summary>
    public const string SoftwareStopText = "소프트웨어 운전 정지";

    /// <summary>
    /// R1 #147 DONE.result 한 줄 (수동 점검). clampState(+clampBasis) · pointVerified(true 확인 / false 실패 / null 판정 불가) ·
    /// poseId · AGV 교환(dock·fullRemoved·emptyPlaced·newPallet). 그 밖의 키는 "키=값". 없으면 빈 문자열.
    /// </summary>
    public static string CommandResultText(IReadOnlyDictionary<string, string?>? r)
    {
        if (r is null || r.Count == 0) return "";
        var parts = new List<string>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        string? Take(string k) { used.Add(k); return r.TryGetValue(k, out var v) ? v : null; }
        if (r.ContainsKey("clampState"))
        {
            var basis = Take("clampBasis") switch { "ESTIMATED" => " (추정)", "CONFIRMED" => " (확인)", null => "", var b => $" ({b})" };
            parts.Add($"고정부 {ClampStateText(Take("clampState"))}{basis}");
        }
        if (r.ContainsKey("pointVerified"))
            parts.Add(Take("pointVerified") switch { "true" => "점 확인됨", "false" => "점 확인 실패", _ => "점 판정 불가" });
        if (r.ContainsKey("poseId")) parts.Add($"자세 {Take("poseId")}");
        if (r.ContainsKey("fullRemoved") || r.ContainsKey("emptyPlaced"))
        {
            Take("jobId");
            var dock = Take("dock") is { } d ? $"도크 {d} " : "";
            parts.Add($"{dock}반출 {(Take("fullRemoved") == "true" ? "확인" : "미확인")} · 빈 팔레트 {(Take("emptyPlaced") == "true" ? "배치" : "미확인")}");
            if (Take("newPallet") is { } np) parts.Add($"새 팔레트 {np}");
        }
        parts.AddRange(r.Where(p => !used.Contains(p.Key)).Select(p => $"{p.Key}={p.Value ?? "null"}"));
        return string.Join(" · ", parts);
    }

    /// <summary>고정부 상태 (R2 clampState). OPEN·CLOSED 말고는 미확인.</summary>
    public static string ClampStateText(string? s) => s switch { "OPEN" => "열림 OPEN", "CLOSED" => "닫힘 CLOSED", _ => "위치 미확인" };

    /// <summary>위쪽 띠 운전 상태. 내가 보낸 일시정지가 진행 중인 DRAINING은 일시정지로 (R1 11-17 ②).</summary>
    public const string PausingText = "일시정지 중 · 현재 원판 처리 후 정지";

    /// <summary>비우기 (R1·R7 11-18): DRAIN DONE = 비우는 중(DRAINING), DRAIN_DONE 이벤트 + IDLE = 비우기 완료.</summary>
    public const string DrainingText = "비우는 중";
    public const string DrainedText = "비우기 완료";

    /// <summary>W10 (11-30 화면 점검 1-3): [비우기]를 "그냥 비움"으로 오해 → 공급을 멈추고 들어간 원판을 다 처리한 뒤 정지.</summary>
    public const string DrainLabel = "비우고 정지";

    /// <summary>
    /// W10 진행 표시: 비우는 중이면 "비우고 정지 중 · 남은 원판 N장"(R1 line/discs 수), 끝나면 "비우고 정지 완료 · 남은 원판 0장".
    /// 내가 보낸 일시정지로 생긴 DRAINING, 그 밖의 상태는 빈 문자열. 남은 수를 모르면(line/discs 못 받음) "미확인".
    /// </summary>
    public static string DrainProgress(RunState run, bool pauseInProgress, int? remaining, bool drained) => run switch
    {
        RunState.Draining when !pauseInProgress => $"{DrainLabel} 중 · 남은 원판 {(remaining is int n ? $"{n}장" : UnknownText)}",
        RunState.Idle when drained => $"{DrainLabel} 완료 · 남은 원판 0장",
        _ => "",
    };

    /// <param name="drainFinished">DRAIN_DONE 이벤트를 받은 뒤 아직 다른 운전 상태로 바뀌지 않음 (LineStore.DrainFinished).</param>
    public static string RunText(RunState s, bool pauseInProgress, bool drainFinished = false) => s switch
    {
        RunState.Draining when pauseInProgress => PausingText,
        RunState.Idle when drainFinished => DrainedText,
        _ => Of(s),
    };

    // ---------- 주 벨트 (line/equip/mainbelt, PR 점검 11-20) ----------
    public const string UnknownStateText = "상태 미확인";
    /// <summary>값이 오지 않음 (0과 구분).</summary>
    public const string UnknownText = "미확인";

    /// <summary>
    /// 운전 화면의 주 벨트 문구. 연결이 끊겼거나 아직 못 받았으면 "상태 미확인"이 먼저.
    /// RUN = 돌고 있음, IDLE = 멈춤 (W11: 예전 "출력 켜짐/꺼짐"은 현장에서 안 쓰는 말), WARN = ▲ 경고 + sub, DOWN = sub (비면 상태 미확인).
    /// </summary>
    public static string BeltText(bool connected, bool received, EquipState state, string? sub)
    {
        var s = string.IsNullOrWhiteSpace(sub) || sub == "-" ? null : sub.Trim();
        var text = !connected || !received ? UnknownStateText : state switch
        {
            EquipState.Run => BeltRunning,
            EquipState.Idle => BeltStopped,
            EquipState.Warn => s is null ? "▲ 경고" : $"▲ 경고 · {SiteWords(s)}",
            EquipState.Down => s is null ? UnknownStateText : SiteWords(s),
            _ => UnknownStateText,
        };
        return $"주 벨트 · {text}";
    }

    public const string BeltRunning = "돌고 있음";
    public const string BeltStopped = "멈춤";

    /// <summary>
    /// W11 (11-30 화면 점검 1-7·2-2): R1·가짜 라인이 보내는 장비 용어를 현장 말로. 12-01 R1 line/equip sub 원문 기준.
    /// 모르는 문구는 그대로 (지어내지 않음).
    /// </summary>
    private static readonly (string From, string To)[] SiteWordMap =
    [
        ("펄스 출력 켜짐", BeltRunning),
        ("펄스 출력 꺼짐", BeltStopped),
        ("출력 미확인", "돌고 있는지 확인 안 됨"),
        ("밀대 출력 켜짐", "밀대 동작 중"),   // #106 점검: 출력은 전진·후퇴 모두 켜짐 → "미는 중"이 아님
        ("USB 시리얼 통신 끊김", "공급 장치(UNO) 연결 끊김"),
        ("매거진 바닥 IR 빔 → 공급 중지", "매거진에 원판이 없어 새 공급을 멈췄습니다"),
    ];

    /// <summary>앞의 "■ "·"▲ " 표시는 두고 뒤 문구만 바꿈. 완전히 같은 문구만 바꾼다.</summary>
    public static string SiteWords(string text)
    {
        var mark = text.StartsWith("■ ") || text.StartsWith("▲ ") ? text[..2] : "";
        var body = text[mark.Length..].Trim();
        foreach (var (from, to) in SiteWordMap)
            if (body == from) return mark + to;
        return text;
    }

    // ---------- R1 신규 상태 (A단계, Line:R1StateV2, 읽기 전용) ----------
    // known = MQTT 연결 + R1 ● + 그 뒤 line/state를 받음 (LineStore.R1ExtrasKnown). 아니면 모두 미확인.

    /// <summary>운전 보류 (R1-03): true → 운전 보류 · 사유, false → 보류 없음, 누락·null·모름 → 보류 상태 미확인.</summary>
    public static (string Text, Tone Tone) RunHold(R1StateExtras x, bool known) => !known || x.RunHold is null
        ? ("보류 상태 미확인", Tone.Neutral)
        : x.RunHold == true ? (RunHoldText(x.RunHoldReason), Tone.Warn) : ("보류 없음", Tone.Neutral);

    /// <summary>
    /// "운전 보류 · 사유". 사유 문장에 이미 "보류"가 있으면(예: "…운전을 보류합니다.") 앞말을 붙이지 않음 — "보류"가 두 번 나오지 않게 (#87 점검).
    /// </summary>
    public static string RunHoldText(string? reason) => Prefixed("운전 보류", reason);

    private static string Prefixed(string head, string? reason)
        => string.IsNullOrWhiteSpace(reason) ? $"{head} · 사유 미확인" : reason.Contains("보류") ? reason.Trim() : $"{head} · {reason.Trim()}";

    /// <summary>재시작 복구 대기 (R1-02): 있으면 "재시작 복구 대기 N건", 없으면(null·생략·모름) 빈 문자열 = 숨김.</summary>
    public static string RestartRecovery(R1StateExtras x, bool known)
        => known && x.RestartRecovery is { } r ? $"재시작 복구 대기 {(r.UnfinishedCount is int n ? $"{n}건" : "(건수 미확인)")}" : "";

    /// <summary>MES 저장 상태 (R1-06) 줄들. 객체가 없거나 모르면 "저장 상태 미확인" 한 줄.</summary>
    public static IReadOnlyList<(string Text, Tone Tone)> MesStorage(R1StateExtras x, bool known)
    {
        if (!known || x.MesStorage is not { } s) return [("저장 상태 미확인", Tone.Neutral)];
        var lines = new List<(string, Tone)>();
        if (s.Delayed == true) lines.Add(($"MES 저장 지연 · 로컬 보관 {Count(s.PendingCount)}", Tone.Warn));
        if (s.ConflictCount > 0) lines.Add(($"저장 충돌 {s.ConflictCount}건", Tone.Warn));
        if (s.CapacityWarning == true) lines.Add(("로컬 보관 용량 경고", Tone.Warn));
        if (s.FeedHold == true) lines.Add(($"신규 투입 보류 · {s.FeedHoldReason ?? "사유 미확인"}", Tone.Alarm));
        if (lines.Count == 0)
            lines.Add((s.PendingCount > 0 ? $"MES 저장 정상 · 확인 대기 {s.PendingCount}건" : "MES 저장 정상", Tone.Neutral));
        return lines;
        static string Count(int? n) => n is int v ? $"{v}건" : "건수 미확인";
    }

    // ---------- 로트 (11-19) ----------
    public const string NoLotText = "로트 없음";

    /// <summary>위쪽 띠 로트: "현재 L-001 · 다음 L-002 (적용 대기)". 다음 로트가 없으면 다음 부분은 숨김.</summary>
    public static string LotText(string? lot, string? nextLot)
    {
        var now = LineStateInfo.LotOrNull(lot) is { } l ? $"현재 {l}" : NoLotText;
        return LineStateInfo.LotOrNull(nextLot) is { } n ? $"{now} · 다음 {n} (적용 대기)" : now;
    }

    public const string StartLotChecking = "착수 확인 중";
    public const string StartLotDone = "착수 완료";
    public const string StartLotUnresolved = "착수 결과 미확인";
    public const string StartLotLockedNote = "착수 결과를 확인하지 못해 운전 시작이 잠겨 있습니다. 가짜 라인 시험 전용. 실제 연동 때 R1 복구 신호로 잠금 해제(후속).";
    public const string StartLotNotReady = "라인 컨트롤러 착수 기능 준비 전";
    /// <summary>Line:R1StateV2 켬: R1 startLotAllowed를 못 받음(누락·R1 끊김·재접속 뒤 새 상태 전) → [착수] 잠금.</summary>
    public const string StartLotGateUnknown = "착수 가능 여부 미확인";
    /// <summary>Line:R1StateV2 켬: R1 startLotAllowed:false → [착수] 잠금 + 사유.</summary>
    public static string StartLotBlocked(string? reason) => Prefixed("착수 보류", reason);
    /// <summary>W2: 진행 중 로트가 있고 다음 로트 예약이 없음 — 보류 아님.</summary>
    public const string LotInProgressNoNext = "현재 로트 진행 중 · 다음 로트 예약 없음";
    /// <summary>
    /// W20: 진행 중 로트도 예약도 없음 — "착수 보류"(노랑) 대신 할 일을 먼저. R1 사유가 있으면 뒤에 붙임
    /// (12-01 11:15 실물: lot "" · nextLot null · "기존 원판을 모두 처리하고 벨트가 멈춘 뒤 착수하세요.").
    /// </summary>
    public const string NextLotNeeded = "다음 로트 예약 필요 · MES 웹에서 다음 로트를 예약";
    public static string NextLotNeededWith(string? reason)
        => string.IsNullOrWhiteSpace(reason) || reason.Contains("예약") ? NextLotNeeded   // 예약 안내는 같은 말이라 붙이지 않음
            : $"{NextLotNeeded} (라인 컨트롤러: {reason.Trim()})";
    /// <summary>W2: [착수] 아래 한 줄 — 무엇을 하는 버튼인지.</summary>
    public static string StartLotHint(string? nextLot)
        => LineStateInfo.LotOrNull(nextLot) is { } n ? $"MES 예약 로트 {n} 를 장비에 적용" : "MES 예약 로트 없음 · MES 웹에서 다음 로트를 예약";

    public static Tone ToneOf(RunState s) => s switch
    {
        RunState.Running => Tone.Ok,
        RunState.Alarm or RunState.EStop => Tone.Alarm,
        _ => Tone.Neutral,
    };

    public static string Of(ControlMode m) => m switch
    {
        ControlMode.Auto => "자동",
        ControlMode.Manual => "수동",
        _ => m.ToString(),
    };

    public static string CommandLabel(string cmd) => cmd switch
    {
        Cmds.Run => "운전",
        Cmds.Pause => "일시정지",
        Cmds.Drain => DrainLabel,
        Cmds.AlarmAck => "알람 확인",
        Cmds.DiscRemoved => "원판 뺌",
        Cmds.MagRefilled => "매거진 보충",
        Cmds.BinEmptied => "수거함 비움",
        Cmds.PalletReturned => "빈 팔레트 반납",
        Cmds.SetMode => "모드 변경",
        Cmds.Manual => "수동 조작",
        Cmds.StartLot => "착수",
        Cmds.ConfirmRestartRecovery => "복구 확인",
        Cmds.ConfirmAuxClampOpen => AuxClampLabel,
        _ => cmd,
    };

    // ---------- NG 고정부 열기 승인 (H-016-R7-1, R1 #114) ----------
    public const string AuxClampLabel = "고정부 열기";
    public const string AuxClampConfirmTitle = "고정부 열기 확인";
    /// <summary>요청.md "확인창" 문구 그대로.</summary>
    public const string AuxClampConfirmMessage =
        "[예]를 누르면 고정부 막대가 움직입니다. 막대 주변에 손이나 공구가 없고 원판이 걸려 있지 않은지 확인했습니까?";
    /// <summary>R7-26 (R1-35): 작업자 펜 확인 경로 확인창. 세 가지(플로터 정지·펜 대기 / 손·물건 없음 / 막대가 바로 움직임).</summary>
    public const string AuxClampPenConfirmTitle = "펜 대기 확인 · 고정부 열기";
    public const string AuxClampPenConfirmMessage =
        "자동으로 펜 위치를 확인할 수 없어 작업자 확인이 필요합니다. 아래를 모두 현장에서 확인했습니까?\n\n" +
        "□ 플로터가 멈췄고 펜이 올라가 대기 위치에 있다\n" +
        "□ 고정부 막대 주변에 손·물건이 없다\n" +
        "□ [예]를 누르면 고정부 막대가 바로 움직입니다";
    public const string AuxClampSentText = "고정부 열기 요청 보냄 · 접수 대기";
    public const string AuxClampCheckingText = "고정부 열기 확인 중";
    public const string AuxClampQueryingText = "고정부 열기 결과 조회 중";
    public const string AuxClampDoneText = "고정부 열기 완료 · 알람 해제와 운전 가능 여부는 라인 상태로 확인 → 운전은 [운전]을 따로";
    public const string AuxClampUnconfirmedText = "고정부 열기 결과 미확인";
    /// <summary>확인창을 연 뒤 연결·알람이 한 번이라도 바뀜 → [예] 무효 (#116 점검 ②).</summary>
    public const string AuxClampChangedText = "고정부 열기 · 보내지 않음: 확인창을 연 뒤 상태가 바뀌어 다시 확인해 주세요";
    public static string AuxClampRejected(string? reason) => $"고정부 열기 거부: {(string.IsNullOrWhiteSpace(reason) ? "이유 없음" : reason.Trim())}";
    /// <summary>결과 미확인 뒤 할 일 — 승인 명령은 다시 보내지 않음.</summary>
    public static string AuxClampUnconfirmed(string? why)
        => $"{AuxClampUnconfirmedText} · 고정부·알람을 현장에서 확인 (자동으로 다시 보내지 않음){(string.IsNullOrWhiteSpace(why) ? "" : $" — {why}")}";

    /// <summary>
    /// 알람 해제에 남은 조건(clearBlockReasons) 한 줄. #114 고정부 경로 코드만 현장 말로 바꾸고, 모르는 코드는 R1 문구 그대로.
    /// </summary>
    public static string ClearBlockText(string code, string reason) => code switch
    {
        AuxClampCodes.OpenRequired => "막대 주변(손·공구·걸린 원판)을 확인한 뒤 운전 화면 [복구 확인]에서 고정부 열기 승인",
        AuxClampCodes.RecoveryPending => "고정부 여는 중 · 결과 확인 대기 (승인 잠금)",
        "AUX_CLAMP_STATE_UNCONFIRMED" => "고정부 위치 응답 없음 · 공급 장치(UNO) USB 연결 확인",
        "AUX_CLAMP_MOTION_UNCONFIRMED" => "이전 고정부 동작이 멈췄는지 확인",
        "PEN_NOT_PARKED" => "플로터 펜이 올라가 대기 위치에 있는지 확인",
        "CAM2_NOT_READY" => "CAM2 마킹 장치 준비 안 됨 · CAM2 프로그램 확인",
        _ => reason,
    };

    public static string Of(AlarmLevel l) => l switch
    {
        AlarmLevel.Alarm => "■ 알람",
        AlarmLevel.Warn => "▲ 경고",
        _ => l.ToString(),
    };

    /// <summary>
    /// R7-24: 알람이 없는데 칸이 빨강(■)일 때 할 일 한 줄 = 최신 운전 보류 사유 → 마지막 거부 사유 → 상태 응답 확인.
    /// 알람이 있으면 null (기존 "알람 화면에서 …" 안내).
    /// </summary>
    public static string? NoAlarmDownText(bool hasAlarm, bool? runHold, string? runHoldReason, string? lastReject)
    {
        if (hasAlarm) return null;
        if (runHold == true && !string.IsNullOrWhiteSpace(runHoldReason)) return "알람 없음 · 운전 보류: " + runHoldReason;
        if (!string.IsNullOrWhiteSpace(lastReject)) return "알람 없음 · 최근 " + lastReject;
        return "알람 없음 · 이 장비의 상태 응답·전원·연결을 확인";
    }
}
