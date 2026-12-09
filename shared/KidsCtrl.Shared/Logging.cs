namespace KidsCtrl.Shared;

/// <summary>
/// The PC's debugging log (DESIGN.md §5, "Debugging logs"): lines from the agent, the tray and the Firefox host, sent to
/// the server. The PC itself filters by the policy's <see cref="LogSettings"/>, so a switched-off log costs nothing.
/// </summary>
public static class LogLevels
{
    public const string Info = "info";
    public const string Warn = "warn";
    public const string Error = "error";

    /// <summary>info 0, warn 1, error 2; anything else is info.</summary>
    public static int Rank(string? level) => level switch { Error => 2, Warn => 1, _ => 0 };

    /// <summary>Lower case, or null for anything else.</summary>
    public static string? Normalize(string? level) => level?.Trim().ToLowerInvariant() switch
    {
        "info" or "information" => Info,
        "warn" or "warning" => Warn,
        "error" or "err" or "fail" => Error,
        _ => null,
    };
}

public sealed class LogSettings
{
    /// <summary>Also what a policy without the section means.</summary>
    public static LogSettings Default => new();

    public bool Enabled { get; set; } = true;
    /// <summary>info sends everything, warn sends warnings and errors, error sends errors only.</summary>
    public string MinLevel { get; set; } = LogLevels.Warn;

    public bool Allows(string level) => Enabled && LogLevels.Rank(level) >= LogLevels.Rank(MinLevel);

    public bool SameAs(LogSettings? other) => other != null && other.Enabled == Enabled && LogLevels.Rank(other.MinLevel) == LogLevels.Rank(MinLevel);
}

public sealed class LogEntry
{
    /// <summary>Chosen by the PC, so that a line sent twice is kept once.</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset Time { get; set; } = DateTimeOffset.UtcNow;
    public string Level { get; set; } = LogLevels.Info;
    /// <summary>The service's part ("TrayKeeper", "AgentEngine"), "Tray", "FirefoxHost" or "Extension".</summary>
    public string Source { get; set; } = "";
    public string Message { get; set; } = "";
}

public sealed class LogBatch
{
    public List<LogEntry> Entries { get; set; } = new();
}

public static class LogLimits
{
    /// <summary>
    /// Newest lines the server keeps per PC, and lines a PC keeps while offline.
    /// TODO(configurable): let the parent choose how many lines to keep (FUTURE.md).
    /// </summary>
    public const int Kept = 500;
    /// <summary>A longer message is cut (with "…").</summary>
    public const int MaxMessage = 2000;
    public const int MaxSource = 60;
    public const int MaxBatch = 200;

    public static string Clip(string? text, int max) =>
        string.IsNullOrEmpty(text) ? "" : text.Length <= max ? text : text[..(max - 1)] + "…";
}
