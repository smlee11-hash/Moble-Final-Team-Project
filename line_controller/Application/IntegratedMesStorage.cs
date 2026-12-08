using System.Text.Json;
using Moble.LineContracts;

namespace LineController;

internal sealed partial class IntegratedLine
{
    private static readonly TimeSpan MesDelayLimit = TimeSpan.FromSeconds(30);
    private const int MesReplayBatch = 50;
    private const int MesEmergencyMemoryLimit = 50;
    private const string MesStorageFlagsState = "mes-storage-flags";
    private readonly int _storageMaximum = RunSettings.ReadPositiveSetting("R1_MES_SPOOL_MAX_EVENTS", 50_000);
    private readonly long _storageFreeMinimum = RunSettings.ReadPositiveSetting("R1_MES_SPOOL_MIN_FREE_MIB", 1024) * 1024L * 1024L;
    private readonly Queue<(string EventId, JsonElement Body)> _mesWriteRecovery = new();
    private bool _mesDelayWarning;
    private bool _mesCapacityHold;
    private bool _mesWriteOverflow;
    private long? _storageFreeBytes;
    private string? _localMesWriteError;
    private MesStorageFlags _storedMesStorageFlags = new(false, false);

    private sealed record MesStorageFlags(bool Delayed, bool CapacityHold);

    // 기본 상한 5만 건에서 100건은 이미 시작한 원판의 결과를 기록할 공간으로 남긴다.
    private int StorageFeedLimit => _storageMaximum - Math.Min(100, Math.Max(1, _storageMaximum / 10));
    private int StorageWarningLimit => (int)(_storageMaximum * 80L / 100);
    private int StorageResumeLimit => (int)(_storageMaximum * 90L / 100);

    private string? StorageFeedHoldReason =>
        _localMesWriteError ??
        (_storageFreeBytes is null ? "R1 기록용 드라이브의 여유 공간을 확인할 수 없습니다." :
         _storageFreeBytes < _storageFreeMinimum ? "R1 기록용 드라이브의 여유 공간이 부족합니다." :
         _mesCapacityHold ? "R1의 로컬 MES 기록이 보관 한도에 가까워 신규 투입을 보류합니다." : null);

    private MesStorageStatus StorageStatus()
    {
        string? reason = StorageFeedHoldReason;
        return new(pendingMes.Count, pendingMes.ConflictCount, _mesDelayWarning,
            pendingMes.TotalCount >= StorageWarningLimit || _storageFreeBytes < _storageFreeMinimum,
            reason is not null, reason);
    }

    public void InitializeMesStorage()
    {
        if (_storageMaximum < 10)
            throw new ArgumentException("R1_MES_SPOOL_MAX_EVENTS는 10 이상이어야 합니다.");
        if (pendingMes.ReadLineState(MesStorageFlagsState) is { } saved &&
            saved.Deserialize<MesStorageFlags>(LineMessageJson.Options) is { } flags)
        {
            _storedMesStorageFlags = flags;
            _mesDelayWarning = flags.Delayed;
            _mesCapacityHold = flags.CapacityHold;
        }
        ObserveStorageVolume();
        SaveOperatorRemovalEvent();
        UpdateMesStorageFlags(DateTimeOffset.UtcNow);
    }

    private void ObserveStorageVolume()
    {
        try
        {
            _storageFreeBytes = pendingMes.AvailableFreeBytes;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _storageFreeBytes = null;
        }
    }

    private void UpdateMesStorageFlags(DateTimeOffset now)
    {
        // 정상 발행 직후 대기 목록이 잠깐 생긴다. 30초가 지난 첫 건부터 경고하고 0건일 때 해제한다.
        _mesDelayWarning = pendingMes.Count > 0 && (_mesDelayWarning ||
            pendingMes.OldestPendingAt is { } oldest && now - oldest >= MesDelayLimit);
        if (pendingMes.TotalCount >= StorageFeedLimit || _storageFreeBytes < _storageFreeMinimum || _storageFreeBytes is null)
            _mesCapacityHold = true;
        else if (pendingMes.TotalCount < StorageResumeLimit && _localMesWriteError is null)
            _mesCapacityHold = false;
    }

    private bool StopForMesWriteFailure(CancellationToken token)
    {
        if (_localMesWriteError is not { } reason)
            return false;
        Alarm(reason, token, "LOCAL_MES_WRITE_FAILED");
        return true;
    }

    private void SaveMesStorageFlags()
    {
        var flags = new MesStorageFlags(_mesDelayWarning, _mesCapacityHold);
        if (flags == _storedMesStorageFlags)
            return;
        // 재시작하더라도 이미 표시한 지연과 수위가 낮아질 때까지의 보류를 유지한다.
        // 상태 파일만 쓰지 못한 경우 생산 기록의 원본은 그대로 남으므로 다음 조회 때 다시 기록한다.
        try
        {
            pendingMes.SaveLineState(MesStorageFlagsState, JsonSerializer.SerializeToElement(flags, LineMessageJson.Options));
            _storedMesStorageFlags = flags;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.Write("mes-storage-state-unavailable", e.Message);
        }
    }

    private void StoreMesEvent(string eventId, JsonElement body)
    {
        var now = DateTimeOffset.UtcNow;
        // 먼저 파일을 확정한 뒤 발행한다. 쓰기 장애 중 들어온 원판 결과는 제한된 메모리에 임시 보관한다.
        if (_mesWriteRecovery.Count != 0 || _mesWriteOverflow)
        {
            KeepMesEventForRecovery(eventId, body);
            return;
        }
        bool sendNow = _mesWritable && Ready("mes") && !pendingMes.HasUnsent;
        try
        {
            pendingMes.Save(eventId, body, sendNow ? now.AddSeconds(5) : DateTimeOffset.MinValue);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            KeepMesEventForRecovery(eventId, body);
            log.Write("mes-local-write-failed", new { eventId, error = e.Message, retainedInMemory = !_mesWriteOverflow });
            return;
        }
        if (sendNow)
            Send("line/mes/event", body);
    }

    private void KeepMesEventForRecovery(string eventId, JsonElement body)
    {
        // 투입 기록을 쓰지 못한 동안 들어온 검사 결과가 먼저 저장되는 것을 막는다.
        if (_mesWriteRecovery.Count < MesEmergencyMemoryLimit)
            _mesWriteRecovery.Enqueue((eventId, body));
        else
        {
            _mesWriteOverflow = true;
            log.Write("mes-local-write-overflow", new { eventId });
        }
        _localMesWriteError = _mesWriteOverflow
            ? "로컬 저장 실패와 임시 보관 한도 초과 · 장비와 생산 기록을 직접 확인하세요."
            : "R1 로컬 파일을 저장하지 못했습니다. 저장 공간과 쓰기 권한을 확인하세요.";
    }

    private void PollMesStorage(DateTimeOffset now)
    {
        ObserveStorageVolume();
        for (int saved = 0; saved < MesReplayBatch && _mesWriteRecovery.TryPeek(out var next); saved++)
        {
            try
            {
                pendingMes.Save(next.EventId, next.Body, DateTimeOffset.MinValue);
                _mesWriteRecovery.Dequeue();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                break;
            }
        }
        if (_mesWriteRecovery.Count == 0 && !_mesWriteOverflow && SaveOperatorRemovalEvent() && SaveRestartRemovalEvents())
            _localMesWriteError = null;

        string? heldRemoval = _pendingOperatorRemoval?.Str("eventId");
        if (_mesWritable && Ready("mes"))
            foreach (var body in pendingMes.ReadDue(now, MesReplayBatch))
                if (heldRemoval is null || body.Str("eventId") != heldRemoval)
                    Send("line/mes/event", body);
        UpdateMesStorageFlags(now);
        SaveMesStorageFlags();
    }
}
