using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Moble.LineContracts;

namespace LineController;

internal sealed class MesPendingStore : IDisposable
{
    private const string ConflictExtension = ".conflict";
    private readonly string _directory;
    private readonly DriveInfo _volume;
    private readonly FileStream _lock;
    private readonly Dictionary<string, Entry> _pending = new(StringComparer.Ordinal);
    private readonly SortedSet<Entry> _byAge = new(Comparer<Entry>.Create((a, b) =>
    {
        int time = a.StoredAt.CompareTo(b.StoredAt);
        return time != 0 ? time : a.Number.CompareTo(b.Number);
    }));
    private readonly SortedSet<Entry> _retrySchedule = new(Comparer<Entry>.Create((a, b) =>
    {
        int time = a.RetryAt.CompareTo(b.RetryAt);
        return time != 0 ? time : a.Number.CompareTo(b.Number);
    }));
    private long _lastNumber;

    public MesPendingStore(string root, RunSettings settings)
    {
        // 로컬 시험용 브로커와 팀 브로커의 미확인 생산 기록이 섞이지 않게 한다.
        string endpoint = $"{settings.UseTls}|{settings.Host.ToLowerInvariant()}|{settings.Port}";
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint)));
        _directory = Path.GetFullPath(Path.Combine(root, key));
        _volume = new DriveInfo(Path.GetPathRoot(_directory)!);
        Directory.CreateDirectory(_directory);
        _lock = new FileStream(Path.Combine(_directory, "writer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            foreach (string path in Directory.EnumerateFiles(_directory))
            {
                string extension = Path.GetExtension(path);
                if (extension is not (".json" or ConflictExtension))
                    continue;
                using var document = JsonDocument.Parse(File.ReadAllBytes(path));
                JsonElement body = document.RootElement;
                if (!long.TryParse(Path.GetFileNameWithoutExtension(path), NumberStyles.None, CultureInfo.InvariantCulture, out long number) ||
                    body.ValueKind != JsonValueKind.Object || body.Str("eventId") is not { Length: > 0 } id)
                    throw new InvalidDataException($"MES 미확인 기록을 읽을 수 없습니다 · {path}");

                // 재시작 때도 원래 발생 시각을 쓴다. 오래된 파일의 형식에 시각이 없으면 파일의 기록 시각을 쓴다.
                var storedAt = ReadStoredAt(body, File.GetLastWriteTimeUtc(path));
                var entry = new Entry(number, path, storedAt, DateTimeOffset.MinValue);
                if (!_pending.TryAdd(id, entry))
                    throw new InvalidDataException($"MES 미확인 기록의 이벤트 ID가 중복됐습니다 · {path}");
                if (!entry.HasConflict)
                    IncludeForRetry(entry);
                _lastNumber = Math.Max(_lastNumber, number);
            }
        }
        catch
        {
            _lock.Dispose();
            throw;
        }
    }

    public int Count => _byAge.Count;
    public int ConflictCount => _pending.Count - Count;
    public int TotalCount => _pending.Count;
    public DateTimeOffset? OldestPendingAt => _byAge.Min?.StoredAt;
    public bool HasUnsent => _retrySchedule.Min?.RetryAt == DateTimeOffset.MinValue;
    public long AvailableFreeBytes => _volume.AvailableFreeSpace;

    public bool Contains(string eventId) => _pending.ContainsKey(eventId);

    public IEnumerable<JsonElement> ReadDue(DateTimeOffset now, int maximum)
    {
        // 아직 보내지 않은 것부터 처리한다. 50건씩 읽어 오래된 미응답 건만 반복 발행하는 상황을 막는다.
        for (int sent = 0; sent < maximum && _retrySchedule.Min is { } entry && entry.RetryAt <= now; sent++)
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(entry.Path));
            _retrySchedule.Remove(entry);
            entry.RetryAt = now.AddSeconds(5);
            _retrySchedule.Add(entry);
            yield return document.RootElement.Clone();
        }
    }

    public JsonElement? ReadLineState(string name)
    {
        string path = Path.Combine(_directory, name + ".state");
        if (!File.Exists(path))
            return null;
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        return document.RootElement.Clone();
    }

    public void SaveLineState(string name, JsonElement body)
    {
        string path = Path.Combine(_directory, name + ".state");
        string temporary = path + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, body, LineMessageJson.Options);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, overwrite: true);
    }

    public void ClearLineState(string name) => File.Delete(Path.Combine(_directory, name + ".state"));

    public void SaveIfAbsent(string eventId, JsonElement body)
    {
        if (!_pending.ContainsKey(eventId))
            Save(eventId, body, DateTimeOffset.MinValue);
    }

    public void Save(string eventId, JsonElement body, DateTimeOffset retryAt)
    {
        if (_pending.ContainsKey(eventId))
            throw new InvalidOperationException($"MES 미확인 기록에 같은 이벤트 ID가 있습니다 · {eventId}");

        long number = _lastNumber + 1;
        string path = Path.Combine(_directory, number.ToString("D20", CultureInfo.InvariantCulture) + ".json");
        string temporary = Path.Combine(_directory, "pending.tmp");

        // 발행 전에 파일을 끝까지 써서 확정한다. 작성 도중 종료된 임시 파일은 재전송 대상에서 제외된다.
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, body, LineMessageJson.Options);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, path);

        var entry = new Entry(number, path, ReadStoredAt(body, DateTimeOffset.UtcNow), retryAt);
        _pending.Add(eventId, entry);
        IncludeForRetry(entry);
        _lastNumber = number;
    }

    public void Confirm(string eventId)
    {
        if (_pending.TryGetValue(eventId, out var entry) && !entry.HasConflict)
        {
            File.Delete(entry.Path);
            _pending.Remove(eventId);
            ExcludeFromRetry(entry);
        }
    }

    public bool HoldConflict(string eventId)
    {
        if (!_pending.TryGetValue(eventId, out var entry) || entry.HasConflict)
            return false;

        // R6가 같은 ID에 다른 본문이 저장됐다고 알려오면 원본을 보존하고 재전송 대상에서 뺀다.
        // 같은 폴더에서 확장자만 바꿔 R1이 다시 켜져도 이 기록의 보류 상태를 읽을 수 있게 한다.
        string path = Path.ChangeExtension(entry.Path, ConflictExtension);
        File.Move(entry.Path, path);
        ExcludeFromRetry(entry);
        _pending[eventId] = entry with { Path = path };
        return true;
    }

    public void Dispose() => _lock.Dispose();

    private void IncludeForRetry(Entry entry)
    {
        _byAge.Add(entry);
        _retrySchedule.Add(entry);
    }

    private void ExcludeFromRetry(Entry entry)
    {
        _byAge.Remove(entry);
        _retrySchedule.Remove(entry);
    }

    private static DateTimeOffset ReadStoredAt(JsonElement body, DateTimeOffset fallback) =>
        body.TryGetProperty("ts", out var value) && value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out var ts)
            ? ts : fallback;

    private sealed record Entry(long Number, string Path, DateTimeOffset StoredAt, DateTimeOffset DueAt)
    {
        public bool HasConflict => System.IO.Path.GetExtension(Path) == ConflictExtension;

        // 재시작 후에는 MES가 저장 가능하다고 응답한 첫 처리 차례에 재전송한다.
        public DateTimeOffset RetryAt { get; set; } = DueAt;
    }
}
