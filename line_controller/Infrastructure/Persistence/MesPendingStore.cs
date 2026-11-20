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
    private readonly FileStream _lock;
    private readonly Dictionary<string, Entry> _pending = new(StringComparer.Ordinal);
    private long _lastNumber;

    public MesPendingStore(string root, RunSettings settings)
    {
        // 로컬 시험용 브로커와 팀 브로커의 미확인 생산 기록이 섞이지 않게 한다.
        string endpoint = $"{settings.UseTls}|{settings.Host.ToLowerInvariant()}|{settings.Port}";
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint)));
        _directory = Path.Combine(root, key);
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
                    body.ValueKind != JsonValueKind.Object || body.Str("eventId") is not { Length: > 0 } id ||
                    !_pending.TryAdd(id, new Entry(number, path, body.Clone())))
                    throw new InvalidDataException($"MES 미확인 기록을 읽을 수 없습니다 · {path}");

                _lastNumber = Math.Max(_lastNumber, number);
            }
        }
        catch
        {
            _lock.Dispose();
            throw;
        }
    }

    public int Count => _pending.Values.Count(entry => !entry.HasConflict);
    public int ConflictCount => _pending.Count - Count;
    public IEnumerable<Entry> InOrder() => _pending.Values.Where(entry => !entry.HasConflict).OrderBy(entry => entry.Number);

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

    public Entry Save(string eventId, JsonElement body)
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

        var entry = new Entry(number, path, body);
        _pending.Add(eventId, entry);
        _lastNumber = number;
        return entry;
    }

    public void Confirm(string eventId)
    {
        if (_pending.TryGetValue(eventId, out var entry) && !entry.HasConflict)
        {
            File.Delete(entry.Path);
            _pending.Remove(eventId);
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
        _pending[eventId] = entry with { Path = path };
        return true;
    }

    public void Dispose() => _lock.Dispose();

    internal sealed record Entry(long Number, string Path, JsonElement Body)
    {
        public bool HasConflict => System.IO.Path.GetExtension(Path) == ConflictExtension;

        // 재시작 후에는 MES가 저장 가능하다고 응답한 첫 처리 차례에 재전송한다.
        public DateTimeOffset LastSent { get; set; } = DateTimeOffset.MinValue;
    }
}
