using System.Threading.Channels;
using KidsCtrl.Shared;
using Microsoft.Extensions.Logging;

namespace KidsCtrl.Agent.Core;

/// <summary>
/// The service's log lines on their way to the server's debugging log (DESIGN.md §5, "Debugging logs"): every info,
/// warning and error line the service writes, plus what the tray, the downtime screen and the Firefox host report. The
/// policy's <c>logging</c> section decides here whether a line goes further. A background loop writes lines to the
/// outbox, never the caller's thread (the guard logs from its hot path). A line repeated within <see cref="FoldWindow"/>
/// is sent once, followed by "(and N more times …)".
/// </summary>
public sealed class ServerLog : ILoggerProvider
{
    /// <summary>Repeats within this window are counted, not sent.</summary>
    public static readonly TimeSpan FoldWindow = TimeSpan.FromMinutes(10);

    sealed class Fold(DateTimeOffset sentAt, LogEntry first)
    {
        public DateTimeOffset SentAt { get; } = sentAt;
        public LogEntry First { get; } = first;
        public int More;
    }

    readonly Channel<LogEntry> _queue = Channel.CreateBounded<LogEntry>(new BoundedChannelOptions(1000) { FullMode = BoundedChannelFullMode.DropOldest });
    readonly Dictionary<string, Fold> _folds = new();
    readonly TimeProvider _time;
    readonly CancellationTokenSource _stop = new();
    volatile AgentEngine? _engine;
    Task? _loop;

    public ServerLog(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    /// <summary>Its policy says what is sent, and its outbox carries it. Earlier lines wait until then.</summary>
    public void Attach(AgentEngine engine)
    {
        _engine = engine;
        _loop ??= Task.Run(() => RunAsync(_stop.Token));
    }

    /// <summary>The default before the engine exists.</summary>
    public LogSettings Settings => _engine?.Logging ?? LogSettings.Default;

    public bool Allows(string level) => Settings.Allows(level);

    /// <summary>Only if the PC's settings want it.</summary>
    public void Add(string level, string source, string message)
    {
        if (!Allows(level)) return;
        _queue.Writer.TryWrite(new LogEntry
        {
            Time = _time.GetUtcNow(), Level = level, Source = LogLimits.Clip(source, LogLimits.MaxSource), Message = LogLimits.Clip(message, LogLimits.MaxMessage),
        });
    }

    /// <summary>The loop does this every second. Tests call it directly.</summary>
    public void Flush()
    {
        lock (_folds) FlushCore();
    }

    void FlushCore()
    {
        var engine = _engine;
        if (engine is null) return;
        var now = _time.GetUtcNow();
        var batch = new List<LogEntry>();
        while (_queue.Reader.TryRead(out var e))
        {
            var key = e.Level + "|" + e.Source + "|" + e.Message;
            if (_folds.TryGetValue(key, out var fold) && now - fold.SentAt < FoldWindow) { fold.More++; continue; }
            _folds[key] = new Fold(now, e);
            batch.Add(e);
        }
        // Folds whose window is over: how many more times the line came.
        foreach (var (key, fold) in _folds.Where(f => now - f.Value.SentAt >= FoldWindow).ToList())
        {
            _folds.Remove(key);
            if (fold.More > 0)
                batch.Add(new LogEntry
                {
                    Time = now, Level = fold.First.Level, Source = fold.First.Source,
                    Message = LogLimits.Clip($"{fold.First.Message} (and {fold.More} more time{(fold.More == 1 ? "" : "s")} in {FoldWindow.TotalMinutes:0} min)", LogLimits.MaxMessage),
                });
        }
        if (batch.Count == 0) return;
        try { engine.Log(batch); }
        catch { /* agent.db unavailable: the file log still has these lines */ }
    }

    async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(1000, ct); } catch (OperationCanceledException) { break; }
            Flush();
        }
    }

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose()
    {
        _stop.Cancel();
        try { _loop?.Wait(TimeSpan.FromSeconds(2)); } catch { }
        Flush();
    }

    /// <summary>Information = info, Warning = warn, Error and Critical = error.</summary>
    public static string? Level(LogLevel level) => level switch
    {
        LogLevel.Information => LogLevels.Info,
        LogLevel.Warning => LogLevels.Warn,
        LogLevel.Error or LogLevel.Critical => LogLevels.Error,
        _ => null,
    };

    sealed class Logger(ServerLog sink, string category) : ILogger
    {
        readonly string _source = category.Contains('.') ? category[(category.LastIndexOf('.') + 1)..] : category;
        // .NET's own chatter ("Application started") is not news below a warning.
        readonly bool _framework = category.StartsWith("Microsoft.", StringComparison.Ordinal) || category.StartsWith("System.", StringComparison.Ordinal);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) =>
            Level(logLevel) is { } level && !(_framework && logLevel < LogLevel.Warning) && sink.Allows(level);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var message = formatter(state, exception);
            if (exception != null) message += $" ({exception.GetType().Name}: {exception.Message})";
            sink.Add(Level(logLevel)!, _source, message);
        }
    }
}
