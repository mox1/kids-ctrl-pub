namespace KidsCtrl.Server;

/// <summary>
/// The server's last log lines in memory, for Settings › Server log, and the log level that every output follows (the
/// console, the --log file and this list). The parent picks the level there.
/// </summary>
public sealed class RecentLog : ILoggerProvider
{
    public const int Keep = 500;
    const int MaxLine = 4000;
    public const string LevelSetting = "server_log_level", DefaultLevel = "info";
    /// <summary>Most detail first.</summary>
    public static readonly Dictionary<string, LogLevel> Levels = new()
    {
        ["debug"] = LogLevel.Debug, ["info"] = LogLevel.Information, ["warn"] = LogLevel.Warning, ["error"] = LogLevel.Error,
    };
    readonly Queue<string> _lines = new();
    volatile string _level = DefaultLevel;

    public string Level { get => _level; set => _level = Levels.ContainsKey(value) ? value : throw new ArgumentException("Unknown log level " + value); }

    /// <summary>
    /// .NET's own messages: warnings and up, and in debug the start and end of each web request. Data protection's "keys
    /// aren't encrypted" warning is expected, because they are in the owner-only data folder.
    /// </summary>
    public bool Allows(string? category, LogLevel level)
    {
        var min = Levels[_level];
        if (category?.StartsWith("Microsoft.", StringComparison.Ordinal) == true)
            min = category.StartsWith("Microsoft.AspNetCore.DataProtection", StringComparison.Ordinal) ? LogLevel.Error
                : min == LogLevel.Debug && category == "Microsoft.AspNetCore.Hosting.Diagnostics" ? LogLevel.Information
                : (LogLevel)Math.Max((int)min, (int)LogLevel.Warning);
        return level >= min;
    }

    /// <summary>A line of its own, as given: what the server prints at start.</summary>
    public void Line(string text)
    {
        if (text.Length > MaxLine) text = text[..MaxLine] + "…";
        lock (_lines)
        {
            _lines.Enqueue(text);
            if (_lines.Count > Keep) _lines.Dequeue();
        }
    }

    /// <summary>Oldest first.</summary>
    public string[] Lines() { lock (_lines) return [.. _lines]; }

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);
    public void Dispose() { }

    sealed class Logger(RecentLog log, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level != LogLevel.None;
        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            log.Line(FileLog.Format(level, category, eventId, formatter(state, exception), exception));
    }
}
