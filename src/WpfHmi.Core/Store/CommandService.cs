using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using WpfHmi.Core.Models;
using WpfHmi.Core.Options;
using WpfHmi.Core.Sources;

namespace WpfHmi.Core.Store;

/// <summary>보낸 명령 하나의 진행 상태 (보냄 → 받음 → 완료 / 거부 / 응답 없음).</summary>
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

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Tone), nameof(IsFinal))]
    private bool _failed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFinal))]
    private bool _done;

    public bool IsFinal => Done || Failed;
    public Tone Tone => Failed ? Tone.Warn : Done ? Tone.Ok : Tone.Neutral;
    public string Text => Reason is null ? $"{Label} · {Status}" : $"{Label} · {Status}: {Reason}";
}

/// <summary>
/// 명령에 번호를 붙여 보내고 line/cmd/ack로 결과를 맞춘다. 정해진 시간 안에 끝/실패가 없으면 "응답 없음".
/// </summary>
public sealed partial class CommandService : ObservableObject
{
    private readonly ILineSource _source;
    private readonly IUiDispatcher _ui;
    private readonly LineOptions _options;
    private readonly ILogger _log;
    private readonly Dictionary<string, SentCommand> _pending = [];
    private readonly string _prefix = $"W{DateTime.Now:HHmmss}";
    private int _seq;

    public CommandService(ILineSource source, LineStore store, IUiDispatcher ui, IOptions<LineOptions> options,
        ILogger<CommandService>? logger = null)
    {
        _log = logger ?? NullLogger<CommandService>.Instance;
        _source = source;
        _ui = ui;
        _options = options.Value;
        store.AckReceived += OnAck;
    }

    /// <summary>가장 최근에 보낸 명령 (화면 결과 줄).</summary>
    [ObservableProperty] private SentCommand? _last;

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
        _ = _source.SendAsync(new LineCommand(id, DateTime.Now, user, cmd, args));
        _ = WatchTimeoutAsync(sent);
        return sent;
    }

    private async Task WatchTimeoutAsync(SentCommand sent)
    {
        await Task.Delay(TimeSpan.FromSeconds(_options.CmdTimeoutSec));
        _ui.Post(() =>
        {
            if (sent.IsFinal) return;
            sent.Status = "응답 없음";
            sent.Reason = $"{_options.CmdTimeoutSec:0.#} s 안에 결과가 오지 않음";
            sent.Failed = true;
            _pending.Remove(sent.CmdId);
            _log.LogWarning("명령 응답 없음 {CmdId} {Cmd} ({Sec} s)", sent.CmdId, sent.Cmd, _options.CmdTimeoutSec);
        });
    }

    private void OnAck(CommandAck ack)
    {
        if (!_pending.TryGetValue(ack.CmdId, out var sent) || sent.IsFinal) return;
        switch (ack.Status)
        {
            case AckStatus.Ack:
                sent.Status = "받음";
                break;
            case AckStatus.Done:
                sent.Status = "완료";
                sent.Done = true;
                _pending.Remove(ack.CmdId);
                _log.LogInformation("명령 완료 {CmdId} {Cmd}", sent.CmdId, sent.Cmd);
                break;
            case AckStatus.Err:
                sent.Status = "거부";
                sent.Reason = ack.Reason ?? "이유 없음";
                sent.Failed = true;
                _pending.Remove(ack.CmdId);
                _log.LogWarning("명령 거부 {CmdId} {Cmd}: {Reason}", sent.CmdId, sent.Cmd, sent.Reason);
                break;
        }
    }
}
