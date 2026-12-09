namespace KidsCtrl.Shared;

/// <summary>A program file found while an install ran, and what the agent knows about where it came from.</summary>
/// <param name="FolderCreated">When <paramref name="Folder"/> (else its install folder) was created. Null if unknown.</param>
/// <param name="RanInInstall">The guard saw the installer, or something it started, start this program.</param>
/// <param name="AlreadyDecided">A rule already decides it, so the install needs no rule for it.</param>
/// <param name="Folder">
/// The folder the install created, when it is below the install folder (an installer that adds "Agent\" to an existing
/// "C:\ProgramData\Battle.net\"). See <see cref="Installs.NewFolder"/>.
/// </param>
public sealed record InstallCandidate(InventoryItem Item, DateTimeOffset? FolderCreated, bool RanInInstall, bool AlreadyDecided, string? Folder = null);

/// <summary>What an install put on the PC: its install folders, the programs in them, and the rules that allow them.</summary>
public sealed class InstallAttribution
{
    public List<string> Folders { get; } = new();
    public List<string> Programs { get; } = new();
    public List<ProgramRule> Rules { get; } = new();
}

/// <summary>
/// Installers the parent allowed (DESIGN.md §5, "What an allowed installer installs"): which programs count as one, and
/// the rules for what one installed.
/// </summary>
public static class Installs
{
    /// <summary>
    /// The words that Windows' installer detection (User Account Control) looks for in a file's name and version resources.
    /// </summary>
    static readonly string[] Keywords = ["install", "setup", "update"];

    /// <summary>A folder created up to this long before the installer started still counts (clock granularity).</summary>
    static readonly TimeSpan Slack = TimeSpan.FromSeconds(2);
    /// <summary>How many folders below an older install folder a new one is looked for.</summary>
    const int MaxDeeper = 2;

    /// <summary>
    /// The folder an install created for a program, and when: its install folder if created since <paramref name="since"/>,
    /// else the first such folder below it on the path (up to <see cref="MaxDeeper"/> levels). Null when there is none, or
    /// the install folder is a broad one (Downloads, Temp...).
    /// </summary>
    public static (string Folder, DateTimeOffset Created)? NewFolder(string path, DateTimeOffset since, Func<string, DateTimeOffset?> created)
    {
        var app = AppFolders.Of(path);
        if (!app.RuleFolder || app.PackageFamilyName != null) return null;
        var folder = app.Folder;
        var p = WinPath.Normalize(path);
        if (!p.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) return null;
        var below = p[folder.Length..].Split('\\');   // the folders below, then the file name
        for (int depth = 0; ; depth++)
        {
            if (created(folder) is not { } when) return null;
            if (when >= since - Slack) return (folder, when);
            if (depth >= MaxDeeper || depth >= below.Length - 1) return null;
            folder += below[depth] + "\\";
        }
    }

    /// <summary>An install as <see cref="OwnerOf"/> weighs it.</summary>
    public sealed record Running(string Id, DateTimeOffset Started, bool StillRunning);

    /// <summary>
    /// Which install made a folder created at <paramref name="created"/>. Of those that had begun by then, one with a
    /// program still running wins (so a short uninstall helper does not take what a running installer made), then the
    /// latest to begin. Null when none had begun.
    /// </summary>
    public static string? OwnerOf(DateTimeOffset created, IEnumerable<Running> installs) =>
        installs.Where(i => i.Started <= created + Slack)
            .OrderByDescending(i => i.StillRunning).ThenByDescending(i => i.Started).FirstOrDefault()?.Id;

    /// <summary>An .msi package, or a program whose name or description says it is an installer.</summary>
    public static bool LooksLikeInstaller(InventoryItem item) =>
        IsPackage(item.Path) ||
        new[] { item.FileName, item.OriginalFileName, item.DisplayName, item.ProductName }
            .Any(v => !string.IsNullOrEmpty(v) && Keywords.Any(k => v.Contains(k, StringComparison.OrdinalIgnoreCase)));

    public static bool IsPackage(string path) => path.EndsWith(".msi", StringComparison.OrdinalIgnoreCase);

    /// <summary>The msiexec options that install a package: /i, /package, /a (administrative), /j (advertise).</summary>
    static readonly string[] InstallOptions = ["i", "package", "a", "j", "jm", "ju"];

    /// <summary>
    /// The package that a Windows Installer command line installs, or null. A product code ({GUID}) instead of a path is a
    /// repair, not an install. So are /x, /f, /p and /update.
    /// </summary>
    public static string? PackageOf(string commandLine)
    {
        var args = SplitCommandLine(commandLine);
        for (int i = 1; i < args.Count - 1; i++)
        {
            var a = args[i];
            if (a.Length < 2 || a[0] is not ('/' or '-') || !InstallOptions.Contains(a[1..], StringComparer.OrdinalIgnoreCase)) continue;
            var package = WinPath.Normalize(args[i + 1]);
            if (package.StartsWith('{') || !IsFullPath(package)) return null;
            return package;
        }
        return null;
    }

    static bool IsFullPath(string p) => p.Length > 3 && char.IsAsciiLetter(p[0]) && p[1] == ':' && p[2] == '\\' || p.StartsWith(@"\\", StringComparison.Ordinal);

    static readonly System.Text.RegularExpressions.Regex TransactionText =
        new(@"transaction:\s*(?<subject>.+?)\.\s+Client Process Id:\s*(?<pid>\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    static readonly System.Text.RegularExpressions.Regex ProductCodeText =
        new(@"^\{[0-9A-F]{8}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{12}\}$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>
    /// Reads event 1040 in the Application log ("Beginning a Windows Installer transaction: X. Client Process Id: N."):
    /// what it works on (a package path or a product code) and the client process. Null for anything else.
    /// </summary>
    public static MsiTransaction? TransactionOf(IReadOnlyList<string?> properties)
    {
        if (properties.Count >= 2 && !string.IsNullOrWhiteSpace(properties[0]) && int.TryParse(properties[1], out var client))
            return new MsiTransaction(properties[0]!.Trim(), client);
        var m = TransactionText.Match(string.Join(" ", properties));
        return m.Success && int.TryParse(m.Groups["pid"].Value, out var pid) ? new MsiTransaction(m.Groups["subject"].Value.Trim(), pid) : null;
    }

    public sealed record MsiTransaction(string Subject, int Client)
    {
        /// <summary>
        /// Set when the subject is a product code: Windows Installer removes, repairs or changes an installed program. A
        /// package path can contain a product code too ("Package Cache\{…}\x.msi"), so only the whole subject counts.
        /// </summary>
        public string? ProductCode => ProductCodeText.IsMatch(Subject) ? Subject.ToUpperInvariant() : null;
    }

    /// <summary>The way programs read a command line: spaces separate, double quotes group.</summary>
    static List<string> SplitCommandLine(string commandLine)
    {
        var args = new List<string>();
        var current = new System.Text.StringBuilder();
        bool quoted = false, any = false;
        foreach (var c in commandLine)
        {
            if (c == '"') { quoted = !quoted; any = true; continue; }
            if (char.IsWhiteSpace(c) && !quoted)
            {
                if (any) { args.Add(current.ToString()); current.Clear(); any = false; }
                continue;
            }
            current.Append(c);
            any = true;
        }
        if (any) args.Add(current.ToString());
        return args;
    }

    static readonly System.Text.RegularExpressions.Regex InstallerWords =
        new(@"[\s-]*\b(setup|installer|install|bootstrapper)\s*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>
    /// The installer's product name, else its description, without a closing "Setup" or "Installer", else its file name.
    /// </summary>
    public static string NameOf(InventoryItem installer)
    {
        foreach (var n in new[] { installer.ProductName, installer.DisplayName })
            if (!string.IsNullOrWhiteSpace(n) && InstallerWords.Replace(n.Trim(), "").Trim() is { Length: > 0 } name) return name;
        return installer.FileName;
    }

    /// <summary>
    /// The programs an install put on the PC, and the allow rules for them. A program counts when it is in a new, not broad,
    /// install folder, nothing decides it yet, and the folder is admin-only, or its publisher signed the installer, or the
    /// install started it. Games in a launcher's library never count (<see cref="AppFolders.InLauncherLibrary"/>).
    /// The rules: folders + signer for signed programs, folders + unsigned for admin-only folders, and an exact path for
    /// each unsigned program in a folder the child can change.
    /// </summary>
    public static InstallAttribution Attribute(string installId, InventoryItem installer, DateTimeOffset started, IEnumerable<InstallCandidate> candidates)
    {
        var result = new InstallAttribution();
        var installerSigner = installer.ToFileFacts().Signer?.RuleValue();
        var taken = new List<(InventoryItem Item, AppFolder App, bool AdminOnly)>();
        foreach (var c in candidates.DistinctBy(c => c.Item.Path, StringComparer.OrdinalIgnoreCase))
        {
            var item = c.Item;
            if (c.AlreadyDecided || item.Source == "package" || item.PackageFamilyName != null) continue;
            if (!item.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || WinPath.Normalize(item.Path) == WinPath.Normalize(installer.Path)) continue;
            // A game that a launcher downloads is new, also while the launcher's install is open.
            if (AppFolders.InLauncherLibrary(item.Path)) continue;
            var app = AppFolders.Of(item.Path);
            if (!app.RuleFolder || c.FolderCreated is not { } created || created < started - Slack) continue;
            if (c.Folder is { } f && WinPath.IsUnder(f, app.Folder)) app = app with { Folder = f.EndsWith('\\') ? f : f + "\\" };
            bool adminOnly = WinPath.IsAdminOnlyFolder(app.Folder);
            var signer = item.ToFileFacts().Signer?.RuleValue();
            bool sameSigner = installerSigner != null && signer != null && string.Equals(signer, installerSigner, StringComparison.OrdinalIgnoreCase);
            if (!adminOnly && !sameSigner && !c.RanInInstall) continue;
            taken.Add((item, app, adminOnly));
        }
        if (taken.Count == 0) return result;

        var what = $"What {installer.FileName} installed ({NameOf(installer)})";
        ProgramRule Rule(RuleType type, string value, RuleConditions? conditions) => new()
        {
            Action = RuleAction.Allow, Type = type, Value = value, Conditions = conditions, Description = what,
            Source = RuleSource.Installer, InstallId = installId,
        };
        static string Folder(AppFolder a) => a.Folder + "*";
        // A launcher's folder: never the games it downloads later ("Steam\*" signed by Valve would allow every Valve game).
        static RuleConditions? Libraries(List<string> folders) =>
            folders.Select(f => AppFolders.LauncherLibraryOf(f.TrimEnd('*'))).OfType<string>().Select(l => l + "*").ToList() is { Count: > 0 } l
                ? new RuleConditions { Paths = l } : null;

        var signed = taken.Where(t => t.Item.ToFileFacts().Signer?.RuleValue() != null).ToList();
        if (signed.Count > 0)
        {
            var paths = signed.Select(t => Folder(t.App)).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
            result.Rules.Add(Rule(RuleType.Conditions, "", new RuleConditions
            {
                Paths = paths,
                Signers = signed.Select(t => t.Item.ToFileFacts().Signer!.RuleValue()!).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList(),
                Except = Libraries(paths),
            }.Clean()));
        }
        var unsigned = taken.Except(signed).ToList();
        var unsignedAdmin = unsigned.Where(t => t.AdminOnly).ToList();
        if (unsignedAdmin.Count > 0)
        {
            var paths = unsignedAdmin.Select(t => Folder(t.App)).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
            result.Rules.Add(Rule(RuleType.Conditions, "", new RuleConditions
            {
                Paths = paths, Signed = false, AdminOnlyFolder = true, Except = Libraries(paths),
            }.Clean()));
        }
        foreach (var t in unsigned.Where(t => !t.AdminOnly).OrderBy(t => t.Item.Path, StringComparer.OrdinalIgnoreCase))
            result.Rules.Add(Rule(RuleType.Path, WinPath.Normalize(t.Item.Path), null));

        result.Folders.AddRange(taken.Select(t => t.App.Folder).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase));
        result.Programs.AddRange(taken.Select(t => t.Item.Path).Order(StringComparer.OrdinalIgnoreCase));
        return result;
    }
}
