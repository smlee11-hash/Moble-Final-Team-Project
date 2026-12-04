using System.IO;
using System.Text;
using Microsoft.Extensions.Logging;

namespace WpfHmi.App.Infrastructure;

/// <summary>
/// 로그를 날짜별 파일(logs/2026-11-11.log)에 한 줄씩 남긴다. 시연 중 화면이 꺼지거나 명령이 거부됐을 때 원인 확인용.
/// 남길 수준은 appsettings.json "Logging:LogLevel"을 따른다.
/// </summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    private readonly object _gate = new();

    public FileLoggerProvider(string directory)
    {
        Directory = directory;
        System.IO.Directory.CreateDirectory(directory);
    }

    public string Directory { get; }

    /// <summary>
    /// W14: 시작이 로그 준비 전에 실패해도(예: 설정 파일 오류) 오류창에 "(로그 폴더 없음)" 대신 실제 기록 파일을 보이게.
    /// 명령줄 --Log:Dir=… (또는 --Log:Dir …)이 있으면 그 폴더, 없으면 실행 파일 옆 logs — 폴더가 없으면 만든다.
    /// </summary>
    public static FileLoggerProvider ForStartupFailure(string[] args, string baseDirectory)
    {
        string? dir = null;
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i].TrimStart('-', '/');
            if (a.StartsWith("Log:Dir=", StringComparison.OrdinalIgnoreCase)) dir = a["Log:Dir=".Length..].Trim('"');
            else if (a.Equals("Log:Dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) dir = args[i + 1].Trim('"');
        }
        return new FileLoggerProvider(string.IsNullOrWhiteSpace(dir) ? Path.Combine(baseDirectory, "logs") : dir);
    }
    public string CurrentPath => Path.Combine(Directory, $"{DateTime.Now:yyyy-MM-dd}.log");

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    internal void Write(string line)
    {
        lock (_gate)
        {
            try { File.AppendAllText(CurrentPath, line + Environment.NewLine, Encoding.UTF8); }
            catch (IOException) { /* 로그 쓰기 실패로 화면이 멈추면 안 됨 */ }
        }
    }

    public void Dispose() { }

    private sealed class FileLogger(FileLoggerProvider provider, string category) : ILogger
    {
        private readonly string _category = category[(category.LastIndexOf('.') + 1)..];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var level = logLevel switch
            {
                LogLevel.Critical => "치명",
                LogLevel.Error => "오류",
                LogLevel.Warning => "경고",
                LogLevel.Information => "정보",
                _ => "상세",
            };
            var text = $"{DateTime.Now:HH:mm:ss.fff} [{level}] {_category}: {formatter(state, exception)}";
            if (exception is not null) text += Environment.NewLine + exception;
            provider.Write(text);
        }
    }
}
