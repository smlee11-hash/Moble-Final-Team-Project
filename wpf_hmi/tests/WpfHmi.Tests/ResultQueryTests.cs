using System.Text;
using Microsoft.Extensions.Options;
using WpfHmi.Core.Fake;
using WpfHmi.Core.Models;
using WpfHmi.Core.Options;
using WpfHmi.Core.Sources;
using WpfHmi.Core.Sources.Mqtt;
using WpfHmi.Core.Store;

namespace WpfHmi.Tests;

/// <summary>
/// 7-5 놓친 결과 조회: 완료 대기 시간이 지나면 1번, 다시 연결되면 1번 line/cmd/result/get으로 묻는다.
/// 답이 없거나 found=false면 "결과 미확인" + 이유 + 지금 라인 상태. 명령은 절대 다시 보내지 않는다.
/// </summary>
public class ResultQueryTests
{
    /// <param name="clock">대기 시간을 가상 시계로 (Advance로만 흐름 — CI 부하·벽시계와 상관없음). 없으면 실제 시간.</param>
    private static (StubSource Src, LineStore Store, CommandService Svc) Make(
        double ackSec, double doneSec, ConnectionState initial = ConnectionState.Connected, StartLotTests.VirtualDelay? clock = null)
    {
        // 가상 시계: 대기 뒤 이어지는 일이 xUnit 동기화 컨텍스트로 미뤄지지 않게 비움 → Advance 안에서 바로 실행 (순서 고정)
        if (clock is not null) SynchronizationContext.SetSynchronizationContext(null);
        var src = new StubSource(initial);
        var store = new LineStore(src, new ImmediateDispatcher());
        var svc = new CommandService(src, store, new ImmediateDispatcher(), Options.Create(new LineOptions
        {
            AckTimeoutSec = ackSec, DoneTimeoutSec = new() { ["Default"] = doneSec }, Operator = "테스트",
        }), delay: clock is null ? null : clock.Delay);
        return (src, store, svc);
    }

    private static LineStateInfo State(RunState run) => new(run, ControlMode.Auto, "기본", 1, "LOT-01", 0);

    [Fact]
    public void 시간_초과_조회_답이_완료면_완료로_반영()
    {
        var clock = new StartLotTests.VirtualDelay();
        var (src, _, svc) = Make(0.1, 0.2, clock: clock);
        src.Answer = id => new CommandResult(id, true, AckStatus.Done);
        var sent = svc.Send(Cmds.Run);
        src.Push(new AckMessage(new CommandAck(sent.CmdId, AckStatus.Ack)));
        clock.Advance(1);                                                       // 완료 대기 0.2 s → 조회
        Assert.True(sent.Done);
        Assert.Equal([sent.CmdId], src.Queried);
        Assert.Equal("운전 · 완료", sent.Text);
        Assert.Single(src.Sent);                                                // 명령은 한 번만 보냄
    }

    [Fact]
    public void 조회_답이_거부면_사유를_보여_준다()
    {
        var clock = new StartLotTests.VirtualDelay();
        var (src, _, svc) = Make(0.1, 0.2, clock: clock);
        src.Answer = id => new CommandResult(id, true, AckStatus.Err, "R2 공급·컨베이어가 준비되지 않았습니다.");
        var sent = svc.Send(Cmds.Run);
        clock.Advance(1);
        Assert.True(sent.Failed && sent.Status == "거부");
        Assert.Equal("운전 · 거부: R2 공급·컨베이어가 준비되지 않았습니다.", sent.Text);
    }

    [Fact]
    public void 기록이_없으면_결과_미확인과_지금_라인_상태()
    {
        var clock = new StartLotTests.VirtualDelay();
        var (src, _, svc) = Make(0.1, 0.2, clock: clock);
        src.Push(new StateMessage(State(RunState.Idle)));
        src.Answer = id => new CommandResult(id, false);
        var sent = svc.Send(Cmds.Run);
        clock.Advance(1);                                                       // 조회 → 기록 없음
        Assert.Equal("결과 미확인", sent.Status);
        Assert.True(sent.Unconfirmed);
        Assert.True(sent.IsFinal);
        Assert.Equal(Tone.Warn, sent.Tone);
        Assert.Contains("라인 컨트롤러에 기록 없음", sent.Text);
        Assert.EndsWith($"지금 라인: {DisplayText.Of(RunState.Idle)}", sent.Text);
    }

    [Fact]
    public void 조회_답이_받음이면_아직_처리_중이고_늦게_온_완료는_반영()
    {
        var clock = new StartLotTests.VirtualDelay();
        var (src, _, svc) = Make(0.1, 0.2, clock: clock);
        src.Answer = id => new CommandResult(id, true, AckStatus.Ack);
        var sent = svc.Send(Cmds.Pause);
        clock.Advance(1);
        Assert.Single(src.Queried);
        Assert.Equal("일시정지 · 받음 · 라인 컨트롤러가 아직 처리 중", sent.Text);
        Assert.True(sent.Unconfirmed);
        Assert.Equal(Tone.Warn, sent.Tone);
        Assert.False(svc.PauseInProgress);                                      // 버튼 잠금은 풂 (7-1과 같음)

        src.Push(new AckMessage(new CommandAck(sent.CmdId, AckStatus.Done)));
        Assert.True(sent.Done);
        Assert.Equal("일시정지 · 완료", sent.Text);
    }

    [Fact]
    public void 받음이_없던_명령도_시간_초과에_조회한다()
    {
        var clock = new StartLotTests.VirtualDelay();
        var (src, _, svc) = Make(0.1, 0.3, clock: clock);
        var sent = svc.Send(Cmds.Run);
        clock.Advance(0.15);                                                    // 받음 대기 0.1 s 지남, 완료 대기 0.3 s 전
        Assert.Equal("응답 없음", sent.Status);
        src.Answer = id => new CommandResult(id, true, AckStatus.Done);
        clock.Advance(1);
        Assert.True(sent.Done);
        Assert.Equal([sent.CmdId], src.Queried);
    }

    [Fact]
    public void 처음_연결은_조회하지_않고_다시_연결되면_조회한다()
    {
        var (src, _, svc) = Make(10, 20, ConnectionState.Disconnected);
        src.SetConnection(ConnectionState.Connected);                           // 처음 연결
        var sent = svc.Send(Cmds.Run);
        Assert.Empty(src.Queried);

        src.SetConnection(ConnectionState.Disconnected);
        src.Answer = id => new CommandResult(id, true, AckStatus.Done);
        src.SetConnection(ConnectionState.Connecting);
        src.SetConnection(ConnectionState.Connected);                           // 다시 연결
        Assert.Equal([sent.CmdId], src.Queried);
        Assert.True(sent.Done);
        Assert.Single(src.Sent);
    }

    [Fact]
    public void 같은_명령은_시간_초과_1번_재연결_1번까지만_조회하고_명령은_다시_보내지_않는다()
    {
        var clock = new StartLotTests.VirtualDelay();
        var (src, _, svc) = Make(0.1, 0.2, clock: clock);
        var sent = svc.Send(Cmds.Run);
        clock.Advance(1);                                                       // 시간 초과 조회 → 답 없음
        Assert.Equal("결과 미확인", sent.Status);
        Assert.Single(src.Queried);

        src.SetConnection(ConnectionState.Disconnected);
        src.SetConnection(ConnectionState.Connected);                           // 재연결 조회
        Assert.Equal(2, src.Queried.Count);
        clock.Advance(2);
        Assert.True(sent.Status == "결과 미확인" && sent.Reason!.StartsWith("다시 연결됨"));

        src.SetConnection(ConnectionState.Disconnected);
        src.SetConnection(ConnectionState.Connected);                           // 세 번째는 묻지 않음
        clock.Advance(3);
        Assert.Equal(2, src.Queried.Count);
        Assert.Single(src.Sent);
    }

    [Fact]
    public void 끊긴_채_시간이_지나면_바로_결과_미확인이고_다시_붙으면_한_번_묻는다()
    {
        var clock = new StartLotTests.VirtualDelay();
        var (src, _, svc) = Make(0.1, 0.2, clock: clock);
        src.Push(new StateMessage(State(RunState.Running)));
        var sent = svc.Send(Cmds.Run);
        src.SetConnection(ConnectionState.Disconnected);
        clock.Advance(1);
        Assert.Equal("결과 미확인", sent.Status);
        Assert.Empty(src.Queried);
        Assert.StartsWith("운전 · 결과 미확인: 0.2 s 안에 완료가 오지 않음 · 연결 끊김 · 지금 라인:", sent.Text);

        src.Answer = id => new CommandResult(id, true, AckStatus.Done);
        src.SetConnection(ConnectionState.Connected);
        Assert.Single(src.Queried);
        Assert.True(sent.Done);
    }

    [Fact]
    public void 내_목록에_없는_번호의_답은_무시한다()
    {
        var (src, _, svc) = Make(10, 20);
        var sent = svc.Send(Cmds.Run);
        src.Push(new ResultMessage(new CommandResult("W-다른WPF-1", false)));
        Assert.Equal("운전 · 보냄", sent.Text);
    }

    [Fact]
    public void 가짜_라인도_기록으로_답한다()
    {
        var line = new FakeLine(new FakeOptions { Seed = 1 }, clock: () => DateTime.Now);
        var cmd = new LineCommand("W-1", DateTimeOffset.Now, "t", Cmds.Run);
        line.Handle(cmd);
        var found = Assert.Single(line.QueryResult("W-1").OfType<ResultMessage>());   // 쌓여 있던 상태 메시지도 같이 나옴
        Assert.True(found.Result.Found);
        Assert.NotNull(found.Result.Status);                                    // 운전 가능 여부에 따라 DONE 또는 ERR
        var none = Assert.Single(line.QueryResult("W-없음").OfType<ResultMessage>());
        Assert.False(none.Result.Found);
    }

    // ---------- LineMapper ----------

    private static LineMessage? Map(string topic, string json) => LineMapper.Map(topic, Encoding.UTF8.GetBytes(json));

    [Fact]
    public void 결과_답_JSON을_읽는다()
    {
        var done = Assert.IsType<ResultMessage>(Map("line/cmd/result", """{"cmdId":"W-1","found":true,"status":"DONE"}"""));
        Assert.Equal(new CommandResult("W-1", true, AckStatus.Done), done.Result);

        var err = Assert.IsType<ResultMessage>(Map("line/cmd/result", """{"cmdId":"W-2","found":true,"status":"ERR","reason":"준비 안 됨"}"""));
        Assert.Equal(new CommandResult("W-2", true, AckStatus.Err, "준비 안 됨"), err.Result);

        var none = Assert.IsType<ResultMessage>(Map("line/cmd/result", """{"cmdId":"W-3","found":false}"""));
        Assert.Equal(new CommandResult("W-3", false), none.Result);
    }

    [Fact]
    public void 결과_조회_요청은_cmdId_하나이고_구독에_결과_토픽이_있다()
    {
        Assert.Equal("""{"cmdId":"W-1"}""", Encoding.UTF8.GetString(LineMapper.ToResultRequestPayload("W-1")));
        Assert.Equal("line/cmd/result/get", LineMapper.ResultRequestTopic);
        Assert.Contains("line/cmd/result", LineMapper.SubscribeTopics);
    }
}
