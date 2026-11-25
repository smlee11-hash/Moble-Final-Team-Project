namespace LineController;

internal sealed partial class IntegratedLine
{
    private bool _ngExitReported;
    private NgExitWatch? _ngExitWatch;

    private sealed class NgExitWatch(SingleWaferCycle wafer, long baseline)
    {
        public SingleWaferCycle Wafer { get; } = wafer;
        public long Baseline { get; } = baseline;
        public bool Interrupted { get; set; }
    }

    private void ObserveNgExit(R2Reply state)
    {
        _ngExitReported |= state.NgExitCount is not null || state.NgExitBlocked is not null;
        if (_ngExitWatch is { } watch && (state.NgExitCount is null || state.NgExitCount < watch.Baseline ||
            state.NgExitBlocked is null || state.Fault is not null))
            watch.Interrupted = true;
    }

    private void InterruptNgExitWatch()
    {
        if (_ngExitWatch is { } watch)
            watch.Interrupted = true;
    }

    private void WatchNgExit(SingleWaferCycle wafer, CancellationToken token)
    {
        if (!_ngExitReported)
            return;
        if (_ngExitWatch is not null ||
            ObserveR2(token) is not { NgExitCount: >= 0 and long baseline, NgExitBlocked: false, Fault: null })
            throw new InvalidOperationException("NG 수거 IR이 비고 통과 횟수를 확인할 수 있는지 점검하세요.");

        // 배출을 시작하기 직전의 누적 통과 횟수를 이 원판에 연결한다.
        _ngExitWatch = new(wafer, baseline);
    }

    private void ConfirmNgExit(SingleWaferCycle wafer, RejectWaferCycle reject)
    {
        if (_ngExitWatch is not { } watch || watch.Wafer != wafer)
            return;
        if (watch.Interrupted ||
            (_r2Observed?.NgExitCount is long rawCount && rawCount - watch.Baseline > 1))
            throw new InvalidOperationException("NG 수거 IR 통과 횟수를 현재 원판과 대조할 수 없습니다.");
        if (!reject.IsDischarging || reject.MarkArrivalId is not { } arrivalId ||
            _r2Observed is not { NgExitCount: long count, NgExitBlocked: false } ||
            count - watch.Baseline != 1)
            return;

        // 수거 IR이 확인한 한 장만 기록한다. 전체 비움은 보조 벨트의 다른 원판까지 대조한다.
        if (reject.ReportDischarge(arrivalId, binConfirmed: true, beltEmpty: !HasOtherAuxiliaryWafer(wafer)))
            RecordMes("AUX_DISCHARGED", wafer, new { });
    }
}
