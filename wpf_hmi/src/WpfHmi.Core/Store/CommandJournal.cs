using System.Text.Json;

namespace WpfHmi.Core.Store;

/// <summary>보낸 명령 기록 한 줄 (W25). Resolved = 완료·거부를 받았거나 R1에 기록이 없다고 확인됨 → 다시 켜도 조회하지 않음.</summary>
public sealed record JournalEntry(string CmdId, string Cmd, string Label, DateTimeOffset SentAt, bool Resolved = false);

/// <summary>
/// 보낸 명령 기록을 WPF 밖(파일)에 남김 (W25·R7-16). WPF를 다시 켜도 결과를 못 받은 명령을 line/cmd/result/get으로 한 번 조회하려고.
/// 명령을 다시 보내는 데는 쓰지 않는다.
/// </summary>
public interface ICommandJournal
{
    IReadOnlyList<JournalEntry> Load();
    void Save(IReadOnlyList<JournalEntry> entries);
}

/// <summary>기록을 남기지 않음 (테스트·기본값).</summary>
public sealed class NoCommandJournal : ICommandJournal
{
    public IReadOnlyList<JournalEntry> Load() => [];
    public void Save(IReadOnlyList<JournalEntry> entries) { }
}

/// <summary>
/// JSON 파일 하나(예: wpf_hmi\logs\sent_commands.json)에 최근 기록을 통째로 씀. 임시 파일에 쓴 뒤 바꿔치기.
/// 읽기·쓰기 실패는 화면을 멈추지 않고 기록 없음으로 다룬다 (Error로 알림 → 로그).
/// </summary>
public sealed class FileCommandJournal(string path) : ICommandJournal
{
    // 한국어 이름(Label)을 사람이 읽을 수 있게 그대로 씀 (\uXXXX로 바꾸지 않음)
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public string Path { get; } = path;

    /// <summary>읽기·쓰기 실패 (CommandService가 로그로 남김).</summary>
    public event Action<Exception>? Error;

    public IReadOnlyList<JournalEntry> Load()
    {
        try
        {
            if (!File.Exists(Path)) return [];
            // [null]·빈 번호 같은 줄은 버림 (손으로 고친 파일·깨진 저장에서 시작을 막지 않게, #101 Codex 점검 후속)
            return (JsonSerializer.Deserialize<List<JournalEntry?>>(File.ReadAllText(Path), Json) ?? [])
                .OfType<JournalEntry>().Where(e => !string.IsNullOrWhiteSpace(e.CmdId) && e.Cmd is not null && e.Label is not null).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Error?.Invoke(ex);
            return [];
        }
    }

    public void Save(IReadOnlyList<JournalEntry> entries)
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path))!);
            var tmp = Path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(entries, Json));
            File.Move(tmp, Path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Error?.Invoke(ex);
        }
    }
}
