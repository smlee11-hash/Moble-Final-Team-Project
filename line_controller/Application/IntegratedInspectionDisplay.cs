using System.Diagnostics;
using Moble.LineContracts;

namespace LineController;

internal sealed partial class IntegratedLine
{
    private const string ClearInspectionDisplay = "CLEAR";
    private sealed record DisplayedInspection(string CycleId, string State);
    private sealed record PendingInspectionDisplay(string Id, int Sequence, string State, Task<R2Reply> Result);
    private readonly List<PendingInspectionDisplay> _lcdPending = [];
    private DisplayedInspection? _lcdRequested;
    private long? _lcdSession;
    private long _lcdOpenedAt;
    private int _lcdSequence;
    private sealed record LcdInitialization(string Id, string? SessionId, bool Retried, string? Error);
    private Task<LcdInitialization>? _lcdInitialization;
    private string? _lcdSessionId;

    // H-012: 검사 결과 LCD 송신은 기본 끔. R1_ENABLE_LCD_DISPLAY가 정확히 "true"일 때만 보낸다(시작 때 한 번 읽음).
    internal const string LcdDisplaySetting = "R1_ENABLE_LCD_DISPLAY";
    internal static bool LcdDisplayRequested => Environment.GetEnvironmentVariable(LcdDisplaySetting) == "true";
    private readonly bool _lcdEnabled = LcdDisplayRequested;

    private void UpdateInspectionDisplay(CancellationToken token)
    {
        // 끈 상태에서는 연결 직후 CLEAR도 보내지 않는다.
        if (!_lcdEnabled)
            return;

        foreach (var pending in _lcdPending.Where(update => update.Result.IsCompleted).ToArray())
        {
            _lcdPending.Remove(pending);
            CompleteInspectionDisplay(pending);
        }

        if (r2.TransportConnected is false || _r2Observed is not { } observed)
            return;

        // R1의 포트 연결 번호로 이전 응답을 버리고, R2가 발급한 식별값으로 UNO의 이전 표시 요청을 구분한다.
        long session = observed.UsbSession ?? 0;
        if (_lcdSession != session)
        {
            _lcdSession = session;
            _lcdOpenedAt = Stopwatch.GetTimestamp();
            _lcdSequence = 0;
            _lcdSessionId = null;
            _lcdRequested = null;
            _lcdInitialization = InitializeInspectionDisplayAsync(observed.UsbSession, token);
            return;
        }

        if (_lcdInitialization is { IsCompleted: true } initialization)
        {
            _lcdInitialization = null;
            var result = initialization.GetAwaiter().GetResult();
            if (result.SessionId is { } sessionId)
            {
                var entry = new { id = result.Id, displaySeq = 0, state = ClearInspectionDisplay, lcdSessionId = sessionId };
                log.Write("r2-lcd-request", entry);
                if (result.Retried)
                    log.Write("r2-lcd-initialization-retry", entry);
                if (result.Error is null)
                {
                    _lcdSessionId = sessionId;
                    log.Write("r2-lcd-done", entry);
                }
            }
            if (result.Error is { } error)
                log.Write("r2-lcd-session-unconfirmed", new { id = result.Id, usbSession = observed.UsbSession, error });
        }
        if (_lcdSessionId is not { } lcdSessionId)
            return;

        var desired = CurrentInspectionDisplay();
        if (desired == _lcdRequested)
            return;
        _lcdRequested = desired;
        _lcdSequence++;
        SendInspectionDisplay(lcdSessionId, desired?.State ?? ClearInspectionDisplay, token);
    }

    private DisplayedInspection? CurrentInspectionDisplay()
    {
        if (!HasMqttConnection || _state is not (RunState.Running or RunState.Draining or RunState.Paused) ||
            Wafer is not { Completed: false, Inspection: { } inspection } wafer ||
            wafer.InspectionReceivedAt < _lcdOpenedAt)
            return null;

        // CAM3가 도착을 먼저 보냈다면 뒤늦은 CAM1 결과는 LCD에 올리지 않는다.
        // 양쪽이 읽은 원판 번호가 다르면 다른 원판의 도착으로 표시를 지우지 않는다.
        if (wafer.Arrival is { } arrival &&
            (inspection.DiscNo is null || arrival.DiscNo is null || inspection.DiscNo == arrival.DiscNo))
            return null;

        return new(wafer.CycleId, inspection.Verdict switch
        {
            InspectionVerdict.Ok => "OK",
            InspectionVerdict.Ng => "NG",
            _ => "UNKNOWN",
        });
    }

    private async Task<LcdInitialization> InitializeInspectionDisplayAsync(long? usbSession, CancellationToken token)
    {
        string id = NewId();
        string? sessionId = null;
        bool retried = false;
        try
        {
            var session = await r2.QueryInspectionDisplaySessionAsync(usbSession, token).ConfigureAwait(false);
            if (session is not { Type: "LCD_SESSION", LcdSessionId: { Length: > 0 and <= 32 } issued } ||
                session.UsbSession != usbSession ||
                issued.Any(value => !char.IsAsciiLetterOrDigit(value) && value != '-'))
                throw new InvalidDataException("R2 LCD 세션 식별값을 확인하지 못했습니다.");
            sessionId = issued;

            R2Reply reply;
            try
            {
                reply = await r2.SetInspectionDisplayAsync(id, issued, 0, ClearInspectionDisplay, usbSession, token)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // 완료 응답만 놓쳤을 수 있어 같은 USB 연결과 같은 명령 번호로 한 번만 다시 확인한다.
                retried = true;
                reply = await r2.SetInspectionDisplayAsync(id, issued, 0, ClearInspectionDisplay, usbSession, token)
                    .ConfigureAwait(false);
            }
            if (reply is not { Status: "DONE" } || reply.UsbSession != usbSession)
                throw new InvalidDataException("R2 LCD 초기화 완료를 확인하지 못했습니다.");
            return new(id, sessionId, retried, null);
        }
        catch (Exception error) when (IsInspectionDisplayError(error))
        {
            // 연결이 바뀌면 이전 작업 결과를 버릴 수 있도록 예외도 결과에 담고, 로그는 운전 루프에서 기록한다.
            return new(id, sessionId, retried, error.Message);
        }
    }

    private void SendInspectionDisplay(string lcdSessionId, string state, CancellationToken token)
    {
        string id = NewId();
        // LCD 응답을 기다리는 동안에도 R1은 벨트 정지와 상태 조회, 다음 LCD 비움을 요청한다.
        log.Write("r2-lcd-request", new { id, displaySeq = _lcdSequence, state, lcdSessionId, cycleId = _lcdRequested?.CycleId });
        _lcdPending.Add(new(id, _lcdSequence, state,
            r2.SetInspectionDisplayAsync(id, lcdSessionId, _lcdSequence, state, _r2Observed?.UsbSession, token)));
    }

    private void CompleteInspectionDisplay(PendingInspectionDisplay pending)
    {
        try
        {
            var reply = pending.Result.GetAwaiter().GetResult();
            if (reply.Status != "DONE")
                throw new InvalidDataException("R2 LCD 표시 완료가 미확인입니다.");
            log.Write("r2-lcd-done", new { id = pending.Id, displaySeq = pending.Sequence, state = pending.State });
        }
        catch (Exception error) when (IsInspectionDisplayError(error))
        {
            // LCD 표시 실패와 기존 R2 USB 단절 처리는 구분한다. 표시 실패는 라인을 정지시키지 않는다.
            log.Write("r2-lcd-unconfirmed", new { id = pending.Id, displaySeq = pending.Sequence, state = pending.State, error = error.Message });
        }
    }

    private static bool IsInspectionDisplayError(Exception error) =>
        error is IOException or TimeoutException or InvalidOperationException
            or InvalidDataException or UnauthorizedAccessException or OperationCanceledException;
}
