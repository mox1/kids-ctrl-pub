using System.Collections.Concurrent;

namespace KidsCtrl.Server;

/// <summary>
/// The server's last errors in memory, for the status bar ("2 server errors in the last 24 hours"). The console log is the
/// full record.
/// </summary>
public sealed class RecentErrors(TimeProvider time) : ILoggerProvider
{
    const int Keep = 50;
    readonly ConcurrentQueue<(DateTimeOffset Time, string Message)> _errors = new();

    public void Add(string message)
    {
        _errors.Enqueue((time.GetUtcNow(), message.Length > 300 ? message[..300] + "…" : message));
        while (_errors.Count > Keep) _errors.TryDequeue(out _);
    }

    public List<(DateTimeOffset Time, string Message)> Since(DateTimeOffset since) => _errors.Where(e => e.Time >= since).ToList();

    public ILogger CreateLogger(string categoryName) => new Logger(this);
    public void Dispose() { }

    sealed class Logger(RecentErrors owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var text = formatter(state, exception);
            owner.Add(exception is null ? text : $"{text} ({exception.GetType().Name}: {exception.Message})");
        }
    }
}
