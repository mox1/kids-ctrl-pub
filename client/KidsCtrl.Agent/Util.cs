using System.Security.Principal;

namespace KidsCtrl.Agent;

public sealed class UsageException(string message) : Exception(message);

public static class Util
{
    public static readonly string Version =
        typeof(Util).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    public static readonly string DataDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "KidsCtrl");

    /// <summary>For the offline test commands. The service logs to <see cref="ServiceLogPath"/>.</summary>
    public const string LogFileName = "guard.log";

    public static readonly string ServiceLogPath = Path.Combine(DataDir, "logs", "agent.log");

    public static bool IsAdmin()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static void RequireAdmin()
    {
        if (!IsAdmin())
            throw new UsageException("This command must be run from an elevated (Run as administrator) terminal.");
    }

    public static string EnsureDataDir()
    {
        Directory.CreateDirectory(DataDir);
        return DataDir;
    }

    public static void Info(string msg) => Write(ConsoleColor.Gray, msg);
    public static void Ok(string msg) => Write(ConsoleColor.Green, msg);
    public static void Warn(string msg) => Write(ConsoleColor.Yellow, msg);
    public static void Err(string msg) => Write(ConsoleColor.Red, msg);
    public static void Head(string msg) => Write(ConsoleColor.Cyan, "\n== " + msg + " ==");

    static readonly object ConsoleLock = new();
    static void Write(ConsoleColor c, string msg)
    {
        lock (ConsoleLock)
        {
            var old = Console.ForegroundColor;
            Console.ForegroundColor = c;
            Console.WriteLine(msg);
            Console.ForegroundColor = old;
        }
    }

    public static void Log(string msg)
    {
        var line = $"{DateTime.Now:HH:mm:ss.fff} {msg}";
        Info(line);
        try
        {
            EnsureDataDir();
            File.AppendAllText(Path.Combine(DataDir, LogFileName), line + Environment.NewLine);
        }
        catch { /* logging must never break enforcement */ }
    }

    public static string ResolveSid(string userName)
    {
        if (userName.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase)) return userName;
        try
        {
            var acct = userName.Contains('\\') ? new NTAccount(userName) : new NTAccount(Environment.MachineName, userName);
            return ((SecurityIdentifier)acct.Translate(typeof(SecurityIdentifier))).Value;
        }
        catch (Exception)
        {
            // Microsoft-account users are often only resolvable without the machine prefix.
            var acct = new NTAccount(userName);
            return ((SecurityIdentifier)acct.Translate(typeof(SecurityIdentifier))).Value;
        }
    }
}
