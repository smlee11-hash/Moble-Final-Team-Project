using WpfHmi.Core.Models;

namespace WpfHmi.Core.Fake;

/// <summary>
/// 가짜 라인 — 현재·대기 로트와 착수(START_LOT). R1 실제 프로그램에는 아직 착수 처리가 없어 여기서 흉내 낸다
/// (R1·R7 11-19, contracts/messages "로트 표시와 착수"). 숫자·시간은 실물값이 아니다.
/// </summary>
public sealed partial class FakeLine
{
    public const string StartLotFailReason = "착수할 대기 로트와 레시피를 확인할 수 없습니다.";

    /// <summary>개발용 오류 넣기 코드: 대기 로트 넣기 / 빼기 (MES가 예약·취소한 것처럼).</summary>
    public const string ReserveNextLot = "NEXT_LOT";
    public const string CancelNextLot = "NEXT_LOT_CANCEL";

    private string? _lot;
    private NextLotInfo? _next;
    private int _lotSeq = 1;
    private readonly List<(double At, Action Act)> _later = [];

    /// <summary>대기 로트 하나 — 자기 레시피 이름·버전을 가진다 (착수하면 그대로 현재 레시피가 됨, +1 하지 않음).</summary>
    public sealed record NextLotInfo(string Lot, string Recipe, int Version);

    public string? Lot => _lot;
    public NextLotInfo? NextLot => _next;

    private void InitLots()
    {
        _lot = LineStateInfo.LotOrNull(_o.Lot);
        if (LineStateInfo.LotOrNull(_o.NextLot) is { } n)
            _next = new NextLotInfo(n, _o.NextRecipe, _o.NextRecipeVersion);
    }

    /// <summary>대기 로트 넣기 (MES 예약 흉내). 이미 있으면 그대로. 번호는 L-FAKE-02, 03 …</summary>
    public void Reserve(string? lot = null, string? recipe = null, int? version = null)
    {
        if (_next is not null && lot is null) return;
        _next = new NextLotInfo(lot ?? $"L-FAKE-{++_lotSeq:00}", recipe ?? _o.NextRecipe, version ?? _o.NextRecipeVersion);
        _stateDirty = true;
        Emit("OPERATOR", detail: $"대기 로트 {_next.Lot} 예약 (레시피 {_next.Recipe} v{_next.Version}) — 가짜 MES");
    }

    /// <summary>대기 로트 빼기 (예약 취소 흉내) → line/state.nextLot = null.</summary>
    public void CancelReserve()
    {
        if (_next is null) return;
        Emit("OPERATOR", detail: $"대기 로트 {_next.Lot} 예약 취소 — 가짜 MES");
        _next = null;
        _stateDirty = true;
    }

    private void Later(double afterSec, Action act) => _later.Add((_t + afterSec, act));

    private void StepLater()
    {
        foreach (var item in _later.Where(x => x.At <= _t).OrderBy(x => x.At).ToList())
        {
            _later.Remove(item);
            item.Act();
        }
    }

    /// <summary>
    /// START_LOT: IDLE이고 대상 = 대기 로트면 ACK → 약 2 s 뒤 현재 로트 = 대기 로트(레시피·버전 그대로), 대기 로트 없음 → DONE.
    /// 아니면 ERR. 시험용 Fake:StartLotMode로 순서·실패를 바꾼다.
    /// </summary>
    private IReadOnlyList<LineMessage> HandleStartLot(LineCommand cmd)
    {
        var mode = _o.StartLotMode;
        var apply = Math.Max(0.1, _o.StartLotApplySec);
        if (Is(mode, "NoReply"))
        {
            // 응답 안 함 — R1에 기록도 없음 (결과 조회 → found:false)
            return Flush();
        }

        var ack = new CommandAck(cmd.CmdId, AckStatus.Ack);
        var ackDelay = Is(mode, "AckLate") ? 6.0 : 0;
        if (ackDelay > 0) Later(ackDelay, () => _out.Add(new AckMessage(ack)));
        else _out.Add(new AckMessage(ack));
        _done[cmd.CmdId] = ack;

        var target = Arg(cmd, "lotNo");
        var ok = Run == RunState.Idle && _next is { } n && n.Lot == target && !Is(mode, "Err");
        if (!ok)
        {
            Finish(new CommandAck(cmd.CmdId, AckStatus.Err, StartLotFailReason), ackDelay + 0.5);
            return Flush();
        }

        var next = _next!;
        var at = ackDelay + apply;
        if (Is(mode, "DoneFirst"))
        {
            Finish(new CommandAck(cmd.CmdId, AckStatus.Done), at);
            Later(at + 1.0, () => Activate(next, cmd.User));
        }
        else
        {
            // 기본 (StateFirst): line/state 먼저, DONE 조금 뒤
            Later(at, () => Activate(next, cmd.User));
            Finish(new CommandAck(cmd.CmdId, AckStatus.Done), at + 0.5);
        }
        return Flush();
    }

    private static bool Is(string? mode, string name) => string.Equals(mode, name, StringComparison.OrdinalIgnoreCase);

    /// <summary>대기 로트를 현재 로트로: 레시피 이름·버전은 예약된 로트 값 그대로.</summary>
    private void Activate(NextLotInfo next, string? user)
    {
        _lot = next.Lot;
        _recipeName = next.Recipe;
        _recipeVersion = next.Version;
        if (_next == next) _next = null;
        _stateDirty = true;
        Emit("OPERATOR", detail: $"로트 {next.Lot} 착수 · 레시피 {next.Recipe} v{next.Version}", user: user);
    }

    /// <summary>끝남/실패를 afterSec 뒤에 보내고, 결과 조회 기록은 그때 바꾼다.</summary>
    private void Finish(CommandAck ack, double afterSec) => Later(afterSec, () => Finish(ack));
}
