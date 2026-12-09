namespace KidsCtrl.Shared;

/// <summary>The app a program file belongs to, for the Programs list and for folder rules.</summary>
/// <param name="Key">The install folder (lower case), or "package:" + the package family name.</param>
/// <param name="Name">The install folder's name, or the package's display name.</param>
/// <param name="Folder">Ends in '\'.</param>
/// <param name="RuleFolder">
/// A rule on the whole folder makes sense: false for a Store package (its folder changes with every version) and for
/// broad folders such as Downloads, a profile or Program Files itself.
/// </param>
public sealed record AppFolder(string Key, string Name, string Folder, bool RuleFolder, string? PackageFamilyName = null);

/// <summary>
/// Finds a program's install folder: the folder right below an install root (Program Files, AppData\Local\Programs...),
/// one level deeper below a publisher's folder ("Program Files\Google\Chrome\"), or a game's folder inside a game library
/// ("Steam\steamapps\common\Portal 2\"). Elsewhere, the file's own folder.
/// </summary>
public static class AppFolders
{
    /// <summary>Folders below which each subfolder is an app.</summary>
    static readonly string[] FixedRoots =
    [
        @"C:\Program Files\", @"C:\Program Files (x86)\", @"C:\ProgramData\", @"C:\XboxGames\",
    ];

    /// <summary>Below C:\Users\&lt;name&gt;\, longest first.</summary>
    static readonly string[] ProfileRoots =
    [
        @"AppData\Local\Programs\", @"AppData\Local\", @"AppData\Roaming\", @"AppData\LocalLow\",
        @"Desktop\", @"Downloads\", @"Documents\", @"OneDrive\Desktop\", @"OneDrive\Documents\",
    ];

    /// <summary>Publisher folders that hold several apps: the app is the next folder down.</summary>
    static readonly HashSet<string> PublisherFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft", "Common Files", "Google", "Adobe", "NVIDIA Corporation", "Intel", "AMD", "Realtek", "Epic Games",
        "Riot Games", "EA Games", "Electronic Arts", "Ubisoft", "Mozilla", "Apple", "Logitech", "Corsair", "BraveSoftware",
        "Yandex", "Packages",
    };

    /// <summary>Game libraries: the folder after these segments is one game.</summary>
    static readonly string[][] Libraries =
    [
        ["steamapps", "common"], ["GOG Galaxy", "Games"], ["Ubisoft Game Launcher", "games"], ["EA Games"], ["Epic Games"],
        ["Riot Games"], ["XboxGames"],
    ];

    /// <summary>
    /// (launcher folder, library folder). Only the launcher puts games there, never its installer. A Steam library can
    /// also be on another drive ("D:\SteamLibrary\steamapps\").
    /// </summary>
    static readonly (string Launcher, string Library)[] LauncherLibraries =
        [("Steam", "steamapps"), ("GOG Galaxy", "Games"), ("Ubisoft Game Launcher", "games")];

    /// <summary>Downloading games included.</summary>
    public static bool InLauncherLibrary(string path)
    {
        var s = WinPath.Normalize(path).Split('\\');
        for (int i = 1; i < s.Length - 1; i++)
            foreach (var (launcher, library) in LauncherLibraries)
                if (s[i].Equals(library, StringComparison.OrdinalIgnoreCase) && (library == "steamapps" || s[i - 1].Equals(launcher, StringComparison.OrdinalIgnoreCase)))
                    return true;
        return false;
    }

    /// <summary>"…\Steam\" -> "…\Steam\steamapps\". Null for other folders.</summary>
    public static string? LauncherLibraryOf(string folder)
    {
        var f = WinPath.Normalize(folder).TrimEnd('\\');
        var name = WinPath.FileName(f);
        foreach (var (launcher, library) in LauncherLibraries)
            if (name.Equals(launcher, StringComparison.OrdinalIgnoreCase)) return $@"{f}\{library}\";
        return null;
    }

    /// <summary>Folders far too broad for a "this folder and its subfolders" rule.</summary>
    public static bool IsBroad(string folder)
    {
        var f = WinPath.Normalize(folder).TrimEnd('\\', '*');
        if (f.Length <= 3) return true;                                           // C: or C:\
        string[] exact = [@"C:\Program Files", @"C:\Program Files (x86)", @"C:\ProgramData", @"C:\Windows", @"C:\Users", @"C:\XboxGames",
                          @"C:\Windows\System32", @"C:\Windows\SysWOW64", @"C:\Program Files\WindowsApps", @"C:\Temp", @"C:\Windows\Temp"];
        if (exact.Any(e => f.Equals(e, StringComparison.OrdinalIgnoreCase))) return true;
        if (UserRelative(f + "\\") is { } rest)
        {
            var r = rest.TrimEnd('\\');
            if (r.Length == 0) return true;                                        // C:\Users\kid
            string[] userBroad = ["AppData", @"AppData\Local", @"AppData\Roaming", @"AppData\LocalLow", @"AppData\Local\Programs", @"AppData\Local\Temp",
                                  "Desktop", "Downloads", "Documents", "OneDrive", @"OneDrive\Desktop", @"OneDrive\Documents", "Music", "Pictures", "Videos"];
            if (userBroad.Any(b => r.Equals(b, StringComparison.OrdinalIgnoreCase))) return true;
        }
        // A publisher's folder right where apps are installed: C:\Program Files\Google, AppData\Local\Microsoft.
        return PublisherFolders.Contains(WinPath.FileName(f)) && WinPath.Directory(f) is { } parent && IsRoot(parent + "\\");
    }

    static bool IsRoot(string folder) =>
        FixedRoots.Any(r => folder.Equals(r, StringComparison.OrdinalIgnoreCase)) ||
        UserRelative(folder) is { } rel && ProfileRoots.Any(r => rel.Equals(r, StringComparison.OrdinalIgnoreCase));

    /// <summary>"C:\Users\kid\AppData\x" -> "AppData\x". Null outside a user's profile.</summary>
    static string? UserRelative(string path)
    {
        const string users = @"C:\Users\";
        if (!path.StartsWith(users, StringComparison.OrdinalIgnoreCase)) return null;
        var rest = path[users.Length..];
        int slash = rest.IndexOf('\\');
        return slash < 0 ? "" : rest[(slash + 1)..];
    }

    /// <param name="packageName">The display name, for a Store app.</param>
    public static AppFolder Of(string path, string? packageFamilyName = null, string? packageName = null)
    {
        var p = WinPath.Normalize(path);
        var dir = (WinPath.Directory(p) ?? p) + "\\";

        // Store apps: the package, whose folder carries the version. Only a package the PC named counts, never a path
        // alone, because a child can make a WindowsApps folder.
        if (packageFamilyName is { } pfn)
            return new AppFolder("package:" + pfn.ToLowerInvariant(), packageName ?? pfn.Split('_')[0], PackageFolder(p) ?? dir, false, pfn);

        var segments = p.Split('\\');
        for (int s = 0; s < segments.Length - 1; s++)
            foreach (var lib in Libraries)
            {
                if (s + lib.Length >= segments.Length - 1) continue;
                if (!lib.Select((x, k) => segments[s + k].Equals(x, StringComparison.OrdinalIgnoreCase)).All(b => b)) continue;
                var folder = string.Join('\\', segments[..(s + lib.Length + 1)]) + "\\";
                if (!IsBroad(folder)) return Make(folder);
            }

        foreach (var root in FixedRoots)
            if (p.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                return Below(root, p[root.Length..], dir);

        if (UserRelative(p) is { } rel)
        {
            var profile = p[..(p.Length - rel.Length)];
            foreach (var root in ProfileRoots)
                if (rel.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    return Below(profile + root, rel[root.Length..], dir);
            return Own(dir);
        }
        return Own(dir);
    }

    /// <summary>"...\WindowsApps\&lt;package full name&gt;\" for a file below it. Null for a package kept elsewhere.</summary>
    static string? PackageFolder(string path)
    {
        const string marker = @"\WindowsApps\";
        int i = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        int end = i < 0 ? -1 : path.IndexOf('\\', i + marker.Length);
        return end > 0 ? path[..(end + 1)] : null;
    }

    /// <summary>The first folder below <paramref name="root"/>, or the second below a publisher's folder.</summary>
    static AppFolder Below(string root, string rest, string dir)
    {
        var parts = rest.Split('\\');
        if (parts.Length < 2) return Own(dir);                           // a file right in the root (e.g. Downloads\game.exe)
        int depth = PublisherFolders.Contains(parts[0]) && parts.Length > 2 ? 2 : 1;
        return Make(root + string.Join('\\', parts[..depth]) + "\\");
    }

    /// <summary>Without trailing version folders ("Tool\1.2.3\" -> "Tool\").</summary>
    static AppFolder Own(string dir)
    {
        var d = dir.TrimEnd('\\');
        while (WinPath.Directory(d) is { } parent && parent.Length > 3 && IsVersion(WinPath.FileName(d))) d = parent;
        return Make(d + "\\");
    }

    static bool IsVersion(string segment)
    {
        var s = segment.StartsWith("app-", StringComparison.OrdinalIgnoreCase) ? segment[4..] : segment.TrimStart('v', 'V');
        return s.Length > 0 && char.IsAsciiDigit(s[0]) && s.All(c => char.IsAsciiDigit(c) || c is '.' or '-' or '_') && s.Contains('.');
    }

    static AppFolder Make(string folder)
    {
        bool broad = IsBroad(folder);
        var name = WinPath.FileName(folder.TrimEnd('\\'));
        if (UserRelative(folder) is { } rel && broad && rel.Length > 0) name = rel.TrimEnd('\\').Replace("\\", " › ");
        return new AppFolder(folder.ToLowerInvariant(), name.Length > 0 ? name : folder, folder, !broad);
    }
}
