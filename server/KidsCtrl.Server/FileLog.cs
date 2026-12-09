using System.Collections.Concurrent;
using System.Text;

namespace KidsCtrl.Server;

/// <summary>
/// --log: the log as a file too, for a Windows service where nobody sees the console. Near 4 MB the file is renamed to
/// &lt;name&gt;.1, replacing the old one.
/// </summary>
public sealed class FileLog : ILoggerProvider
{
    const long MaxBytes = 4 * 1024 * 1024;
    readonly string _path;
    readonly BlockingCollection<string> _queue = new(10_000);
    readonly Thread _writer;

    /// <summary>Throws <see cref="ArgumentException"/> when the file cannot be written: better at start than a silent server.</summary>
    public FileLog(string path)
    {
        _path = path;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new ArgumentException($"Could not write the log file {path}: {ex.Message}");
        }
        _writer = new Thread(Drain) { IsBackground = true, Name = "kidsctrl-log" };
        _writer.Start();
    }

    public string FilePath => _path;

    /// <summary>A line of its own, as given: what the server prints at start, and why it stopped.</summary>
    public void Line(string text) { try { _queue.TryAdd(text, 50); } catch (InvalidOperationException) { /* closed */ } }

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    void Drain()
    {
        foreach (var line in _queue.GetConsumingEnumerable())
        {
            try
            {
                var file = new FileInfo(_path);
                if (file.Exists && file.Length > MaxBytes) File.Move(_path, _path + ".1", overwrite: true);
                File.AppendAllText(_path, line + Environment.NewLine, Encoding.UTF8);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a full disk mustn't stop the server */ }
        }
    }

    /// <summary>Writes what is still queued, waiting a few seconds at most.</summary>
    public void Dispose()
    {
        if (_queue.IsAddingCompleted) return;
        _queue.CompleteAdding();
        _writer.Join(TimeSpan.FromSeconds(3));
    }

    sealed class Logger(FileLog file, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level != LogLevel.None;

        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            file.Line(Format(level, category, eventId, formatter(state, exception), exception));
    }

    /// <summary>The console's single-line shape, so the console, the file and Settings › Server log read alike.</summary>
    public static string Format(LogLevel level, string category, EventId eventId, string message, Exception? exception)
    {
        var name = level switch
        {
            LogLevel.Trace => "trce", LogLevel.Debug => "dbug", LogLevel.Information => "info",
            LogLevel.Warning => "warn", LogLevel.Error => "fail", _ => "crit",
        };
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {name}: {category}[{eventId.Id}] {message}";
        return exception is null ? line : line + " " + exception.ToString().ReplaceLineEndings(" ");
    }
}
