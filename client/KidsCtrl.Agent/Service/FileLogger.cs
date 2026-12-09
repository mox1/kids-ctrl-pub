using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.Logging;

namespace KidsCtrl.Agent.Service;

/// <summary>The service has no console. One line per entry, rotated near 4 MB.</summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    readonly string _path;
    readonly LogLevel _minLevel;
    readonly BlockingCollection<string> _queue = new(10_000);
    readonly Thread _writer;

    public FileLoggerProvider(string path, LogLevel minLevel)
    {
        _path = path;
        _minLevel = minLevel;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _writer = new Thread(Drain) { IsBackground = true, Name = "kidsctrl-log" };
        _writer.Start();
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(categoryName, _minLevel, Enqueue);

    void Enqueue(string line) { try { _queue.TryAdd(line, 50); } catch { } }

    void Drain()
    {
        foreach (var line in _queue.GetConsumingEnumerable())
        {
            try
            {
                var fi = new FileInfo(_path);
                if (fi.Exists && fi.Length > 4 * 1024 * 1024)
                {
                    File.Delete(_path + ".1");
                    File.Move(_path, _path + ".1");
                }
                File.AppendAllText(_path, line + Environment.NewLine, Encoding.UTF8);
            }
            catch { }
        }
    }

    public void Dispose()
    {
        _queue.CompleteAdding();
        try { _writer.Join(TimeSpan.FromSeconds(2)); } catch { }
    }
}

sealed class FileLogger(string category, LogLevel minLevel, Action<string> write) : ILogger
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => logLevel >= minLevel && logLevel != LogLevel.None;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel)) return;
        var shortCat = category.Contains('.') ? category[(category.LastIndexOf('.') + 1)..] : category;
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {Level(logLevel)} {shortCat}: {formatter(state, exception)}";
        if (exception != null) line += " | " + exception;
        write(line);
    }

    static string Level(LogLevel l) => l switch
    {
        LogLevel.Trace => "trce", LogLevel.Debug => "dbug", LogLevel.Information => "info",
        LogLevel.Warning => "warn", LogLevel.Error => "fail", LogLevel.Critical => "crit", _ => "----",
    };
}
