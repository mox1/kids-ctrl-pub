using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace KidsCtrl.Shared;

/// <summary>Case-insensitive wildcard match: '*' is any run of characters, '?' is one character.</summary>
public static class Glob
{
    static readonly ConcurrentDictionary<string, Regex> Cache = new();

    public static bool IsMatch(string pattern, string text)
    {
        if (!Cache.TryGetValue(pattern, out var rx))
        {
            // Only on a miss: Count takes every lock of the dictionary, which cost seconds per Programs list.
            if (Cache.Count > 4096) Cache.Clear(); // patterns come from rules, so this only guards against misuse
            rx = Cache.GetOrAdd(pattern, p => new Regex(
                "^" + Regex.Escape(p).Replace(@"\*", ".*").Replace(@"\?", ".") + "$",
                // Linear time whatever the pattern: a rule like "*a*a*a*a*" must not stall the guard.
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.NonBacktracking));
        }
        return rx.IsMatch(text);
    }

    public static bool HasWildcards(string pattern) => pattern.IndexOfAny(['*', '?']) >= 0;
}

/// <summary>
/// Windows path helpers that work the same on Linux, where the server evaluates paths from the agent. System.IO.Path
/// there treats "C:\Windows\explorer.exe" as one file name.
/// </summary>
public static class WinPath
{
    public static string FileName(string path)
    {
        int i = path.LastIndexOfAny(['\\', '/']);
        return i >= 0 ? path[(i + 1)..] : path;
    }

    public static string? Directory(string path)
    {
        int i = path.LastIndexOfAny(['\\', '/']);
        return i > 0 ? path[..i] : null;
    }

    public static string Normalize(string path) => path.Replace('/', '\\');

    const string UsersRoot = @"C:\Users\";
    /// <summary>Folders below C:\Users that are not one account's. They are the same on every PC, so they stay as they are.</summary>
    static readonly string[] SharedProfiles = ["Public", "Default", "Default User", "All Users"];

    /// <summary>
    /// "C:\Users\alice\AppData\Local\X\x.exe" -> "C:\Users\*\AppData\Local\X\x.exe". Synced settings use it because the
    /// same child has another account name on another PC. Anything else comes back unchanged.
    /// </summary>
    public static string AnyAccount(string path)
    {
        var p = Normalize(path);
        if (!p.StartsWith(UsersRoot, StringComparison.OrdinalIgnoreCase)) return path;
        int end = p.IndexOf('\\', UsersRoot.Length);
        if (end < 0) return path;                                     // C:\Users\kid itself
        var name = p[UsersRoot.Length..end];
        if (name.Length == 0 || Glob.HasWildcards(name) || SharedProfiles.Contains(name, StringComparer.OrdinalIgnoreCase)) return path;
        return UsersRoot + "*" + p[end..];
    }

    /// <summary>"C:\Users\*\AppData\Local\X\*" -> "AppData\Local\X\*". Null for any other path.</summary>
    public static string? AnyAccountRest(string pathGlob)
    {
        var p = Normalize(pathGlob.Trim());
        const string any = UsersRoot + @"*\";
        return p.StartsWith(any, StringComparison.OrdinalIgnoreCase) && p.Length > any.Length ? p[any.Length..] : null;
    }

    /// <summary>Also true for the folder itself.</summary>
    public static bool IsUnder(string path, string folder)
    {
        var p = Normalize(path);
        var f = Normalize(folder).TrimEnd('\\');
        return p.Equals(f, StringComparison.OrdinalIgnoreCase) ||
               p.StartsWith(f + "\\", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The package full name for a file inside <paramref name="store"/>, the PC's WindowsApps folder, which only the system
    /// writes to. A WindowsApps folder anywhere else says nothing, because a child can make one.
    /// </summary>
    public static string? PackageFullNameFromPath(string path, string store)
    {
        var p = Normalize(path);
        var root = Normalize(store).TrimEnd('\\') + "\\";
        if (!p.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;
        var rest = p[root.Length..];
        int slash = rest.IndexOf('\\');
        return slash > 0 ? rest[..slash] : null;
    }

    /// <summary>
    /// "Microsoft.WindowsCalculator_11.2607.0.0_x64__8wekyb3d8bbwe" -> "Microsoft.WindowsCalculator_8wekyb3d8bbwe".
    /// A full name is Name_Version_Arch_ResourceId_PublisherId. The family name is Name_PublisherId.
    /// </summary>
    public static string? PackageFamilyFromFullName(string fullName)
    {
        var parts = fullName.Split('_');
        if (parts.Length != 5 || parts[0].Length == 0 || parts[4].Length != 13) return null;
        return parts[0] + "_" + parts[4];
    }

    /// <summary>
    /// Folders that a standard user cannot write to on a default Windows install. A path rule anywhere else could let the
    /// child swap in another exe under an allowed name.
    /// </summary>
    public static bool IsAdminOnlyFolder(string path)
    {
        var p = Normalize(path);
        string[] roots = [@"C:\Program Files\", @"C:\Program Files (x86)\", @"C:\Windows\"];
        foreach (var root in roots)
        {
            if (!p.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
            if (root == @"C:\Windows\")
            {
                // Windows subfolders that standard users can write to.
                var rest = p[root.Length..];
                foreach (var w in UserWritableWindowsFolders)
                    if (rest.StartsWith(w + "\\", StringComparison.OrdinalIgnoreCase)) return false;
            }
            return true;
        }
        return false;
    }

    static readonly string[] UserWritableWindowsFolders =
    {
        "Temp", "Tasks", "tracing", @"System32\Tasks", @"SysWOW64\Tasks", @"System32\Tasks_Migrated",
        @"System32\spool\drivers\color", @"System32\spool\PRINTERS", @"System32\spool\SERVERS",
        @"System32\Microsoft\Crypto\RSA\MachineKeys", @"System32\com\dmp", @"SysWOW64\com\dmp",
        @"System32\FxsTmp", @"SysWOW64\FxsTmp", @"Registration\CRMLog", @"debug\WIA",
        @"PLA\Reports", @"PLA\Rules", @"PLA\Templates",
    };
}
