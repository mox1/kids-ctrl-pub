using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using KidsCtrl.Agent.Core;
using KidsCtrl.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace KidsCtrl.Agent.Service;

/// <summary>
/// Finds the programs installed on the PC:
///   - The full scan (after pairing, and when a parent asks) looks everywhere: Program Files, each user's AppData and
///     Desktop, C:\Games, the uninstall entries' folders, Start-menu shortcuts, Store packages and running processes.
///   - The check every 60 s compares only a cheap fingerprint of the install locations. When it changed during an allowed
///     install, the install locations are scanned for what that install created.
///   - Every other program is found when it first runs.
/// Every file goes through <see cref="InventoryItems"/>, so agent.db's cache reads and signature-checks a file once per
/// version. User folders come from <see cref="UserProfiles"/>, never from SYSTEM's profile. Scans run in Windows'
/// background mode.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class InventoryScanner(AgentStore store, InventoryItems items, ILogger log)
{
    const string FingerprintKey = "install_fingerprint";
    const string UninstallPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    /// <summary>Where games without an installer are commonly put.</summary>
    const string GamesFolder = @"C:\Games";
    /// <summary>In the profile, or in OneDrive when it backs the Desktop up.</summary>
    static readonly string[] DesktopFolders = ["Desktop", @"OneDrive\Desktop"];

    static readonly HashSet<string> SkipFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "cache", "caches", "temp", "tmp", "logs", "crashpad", "crashdumps", "gpucache", "code cache", "shadercache",
        "service worker", "blob_storage", "node_modules", ".git", "$recycle.bin", "packages", "installer",
        "inetcache", "d3dscache", "dxcache", "glcache", "squirreltemp", "package cache", "downloaded installations",
        "__pycache__", "site-packages",
    };

    static EnumerationOptions Walk(int depth) => new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Offline,
        MaxRecursionDepth = depth,
    };

    // ------------------------------------------------------------------ full scan and the 60 s check

    /// <summary>0 between scans. Shown as progress on the parent page.</summary>
    public int FullScanFound => Volatile.Read(ref _fullScanFound);
    int _fullScanFound;

    /// <summary>
    /// The report also carries stored programs that this scan did not find but whose files still exist. Stored programs
    /// whose files are gone are listed as removed. <paramref name="extraRoots"/> are walked all the way down ("scan
    /// --everywhere"). <paramref name="keep"/> false (a rescan for review): nothing is stored in agent.db.
    /// </summary>
    public InventoryReport FullScan(CancellationToken ct, IReadOnlyList<string>? extraRoots = null, bool keep = true)
    {
        try { return FullScanCore(ct, extraRoots ?? [], keep); }
        finally { Volatile.Write(ref _fullScanFound, 0); }
    }

    InventoryReport FullScanCore(CancellationToken ct, IReadOnlyList<string> extraRoots, bool keep)
    {
        var sw = Stopwatch.StartNew();
        var profiles = UserProfiles.All();
        // Before walking, so that something installed during the scan is still picked up by the next check.
        store.SetMeta(FingerprintKey, InstallFingerprint(profiles));

        var found = new Dictionary<string, InventoryItem>(StringComparer.OrdinalIgnoreCase);
        void Add(string path, string source)
        {
            ct.ThrowIfCancellationRequested();
            if (!LooksLikeProgram(path) || found.ContainsKey(path)) return;
            if (items.Describe(path, source, keep) is { } item && found.TryAdd(item.Path, item)) Volatile.Write(ref _fullScanFound, found.Count);
        }
        foreach (var (path, source) in Executables(profiles, includeUserData: true, ct)) Add(path, source);
        foreach (var root in extraRoots)
            foreach (var exe in SafeEnumerateExe(root, int.MaxValue, int.MaxValue, ct)) Add(exe, "system");
        foreach (var p in Process.GetProcesses())
            using (p) { try { if (ProcessInspector.Get(p.Id).ImagePath is { } ip) Add(ip, "running"); } catch { } }
        foreach (var pkg in Packages(ct, keep)) if (found.TryAdd(pkg.Path, pkg)) Volatile.Write(ref _fullScanFound, found.Count);

        var (programs, removed) = InventoryDiff.Full(found.Values, store.LoadInventory().Values.Select(c => c.Item), Exists);
        log.LogInformation("Full scan: {Found} programs found, {Total} in the inventory, {Removed} gone, in {Seconds:F0} s",
            found.Count, programs.Count, removed.Count, sw.Elapsed.TotalSeconds);
        return new InventoryReport
        {
            Full = true,
            ScannedAt = DateTimeOffset.UtcNow,
            Programs = programs,
            Removed = removed,
            Users = SystemFacts.LocalUsers(), // null when they could not be read: the server keeps what it has
            Os = SystemFacts.Os(),
            Browsers = SystemFacts.Browsers(profiles),
        };
    }

    /// <summary>
    /// Whether the install fingerprint changed. If so, during an allowed install (<paramref name="createdSince"/>), the
    /// install locations are scanned for program files created since, so that the install can claim them. Nothing else is
    /// scanned: a program reaches the server when it first runs.
    /// </summary>
    public bool CheckInstalls(DateTimeOffset? createdSince, CancellationToken ct)
    {
        var profiles = UserProfiles.All();
        var fingerprint = InstallFingerprint(profiles);
        if (fingerprint == store.GetMeta(FingerprintKey)) return false;
        if (createdSince is { } since)
        {
            var sw = Stopwatch.StartNew();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (path, source) in Executables(profiles, includeUserData: false, ct))
            {
                ct.ThrowIfCancellationRequested();
                if (LooksLikeProgram(path) && seen.Add(path) && CreatedSince(path, since)) items.Describe(path, source);
            }
            log.LogInformation("Install locations changed during an install: looked at {Count} programs in {Seconds:F1} s", seen.Count, sw.Elapsed.TotalSeconds);
        }
        store.SetMeta(FingerprintKey, fingerprint);
        return true;
    }

    /// <summary>Their files or package folders are gone.</summary>
    public List<string> GoneFiles() => InventoryDiff.Gone(store.LoadInventory().Values.Select(c => c.Item), Exists);

    /// <summary>
    /// Background mode lowers only this thread's CPU and disk priority. The process guard keeps its normal priority.
    /// </summary>
    public static Task<T> RunInBackground<T>(Func<T> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            bool background = Native.SetThreadPriority(Native.GetCurrentThread(), Native.THREAD_MODE_BACKGROUND_BEGIN);
            try { done.SetResult(work()); }
            catch (Exception ex) { done.SetException(ex); }
            finally { if (background) Native.SetThreadPriority(Native.GetCurrentThread(), Native.THREAD_MODE_BACKGROUND_END); }
        })
        { IsBackground = true, Name = "kidsctrl-scan" };
        thread.Start();
        return done.Task;
    }

    // ------------------------------------------------------------------ the install fingerprint

    /// <summary>
    /// The uninstall entries' names, the Store packages, and the top-level folders (with times) of Program Files and each
    /// user's AppData\Local\Programs. The rest of AppData is left out, because apps change files there all the time.
    /// </summary>
    string InstallFingerprint(List<UserProfiles.Profile> profiles)
    {
        var sb = new StringBuilder();
        foreach (var key in UninstallKeys(profiles))
            using (key) foreach (var name in key.GetSubKeyNames().Order(StringComparer.OrdinalIgnoreCase)) sb.Append(name).Append('|');
        foreach (var name in PackageFullNames().Order(StringComparer.OrdinalIgnoreCase)) sb.Append(name).Append('|');
        foreach (var root in InstallRoots(profiles).Select(r => r.Dir))
        {
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(root).Order(StringComparer.OrdinalIgnoreCase))
                    if (!SkipFolderNames.Contains(Path.GetFileName(dir)))
                        sb.Append(dir).Append(Directory.GetLastWriteTimeUtc(dir).Ticks).Append('|');
            }
            catch { sb.Append(root).Append("!|"); }
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    // ------------------------------------------------------------------ where to look

    /// <summary>Both Program Files folders and each user's AppData\Local\Programs.</summary>
    static IEnumerable<(string Dir, string Source)> InstallRoots(List<UserProfiles.Profile> profiles)
    {
        foreach (var pf in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }
                     .Select(Environment.GetFolderPath).Where(d => d.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
            if (Directory.Exists(pf)) yield return (pf, "programFiles");
        foreach (var p in profiles)
        {
            var programs = Path.Combine(p.Path, @"AppData\Local\Programs");
            if (Directory.Exists(programs)) yield return (programs, "userFolder");
        }
    }

    IEnumerable<(string Path, string Source)> Executables(List<UserProfiles.Profile> profiles, bool includeUserData, CancellationToken ct)
    {
        foreach (var (dir, source) in InstallRoots(profiles))
            foreach (var exe in SafeEnumerateExe(dir, 8, int.MaxValue, ct)) yield return (exe, source);

        // Per-user programs outside AppData\Local\Programs (Discord, Roblox, Spotify...), without caches and temp folders.
        // Also each account's Desktop and C:\Games, where programs without an installer are kept.
        if (includeUserData)
        {
            foreach (var p in profiles)
            {
                foreach (var sub in new[] { @"AppData\Local", @"AppData\Roaming" })
                    foreach (var exe in SafeEnumerateExe(Path.Combine(p.Path, sub), 6, int.MaxValue, ct)) yield return (exe, "userFolder");
                foreach (var desktop in DesktopFolders)
                    foreach (var exe in SafeEnumerateExe(Path.Combine(p.Path, desktop), 4, int.MaxValue, ct)) yield return (exe, "userFolder");
            }
            foreach (var exe in SafeEnumerateExe(GamesFolder, 6, int.MaxValue, ct)) yield return (exe, "folder");
        }

        // The uninstall entries point at install folders anywhere, for example D:\Games.
        foreach (var pair in UninstallEntries(profiles, ct)) yield return pair;

        foreach (var target in StartMenuTargets(profiles)) yield return (target, "startMenu");
    }

    IEnumerable<string> SafeEnumerateExe(string dir, int depth, int max, CancellationToken ct)
    {
        if (!Directory.Exists(dir)) yield break;
        IEnumerator<string> e;
        try { e = Directory.EnumerateFiles(dir, "*.exe", Walk(depth)).GetEnumerator(); }
        catch { yield break; }
        using (e)
        {
            int count = 0;
            while (count < max)
            {
                ct.ThrowIfCancellationRequested();
                string current;
                try { if (!e.MoveNext()) break; current = e.Current; }
                catch { break; }
                if (current.Split(Path.DirectorySeparatorChar).Any(SkipFolderNames.Contains)) continue;
                count++;
                yield return current;
            }
        }
    }

    /// <summary>The machine's (64- and 32-bit) and each signed-in user's.</summary>
    static IEnumerable<RegistryKey> UninstallKeys(List<UserProfiles.Profile> profiles)
    {
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            RegistryKey? key = null;
            try { using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view); key = hklm.OpenSubKey(UninstallPath); }
            catch { }
            if (key != null) yield return key;
        }
        // A user's hive is loaded only while they are signed in. The full scan still finds others' programs in AppData.
        foreach (var p in profiles)
        {
            RegistryKey? key = null;
            try { key = Registry.Users.OpenSubKey($@"{p.Sid}\{UninstallPath}"); }
            catch { }
            if (key != null) yield return key;
        }
    }

    IEnumerable<(string Path, string Source)> UninstallEntries(List<UserProfiles.Profile> profiles, CancellationToken ct)
    {
        foreach (var uninstall in UninstallKeys(profiles))
        {
            using (uninstall)
            {
                foreach (var name in uninstall.GetSubKeyNames())
                {
                    ct.ThrowIfCancellationRequested();
                    string? icon = null, location = null;
                    try
                    {
                        using var app = uninstall.OpenSubKey(name);
                        icon = Unquote(app?.GetValue("DisplayIcon") as string);
                        location = app?.GetValue("InstallLocation") as string;
                    }
                    catch { continue; }
                    if (icon is not null && icon.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(icon))
                        yield return (icon, "uninstall");
                    // Games keep their exe below the install folder (Binaries\Win64\...), so look a few levels down.
                    if (!string.IsNullOrWhiteSpace(location))
                        foreach (var exe in SafeEnumerateExe(Unquote(location)!, 4, 500, ct)) yield return (exe, "uninstall");
                }
            }
        }
    }

    /// <summary>The shared Start menu and each user's own.</summary>
    static IEnumerable<string> StartMenuTargets(List<UserProfiles.Profile> profiles)
    {
        var menus = new List<(string Dir, string? Profile)> { (Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), null) };
        menus.AddRange(profiles.Select(p => (Path.Combine(p.Path, @"AppData\Roaming\Microsoft\Windows\Start Menu"), (string?)p.Path)));
        foreach (var (dir, profile) in menus.Where(m => Directory.Exists(m.Dir)))
        {
            string[] shortcuts;
            try { shortcuts = Directory.GetFiles(dir, "*.lnk", SearchOption.AllDirectories); }
            catch { continue; }
            foreach (var lnk in shortcuts)
                if (ShellLink.ResolveTarget(lnk, profile) is { } target && target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(target))
                    yield return target;
        }
    }

    // ------------------------------------------------------------------ packaged (Store) apps

    static readonly string RepositoryPath = @"Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";
    static readonly string AllUserStorePath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Appx\AppxAllUserStore\Applications";

    /// <summary>From the AppModel repository and the store of packages installed for any user.</summary>
    static HashSet<string> PackageFullNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var repo = Registry.ClassesRoot.OpenSubKey(RepositoryPath);
            if (repo != null) names.UnionWith(repo.GetSubKeyNames());
        }
        catch { }
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var all = hklm.OpenSubKey(AllUserStorePath);
            if (all != null) names.UnionWith(all.GetSubKeyNames());
        }
        catch { }
        names.RemoveWhere(n => WinPath.PackageFamilyFromFullName(n) is null);
        return names;
    }

    /// <summary>One item per package (its install folder), stored in agent.db when <paramref name="keep"/>.</summary>
    List<InventoryItem> Packages(CancellationToken ct, bool keep)
    {
        var results = new List<InventoryItem>();
        try
        {
            using var repo = Registry.ClassesRoot.OpenSubKey(RepositoryPath);
            foreach (var fullName in PackageFullNames())
            {
                ct.ThrowIfCancellationRequested();
                string? folder = null, display = null;
                try
                {
                    using var pkg = repo?.OpenSubKey(fullName);
                    folder = pkg?.GetValue("PackageRootFolder") as string;
                    display = pkg?.GetValue("DisplayName") as string;
                }
                catch { }
                folder ??= Path.Combine(ProcessInspector.StoreFolder, fullName);
                if (!Directory.Exists(folder)) continue;
                results.Add(new InventoryItem
                {
                    Path = folder,
                    DisplayName = PackageDisplayName(fullName, display),
                    PackageFamilyName = WinPath.PackageFamilyFromFullName(fullName),
                    Source = "package",
                    SignatureStatus = "Package",
                });
            }
        }
        catch (Exception ex) { log.LogWarning("Listing the Store apps failed (the scan goes on without them): {Error}", ex.Message); }
        if (keep) store.UpsertInventory(results, reported: false);
        return results;
    }

    /// <summary>
    /// Store apps usually give a resource reference ("ms-resource:AppName"), which SHLoadIndirectString resolves.
    /// Otherwise the package name is used.
    /// </summary>
    static string PackageDisplayName(string fullName, string? raw)
    {
        if (!string.IsNullOrWhiteSpace(raw))
        {
            if (!raw.StartsWith("@{", StringComparison.Ordinal) && !raw.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase)) return raw;
            var packageName = fullName.Split('_')[0];
            var candidates = raw.StartsWith("@{", StringComparison.Ordinal)
                ? new[] { raw }
                : new[] { $"@{{{fullName}?{raw}}}", $"@{{{fullName}?ms-resource://{packageName}/Resources/{raw["ms-resource:".Length..].TrimStart('/')}}}" };
            foreach (var source in candidates)
            {
                var sb = new StringBuilder(512);
                try
                {
                    if (Native.SHLoadIndirectString(source, sb, sb.Capacity, IntPtr.Zero) == 0 && sb.Length > 0 &&
                        !sb.ToString().StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase))
                        return sb.ToString();
                }
                catch { }
            }
        }
        // "Microsoft.MinecraftUWP_1.21.0.0_x64__8wekyb3d8bbwe" -> "MinecraftUWP": only the publisher part goes, so
        // "MicrosoftCorporationII.WinAppRuntime.Main.1.8_…" -> "WinAppRuntime.Main.1.8", not "8".
        var name = fullName.Split('_')[0];
        var dot = name.IndexOf('.');
        return dot >= 0 && dot < name.Length - 1 ? name[(dot + 1)..] : name;
    }

    // ------------------------------------------------------------------ helpers

    static bool LooksLikeProgram(string path) => path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

    static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    static bool CreatedSince(string path, DateTimeOffset since)
    {
        try { return File.GetCreationTimeUtc(path) >= since.UtcDateTime; }
        catch { return false; }
    }

    static string? Unquote(string? s) => s is null ? null : s.Trim().Trim('"').Split(',')[0].Trim().Trim('"');
}
