using System.Text.Json;
using Moble.LineContracts;

namespace LineController;

internal sealed class LineJournal(string directory)
{
    public void Write(string kind, object entry)
    {
        Directory.CreateDirectory(directory);
        var now = DateTimeOffset.Now;
        string line = JsonSerializer.Serialize(new { ts = now, kind, entry }, LineMessageJson.Options);
        File.AppendAllText(Path.Combine(directory, $"r1-{now:yyyy-MM-dd}.log"), line + Environment.NewLine);
    }
}
