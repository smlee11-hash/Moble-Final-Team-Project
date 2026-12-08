using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using WpfHmi.Core.Models;
using WpfHmi.Core.Options;
using WpfHmi.Core.Sources;

namespace WpfHmi.Core.Store;

/// <summary>
/// 보낸 명령 하나의 진행 상태.
/// 보냄 → 받음 → 완료 / 거부. ACK가 안 오면 "응답 없음", 완료 대기 시간이 지나면 "결과 확인 중"(결과 조회)
/// → 답이 없거나 R1에 기록이 없으면 "결과 미확인" (7-5).
/// 늦게 온 응답은 언제든 반영한다.
/// </summary>
public sealed partial class SentCommand(string cmdId, string cmd, string label) : ObservableObject
{
    public string CmdId { get; } = cmdId;
    public string Cmd { get; } = cmd;
    public string Label { get; } = label;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Text), nameof(Tone), nameof(IsFinal))]
    private string _status = "보냄";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Text), nameof(Tone), nameof(IsFinal))]
    private string? _reason;

    /// <summary>거부(ERR) 또는 응답 없음.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Tone), nameof(IsFinal))]
    private bool _failed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Tone), nameof(IsFinal))]
    private bool _done;

    /// <summary>완료 대기 시간 안에 DONE·ERR가 안 옴 → 결과 확인 중 / 결과 미확인 / 받음(아직 처리 중).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Tone), nameof(IsFinal))]
    private bool _unconfirmed;

    public bool Acked { get; internal set; }

    /// <summary>
    /// 이 서비스의 대기 시간·결과 조회·재연결 조회를 쓰지 않음 — 다른 곳이 응답을 직접 지켜봄 (START_LOT → StartLotService).
    /// ACK·DONE·ERR·조회 답도 이 서비스는 건드리지 않는다.
    /// </summary>
    public bool WatchedElsewhere { get; init; }

    /// <summary>W25: 이전 실행(WPF를 다시 켜기 전)에 보낸 명령 — 기록 파일에서 되살려 결과만 조회함. 다시 보내지 않음.</summary>
    public bool Restored { get; init; }

    /// <summary>더 기다리지 않는 상태 (버튼 잠금 해제 기준). 결과 확인 중·결과 미확인도 포함.</summary>
    public bool IsFinal => Done || Failed || Unconfirmed;

    public Tone Tone => Failed || Unconfirmed ? Tone.Warn : Done ? Tone.Ok : Tone.Neutral;
    public string Text => Reason is null ? $"{Label} · {Status}{ResultSuffix}" : $"{Label} · {Status}: {Reason}";

    /// <summary>R1 #147 DONE.result (수동 점검의 clampState·pointVerified 등). 없으면 null.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Text))]
    private IReadOnlyDictionary<string, string?>? _result;

    private string ResultSuffix => DisplayText.CommandResultText(Result) is { Length: > 0 } t ? $" · {t}" : "";

    // ---- 결과 조회 (7-5): 한 명령에 시간 초과 1번, 재연결 1번까지 ----
    internal DateTime SentAt { get; } = DateTime.Now;
    internal bool TimedOut { get; set; }
    internal bool TimeoutQueried { get; set; }
    internal bool ReconnectQueried { get; set; }
    internal bool Querying { get; set; }
    internal int QueryNo { get; set; }
}

/// <summary>
/// 명령에 번호를 붙여 보내고 line/cmd/ack로 결과를 맞춘다.
/// 번호: W{켠 날짜}T{켠 시각}-{실행별 4자}-{순번} (R1 11-16·11-17 합의).
/// 놓친 결과는 line/cmd/result/get으로 조회한다 (7-5). <b>명령은 절대 다시 보내지 않는다.</b>
/// </summary>
public sealed partial class CommandService : ObservableObject
{
    /// <summary>결과를 기억하는 명령 수 (넘으면 끝난 것부터 잊음).</summary>
    public const int MaxTracked = 20;

    /// <summary>
    /// 접수(ACK) 대기 시간이 지나면 "응답 없음" 대신 바로 결과를 조회하는 명령 — 장비를 움직이는 승인이라
    /// 잠금을 풀어 두 번 보내게 하지 않는다 (H-016-R7-1 고정부 열기, H-018-R7-1 소프트웨어 정지 해제).
    /// </summary>
    public static readonly IReadOnlySet<string> QueryOnAckTimeout = new HashSet<string> { Cmds.ConfirmAuxClampOpen, Cmds.ConfirmSoftwareStop };

    private readonly ILineSource _source;
    private readonly LineStore _store;
    private readonly IUiDispatcher _ui;
    private readonly LineOptions _options;
    private readonly ILogger _log;
    private readonly Dictionary<string, SentCommand> _pending = [];
    private readonly string _prefix;
    private int _seq;
    private bool _everConnected;
    private readonly ICommandJournal _journal;
    private readonly List<JournalEntry> _journalEntries;
    private readonly List<SentCommand> _restored = [];

    private readonly Func<DateTimeOffset> _now;
    private readonly Func<TimeSpan, Task> _delay;

    /// <param name="journal">W25: 보낸 명령 기록 파일 (없으면 기록 안 함).</param>
    /// <param name="clock">기록의 지금 시각 (시험에서 시간 흐름을 넣으려고). 없으면 DateTimeOffset.Now.</param>
    /// <param name="delay">
    /// 접수·완료 대기와 결과 조회 대기를 기다리기. 기본 Task.Delay(실제 시간, 지금과 같음).
    /// 시험은 가상 시계를 넣어 PC·CI 부하와 상관없이 같은 순서로 돌린다 (StartLotService와 같은 방식, #116 CI 대응).
    /// </param>
    public CommandService(ILineSource source, LineStore store, IUiDispatcher ui, IOptions<LineOptions> options,
        ILogger<CommandService>? logger = null, ICommandJournal? journal = null, Func<DateTimeOffset>? clock = null,
        Func<TimeSpan, Task>? delay = null)
    {
        _now = clock ?? (() => DateTimeOffset.Now);
        _delay = delay ?? (t => Task.Delay(t));
        _log = logger ?? NullLogger<CommandService>.Instance;
        _source = source;
        _store = store;
        _ui = ui;
        _options = options.Value;
        DiscRemovals = new DiscRemovals(store);
        ClampPenApprovals = new ClampPenApprovals(store);
        RunId = AppRun.Id;
        _prefix = $"W{DateTime.Now:yyyyMMdd'T'HHmmss}-{RunId}";
        store.AckReceived += OnAck;
        store.ResultReceived += OnResult;
        _everConnected = store.Connection == ConnectionState.Connected;
        store.PropertyChanged += OnStoreChanged;

        _journal = journal ?? new NoCommandJournal();
        if (_journal is FileCommandJournal file)
            file.Error += ex => _log.LogWarning(ex, "보낸 명령 기록 파일 읽기·쓰기 실패 {Path}", file.Path);
        _journalEntries = RestoreFromJournal();
        if (_everConnected) QueryRestored();   // 이미 연결돼 있으면 바로, 아니면 처음 연결될 때
    }

    // ===================== W25 (R7-16): 다시 켠 뒤 결과를 못 받은 명령 조회 =====================

    /// <summary>이전 실행에서 되살린 명령 (결과 조회만, 다시 보내지 않음).</summary>
    public IReadOnlyList<SentCommand> Restored => _restored;

    public const string RestoredPrefix = "이전 실행 · ";

    /// <summary>
    /// 기록 파일을 읽어 CommandJournalMaxAgeMin 안이고 결과를 못 받은 것만 되살림. 오래된 기록은 버리고 파일을 다시 씀.
    /// 되살린 명령은 완료 대기 시간이 이미 지난 것으로 보고, 조회는 시작(또는 처음 연결) 때 한 번만.
    /// </summary>
    private List<JournalEntry> RestoreFromJournal()
    {
        var now = _now();
        var loaded = _journal.Load();
        var kept = loaded.Where(e => Fresh(e, now)).ToList();
        foreach (var e in kept.Where(e => !e.Resolved))
        {
            var sent = new SentCommand(e.CmdId, e.Cmd, RestoredPrefix + e.Label) { Restored = true };
            sent.Status = "결과 미확인 · WPF 다시 켬";
            sent.TimedOut = true;
            sent.TimeoutQueried = true;
            sent.Unconfirmed = true;
            _pending[e.CmdId] = sent;
            _restored.Add(sent);
        }
        if (kept.Count != loaded.Count) _journal.Save(kept);
        if (_restored.Count > 0)
            _log.LogInformation("이전 실행에서 결과를 못 받은 명령 {Count}개 — 연결되면 한 번 조회 ({Ids})", _restored.Count,
                string.Join(",", _restored.Select(r => $"{r.CmdId} {r.Cmd}")));
        if (loaded.Count > kept.Count)
            _log.LogInformation("보낸 명령 기록 {Count}개는 {Min}분이 지나 조회하지 않음", loaded.Count - kept.Count, _options.CommandJournalMaxAgeMin);
        return kept;
    }

    /// <summary>기록이 조회 기간(CommandJournalMaxAgeMin) 안인가. 시계가 뒤로 간 1분 넘는 미래 기록도 버림.</summary>
    private bool Fresh(JournalEntry e, DateTimeOffset now)
        => now - e.SentAt <= TimeSpan.FromMinutes(_options.CommandJournalMaxAgeMin) && e.SentAt <= now.AddMinutes(1);

    /// <summary>
    /// 되살린 명령을 한 번씩 조회. 조회하는 순간에 다시 기간을 봄 — 첫 연결을 기다리는 동안 기간이 지난 것은
    /// 조회하지 않고 결과 미확인으로 끝내고 기록에서 지움 (#101 Codex 점검).
    /// </summary>
    private void QueryRestored()
    {
        var now = _now();
        var expired = 0;
        foreach (var sent in _restored.Where(r => !r.ReconnectQueried && !r.Done && !r.Failed).ToList())
        {
            sent.ReconnectQueried = true;
            var entry = _journalEntries.FirstOrDefault(e => e.CmdId == sent.CmdId);
            if (entry is null || !Fresh(entry, now))
            {
                if (entry is not null) _journalEntries.Remove(entry);
                _pending.Remove(sent.CmdId);
                sent.Status = "결과 미확인";
                sent.Reason = $"WPF 다시 켬 · {_options.CommandJournalMaxAgeMin:0.#}분이 지나 조회하지 않음";
                expired++;
                continue;
            }
            Query(sent, "WPF 다시 켬");
        }
        if (expired == 0) return;
        _journal.Save(_journalEntries);
        _log.LogInformation("이전 실행 명령 {Count}개는 연결을 기다리는 동안 {Min}분이 지나 조회하지 않음", expired, _options.CommandJournalMaxAgeMin);
    }

    /// <summary>이전 실행 명령의 조회 답(완료·거부·기록 없음·응답 없음)을 이벤트 기록에 한 줄.</summary>
    private void NoteRestored(SentCommand sent)
    {
        if (!sent.Restored) return;
        _store.AddNote("명령", $"{sent.Text} ({sent.CmdId})", sent.Done ? Tone.Ok : Tone.Warn);
        _log.LogInformation("이전 실행 명령 조회 결과 {CmdId}: {Text}", sent.CmdId, sent.Text);
    }

    private void JournalAdd(SentCommand sent)
    {
        _journalEntries.Add(new JournalEntry(sent.CmdId, sent.Cmd, sent.Label, _now()));
        var max = Math.Max(1, _options.CommandJournalMaxEntries);
        if (_journalEntries.Count > max) _journalEntries.RemoveRange(0, _journalEntries.Count - max);
        _journal.Save(_journalEntries);
    }

    /// <summary>결과가 정해짐(완료·거부·R1에 기록 없음) → 다시 켜도 조회하지 않게 표시.</summary>
    private void JournalResolve(string cmdId)
    {
        var i = _journalEntries.FindIndex(e => e.CmdId == cmdId);
        if (i < 0 || _journalEntries[i].Resolved) return;
        _journalEntries[i] = _journalEntries[i] with { Resolved = true };
        _journal.Save(_journalEntries);
    }

    /// <summary>이번 실행을 구분하는 4자 (같은 초에 WPF가 여러 대 켜져도 번호가 겹치지 않게).</summary>
    public string RunId { get; }

    /// <summary>원판 뺌 진행·결과 (맵 탭·알람 카드가 같이 씀, W18·W24).</summary>
    public DiscRemovals DiscRemovals { get; }

    /// <summary>R7-26: 고정부 알람에 작업자 펜 승인을 보낸 기록 (운전 화면이 남기고 알람 카드가 [원판 뺌] 잠금에 씀).</summary>
    public ClampPenApprovals ClampPenApprovals { get; }

    /// <summary>R7-24: 마지막으로 거부된 명령과 R1 사유 한 줄 (알람 없는 빨간 칸에 보임). 없으면 null.</summary>
    [ObservableProperty] private string? _lastRejectText;

    /// <summary>가장 최근에 보낸 명령 (화면 결과 줄).</summary>
    [ObservableProperty] private SentCommand? _last;

    /// <summary>
    /// 내가 보낸 일시정지가 아직 끝나지 않음 (받음 상태). R1은 진행 중인 원판을 처리한 뒤 PAUSED + DONE을 보낸다.
    /// 이 동안 위쪽 띠는 "일시정지 중 · 현재 원판 처리 후 정지" (R1 11-17 ②).
    /// </summary>
    [ObservableProperty] private bool _pauseInProgress;

    /// <param name="label">화면에 보일 이름 (없으면 명령 이름의 한국어). 예: 수동 동작 "게이트 열기".</param>
    /// <param name="watchedElsewhere">true면 번호 붙여 보내기만 하고 대기 시간·결과 조회는 부른 쪽이 직접 (START_LOT).</param>
    /// <param name="beforeSend">보내기 직전에 부름 — 응답이 바로 와도(가짜 라인) 부른 쪽이 번호를 먼저 알도록.</param>
    public SentCommand Send(string cmd, IReadOnlyDictionary<string, string>? args = null, string? label = null,
        bool watchedElsewhere = false, Action<SentCommand>? beforeSend = null)
    {
        var id = $"{_prefix}-{++_seq}";
        var sent = new SentCommand(id, cmd, label ?? DisplayText.CommandLabel(cmd)) { WatchedElsewhere = watchedElsewhere };
        Track(sent);
        beforeSend?.Invoke(sent);
        var user = string.IsNullOrWhiteSpace(_options.Operator) ? "-" : _options.Operator;
        _log.LogInformation("명령 보냄 {CmdId} {Cmd} {Args} (작업자 {User})", id, cmd,
            args is null ? "" : string.Join(",", args.Select(a => $"{a.Key}={a.Value}")), user);
        var command = new LineCommand(id, DateTimeOffset.Now, user, cmd, args);
        _lastCommand = (command, sent.Label);
        JournalAdd(sent);
        _ = _source.SendAsync(command);
        if (!watchedElsewhere) _ = WatchAsync(sent);
        UpdatePause();
        return sent;
    }

    private (LineCommand Command, string Label)? _lastCommand;

    /// <summary>
    /// 개발용 (Dev:AllowResend): 마지막 명령을 같은 번호·같은 본문(시각 포함)으로 다시 보낸다 — R1 첫 시험 3번.
    /// 화면 결과 줄은 "(같은 번호 다시)"로 따로 보여 준다. 보낸 명령이 없으면 null.
    /// </summary>
    public SentCommand? ResendLast()
    {
        if (_lastCommand is not { } last) return null;
        if (last.Command.Cmd == Cmds.StartLot)
        {
            // 착수는 다시 보내지 않는다 (11-19: 자동 재전송 없음, 확인은 [결과 다시 확인]으로)
            _log.LogWarning("개발용 같은 번호 다시 보내기: START_LOT는 하지 않음 {CmdId}", last.Command.CmdId);
            return null;
        }
        var sent = new SentCommand(last.Command.CmdId, last.Command.Cmd, $"{last.Label} (같은 번호 다시)");
        Track(sent);
        _log.LogWarning("개발용: 같은 번호로 다시 보냄 {CmdId} {Cmd}", last.Command.CmdId, last.Command.Cmd);
        _ = _source.SendAsync(last.Command);
        _ = WatchAsync(sent);
        UpdatePause();
        return sent;
    }

    private void Track(SentCommand sent)
    {
        // 기억하는 수를 넘으면 더 기다리지 않는 것 중 오래된 것부터 잊는다.
        // 이전 실행에서 되살린 명령(W25)은 이 제한에서 빼고 따로 둠 — 최대 기록 수(50)만큼이라, 새 명령 때문에
        // 재시작 조회의 답을 버리지 않게 (#101 Codex 점검: 50건 조회 중 새 명령 하나에 19건만 반영)
        while (_pending.Values.Count(s => !s.Restored) >= MaxTracked)
        {
            var mine = _pending.Values.Where(s => !s.Restored).ToList();
            var oldest = mine.Where(s => s.IsFinal).OrderBy(s => s.SentAt).FirstOrDefault()
                         ?? mine.OrderBy(s => s.SentAt).First();
            _pending.Remove(oldest.CmdId);
        }
        _pending[sent.CmdId] = sent;
        Last = sent;
    }

    private bool IsCurrent(SentCommand sent) =>
        _pending.TryGetValue(sent.CmdId, out var cur) && ReferenceEquals(cur, sent);

    private async Task WatchAsync(SentCommand sent)
    {
        var ackSec = _options.AckTimeoutSec;
        var doneSec = Math.Max(_options.DoneTimeoutFor(sent.Cmd), ackSec);

        await _delay(TimeSpan.FromSeconds(ackSec));
        _ui.Post(() =>
        {
            if (!IsCurrent(sent) || sent.Acked || sent.IsFinal || sent.Querying) return;
            if (QueryOnAckTimeout.Contains(sent.Cmd))
            {
                // 고정부 열기 승인: "응답 없음"으로 잠금을 풀지 않고 원래 번호로 바로 조회 (H-016-R7-1).
                // 답이 없으면 완료 대기를 계속하고, 완료 대기 시간에 한 번 더 조회 → 그래도 없으면 결과 미확인. 다시 보내지 않음
                _log.LogWarning("명령 접수 응답 없음 → 결과 조회 {CmdId} {Cmd} ({Sec} s)", sent.CmdId, sent.Cmd, ackSec);
                Query(sent, $"{ackSec:0.#} s 안에 받음 응답이 없음");
                return;
            }
            sent.Status = "응답 없음";
            sent.Reason = $"{ackSec:0.#} s 안에 받음 응답이 없음";
            sent.Failed = true;
            _log.LogWarning("명령 응답 없음 {CmdId} {Cmd} ({Sec} s)", sent.CmdId, sent.Cmd, ackSec);
            UpdatePause();
        });

        await _delay(TimeSpan.FromSeconds(doneSec - ackSec));
        _ui.Post(() =>
        {
            if (!IsCurrent(sent)) return;   // 완료·거부로 이미 끝남
            sent.TimedOut = true;
            _log.LogWarning("명령 완료 대기 시간 지남 {CmdId} {Cmd} ({Sec} s)", sent.CmdId, sent.Cmd, doneSec);
            if (sent.TimeoutQueried) return;
            sent.TimeoutQueried = true;
            if (sent.Querying)
            {
                // 재연결 조회가 진행 중 → 그 답으로 판단 (조회를 겹쳐 보내지 않음)
                sent.Unconfirmed = true;
                UpdatePause();
                return;
            }
            Query(sent, $"{doneSec:0.#} s 안에 완료가 오지 않음");
        });
    }

    // ===================== 결과 조회 (7-5) =====================

    private void OnStoreChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(LineStore.Connection) || _store.Connection != ConnectionState.Connected) return;
        if (!_everConnected)
        {
            _everConnected = true;   // 처음 연결은 이번 실행 명령을 조회하지 않음 (이전 실행 기록만, W25)
            QueryRestored();
            return;
        }
        var targets = _pending.Values.Where(s => !s.ReconnectQueried && !s.WatchedElsewhere).ToList();
        if (targets.Count > 0)
            _log.LogInformation("다시 연결됨 — 결과를 못 받은 명령 {Count}개 조회", targets.Count);
        foreach (var sent in targets)
        {
            sent.ReconnectQueried = true;
            Query(sent, "다시 연결됨");
        }
    }

    private void Query(SentCommand sent, string why)
    {
        if (_store.Connection != ConnectionState.Connected)
        {
            MarkUnresolved(sent, $"{why} · 연결 끊김");
            return;
        }
        sent.Querying = true;
        var no = ++sent.QueryNo;
        sent.Failed = false;
        sent.Status = "결과 확인 중";
        sent.Reason = $"{why} — 결과 조회 중";
        if (sent.TimedOut) sent.Unconfirmed = true;   // 완료 대기가 끝났으면 버튼 잠금은 풂 (7-1과 같음)
        UpdatePause();
        _log.LogInformation("결과 조회 {CmdId} {Cmd} ({Why})", sent.CmdId, sent.Cmd, why);
        _ = _source.RequestResultAsync(sent.CmdId);
        _ = WaitQueryAsync(sent, no, why);
    }

    private async Task WaitQueryAsync(SentCommand sent, int no, string why)
    {
        await _delay(TimeSpan.FromSeconds(_options.AckTimeoutSec));
        _ui.Post(() =>
        {
            if (!IsCurrent(sent) || !sent.Querying || sent.QueryNo != no) return;
            sent.Querying = false;
            if (sent.TimedOut)
            {
                MarkUnresolved(sent, $"{why} · 조회 응답 없음");
                return;
            }
            // 아직 완료 대기 중 (재연결 조회) → 원래 상태로 두고 계속 기다림. 시간 초과 때 한 번 더 조회함
            sent.Status = sent.Acked ? "받음" : "보냄";
            sent.Reason = null;
            _log.LogWarning("결과 조회 응답 없음 {CmdId} — 완료 대기 계속", sent.CmdId);
        });
    }

    private void OnResult(CommandResult r)
    {
        // 기록 파일: 결과가 정해진 답(완료·거부·R1에 기록 없음)이면 명령 종류·지켜보는 곳과 상관없이 결과 있음 —
        // 착수(START_LOT)는 StartLotService가 답을 처리해 아래에서 건너뛰므로 여기서 먼저 (#101 Codex 점검)
        if (!r.Found || r.Status is AckStatus.Done or AckStatus.Err) JournalResolve(r.CmdId);
        // 내 목록에 없는 번호: 다른 WPF가 물은 답일 수 있음 → 무시
        if (!_pending.TryGetValue(r.CmdId, out var sent) || sent.WatchedElsewhere) return;
        sent.Querying = false;
        if (!r.Found)
        {
            MarkUnresolved(sent, "라인 컨트롤러에 기록 없음 (명령이 닿지 않았거나 R1이 다시 켜짐)");
            return;
        }
        _log.LogInformation("결과 조회 답 {CmdId}: {Status} {Reason}", r.CmdId, r.Status, r.Reason);
        switch (r.Status)
        {
            case AckStatus.Done or AckStatus.Err:
                OnAck(new CommandAck(r.CmdId, r.Status.Value, r.Reason, r.Result));
                return;
            case AckStatus.Ack:
                sent.Acked = true;
                sent.Failed = false;
                sent.Reason = null;
                if (sent.TimedOut)
                {
                    sent.Status = "받음 · 라인 컨트롤러가 아직 처리 중";
                    sent.Unconfirmed = true;
                }
                else
                {
                    sent.Status = sent.Cmd == Cmds.Pause ? "받음 · 현재 원판 처리 후 정지" : "받음";
                }
                break;
            default:
                MarkUnresolved(sent, "조회 답에 상태가 없음");
                return;
        }
        UpdatePause();
    }

    /// <summary>결과 미확인 (노랑) + 이유 + 지금 라인 상태. 목록에는 남겨 둠 → 늦게 온 응답·재연결 조회는 반영.</summary>
    private void MarkUnresolved(SentCommand sent, string why)
    {
        sent.Querying = false;
        sent.Failed = false;
        sent.Status = "결과 미확인";
        sent.Reason = $"{why} · 지금 라인: {LineNow(sent)}";
        sent.Unconfirmed = true;
        _log.LogWarning("명령 결과 미확인 {CmdId} {Cmd}: {Reason}", sent.CmdId, sent.Cmd, sent.Reason);
        NoteRestored(sent);
        UpdatePause();
    }

    private string LineNow(SentCommand except) =>
        _store.State is { } s
            ? DisplayText.RunText(s.Run, _pending.Values.Any(p => p != except && p.Cmd == Cmds.Pause && !p.IsFinal), _store.DrainFinished)
            : "알 수 없음";

    // ===================== 응답 =====================

    private void OnAck(CommandAck ack)
    {
        if (ack.Status is AckStatus.Done or AckStatus.Err) JournalResolve(ack.CmdId);   // 착수 등 다른 곳이 지켜보는 명령도
        if (!_pending.TryGetValue(ack.CmdId, out var sent) || sent.WatchedElsewhere) return;
        switch (ack.Status)
        {
            case AckStatus.Ack:
                if (sent.Acked || sent.Unconfirmed) return;
                sent.Acked = true;
                sent.Failed = false;
                sent.Reason = null;
                sent.Status = sent.Cmd == Cmds.Pause ? "받음 · 현재 원판 처리 후 정지" : "받음";
                break;
            case AckStatus.Done:
                sent.Acked = true;
                sent.Querying = false;
                sent.Unconfirmed = false;
                sent.Failed = false;
                sent.Reason = null;
                sent.Result = ack.Result;
                sent.Status = "완료";
                sent.Done = true;
                _pending.Remove(ack.CmdId);
                _log.LogInformation("명령 완료 {CmdId} {Cmd}", sent.CmdId, sent.Cmd);
                NoteRestored(sent);
                break;
            case AckStatus.Err:
                sent.Acked = true;
                sent.Querying = false;
                sent.Unconfirmed = false;
                sent.Status = "거부";
                sent.Reason = ack.Reason ?? "이유 없음";
                sent.Failed = true;
                LastRejectText = $"{sent.Label} 거부: {sent.Reason}";
                _pending.Remove(ack.CmdId);
                _log.LogWarning("명령 거부 {CmdId} {Cmd}: {Reason}", sent.CmdId, sent.Cmd, sent.Reason);
                NoteRestored(sent);
                break;
        }
        UpdatePause();
    }

    private void UpdatePause() =>
        PauseInProgress = _pending.Values.Any(s => s.Cmd == Cmds.Pause && !s.IsFinal);
}
