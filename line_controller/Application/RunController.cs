using Moble.LineContracts;

namespace LineController;

internal sealed class RunController(IMainBelt mainBelt)
{
    private readonly Dictionary<string, CommandAck> _results = new(StringComparer.Ordinal);
    private bool _running;
    private string? _pendingStart;

    // 기본 RUN 시험의 상태다. 프로그램 경과 시간은 MQTT 발행 때 공통 시계에서 채운다.
    public LineStateInfo State => new(
        _running ? RunState.Running : RunState.Idle, ControlMode.Auto, "기본", 1, "LOT-01", 0, RunHold: false,
        StartLotAllowed: false, StartLotBlockReason: "통합 실행 모드에서 착수할 수 있습니다.");

    public CommandAck? PreviousReply(string cmdId) =>
        _pendingStart == cmdId ? new(cmdId, AckStatus.Ack) : _results.GetValueOrDefault(cmdId);

    public CommandAck? BeginStart(string cmdId)
    {
        if (_running)
            return Remember(new(cmdId, AckStatus.Err, "이미 운전 중입니다."));

        if (_pendingStart is not null)
            return Remember(new(cmdId, AckStatus.Err, "메인 벨트 시작을 확인 중입니다."));

        if (!mainBelt.IsReady)
            return Remember(new(cmdId, AckStatus.Err, "R2 공급·컨베이어가 준비되지 않았습니다."));

        _pendingStart = cmdId;
        return null;
    }

    public Task<bool> RequestBeltStartAsync(CancellationToken cancellationToken) =>
        mainBelt.StartAsync(cancellationToken);

    public CommandAck CompleteStart(string cmdId, bool pulseOutput)
    {
        _pendingStart = null;

        // R2가 메인 벨트 펄스 출력을 켰다고 답해야 WPF에 운전 시작 완료를 알린다.
        // 이번 단계에서 이 응답은 모의 값이며 벨트의 실제 움직임을 측정하지 않는다.
        if (!pulseOutput)
            return Remember(new(cmdId, AckStatus.Err, "R2에서 메인 벨트 펄스 출력이 켜졌는지 확인하지 못했습니다."));

        _running = true;
        return Remember(new(cmdId, AckStatus.Done));
    }

    private CommandAck Remember(CommandAck reply)
    {
        _results.Add(reply.CmdId, reply);
        return reply;
    }
}
