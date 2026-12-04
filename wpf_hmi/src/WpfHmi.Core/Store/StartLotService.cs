using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using WpfHmi.Core.Models;
using WpfHmi.Core.Options;
using WpfHmi.Core.Sources;

namespace WpfHmi.Core.Store;

/// <summary>착수 한 건의 진행 단계.</summary>
public enum StartLotPhase
{
    /// <summary>보낸 착수 없음.</summary>
    None,
    /// <summary>보냄 — ACK 대기 (AckTimeoutSec).</summary>
    Sent,
    /// <summary>ACK 받음 — 완료 대기 (ACK 시각부터 StartLotDoneAfterAckSec).</summary>
    Acked,
    /// <summary>응답을 놓쳐 결과 조회 + line/state 다시 받는 중.</summary>
    Querying,
    /// <summary>같은 cmdId DONE + line/state.lot = 대상 → 착수 완료 (RUN 잠금 풂).</summary>
    Completed,
    /// <summary>ERR — R1 사유 표시, RUN 잠금 유지.</summary>
    Rejected,
    /// <summary>결과를 확인하지 못함 — RUN 잠금 유지, [결과 다시 확인]만.</summary>
    Unconfirmed,
}

/// <summary>
/// 대기 로트 착수(START_LOT) 한 건을 지켜본다 (R1·R7 11-19, contracts/messages "로트 표시와 착수").
/// <list type="bullet">
/// <item>보냄: line/cmd {cmd:"START_LOT", args:{lotNo: 화면의 nextLot}}. 번호는 CommandService 형식. CommandService의 대기 시간·조회는 쓰지 않음.</item>
/// <item>ACK를 AckTimeoutSec(3 s) 기다림 → ACK부터 완료를 StartLotDoneAfterAckSec(30 s) 기다림.</item>
/// <item>응답을 놓치면 같은 cmdId로 line/cmd/result/get + line/state 다시 받기. 확인 안 되면 "착수 결과 미확인". <b>자동 재전송 없음.</b></item>
/// <item>착수 완료 = 같은 cmdId DONE(직접 또는 조회 답) + line/state.lot = 대상. 도착 순서 무관, 대기 시간이 지난 뒤 온 것도 같은 조건.</item>
/// <item>착수를 보낸 뒤 완료 전까지 RUN 잠금. ERR·미확인이면 잠금 유지 (실패 뒤 기존 로트로 운전하는 조건은 R1과 합의 뒤).</item>
/// <item>가짜 라인 시험 전용 (Line:StartLotEnabled, 기본 = 가짜 라인일 때만). 꺼지면 착수를 보내지 않고 "라인 컨트롤러 착수 기능 준비 전".</item>
/// <item>잠금은 이번 실행 동안 메모리에만 둔다. 실제 연동 때는 R1 복구 신호로 잠금을 풀도록 바꾼다 (후속, 담당 R1 확인).</item>
/// </list>
/// </summary>
public sealed partial class StartLotService : ObservableObject
{
    private enum QueryWhy { AckTimeout, DoneTimeout, Recheck }

    private readonly ILineSource _source;
    private readonly LineStore _store;
    private readonly CommandService _commands;
    private readonly IUiDispatcher _ui;
    private readonly LineOptions _o;
    private readonly ILogger _log;
    private int _gen;            // 대기 타이머 세대 (단계가 바뀌면 지난 타이머는 무시)
    private QueryWhy _why;
    private bool _answered;      // 이번 조회에 답이 옴

    /// <param name="delay">
    /// W22 (R7-13): 대기 시간 기다리기. 기본 Task.Delay(실제 시간). 시험은 가상 시계를 넣어 PC 부하와 상관없이 같은 순서로 돌린다
    /// (예전 1초 기준 시험은 0.15~0.2 s 여유라 전체 시험 중 가끔 실패).
    /// </param>
    public StartLotService(ILineSource source, LineStore store, CommandService commands, IUiDispatcher ui,
        IOptions<LineOptions> options, ILogger<StartLotService>? logger = null, Func<TimeSpan, Task>? delay = null)
    {
        _delay = delay ?? (t => Task.Delay(t));
        _source = source;
        _store = store;
        _commands = commands;
        _ui = ui;
        _o = options.Value;
        _log = logger ?? NullLogger<StartLotService>.Instance;
        Enabled = _o.StartLotOn;
        _v2 = _o.R1StateV2;
        if (!Enabled)
        {
            // 착수 기능 꺼짐 — 응답도 보지 않음 (보낸 착수가 없으므로)
            Text = DisplayText.StartLotNotReady;
            return;
        }
        store.AckReceived += OnAck;
        store.ResultReceived += OnResult;
        store.PropertyChanged += OnStoreChanged;
    }

    // ===================== 상태 =====================

    [ObservableProperty] private StartLotPhase _phase;

    /// <summary>보낸 착수의 번호·대상 로트 (없으면 null).</summary>
    [ObservableProperty] private string? _cmdId;
    [ObservableProperty] private string? _targetLot;

    /// <summary>같은 cmdId의 DONE을 받음 (직접 또는 조회 답).</summary>
    [ObservableProperty] private bool _doneReceived;

    /// <summary>화면 한 줄 (비면 숨김). 예: "착수 확인 중 · L-002", "거부: …", "착수 결과 미확인: …".</summary>
    [ObservableProperty] private string _text = "";
    [ObservableProperty] private Tone _tone = Tone.Neutral;

    /// <summary>화면 결과 줄 (CommandService.Last와 같은 것).</summary>
    public SentCommand? Sent { get; private set; }

    /// <summary>지금 line/state의 현재 로트가 착수 대상과 같음.</summary>
    public bool StateMatched => TargetLot is not null && _store.State?.Lot == TargetLot;

    /// <summary>끝났는지 확인되지 않은 착수가 있음 (보냄·받음·조회 중·미확인) → 새 착수를 보내지 않음.</summary>
    public bool Unresolved => Phase is StartLotPhase.Sent or StartLotPhase.Acked or StartLotPhase.Querying or StartLotPhase.Unconfirmed;

    /// <summary>RUN 잠금: 착수를 보낸 뒤 착수 완료가 아님 (ERR·미확인 포함).</summary>
    public bool RunLocked => Phase is not (StartLotPhase.None or StartLotPhase.Completed);

    private bool Online => _store.Connection == ConnectionState.Connected;

    /// <summary>
    /// [착수]: 연결됨 + IDLE + 대기 로트 있음 + 끝나지 않은 착수 없음 + 수동 모드 아님 + R1 허용(Line:R1StateV2일 때만).
    /// </summary>
    public bool CanStart => Enabled && Online && _store.State is { Run: RunState.Idle, NextLot: { } } s && s.Mode != ControlMode.Manual && !Unresolved
        && R1Allows;

    /// <summary>
    /// R1이 [착수]를 허용함 (B단계 일부, R1-03 · R7 착수 재요청 회신 3절). Line:R1StateV2가 꺼져 있으면 늘 true (지금 동작 그대로).
    /// 켜져 있으면 MQTT 연결 + R1 ● + 그 뒤 받은 line/state의 startLotAllowed:true일 때만. 누락·R1 끊김·재접속 뒤 새 상태 전 = 잠금.
    /// </summary>
    public bool R1Allows => !_v2 || (_store.R1ExtrasKnown && _store.R1Extras.StartLotAllowed == true);

    /// <summary>R1이 [착수]를 막은 이유 한 줄 (스위치 꺼짐·착수 기능 꺼짐·허용이면 빈 문자열).</summary>
    public string GateText => !_v2 || !Enabled || R1Allows ? ""
        : LotInProgressNoNext ? DisplayText.LotInProgressNoNext
        : NoLotNoNext ? DisplayText.NextLotNeededWith(_store.R1Extras.StartLotBlockReason)
        : _store.R1ExtrasKnown && _store.R1Extras.StartLotAllowed == false ? DisplayText.StartLotBlocked(_store.R1Extras.StartLotBlockReason)
        : DisplayText.StartLotGateUnknown;

    /// <summary>
    /// W2 (11-30 A10): 진행 중 로트가 있고 다음 로트 예약이 없음 → R1이 startLotAllowed:false를 보내도 "보류"가 아님.
    /// (착수 성공 뒤에도 "착수 보류 · MES에서 다음 로트를 예약해 주세요"로 보여 헷갈림)
    /// </summary>
    public bool LotInProgressNoNext => _store.R1ExtrasKnown && _store.R1Extras.StartLotAllowed == false
        && LineStateInfo.LotOrNull(_store.State?.Lot) is not null && LineStateInfo.LotOrNull(_store.State?.NextLot) is null;

    /// <summary>W20: R1이 착수를 막았고 진행 중 로트도 다음 로트 예약도 없음 → "다음 로트 예약 필요"(보류 아님, 회색).</summary>
    public bool NoLotNoNext => _store.R1ExtrasKnown && _store.R1Extras.StartLotAllowed == false
        && LineStateInfo.LotOrNull(_store.State?.Lot) is null && LineStateInfo.LotOrNull(_store.State?.NextLot) is null;

    /// <summary>
    /// 화면 한 줄: 보낸 착수가 진행·거부·미확인이면 그 결과(Text)가 먼저, 아니면 R1이 막은 이유(GateText), 그것도 없으면 Text.
    /// </summary>
    public string ShownText => Phase is not (StartLotPhase.None or StartLotPhase.Completed) || GateText == "" ? Text : GateText;
    public Tone ShownTone => Phase is not (StartLotPhase.None or StartLotPhase.Completed) || GateText == "" ? Tone
        : _store.R1ExtrasKnown && _store.R1Extras.StartLotAllowed == false && !LotInProgressNoNext && !NoLotNoNext ? Tone.Warn : Tone.Neutral;

    private readonly bool _v2;

    /// <summary>[결과 다시 확인]: 미확인일 때만 (조회만, 착수를 다시 보내지 않음).</summary>
    public bool CanRecheck => Enabled && Online && Phase == StartLotPhase.Unconfirmed;

    /// <summary>착수 기능을 씀 (Line:StartLotEnabled, 기본 = 가짜 라인일 때만). false면 START_LOT을 절대 보내지 않음.</summary>
    public bool Enabled { get; }

    /// <summary>ERR·미확인 뒤 대기 로트가 없어져 [착수]를 누를 수 없음 → 잠금 안내 (가짜 라인 시험 전용, 실제 연동 때 R1 복구 신호로 해제 — 후속).</summary>
    public bool ShowLockedNote => Phase is StartLotPhase.Rejected or StartLotPhase.Unconfirmed && _store.State?.NextLot is null;

    /// <summary>[착수] 버튼·잠금 등 계산 값이 바뀜 (화면이 버튼을 다시 계산).</summary>
    public event Action? Changed;

    // ===================== 보내기 =====================

    /// <summary>화면의 nextLot으로 착수를 보낸다. 보낼 수 없으면 null.</summary>
    public SentCommand? Start()
    {
        if (!Enabled || !CanStart || _store.State?.NextLot is not { } lot) return null;
        var gen = 0;
        // 번호·대상·ACK 대기는 보내기 전에 정함 — 응답이 바로 와도(가짜 라인) 놓치지 않게
        var sent = _commands.Send(Cmds.StartLot, new Dictionary<string, string> { ["lotNo"] = lot }, watchedElsewhere: true,
            beforeSend: s =>
            {
                Sent = s;
                CmdId = s.CmdId;
                TargetLot = lot;
                DoneReceived = false;
                SetPhase(StartLotPhase.Sent, $"{DisplayText.StartLotChecking} · {lot}", Tone.Neutral);
                _log.LogInformation("착수 보냄 {CmdId} {Lot}", s.CmdId, lot);
                gen = ++_gen;
                Notify();
            });
        _ = AfterAsync(_o.AckTimeoutSec, gen, () =>
        {
            if (Phase != StartLotPhase.Sent) return;
            Query(QueryWhy.AckTimeout, $"{_o.AckTimeoutSec:0.#} s 안에 받음 응답이 없음");
        });
        return sent;
    }

    /// <summary>[결과 다시 확인]: 같은 cmdId로 결과 조회 + line/state 다시 받기. 착수를 다시 보내지 않는다.</summary>
    public void Recheck()
    {
        if (!Enabled || !CanRecheck) return;
        Query(QueryWhy.Recheck, "다시 확인");
    }

    // ===================== 대기 =====================

    private void StartDoneWait()
    {
        var gen = ++_gen;
        _ = AfterAsync(_o.StartLotDoneAfterAckSec, gen, () =>
        {
            if (Phase != StartLotPhase.Acked) return;
            Query(QueryWhy.DoneTimeout, $"받음 뒤 {_o.StartLotDoneAfterAckSec:0.#} s 안에 착수 완료가 확인되지 않음");
        });
    }

    private void Query(QueryWhy why, string reason)
    {
        if (CmdId is null) return;
        if (!Online)
        {
            Unconfirm($"{reason} · 연결 끊김");
            return;
        }
        _why = why;
        _answered = false;
        SetPhase(StartLotPhase.Querying, $"{DisplayText.StartLotChecking} · {reason} — 결과 조회 중", Tone.Neutral);
        if (Sent is { } s) { s.Status = "결과 확인 중"; s.Reason = reason; }
        _log.LogInformation("착수 결과 조회 {CmdId} ({Why})", CmdId, reason);
        _ = _source.RequestResultAsync(CmdId);
        _ = _source.RefreshStateAsync();
        var gen = ++_gen;
        _ = AfterAsync(_o.AckTimeoutSec, gen, () =>
        {
            if (Phase != StartLotPhase.Querying) return;
            if (DoneReceived && !StateMatched)
                Unconfirm($"{reason} · 완료는 받았지만 라인 상태의 현재 로트가 {TargetLot}이 아님 ({_store.State?.Lot ?? DisplayText.NoLotText})");
            else if (!_answered)
                Unconfirm($"{reason} · 조회 응답 없음");
            else
                Unconfirm(reason);
        });
        Notify();
    }

    private readonly Func<TimeSpan, Task> _delay;

    private async Task AfterAsync(double sec, int gen, Action action)
    {
        await _delay(TimeSpan.FromSeconds(Math.Max(0, sec))).ConfigureAwait(false);   // 화면 반영은 아래 _ui.Post가 함
        _ui.Post(() => { if (gen == _gen) action(); });
    }

    // ===================== 응답 =====================

    private void OnAck(CommandAck ack)
    {
        if (ack.CmdId != CmdId) return;
        switch (ack.Status)
        {
            case AckStatus.Ack:
                if (Phase != StartLotPhase.Sent) return;   // 늦은 ACK (이미 조회·미확인 등) → 그대로
                Acked();
                break;
            case AckStatus.Done:
                OnDone();
                break;
            case AckStatus.Err:
                OnErr(ack.Reason);
                break;
        }
    }

    private void OnResult(CommandResult r)
    {
        if (r.CmdId != CmdId) return;   // 다른 명령의 답 (CommandService 몫)
        _answered = true;
        if (!r.Found)
        {
            if (Phase is StartLotPhase.Completed or StartLotPhase.Rejected) return;
            Unconfirm("라인 컨트롤러에 기록 없음 (명령이 닿지 않았거나 R1이 다시 켜짐)");
            return;
        }
        switch (r.Status)
        {
            case AckStatus.Done: OnDone(); break;
            case AckStatus.Err: OnErr(r.Reason); break;
            case AckStatus.Ack:
                // ACK 대기 중 조회 → 받은 것 확인, 이제부터 완료 대기. 완료 대기·다시 확인 중 → 아직 처리 중 = 미확인
                if (Phase == StartLotPhase.Querying && _why == QueryWhy.AckTimeout) Acked();
                else if (Phase is StartLotPhase.Querying or StartLotPhase.Unconfirmed) Unconfirm("라인 컨트롤러가 아직 처리 중");
                break;
            default:
                Unconfirm("조회 답에 상태가 없음");
                break;
        }
    }

    private void Acked()
    {
        if (Sent is { } s) { s.Acked = true; s.Status = DisplayText.StartLotChecking; s.Reason = null; s.Failed = false; }
        SetPhase(StartLotPhase.Acked, $"{DisplayText.StartLotChecking} · {TargetLot}", Tone.Neutral);
        StartDoneWait();
        Notify();
    }

    private void OnDone()
    {
        if (Phase is StartLotPhase.Completed or StartLotPhase.Rejected) return;
        DoneReceived = true;
        if (Sent is { } s) s.Acked = true;
        _log.LogInformation("착수 DONE {CmdId} (라인 상태 로트 일치: {Matched})", CmdId, StateMatched);
        if (TryComplete()) return;
        if (Phase == StartLotPhase.Sent)
        {
            // ACK 없이 DONE이 먼저 → 받은 것으로 보고 라인 상태를 완료 대기 시간 동안 기다림
            Acked();
        }
        if (Phase == StartLotPhase.Acked)
        {
            Text = $"{DisplayText.StartLotChecking} · 완료 받음, 라인 상태가 {TargetLot}이 되기를 기다림";
            if (Sent is { } s2) s2.Status = "완료 받음 · 라인 상태 확인 중";
        }
        Notify();
    }

    private void OnErr(string? reason)
    {
        if (Phase is StartLotPhase.Completed or StartLotPhase.Rejected) return;
        var why = string.IsNullOrWhiteSpace(reason) ? "이유 없음" : reason;
        ++_gen;
        SetPhase(StartLotPhase.Rejected, $"거부: {why}", Tone.Warn);
        if (Sent is { } s) { s.Acked = true; s.Unconfirmed = false; s.Status = "거부"; s.Reason = why; s.Failed = true; }
        _log.LogWarning("착수 거부 {CmdId}: {Reason}", CmdId, why);
        Notify();
    }

    /// <summary>DONE + line/state 로트 = 대상이면 착수 완료. 이미 끝났거나 아니면 false.</summary>
    private bool TryComplete()
    {
        if (Phase is StartLotPhase.None or StartLotPhase.Completed or StartLotPhase.Rejected) return false;
        if (!DoneReceived || !StateMatched) return false;
        ++_gen;
        SetPhase(StartLotPhase.Completed, $"{DisplayText.StartLotDone} · {TargetLot}", Tone.Ok);
        if (Sent is { } s) { s.Acked = true; s.Failed = false; s.Unconfirmed = false; s.Reason = null; s.Status = DisplayText.StartLotDone; s.Done = true; }
        _log.LogInformation("착수 완료 {CmdId} {Lot}", CmdId, TargetLot);
        Notify();
        return true;
    }

    private void Unconfirm(string why)
    {
        if (Phase is StartLotPhase.None or StartLotPhase.Completed or StartLotPhase.Rejected) return;
        ++_gen;
        var lineNow = _store.State is { } st ? $"지금 로트 {st.Lot ?? DisplayText.NoLotText}" : "라인 상태 모름";
        SetPhase(StartLotPhase.Unconfirmed, $"{DisplayText.StartLotUnresolved}: {why} · {lineNow}", Tone.Warn);
        if (Sent is { } s) { s.Failed = false; s.Status = DisplayText.StartLotUnresolved; s.Reason = why; s.Unconfirmed = true; }
        _log.LogWarning("착수 결과 미확인 {CmdId}: {Why}", CmdId, why);
        Notify();
    }

    private void SetPhase(StartLotPhase phase, string text, Tone tone)
    {
        Phase = phase;
        Text = text;
        Tone = tone;
    }

    private void OnStoreChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LineStore.State)) TryComplete();
        if (e.PropertyName is nameof(LineStore.State) or nameof(LineStore.Connection)
            or nameof(LineStore.R1Extras) or nameof(LineStore.R1ExtrasKnown)) Notify();
    }

    private void Notify()
    {
        OnPropertyChanged(nameof(StateMatched));
        OnPropertyChanged(nameof(Unresolved));
        OnPropertyChanged(nameof(RunLocked));
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(CanRecheck));
        OnPropertyChanged(nameof(ShowLockedNote));
        OnPropertyChanged(nameof(R1Allows));
        OnPropertyChanged(nameof(GateText));
        OnPropertyChanged(nameof(ShownText));
        OnPropertyChanged(nameof(ShownTone));
        Changed?.Invoke();
    }
}
