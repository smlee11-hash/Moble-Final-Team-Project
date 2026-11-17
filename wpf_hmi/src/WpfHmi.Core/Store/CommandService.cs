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
/// 보냄 → 받음 → 완료 / 거부. ACK가 안 오면 "응답 없음", ACK 뒤 완료가 안 오면 "결과 확인 중".
/// 늦게 온 응답은 반영한다 (응답 없음 → 받음·완료·거부, 결과 확인 중 → 완료·거부).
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

    /// <summary>ACK는 왔는데 완료 대기 시간 안에 DONE·ERR가 안 옴.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Tone), nameof(IsFinal))]
    private bool _unconfirmed;

    public bool Acked { get; internal set; }

    /// <summary>더 기다리지 않는 상태 (버튼 잠금 해제 기준). 결과 확인 중도 포함.</summary>
    public bool IsFinal => Done || Failed || Unconfirmed;

    public Tone Tone => Failed || Unconfirmed ? Tone.Warn : Done ? Tone.Ok : Tone.Neutral;
    public string Text => Reason is null ? $"{Label} · {Status}" : $"{Label} · {Status}: {Reason}";
}

/// <summary>
/// 명령에 번호를 붙여 보내고 line/cmd/ack로 결과를 맞춘다.
/// 번호: W{켠 날짜}T{켠 시각}-{실행별 4자}-{순번} (R1 11-16·11-17 합의).
/// </summary>
public sealed partial class CommandService : ObservableObject
{
    private readonly ILineSource _source;
    private readonly IUiDispatcher _ui;
    private readonly LineOptions _options;
    private readonly ILogger _log;
    private readonly Dictionary<string, SentCommand> _pending = [];
    private readonly string _prefix;
    private int _seq;

    public CommandService(ILineSource source, LineStore store, IUiDispatcher ui, IOptions<LineOptions> options,
        ILogger<CommandService>? logger = null)
    {
        _log = logger ?? NullLogger<CommandService>.Instance;
        _source = source;
        _ui = ui;
        _options = options.Value;
        RunId = AppRun.Id;
        _prefix = $"W{DateTime.Now:yyyyMMdd'T'HHmmss}-{RunId}";
        store.AckReceived += OnAck;
    }

    /// <summary>이번 실행을 구분하는 4자 (같은 초에 WPF가 여러 대 켜져도 번호가 겹치지 않게).</summary>
    public string RunId { get; }

    /// <summary>가장 최근에 보낸 명령 (화면 결과 줄).</summary>
    [ObservableProperty] private SentCommand? _last;

    /// <summary>
    /// 내가 보낸 일시정지가 아직 끝나지 않음 (받음 상태). R1은 진행 중인 원판을 처리한 뒤 PAUSED + DONE을 보낸다.
    /// 이 동안 위쪽 띠는 "일시정지 중 · 현재 원판 처리 후 정지" (R1 11-17 ②).
    /// </summary>
    [ObservableProperty] private bool _pauseInProgress;

    /// <param name="label">화면에 보일 이름 (없으면 명령 이름의 한국어). 예: 수동 동작 "게이트 열기".</param>
    public SentCommand Send(string cmd, IReadOnlyDictionary<string, string>? args = null, string? label = null)
    {
        var id = $"{_prefix}-{++_seq}";
        var sent = new SentCommand(id, cmd, label ?? DisplayText.CommandLabel(cmd));
        _pending[id] = sent;
        Last = sent;
        var user = string.IsNullOrWhiteSpace(_options.Operator) ? "-" : _options.Operator;
        _log.LogInformation("명령 보냄 {CmdId} {Cmd} {Args} (작업자 {User})", id, cmd,
            args is null ? "" : string.Join(",", args.Select(a => $"{a.Key}={a.Value}")), user);
        var command = new LineCommand(id, DateTimeOffset.Now, user, cmd, args);
        _lastCommand = (command, sent.Label);
        _ = _source.SendAsync(command);
        _ = WatchAsync(sent);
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
        var sent = new SentCommand(last.Command.CmdId, last.Command.Cmd, $"{last.Label} (같은 번호 다시)");
        _pending[sent.CmdId] = sent;
        Last = sent;
        _log.LogWarning("개발용: 같은 번호로 다시 보냄 {CmdId} {Cmd}", last.Command.CmdId, last.Command.Cmd);
        _ = _source.SendAsync(last.Command);
        _ = WatchAsync(sent);
        UpdatePause();
        return sent;
    }

    private async Task WatchAsync(SentCommand sent)
    {
        var ackSec = _options.AckTimeoutSec;
        var doneSec = Math.Max(_options.DoneTimeoutFor(sent.Cmd), ackSec);

        await Task.Delay(TimeSpan.FromSeconds(ackSec));
        _ui.Post(() =>
        {
            if (sent.Acked || sent.IsFinal) return;
            sent.Status = "응답 없음";
            sent.Reason = $"{ackSec:0.#} s 안에 받음 응답이 없음";
            sent.Failed = true;
            _log.LogWarning("명령 응답 없음 {CmdId} {Cmd} ({Sec} s)", sent.CmdId, sent.Cmd, ackSec);
            UpdatePause();
        });

        await Task.Delay(TimeSpan.FromSeconds(doneSec - ackSec));
        _ui.Post(() =>
        {
            if (!_pending.ContainsKey(sent.CmdId)) return;   // 완료·거부로 이미 끝남
            if (!sent.Acked)
            {
                // 끝까지 ACK도 없음 → 더 기다리지 않음
                _pending.Remove(sent.CmdId);
                return;
            }
            sent.Status = "결과 확인 중";
            sent.Reason = $"{doneSec:0.#} s 안에 완료가 오지 않음 — 라인 상태를 확인하세요";
            sent.Unconfirmed = true;
            _log.LogWarning("명령 결과 확인 중 {CmdId} {Cmd} ({Sec} s)", sent.CmdId, sent.Cmd, doneSec);
            UpdatePause();
        });
    }

    private void OnAck(CommandAck ack)
    {
        if (!_pending.TryGetValue(ack.CmdId, out var sent)) return;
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
                sent.Unconfirmed = false;
                sent.Failed = false;
                sent.Reason = null;
                sent.Status = "완료";
                sent.Done = true;
                _pending.Remove(ack.CmdId);
                _log.LogInformation("명령 완료 {CmdId} {Cmd}", sent.CmdId, sent.Cmd);
                break;
            case AckStatus.Err:
                sent.Acked = true;
                sent.Unconfirmed = false;
                sent.Status = "거부";
                sent.Reason = ack.Reason ?? "이유 없음";
                sent.Failed = true;
                _pending.Remove(ack.CmdId);
                _log.LogWarning("명령 거부 {CmdId} {Cmd}: {Reason}", sent.CmdId, sent.Cmd, sent.Reason);
                break;
        }
        UpdatePause();
    }

    private void UpdatePause() =>
        PauseInProgress = _pending.Values.Any(s => s.Cmd == Cmds.Pause && !s.IsFinal);
}
