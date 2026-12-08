using System.Diagnostics;
using Moble.LineContracts;

namespace LineController;

internal sealed partial class IntegratedLine
{
    private const string ClearInspectionDisplay = "CLEAR";
    private sealed record DisplayedInspection(string CycleId, string State);
    private sealed record PendingInspectionDisplay(string Id, int Sequence, string State, long? Session, Task<R2Reply> Result);
    private readonly List<PendingInspectionDisplay> _lcdPending = [];
    private DisplayedInspection? _lcdRequested;
    private long? _lcdSession;
    private long _lcdOpenedAt;
    private int _lcdSequence;
    private bool _lcdInitialized;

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

        // 실물은 STATE 응답의 USB 연결 번호를 쓴다. 모의 장비에는 단일 연결만 있다.
        long session = observed.UsbSession ?? 0;
        if (_lcdSession != session)
        {
            _lcdSession = session;
            _lcdOpenedAt = Stopwatch.GetTimestamp();
            _lcdSequence = 0;
            _lcdInitialized = false;
            _lcdRequested = null;
            SendInspectionDisplay(ClearInspectionDisplay, token);
            return;
        }
        if (!_lcdInitialized)
            return;

        var desired = CurrentInspectionDisplay();
        if (desired == _lcdRequested)
            return;
        _lcdRequested = desired;
        _lcdSequence++;
        SendInspectionDisplay(desired?.State ?? ClearInspectionDisplay, token);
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

    private void SendInspectionDisplay(string state, CancellationToken token)
    {
        string id = NewId();
        // LCD 응답을 기다리는 동안에도 R1은 벨트 정지와 상태 조회, 다음 LCD 비움을 요청한다.
        log.Write("r2-lcd-request", new { id, displaySeq = _lcdSequence, state, cycleId = _lcdRequested?.CycleId });
        _lcdPending.Add(new(id, _lcdSequence, state, _lcdSession,
            r2.SetInspectionDisplayAsync(id, _lcdSequence, state, _r2Observed?.UsbSession, token)));
    }

    private void CompleteInspectionDisplay(PendingInspectionDisplay pending)
    {
        try
        {
            var reply = pending.Result.GetAwaiter().GetResult();
            if (reply.Status != "DONE")
                throw new InvalidDataException("R2 LCD 표시 완료가 미확인입니다.");
            if (pending.Sequence == 0 && pending.Session == _lcdSession)
                _lcdInitialized = true;
            log.Write("r2-lcd-done", new { id = pending.Id, displaySeq = pending.Sequence, state = pending.State });
        }
        catch (Exception error) when (error is IOException or TimeoutException or InvalidOperationException
            or InvalidDataException or UnauthorizedAccessException or OperationCanceledException)
        {
            // LCD 표시 실패와 기존 R2 USB 단절 처리는 구분한다. 표시 실패는 라인을 정지시키지 않는다.
            log.Write("r2-lcd-unconfirmed", new { id = pending.Id, displaySeq = pending.Sequence, state = pending.State, error = error.Message });
        }
    }
}
