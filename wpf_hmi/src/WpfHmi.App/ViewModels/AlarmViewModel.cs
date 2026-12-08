using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Options;
using WpfHmi.App.Infrastructure;
using WpfHmi.Core.Options;
using WpfHmi.Core.Mes;
using WpfHmi.Core.Models;
using WpfHmi.Core.Sources;
using WpfHmi.Core.Store;

namespace WpfHmi.App.ViewModels;

/// <summary>
/// 지금 걸린 알람·경고 카드 하나: 내용 · 조치 · [조치 신호] · [원판 뺌] · [확인] · 결과.
/// ■ 알람은 한 건, ▲ 경고는 같은 종류 묶음(AlarmGroup).
/// </summary>
public sealed partial class AlarmCardViewModel : ObservableObject
{
    private readonly CommandService _commands;
    private readonly IDialogService _dialog;
    private readonly AlarmInfo _info;

    public AlarmCardViewModel(AlarmGroup group, CommandService commands, IDialogService dialog)
    {
        Group = group;
        _commands = commands;
        _dialog = dialog;
        _info = AlarmCatalog.Get(group.Latest.Code);
    }

    public AlarmGroup Group { get; private set; }
    public string Key => Group.Key;
    public ActiveAlarm Alarm => Group.Latest;
    public string AlarmId => Alarm.AlarmId;
    public int Count => Group.Count;
    public bool IsGrouped => Count > 1;
    public string LevelText => DisplayText.Of(Alarm.Level);

    /// <summary>
    /// R7-25: 지금 R1이 보낸 활성 알람 목록 (AlarmViewModel이 넣어 줌). 송신 직전에 이 카드의 알람 번호가 아직 있는지 대조한다.
    /// null이면 대조하지 않음(시험용).
    /// </summary>
    public Func<IEnumerable<ActiveAlarm>>? CurrentAlarms { get; init; }

    /// <summary>R7-25: 그 알람 번호가 지금도 활성인가.</summary>
    private bool StillActive(string alarmId) =>
        CurrentAlarms is null || CurrentAlarms().Any(x => x.AlarmId == alarmId);

    /// <summary>R7-25·R7-21: 송신하지 않고 멈춘 이유 한 줄 (알람이 바뀜 등). 비면 숨김.</summary>
    [ObservableProperty] private string _staleText = "";
    public const string AlarmChangedText = "알람이 바뀌었습니다 — 보내지 않음. 새 알람 카드에서 다시 확인하세요";

    private bool StopIfChanged(string alarmId)
    {
        if (StillActive(alarmId)) return false;
        StaleText = AlarmChangedText;
        return true;
    }

    /// <summary>Line:R1StateV2일 때만 line/alarm의 acknowledged를 보여 줌 (A단계).</summary>
    public bool ShowAcknowledged { get; init; }

    /// <summary>
    /// line/alarm을 끊긴 뒤 다시 받음 (LineStore.AlarmsKnown). R1 끊김·MQTT 끊김 동안은 false → [확인됨]을 숨김 (Codex 점검 ④).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAcknowledged), nameof(LinkLockText), nameof(HasLinkLock))]
    private bool _alarmsKnown;

    /// <summary>
    /// 라인 컨트롤러(R1) 연결 확인 = line/link R1 줄 connected:true (LineStore.LineControllerOnline == true). 화면(AlarmViewModel)이 넣어 줌.
    /// #106 Codex 점검: 재접속 때 유지된 line/alarm이 line/link보다 먼저 오면 AlarmsKnown만으로는 버튼이 잠깐 켜졌음 → 둘 다 필요.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LinkLockText), nameof(HasLinkLock))]
    private bool _r1Linked;

    /// <summary>R7-12: 명령을 보내도 됨 = 이번 연결에서 알람 목록을 받음 + R1 연결 확인. 아니면 모든 버튼·후속 전송 잠금.</summary>
    public bool CommandsOpen => AlarmsKnown && R1Linked;

    // ---------- R7-12 ① R1·MQTT 끊김 동안 버튼 잠금 ----------
    // 알람 목록을 (다시) 받기 전(AlarmsKnown false = MQTT 끊김·R1 끊김·재접속 뒤 line/alarm 전)에는 [확인]·[조치 신호]·[원판 뺌]·
    // [현장 조치 완료]를 잠근다 — 눌러도 R1에 닿지 않아 "응답 없음"으로 끝나 작업자가 헷갈렸음 (#77 점검).

    /// <summary>R1 끊김 동안 버튼 아래 한 줄. 연결돼 있으면 빈 문자열.</summary>
    public string LinkLockText => CommandsOpen ? "" : LinkLockMessage;
    public bool HasLinkLock => !CommandsOpen;
    public const string LinkLockMessage = "라인 컨트롤러(R1) 연결 확인 전 — 다시 연결돼 알람 목록을 받으면 누를 수 있음";

    partial void OnR1LinkedChanged(bool value) => OnAlarmsKnownChanged(AlarmsKnown);

    partial void OnAlarmsKnownChanged(bool value)
    {
        AckCommand.NotifyCanExecuteChanged();
        FixSignalCommand.NotifyCanExecuteChanged();
        DiscRemovedCommand.NotifyCanExecuteChanged();
        FieldFixDoneCommand.NotifyCanExecuteChanged();
        _linkEpoch++;                                // R7-21·R7-25: 열려 있는 확인창은 무효
        if (!CommandsOpen) _retractSentKey = null;   // R7-21: 연결이 바뀌면 후퇴는 다시 승인
        PusherRetractCommand.NotifyCanExecuteChanged();
    }

    /// <summary>[확인됨] — 작업자가 확인했지만 원인이 남아 R1이 목록에 둔 알람 (R1-04). 묶음이면 모두 확인됐을 때.</summary>
    public bool IsAcknowledged => ShowAcknowledged && AlarmsKnown && Group.Items.All(a => a.Acknowledged);
    public Tone Tone => Alarm.Level == AlarmLevel.Alarm ? Tone.Alarm : Tone.Warn;
    public string Time => $"{Alarm.Ts:HH:mm:ss}";

    /// <summary>묶인 경고면 "처음 10:16:20부터 47번".</summary>
    public string GroupText => IsGrouped ? $"처음 {Group.First.Ts:HH:mm:ss}부터 {Count}번 · 최근 것을 보여 줌" : "";

    /// <summary>걸린 지 얼마나 됐나 (예: "2분 12초째", 묶음이면 처음부터). 1초마다 UpdateElapsed로 갱신.</summary>
    [ObservableProperty] private string _elapsed = "";

    public void UpdateElapsed(DateTime now) => Elapsed = FormatElapsed(now - Group.First.Ts);

    public static string FormatElapsed(TimeSpan t)
    {
        if (t < TimeSpan.FromSeconds(1)) return "방금";
        if (t.TotalMinutes < 1) return $"{t.Seconds}초째";
        if (t.TotalHours < 1) return $"{t.Minutes}분 {t.Seconds:00}초째";
        return $"{(int)t.TotalHours}시간 {t.Minutes:00}분째";
    }

    public string Title => Alarm.Title + (IsGrouped ? $" ×{Count}" : Alarm.Disc is int n ? $" — 원판 #{n:00}" : "");
    public string Detail => Alarm.Detail;
    public string Fix => string.IsNullOrWhiteSpace(Alarm.Fix) ? _info.Fix : Alarm.Fix;

    /// <summary>조치에 쓰는 작업자 신호 (예: 수거함 비움). 없으면 버튼 숨김.</summary>
    public bool HasFixSignal => _info.FixSignal is not null;
    public string FixSignalLabel => _info.FixSignal is { } s ? DisplayText.CommandLabel(s) : "";

    /// <summary>
    /// [원판 뺌] 보임 (W24·R7-15): 원판이 걸린 ■ 알람 한 건 = 원판 번호나 처리 건(cycleId)이 있음.
    /// 화면설계용 임시 코드(받침 도착 실패 등)만이 아니라 R1 실제 코드(R1_FAULT·R4_PICK_FAILED·R4_UNHEALTHY·COMM_LOST …)도.
    /// R2 FEED 실패는 [현장 조치 완료]가 원판 제거까지 하므로 뺌. ▲ 경고는 원판 정리 대상이 아님.
    /// </summary>
    public bool HasDiscRemoved => !IsGrouped && Alarm.Level == AlarmLevel.Alarm && Alarm.Code != FeedFaultCode
                                  && (Alarm.Disc is not null || !string.IsNullOrWhiteSpace(Alarm.CycleId));
    public string DiscRemovedLabel => Alarm.Disc is int n ? $"#{n:00} 원판 뺌" : "원판 뺌";

    // ---------- 원판 뺌 잠금 (W18·R7-14: DONE 뒤 잠금·"제거 확인됨", 맵 탭과 같은 cycleId면 같이 잠금) ----------

    /// <summary>원판 뺌 진행·결과를 맵 탭과 같이 기억하는 곳 (CommandService.DiscRemovals).</summary>
    public DiscRemovals Removals => _commands.DiscRemovals;

    /// <summary>기억 키: cycleId가 있으면 처리 건(맵 탭과 공유), 없으면 이 알람 번호.</summary>
    private string RemoveKey => DiscRemovals.Key(Alarm.CycleId, "alarm:" + Alarm.AlarmId);

    /// <summary>이 원판의 원판 뺌이 DONE → 버튼 잠금, 결과 줄 대신 "제거 확인됨" 고정.</summary>
    public bool DiscRemovedDone => HasDiscRemoved && Removals.IsRemoved(RemoveKey);
    public const string DiscRemovedDoneText = WaferViewModel.RemovedText;

    private bool CanDiscRemoved() => CommandsOpen && RemoveEligible && !ClampRemovalLocked && Removals.BlockReason is null;
    private bool RemoveEligible => HasDiscRemoved && !Removals.IsRemoved(RemoveKey) && !Removals.IsBusy(RemoveKey);

    /// <summary>W23 (R7-17): [원판 뺌]을 누를 수 없는 이유 한 줄 (R1이 보낸 로봇·벨트·공급기 상태 기준). 막지 않으면 빈 문자열.</summary>
    public string DiscRemovedBlockedText => !RemoveEligible ? ""
        : ClampRemovalLocked ? WaferViewModel.BlockedPrefix + ClampRemovalLockText
        : Removals.BlockReason is { } r ? WaferViewModel.BlockedPrefix + r : "";

    // ---------- R7-26 (R1-35) 작업자 펜 확인 경로의 [원판 뺌] 잠금 ----------
    // R1 IntegratedAuxClamp.ReadClampRecoveryBlock: 자동 펜 확인 불가 → AUX_CLAMP_PEN_CONFIRM_REQUIRED → 작업자 확인으로 열린 뒤
    // AUX_CLAMP_REMOVAL_REQUIRED. 이 경로는 열기 승인 전(PEN_CONFIRM_REQUIRED가 떠 있음)과, 펜 승인을 보낸 뒤
    // REMOVAL_REQUIRED를 받기 전(중간에 OPEN_REQUIRED·RECOVERY_PENDING·조건 없음이 와도) [원판 뺌]을 잠근다.
    // 기준은 "펜 승인을 보낸 기록"(CommandService.ClampPenApprovals) — #145 리뷰: 마지막으로 본 조건은 덮어써져 잠금이 풀렸음.
    // 자동 펜 확인 경로(OPEN_REQUIRED → 열림 → 조건 없음)는 기존대로 잠그지 않음.

    private ClampPenApprovals PenApprovals => _commands.ClampPenApprovals;

    public const string ClampRemovalLockText = "작업자 펜 확인 경로 — [복구 확인]으로 고정부를 연 뒤 R1이 원판 제거를 요청하면 누를 수 있음";

    private bool IsClampAlarm => Alarm.Code == AuxClampCodes.Unconfirmed;
    private bool HasReason(string code) => Alarm.ClearBlockReasons?.Any(r => r.Code == code) == true;

    /// <summary>R1이 고정부 열림 뒤 원판 제거를 요청함 (작업자 펜 확인 경로).</summary>
    private bool ClampRemovalRequired => IsClampAlarm && HasReason(AuxClampCodes.RemovalRequired);

    /// <summary>작업자 펜 확인 경로인데 아직 REMOVAL_REQUIRED를 받지 않음 → [원판 뺌] 잠금.</summary>
    public bool ClampRemovalLocked => IsClampAlarm && !HasReason(AuxClampCodes.RemovalRequired)
        && (HasReason(AuxClampCodes.PenConfirmRequired)
            || PenApprovals.IsPenApproved(Alarm.AlarmId, Alarm.CycleId));
    public bool HasDiscRemovedBlocked => DiscRemovedBlockedText.Length > 0;

    /// <summary>맵 탭에서 같은 처리 건을 보내거나 끝났을 때 (AlarmViewModel이 부름).</summary>
    internal void NotifyRemoval()
    {
        OnPropertyChanged(nameof(DiscRemovedDone));
        OnPropertyChanged(nameof(ShowResult));
        OnPropertyChanged(nameof(DiscRemovedBlockedText));
        OnPropertyChanged(nameof(HasDiscRemovedBlocked));
        OnPropertyChanged(nameof(PusherRetractBlockedText));
        OnPropertyChanged(nameof(HasPusherRetractBlocked));
        DiscRemovedCommand.NotifyCanExecuteChanged();
        PusherRetractCommand.NotifyCanExecuteChanged();
    }

    /// <summary>이 카드에서 마지막으로 보낸 명령 (거부 이유 표시).</summary>
    [ObservableProperty] private SentCommand? _result;

    // ---------- [확인] 중복 전송 막기 (11-28 현장: 같은 알람 ALARM_ACK 9번) ----------

    /// <summary>ALARM_ACK가 DONE으로 끝난 알람 번호. 화면(AlarmViewModel)이 같이 들고 있어 카드가 새로 만들어져도 유지.</summary>
    public ISet<string> AckedIds { get; init; } = new HashSet<string>();

    /// <summary>이 화면이 보낸 ALARM_ACK가 DONE이 된 시각 (알람 번호 → 시각). R1이 다른 곳에서 확인했으면 없음.</summary>
    public IDictionary<string, DateTime> AckedAt { get; init; } = new Dictionary<string, DateTime>();

    // ---------- 3단계 표시 (W5, 11-28: [확인] 9~12회 반복 — 눌러도 변화 없어 보임) ----------
    // ① 새 알람(미확인) → ② 확인됨(시각 · 원인 남음 · 할 일) → ③ 해제(R1이 목록에서 뺌 → 카드가 사라지고 이력에 해제 시각)

    /// <summary>1 = 새 알람(미확인), 2 = 확인됨·원인 남음. 해제되면 카드 자체가 없어짐.</summary>
    public int Stage => AckDone ? 2 : 1;

    public string StageText => AckDone
        ? $"② 확인됨{(AckedAtText is { } t ? " " + t : "")} · 원인 남음 — 할 일: {Fix} → 원인이 풀리면 라인 컨트롤러가 ③ 해제"
        : AckPending ? "① 새 알람 · 확인 보내는 중" : "① 새 알람 · 미확인 — 원인을 보고 [확인]";
    public Tone StageTone => AckDone ? Tone.Ok : Tone;

    private string? AckedAtText => Group.Items.Select(a => AckedAt.TryGetValue(a.AlarmId, out var t) ? t : (DateTime?)null).Max() is DateTime at
        ? $"{at:HH:mm:ss}" : null;

    /// <summary>
    /// 남은 조건 (R1 clearBlockReasons의 reason). 이 화면의 확인 DONE 뒤에는 "알람 확인" 조건은 R1이 다시 보내기 전이라도 뺌.
    /// 비면 숨김 (필드 생략 = 기존 조치 안내만).
    /// </summary>
    public IReadOnlyList<string> RemainingReasons => (Alarm.ClearBlockReasons ?? [])
        .Where(r => !(AckDone && r.Code == AlarmAckRequiredCode)).Select(r => DisplayText.ClearBlockText(r.Code, r.Reason)).ToList();
    public bool HasRemaining => RemainingReasons.Count > 0;
    public const string AlarmAckRequiredCode = "ALARM_ACK_REQUIRED";

    private int _ackPending;

    /// <summary>확인됨 = R1 acknowledged 또는 이 화면이 보낸 ALARM_ACK DONE (묶음이면 모두).</summary>
    public bool AckDone => Group.Items.All(a => a.Acknowledged || AckedIds.Contains(a.AlarmId));
    public bool AckPending => _ackPending > 0;
    public string AckButtonText => AckDone ? "확인됨 · 원인 처리 대기" : AckPending ? "확인 보내는 중" : "확인";
    private bool CanAck() => CommandsOpen && !AckDone && !AckPending && ToAck().Any();

    /// <summary>
    /// 확인을 보낼 알람: 아직 확인 안 됨 + alarmId가 있음. 빈 alarmId는 R1이 어느 알람인지 알 수 없어 ALARM_ACK를 보내지 않고 건너뜀 (#87 점검).
    /// </summary>
    private IEnumerable<ActiveAlarm> ToAck()
        => Group.Items.Where(a => !a.Acknowledged && !AckedIds.Contains(a.AlarmId) && !string.IsNullOrWhiteSpace(a.AlarmId));

    /// <summary>[확인]: 묶음이면 묶인 것 모두 ALARM_ACK (알람 번호마다 하나씩 — 라인 약속은 그대로). 확인 대기 중·확인됨이면 잠금.</summary>
    [RelayCommand(CanExecute = nameof(CanAck))]
    private void Ack() => SendAcks(showResult: true);

    /// <summary>아직 확인 안 된 것마다 ALARM_ACK. showResult=false면 결과 줄은 조치 명령 결과를 그대로 둠 (조치 버튼과 같이 보낼 때).</summary>
    private void SendAcks(bool showResult)
    {
        if (!CanAck()) return;
        foreach (var a in ToAck().ToList())
        {
            if (StopIfChanged(a.AlarmId)) continue;   // R7-25: 송신 직전 현재 알람 번호 대조
            var sent = _commands.Send(Cmds.AlarmAck, new Dictionary<string, string> { ["alarmId"] = a.AlarmId },
                IsGrouped ? $"경고 {Count}건 확인" : null);
            if (showResult) Result = sent;
            TrackAck(sent, a.AlarmId);
        }
    }

    /// <summary>
    /// ALARM_ACK 하나를 지켜봄: 끝날 때까지 [확인] 잠금, DONE이면 확인됨으로 기억.
    /// R7-12 ②: 응답 없음·결과 미확인으로 먼저 끝난 뒤 같은 번호의 DONE이 늦게 와도(늦은 ACK·결과 조회 답) 확인됨으로 기억.
    /// </summary>
    private void TrackAck(SentCommand sent, string alarmId)
    {
        _ackPending++;
        var released = false;
        sent.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not (nameof(SentCommand.IsFinal) or nameof(SentCommand.Done))) return;
            var changed = false;
            if (!released && sent.IsFinal) { released = true; _ackPending--; changed = true; }
            if (sent.Done && AckedIds.Add(alarmId)) { AckedAt[alarmId] = DateTime.Now; changed = true; }
            if (changed) NotifyAck();
        };
        NotifyAck();
    }

    private void NotifyAck()
    {
        OnPropertyChanged(nameof(AckDone));
        OnPropertyChanged(nameof(AckPending));
        OnPropertyChanged(nameof(AckButtonText));
        OnPropertyChanged(nameof(Stage));
        OnPropertyChanged(nameof(StageText));
        OnPropertyChanged(nameof(StageTone));
        OnPropertyChanged(nameof(RemainingReasons));
        OnPropertyChanged(nameof(HasRemaining));
        AckCommand.NotifyCanExecuteChanged();
        FieldFixDoneCommand.NotifyCanExecuteChanged();
    }

    /// <summary>조치 신호. 조치 버튼을 누르면 확인도 같이 기록 (W5) — 결과 줄은 조치 결과.</summary>
    [RelayCommand(CanExecute = nameof(CanFixSignal))]
    private void FixSignal()
    {
        if (!CanFixSignal() || _info.FixSignal is not { } s) return;
        Result = _commands.Send(s);
        SendAcks(showResult: false);
    }

    private bool CanFixSignal() => CommandsOpen;

    /// <summary>[원판 뺌]: 확인창(맵 탭과 같은 2항목) → DISC_REMOVED. cycleId가 있으면 cycleId로, 없을 때만 disc (W18).</summary>
    [RelayCommand(CanExecute = nameof(CanDiscRemoved))]
    private void DiscRemoved()
    {
        if (!CanDiscRemoved()) return;
        var alarm = Alarm;
        var epoch = _linkEpoch;
        var clampAlarm = IsClampAlarm;
        var clampRemoval = ClampRemovalRequired;
        if (DiscRemovals.Args(alarm.CycleId, alarm.Disc) is not { } args) return;
        args = WithAlarmId(args, alarm.AlarmId);
        var who = alarm.Disc is int n ? $"#{n:00} 원판" : "원판";
        if (alarm.CycleId is { Length: > 0 } c) who += $" (처리 {WaferViewModel.Short(c)})";
        if (!_dialog.Confirm("원판 뺌 신호", who + "\n\n" + WaferViewModel.RemoveConfirmText)) return;
        if (StopIfChanged(alarm.AlarmId)) return;   // R7-25: 창이 열린 동안 알람이 바뀌었으면 보내지 않음
        // R7-26: 고정부 알람은 창을 연 경로와 상관없이 [예] 직전에 알람 ID·cycleId·연결·지금 누를 수 있는지(펜 승인 잠금 포함) 재대조.
        // 제거 요청(REMOVAL_REQUIRED)에서 연 창이면 그 조건이 그대로인지도 본다.
        if (clampAlarm && (!SameApproval(alarm, epoch) || !CanDiscRemoved() || clampRemoval && !ClampRemovalRequired))
        { StaleText = AlarmChangedText; return; }
        var key = RemoveKey;
        Result = _commands.Send(Cmds.DiscRemoved, args);
        Removals.Track(key, Result);   // Changed → AlarmViewModel → NotifyRemoval
        SendAcks(showResult: false);   // 조치 버튼 = 확인도 같이 기록 (W5)
    }

    // ---------- R2 FEED 실패 뒤 현장 조치 완료 (11-28 현장 시험) ----------
    // R1(IntegratedOperatorService): ALARM_ACK(alarmId) + DISC_REMOVED(cycleId 또는 disc)로 미완료 건이 닫히고
    // 장비 정지·준비가 확인되면 R1이 알람을 스스로 풂(TryClearOperatorAlarm) → IDLE. 운전 시작은 따로 RUN.
    public const string FeedFaultCode = "R2_FEED_FAULT";

    /// <summary>[현장 조치 완료] 보임 = R2 FEED 실패 알람 한 건.</summary>
    public bool HasFieldFixDone => Alarm.Code == FeedFaultCode && !IsGrouped;

    public const string FieldFixDoneText = "원판 제거 확인됨 · 알람은 R1이 남은 조건을 확인하면 자동 해제";
    public const string FeedLockNote = "R2 공급 실패 잠금이 남아 있음 — 지금은 R1 재시작(UNO 재시작) 뒤 [복구 확인]으로 해제 (H-007에서 개선 예정)";

    /// <summary>ALARM_ACK·DISC_REMOVED가 모두 DONE인 알람 번호 (화면이 같이 들고 있어 카드가 새로 만들어져도 유지).</summary>
    public ISet<string> FieldFixCompletedIds { get; init; } = new HashSet<string>();

    private bool _fieldFixBusy;

    /// <summary>이 알람은 현장 조치 완료가 끝남 → 버튼 잠금, 결과 줄 고정, 다시 보내지 않음 (11-28: 지운 뒤 또 눌러 거부 문구가 성공을 덮음).</summary>
    public bool FieldFixCompleted => FieldFixCompletedIds.Contains(Alarm.AlarmId);

    /// <summary>카드 결과 줄: 현장 조치 완료가 끝났으면 고정 문구 대신 이 줄을 보이고 일반 결과 줄은 숨김.</summary>
    public bool ShowResult => Result is not null && !FieldFixCompleted && !DiscRemovedDone;

    private bool CanFieldFixDone() => CommandsOpen && HasFieldFixDone && !_fieldFixBusy && !FieldFixCompleted && !AckPending;

    /// <summary>공급 칸(line/equip/feeder) — 공급 실패 잠금 안내용. AlarmViewModel이 넣어 줌.</summary>
    public EquipItem? Feeder
    {
        get => _feeder;
        init
        {
            _feeder = value;
            if (value is not null) value.PropertyChanged += (_, _) => OnPropertyChanged(nameof(ShowFeedLockNote));
        }
    }
    private readonly EquipItem? _feeder;

    /// <summary>FEED 실패 알람이 남아 있고 공급 칸이 "공급 오류"(R1: R2 fault) → 안내 한 줄. WPF로는 못 푸는 잠금.</summary>
    public bool ShowFeedLockNote => Alarm.Code == FeedFaultCode && _feeder is { Received: true, State: EquipState.Down } f
                                    && f.Status.Contains("공급 오류");

    /// <summary>확인창 예 → ALARM_ACK(이미 확인됐으면 생략) → DISC_REMOVED. 거부면 거기서 멈추고 reason을 그대로 표시.</summary>
    [RelayCommand(CanExecute = nameof(CanFieldFixDone))]
    private void FieldFixDone()
    {
        if (!CanFieldFixDone()) return;
        // R7-25: 확인창을 열기 전에 승인 대상(알람·처리 건·연결)을 고정하고 송신 직전마다 대조한다.
        var alarm = Alarm;
        var epoch = _linkEpoch;
        if (!_dialog.Confirm("현장 조치 완료", "원인을 고치고 원판을 치웠습니까?")) return;
        if (!SameApproval(alarm, epoch)) { StaleText = AlarmChangedText; return; }
        var removeArgs = DiscRemovals.Args(alarm.CycleId, alarm.Disc) is { } found ? WithAlarmId(found, alarm.AlarmId) : null;
        var removeKey = RemoveKey;
        SetFieldFixBusy(true);
        // 확인됨이거나 alarmId가 비면 ALARM_ACK 없이 원판 제거만 (빈 번호로 확인을 보내지 않음, #87 점검)
        if (AckDone || string.IsNullOrWhiteSpace(alarm.AlarmId)) { SendRemoval(alarm, epoch, removeArgs, removeKey); return; }

        var ack = _commands.Send(Cmds.AlarmAck, new Dictionary<string, string> { ["alarmId"] = alarm.AlarmId });
        Result = ack;
        TrackAck(ack, alarm.AlarmId);
        var handled = false;
        ack.PropertyChanged += (_, e) =>
        {
            if (handled || e.PropertyName != nameof(SentCommand.IsFinal) || !ack.IsFinal) return;
            handled = true;
            // #106 Codex 점검: 확인의 DONE(재연결 조회 답 포함)이 카드가 잠긴 동안 오면 원판 제거를 보내지 않음 — 풀린 뒤 다시 누르면 제거만 보냄
            if (ack.Done && CommandsOpen) SendRemoval(alarm, epoch, removeArgs, removeKey);
            else SetFieldFixBusy(false);
        };
    }

    /// <summary>R7-25: 처음 승인한 알람이 지금도 활성이고, 이 카드의 알람·처리 건과 연결이 그대로인가.</summary>
    private bool SameApproval(ActiveAlarm approved, long epoch) =>
        _linkEpoch == epoch && StillActive(approved.AlarmId) &&
        Alarm.AlarmId == approved.AlarmId && Alarm.CycleId == approved.CycleId;

    private void SendRemoval(ActiveAlarm approved, long epoch, Dictionary<string, string>? removeArgs, string removeKey)
    {
        var alarmId = approved.AlarmId;
        if (removeArgs is null) { SetFieldFixBusy(false); return; }   // cycleId·원판 번호 모두 없음 → 알람 확인까지만
        if (Removals.IsRemoved(removeKey))
        {
            // #106 Codex 점검(역방향 중복): 맵 탭이 같은 처리 건을 먼저 지웠으면 DISC_REMOVED를 다시 보내지 않고 현장 조치 완료로 둠
            FieldFixCompletedIds.Add(alarmId);
            SetFieldFixBusy(false);
            return;
        }
        if (!CommandsOpen) { SetFieldFixBusy(false); return; }        // 잠긴 동안은 어떤 경로로도 보내지 않음
        // R7-25: ALARM_ACK 뒤 [원판 뺌]을 보낼 때도 처음 승인한 알람·처리 건이 그대로인지 다시 본다
        if (!SameApproval(approved, epoch)) { StaleText = AlarmChangedText; SetFieldFixBusy(false); return; }
        var remove = _commands.Send(Cmds.DiscRemoved, removeArgs, "현장 조치 완료 · 원판 제거");
        Result = remove;
        Removals.Track(removeKey, remove);   // 맵 탭도 같은 처리 건이면 잠금 (W18)
        var released = false;
        remove.PropertyChanged += (_, e) =>
        {
            // R7-12 ②: 응답 없음 뒤 늦게 온 DONE도 현장 조치 완료로 잠금
            if (e.PropertyName is not (nameof(SentCommand.IsFinal) or nameof(SentCommand.Done))) return;
            var changed = false;
            if (remove.Done) changed |= FieldFixCompletedIds.Add(alarmId);
            if (!released && remove.IsFinal) { released = true; changed = true; }
            if (changed) SetFieldFixBusy(false);
        };
    }

    /// <summary>R7-25: R1이 대조할 수 있게 원판 뺌에 승인한 알람 번호를 같이 보냄 (빈 번호는 보내지 않음).</summary>
    private static Dictionary<string, string> WithAlarmId(Dictionary<string, string> args, string alarmId)
    {
        var copy = new Dictionary<string, string>(args);
        if (!string.IsNullOrWhiteSpace(alarmId)) copy["alarmId"] = alarmId;
        return copy;
    }

    // ---------- R7-21 밀대 후퇴 승인 (R1 clearBlockReasons R2_PUSHER_RETRACT_REQUIRED) ----------
    public const string PusherRetractCode = "R2_PUSHER_RETRACT_REQUIRED";
    public const string PusherRetractConfirmText =
        "밀대를 한 번 후퇴시킵니다. 아래 셋을 모두 확인했습니까?\n\n" +
        "□ 해당 원판을 치웠다\n□ 손이 밀대 구역 밖에 있다\n□ 승인 직후 밀대가 움직인다는 것을 안다";

    /// <summary>연결(알람 수신·R1 연결)이 바뀔 때마다 +1. 확인창 전후·송신 직전에 대조한다.</summary>
    private long _linkEpoch;

    /// <summary>이번 연결에서 후퇴 승인을 보낸 알람|처리 건. 알람·처리 건이 바뀌거나 연결이 끊기면 다시 승인받는다.</summary>
    private string? _retractSentKey;
    private SentCommand? _retractCmd;

    private string RetractKey => Alarm.AlarmId + "|" + Alarm.CycleId;

    /// <summary>[밀대 후퇴 승인] 보임 = 최신 알람 한 건에 처리 건이 있고 R1이 후퇴 승인을 남은 조건으로 보냄.</summary>
    public bool HasPusherRetract => !IsGrouped && !string.IsNullOrWhiteSpace(Alarm.CycleId) && !string.IsNullOrWhiteSpace(Alarm.AlarmId)
                                    && Alarm.ClearBlockReasons?.Any(r => r.Code == PusherRetractCode) == true;

    private bool CanPusherRetract() => CommandsOpen && HasPusherRetract && _retractSentKey != RetractKey && !RetractTargetRemoved;

    /// <summary>
    /// R7-27 (12-07 V14): 후퇴 승인 대상 cycleId의 원판을 이미 [원판 뺌]으로 제거함(DONE) → R1이 "한 건으로 확인할 수 없습니다"로 거부하므로
    /// 보내지 않고 잠금 + 사유. R1 #147은 공급 고장 처리 건을 별도 필드로 싣지 않고 알람의 cycleId를 대상(정지 뒤 복구 알람은 공급 원판 cycleId)으로 씀.
    /// </summary>
    private bool RetractTargetRemoved => HasPusherRetract && Removals.IsRemoved(RemoveKey);

    public const string RetractRemovedText = "이 처리 건의 원판은 이미 제거됨 — 밀대 후퇴 대상이 아님. R1이 공급 고장 처리 건으로 알람을 다시 보내면 승인 (R7-27)";

    /// <summary>[밀대 후퇴 승인]을 누를 수 없는 이유 한 줄. 막지 않으면 빈 문자열.</summary>
    public string PusherRetractBlockedText => RetractTargetRemoved ? WaferViewModel.BlockedPrefix + RetractRemovedText : "";
    public bool HasPusherRetractBlocked => PusherRetractBlockedText.Length > 0;

    /// <summary>확인창(3항목) → DISC_REMOVED { cycleId, alarmId, allowPusherRetract:"true" } 한 번.</summary>
    [RelayCommand(CanExecute = nameof(CanPusherRetract))]
    private void PusherRetract()
    {
        if (!CanPusherRetract()) return;
        var alarm = Alarm;
        var key = RetractKey;
        var epoch = _linkEpoch;
        if (!_dialog.Confirm("밀대 후퇴 승인", PusherRetractConfirmText)) return;
        if (StopIfChanged(alarm.AlarmId) || RetractKey != key || _linkEpoch != epoch || !CanPusherRetract())
        { StaleText = AlarmChangedText; return; }
        _retractSentKey = key;
        var sent = _commands.Send(Cmds.DiscRemoved, new Dictionary<string, string>
        {
            ["cycleId"] = alarm.CycleId!, ["alarmId"] = alarm.AlarmId, ["allowPusherRetract"] = "true",
        }, "밀대 후퇴 승인 · 원판 제거");
        _retractCmd = sent;
        Result = sent;
        Removals.Track(RemoveKey, sent);
        // 거부·응답 없음이면 다시 누를 수 있게 (새 확인창·새 번호). 완료·처리 중이면 그대로 잠금.
        sent.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not (nameof(SentCommand.Failed) or nameof(SentCommand.Unconfirmed))) return;
            if (ReferenceEquals(_retractCmd, sent) && (sent.Failed || sent.Unconfirmed) && _retractSentKey == key) _retractSentKey = null;
            PusherRetractCommand.NotifyCanExecuteChanged();
        };
        PusherRetractCommand.NotifyCanExecuteChanged();
    }

    private void SetFieldFixBusy(bool busy)
    {
        _fieldFixBusy = busy;
        OnPropertyChanged(nameof(FieldFixCompleted));
        OnPropertyChanged(nameof(ShowResult));
        FieldFixDoneCommand.NotifyCanExecuteChanged();
    }

    partial void OnResultChanged(SentCommand? value) => OnPropertyChanged(nameof(ShowResult));

    internal void Update(AlarmGroup g)
    {
        if (g.Items.SequenceEqual(Group.Items)) return;
        Group = g;
        OnPropertyChanged(string.Empty);
        AckCommand.NotifyCanExecuteChanged();
        FieldFixDoneCommand.NotifyCanExecuteChanged();
        DiscRemovedCommand.NotifyCanExecuteChanged();
        PusherRetractCommand.NotifyCanExecuteChanged();
    }
}

/// <summary>알람 이력 한 줄.</summary>
public sealed record AlarmHistoryLine(AlarmHistoryRow Row)
{
    public string LevelText => DisplayText.Of(Row.Level);
    public Tone Tone => Row.Level == AlarmLevel.Alarm ? Tone.Alarm : Tone.Warn;
    public string Raised => $"{Row.RaisedAt:HH:mm:ss}";
    public string Content => string.IsNullOrWhiteSpace(Row.Detail) ? Row.Title : $"{Row.Title} — {Row.Detail}";
    public string Ack => Row.AckAt is { } t ? $"{t:HH:mm:ss}" : "-";
    public string Cleared => Row.ClearedAt is { } t ? $"{t:HH:mm:ss}" : "(걸려 있음)";
    public string Handler => Row.Handler;
    public string Memo => Row.Memo;
    public override string ToString() => $"{LevelText} {Raised} {Content}";
}

public enum HistoryRange { Today, LastHour }

/// <summary>③ 알람: 지금 걸린 알람·경고(조치·확인) + 알람 이력(MES).</summary>
public sealed partial class AlarmViewModel : PageViewModel
{
    private readonly LineStore _store;
    private readonly CommandService _commands;
    private readonly IDialogService _dialog;
    private readonly IMesClient _mes;
    private readonly IUiDispatcher _ui;
    private readonly WaferViewModel? _wafer;
    private bool _reloadQueued;

    public AlarmViewModel(LineStore store, CommandService commands, IDialogService dialog, IMesClient mes, IUiDispatcher ui,
        WaferViewModel? wafer = null, IOptions<LineOptions>? lineOptions = null) : base("알람")
    {
        _showAcknowledged = lineOptions?.Value.R1StateV2 == true;
        _store = store;
        _commands = commands;
        _dialog = dialog;
        _mes = mes;
        _ui = ui;
        _wafer = wafer;
        _store.AlarmsChanged += SyncCards;
        _store.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not (nameof(LineStore.AlarmsKnown) or nameof(LineStore.LineControllerOnline))) return;
            foreach (var c in Cards)
            {
                c.AlarmsKnown = _store.AlarmsKnown;
                c.R1Linked = _store.LineControllerOnline == true;
            }
        };
        _mes.Changed += QueueReload;
        // 원판 뺌 진행·결과가 바뀜 (이 화면 또는 맵 탭) → 카드 잠금·"제거 확인됨" 다시 계산 (W18·W24)
        _commands.DiscRemovals.Changed += () => _ui.Post(() => { foreach (var c in Cards) c.NotifyRemoval(); });
        // R7-26: 펜 승인 기록이 바뀜 (운전 화면에서 보냄·연결 변경) → [원판 뺌] 잠금 다시 계산
        _commands.ClampPenApprovals.Changed += () => _ui.Post(() => { foreach (var c in Cards) c.NotifyRemoval(); });
        SyncCards();
        _clock = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clock.Tick += (_, _) => Tick(DateTime.Now);
        _clock.Start();
    }

    private readonly System.Windows.Threading.DispatcherTimer _clock;
    private readonly bool _showAcknowledged;

    /// <summary>카드의 "○분째"를 갱신 (테스트에서는 시각을 넣어 직접 부름).</summary>
    public void Tick(DateTime now)
    {
        foreach (var c in Cards) c.UpdateElapsed(now);
    }

    // ---------- 지금 걸린 것 ----------
    /// <summary>W4: 라인 컨트롤러 ●가 아님 → 카드는 유지 발행된 예전 알람일 수 있음. 흐리게 + "R1 미연결 · 이전 기록" (공통 틀이 넣어 줌).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CardsOpacity))]
    private bool _r1Offline;
    public double CardsOpacity => R1Offline ? OfflineAlarmOpacity : 1.0;

    /// <summary>R1 미연결 때 알람 카드·요약 흐림 (#87 점검: 0.45는 제목·내용이 안 읽혀 0.75).</summary>
    public const double OfflineAlarmOpacity = 0.75;

    public ObservableCollection<AlarmCardViewModel> Cards { get; } = [];
    public bool HasNoActive => Cards.Count == 0;

    /// <summary>알람 확인 DONE · 현장 조치 완료 DONE 알람 번호 (카드가 다시 만들어져도 중복 전송 안 함).</summary>
    private readonly HashSet<string> _ackedIds = [];
    private readonly Dictionary<string, DateTime> _ackedAt = [];
    private readonly HashSet<string> _fieldFixCompletedIds = [];

    /// <summary>활성 목록이 바뀌어도 같은 알람·같은 경고 묶음의 카드(와 그 결과 줄)는 그대로 둔다.</summary>
    private void SyncCards()
    {
        var byKey = Cards.ToDictionary(c => c.Key);
        var next = new List<AlarmCardViewModel>();
        foreach (var g in AlarmGroup.Make(_store.ActiveAlarms))
        {
            if (byKey.TryGetValue(g.Key, out var card)) card.Update(g);
            else
            {
                card = new AlarmCardViewModel(g, _commands, _dialog)
                {
                    CurrentAlarms = () => _store.ActiveAlarms,
                    ShowAcknowledged = _showAcknowledged, AckedIds = _ackedIds, AckedAt = _ackedAt, FieldFixCompletedIds = _fieldFixCompletedIds,
                    Feeder = _store.Equip.TryGetValue("feeder", out var feeder) ? feeder : null,
                };
                card.UpdateElapsed(DateTime.Now);
            }
            card.AlarmsKnown = _store.AlarmsKnown;
            card.R1Linked = _store.LineControllerOnline == true;
            next.Add(card);
        }
        if (next.SequenceEqual(Cards)) return;
        Cards.Clear();
        foreach (var c in next) Cards.Add(c);
        OnPropertyChanged(nameof(HasNoActive));
    }

    [RelayCommand]
    private async Task ShowDisc(AlarmCardViewModel card)
    {
        if (_wafer is not null && card.Alarm.Disc is int n) await _wafer.ShowDiscAsync(n);
    }

    // ---------- 이력 ----------
    public ObservableCollection<AlarmHistoryLine> History { get; } = [];

    [ObservableProperty] private HistoryRange _range = HistoryRange.Today;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowingAllLevels))]
    private bool _onlyAlarms;

    public bool IsToday { get => Range == HistoryRange.Today; set { if (value) Range = HistoryRange.Today; } }
    public bool IsLastHour { get => Range == HistoryRange.LastHour; set { if (value) Range = HistoryRange.LastHour; } }
    public bool ShowingAllLevels { get => !OnlyAlarms; set { if (value) OnlyAlarms = false; } }

    partial void OnRangeChanged(HistoryRange value)
    {
        OnPropertyChanged(nameof(IsToday));
        OnPropertyChanged(nameof(IsLastHour));
        History.Clear();
        _ = ReloadAsync();
    }

    partial void OnOnlyAlarmsChanged(bool value) { History.Clear(); _ = ReloadAsync(); }

    [ObservableProperty] private string _historySummary = "";

    protected override void OnSelectionChanged(bool selected) { if (selected) _ = ReloadAsync(); }

    private void QueueReload()
    {
        if (_reloadQueued) return;
        _reloadQueued = true;
        _ui.Post(() => { _reloadQueued = false; if (IsSelected) _ = ReloadAsync(); });
    }

    /// <summary>[오늘] 0시부터 / [최근 1시간]. 바뀐 줄만 고쳐 스크롤 위치를 지킨다.</summary>
    public Task ReloadAsync() => TryMesAsync(ReloadCoreAsync);

    private async Task ReloadCoreAsync()
    {
        var from = Range == HistoryRange.Today ? DateTime.Today : DateTime.Now.AddHours(-1);
        var rows = (await _mes.GetAlarmsAsync(from)).Where(r => !OnlyAlarms || r.Level == AlarmLevel.Alarm).ToList();
        HistorySummary = $"{rows.Count}건 · 알람 {rows.Count(r => r.Level == AlarmLevel.Alarm)} · 경고 {rows.Count(r => r.Level == AlarmLevel.Warn)}"
                         + $" · 걸려 있음 {rows.Count(r => r.ClearedAt is null)}";

        var want = rows.Select(r => r.AlarmId).ToHashSet();
        for (var i = History.Count - 1; i >= 0; i--)
            if (!want.Contains(History[i].Row.AlarmId)) History.RemoveAt(i);
        for (var i = 0; i < rows.Count; i++)
        {
            var line = new AlarmHistoryLine(rows[i]);
            if (i < History.Count && History[i].Row.AlarmId == rows[i].AlarmId)
            {
                if (History[i].Row != rows[i]) History[i] = line;
            }
            else History.Insert(i, line);
        }
    }

    public string ExcelTodo => "엑셀 내보내기는 MES(R6) 기능 — TODO(R6) GET /export.xlsx";
    public string MemoTodo => "원인·메모 입력은 MES(R6) 관리 웹에서 — TODO(R6)";
}
