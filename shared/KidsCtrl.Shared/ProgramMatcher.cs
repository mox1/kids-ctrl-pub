using System.Text.Json.Serialization;

namespace KidsCtrl.Shared;

public sealed class ProgramFacts
{
    public int Pid { get; init; }
    public string? ImagePath { get; init; }
    public string? PackageFamilyName { get; init; }
    /// <summary>PackageFamilyName came from the file's Store folder, not from the process.</summary>
    public bool PackageFromPath { get; init; }
    public string? UserSid { get; init; }
    public string? UserName { get; init; }
    public uint SessionId { get; init; }
    /// <summary>
    /// The parent processes, nearest first, for <see cref="ProgramRule.AllowChildren"/> rules. Read only when such a rule
    /// exists. Null: unknown (the server's list).
    /// </summary>
    public Lazy<IReadOnlyList<ProgramAncestor>>? Ancestors { get; set; }
}

/// <summary>A parent process with its file's facts (read when a rule needs them).</summary>
public sealed record ProgramAncestor(ProgramFacts Facts, Lazy<FileFacts> File);

/// <summary>Expensive to compute, so it is asked for lazily.</summary>
public sealed class FileFacts
{
    public string? OriginalFileName { get; init; }
    /// <summary>Only "Valid" means that Windows verified the file and its certificate chain.</summary>
    public string SignatureStatus { get; init; } = "Unknown";
    /// <summary>Embedded or Catalog.</summary>
    public string? SignatureKind { get; init; }
    public bool IsSigned => SignatureStatus == "Valid";
    // Only set when the signature is Valid, so no rule can ever match on names from an untrusted signature.
    public CertName? Signer { get; init; }
    public CertName? Issuer { get; init; }

    public static readonly FileFacts Unknown = new();
}

[JsonConverter(typeof(CamelEnum<DecisionLevel>))]
public enum DecisionLevel
{
    /// <summary>No image path: the process exited or could not be opened.</summary>
    NoPath,
    /// <summary>KidsCtrl's own programs are never closed.</summary>
    Own,
    OutOfScope,
    /// <summary>A genuine Windows process that the session needs (explorer, dwm, the lock screen...).</summary>
    Protected,
    /// <summary>A built-in utility (Command Prompt, PowerShell...) that the parent's switch blocks.</summary>
    Utility,
    /// <summary>Path, name or package rule.</summary>
    Program,
    /// <summary>KidsCtrl's built-in allow list: Windows and its apps (builtin-rules.json).</summary>
    BuiltIn,
    /// <summary>Signer or issuer rule.</summary>
    Publisher,
    /// <summary>
    /// A Store app that Windows installs for every account (provisioned): allowed when no rule decides it.
    /// </summary>
    Windows,
    Default,
}

/// <param name="Above">The rule matched a parent process and allows what it starts (<see cref="ProgramRule.AllowChildren"/>).</param>
public sealed record RuleMatch(ProgramRule Rule, string Why, bool Above = false);

/// <param name="BuiltIn">For a built-in rule or utility, which has no <see cref="ProgramRule"/>: what it is, for example "Windows".</param>
/// <param name="StartsInstalls">Allowed by a built-in rule whose installers start an install (<see cref="BuiltInAllow.Installs"/>).</param>
public sealed record Decision(bool Block, ProgramRule? Rule, string Reason, DecisionLevel Level, IReadOnlyList<RuleMatch> Matches, string? BuiltIn = null,
    bool StartsInstalls = false)
{
    public bool ByDefault => Level == DecisionLevel.Default;
    public string RuleText => Rule?.ToString()
        ?? (Level == DecisionLevel.Utility ? $"built-in utility: {BuiltIn}"
            : Level == DecisionLevel.BuiltIn ? $"built-in: {BuiltIn}"
            : Level == DecisionLevel.Windows ? "installed by Windows"
            : ByDefault ? (Block ? "default: block" : "default: allow") : "-");
    /// <summary>Rules that matched at the deciding level but lost, for example an allow beaten by a block.</summary>
    public IEnumerable<ProgramRule> Overridden => Matches.Select(m => m.Rule).Where(r => r != Rule);
    /// <summary>Allowed by a rule on a parent process (only the PC can tell).</summary>
    public bool ByWhatStartedIt => Rule != null && Matches.Any(m => m.Rule == Rule && m.Above);
}

public sealed class MatcherOptions
{
    /// <summary>Exe paths, or folders ending in '\'. They are never closed.</summary>
    public IReadOnlyList<string> OwnPaths { get; init; } = Array.Empty<string>();
    /// <summary>Turns a user name from Programs.Users into a SID (Windows only). Without it, values must be SIDs.</summary>
    public Func<string, string>? ResolveUser { get; init; }
    /// <summary>
    /// Provisioned Store packages, as the PC reported them. Their programs are allowed when no rule decides them
    /// (<see cref="DecisionLevel.Windows"/>).
    /// </summary>
    public IReadOnlyCollection<string>? WindowsPackages { get; init; }
}

/// <summary>
/// Decides whether a program can run. The first step that applies decides:
///   1. no image path, KidsCtrl's own programs, users out of scope, protected Windows processes: allow
///   2. built-in utilities that the parent's switches block: block
///   3. rules on the program itself (path, name, package), and allow rules on a parent process
///      (<see cref="ProgramRule.AllowChildren"/>)
///   4. KidsCtrl's built-in allow list (<see cref="BuiltInRules"/>): allow
///   5. rules on its publisher (signer, issuer)
///   6. provisioned Store apps (<see cref="MatcherOptions.WindowsPackages"/>): allow
///   7. the default action
/// So "allow C:\Games\x.exe" beats "block signer Valve", and "block charmap.exe" beats the built-in list. Within one
/// level, block wins over allow, but a parent's own rule beats the <see cref="RuleSource.Safety"/> rules. A publisher
/// rule never overrides the built-in list, so even "block signer Microsoft" leaves Windows working.
/// </summary>
public sealed class ProgramMatcher
{
    readonly List<ProgramRule> _programRules;
    readonly List<ProgramRule> _publisherRules;
    readonly List<ProgramRule> _childRules;
    readonly List<ProgramRule> _supported;
    readonly HashSet<string>? _userSids;
    readonly MatcherOptions _options;
    readonly List<BuiltInUtility> _blockedUtilities;
    readonly List<BuiltInAllow> _builtInAllow;
    readonly List<BuiltInAllow> _kidsCtrl;
    readonly HashSet<string> _windowsPackages;

    public RuleAction DefaultAction { get; }
    public IReadOnlyList<ProgramRule> Unsupported { get; }

    /// <summary>
    /// Windows processes that are never closed, so that a rule cannot break the session. A name counts only if the file
    /// is genuinely Microsoft's (signature or package identity) and in an admin-only folder
    /// (<see cref="WinPath.IsAdminOnlyFolder"/>). So a game renamed to explorer.exe is not protected. Tools a parent can
    /// want to block (Settings, Task Manager, terminals) are not on this list.
    /// </summary>
    static readonly HashSet<string> Protected = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer.exe", "winlogon.exe", "csrss.exe", "dwm.exe", "logonui.exe", "sihost.exe", "ctfmon.exe",
        "svchost.exe", "runtimebroker.exe", "startmenuexperiencehost.exe", "shellexperiencehost.exe",
        "searchhost.exe", "textinputhost.exe", "conhost.exe", "consent.exe", "userinit.exe", "fontdrvhost.exe",
        "taskhostw.exe", "lsass.exe", "services.exe", "smss.exe", "wininit.exe", "securityhealthsystray.exe",
        "applicationframehost.exe", "lockapp.exe", "shellhost.exe", "dllhost.exe", "smartscreen.exe",
        "backgroundtaskhost.exe", "credentialuibroker.exe", "useroobebroker.exe",
    };

    /// <summary>Publisher IDs in package family names: Microsoft (Store apps) and Windows (system apps).</summary>
    static readonly string[] MicrosoftPackagePublishers = { "_8wekyb3d8bbwe", "_cw5n1h2txyewy" };

    /// <param name="builtIn">Default: <see cref="BuiltInRules.Current"/>. Tests pass others.</param>
    public ProgramMatcher(ProgramSettings settings, MatcherOptions? options = null, BuiltInRules? builtIn = null)
    {
        _options = options ?? new MatcherOptions();
        _windowsPackages = new HashSet<string>(_options.WindowsPackages ?? [], StringComparer.OrdinalIgnoreCase);
        builtIn ??= BuiltInRules.Current;
        _builtInAllow = builtIn.Allow;
        _kidsCtrl = builtIn.KidsCtrl;
        // A utility the policy does not mention (or know) is allowed.
        _blockedUtilities = builtIn.Utilities.Where(u => settings.Utilities?.GetValueOrDefault(u.Id) == true).ToList();
        var supported = _supported = settings.Rules.Where(r => r.IsSupported).ToList();
        _programRules = supported.Where(r => r.IsProgramLevel).ToList();
        _publisherRules = supported.Where(r => !r.IsProgramLevel).ToList();
        _childRules = supported.Where(r => r.AllowsChildren).ToList();
        Unsupported = settings.Rules.Where(r => !r.IsSupported).ToList();
        DefaultAction = settings.DefaultAction == RuleAction.Block ? RuleAction.Block : RuleAction.Allow;
        if (!settings.AppliesToAllUsers)
        {
            var resolve = _options.ResolveUser ?? (u => u);
            _userSids = settings.Users.Select(u => u.Trim()).Where(u => u.Length > 0).Select(resolve)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
    }

    public bool ScopeIncludesEveryone => _userSids is null;

    /// <summary>The guard re-checks a new process whose package identity was not readable yet.</summary>
    public bool HasPackageRules => _programRules.Any(r => r.Type == RuleType.Package || r.Conditions?.Packages is { Count: > 0 }) || _blockedUtilities.Any(u => u.Packages.Count > 0);

    /// <summary>How many parent processes up "and any program it starts" looks.</summary>
    public const int MaxLevelsUp = 8;

    /// <summary>The guard then reads each new program's parent processes.</summary>
    public bool NeedsAncestors => _childRules.Count > 0;

    public ProgramRule? Rule(string id) => _supported.FirstOrDefault(r => r.Id == id);

    public IReadOnlyList<BuiltInUtility> BlockedUtilities => _blockedUtilities;

    public string ScopeDescription => _userSids is null
        ? "ALL signed-in user accounts (including administrators)"
        : _userSids.Count == 0 ? "nobody (no child accounts are selected)" : "users " + string.Join(", ", _userSids);

    public bool AppliesToUser(string? sid)
    {
        if (sid is null) return false;
        if (_userSids is not null) return _userSids.Contains(sid);
        return IsUserAccount(sid); // "everyone" means the real user accounts
    }

    /// <summary>
    /// Local, domain or Microsoft account (S-1-5-21-...) or Microsoft Entra (S-1-12-1-...). Never SYSTEM, service
    /// accounts, or window-manager/font-driver accounts.
    /// </summary>
    public static bool IsUserAccount(string? sid) =>
        sid != null && (sid.StartsWith("S-1-5-21-", StringComparison.Ordinal) || sid.StartsWith("S-1-12-1-", StringComparison.Ordinal));

    public bool IsOwn(string imagePath) => _options.OwnPaths.Any(own =>
        own.EndsWith('\\') ? WinPath.IsUnder(imagePath, own) : string.Equals(WinPath.Normalize(imagePath), WinPath.Normalize(own), StringComparison.OrdinalIgnoreCase));

    public Decision Evaluate(ProgramFacts p, Func<FileFacts> fileFacts)
    {
        if (p.ImagePath is null) return new(false, null, "no image path (process already exited or access denied)", DecisionLevel.NoPath, []);
        var file = new Lazy<FileFacts>(() => fileFacts() ?? FileFacts.Unknown);
        // The path conditions of the built-in "kidsctrl" rules come first, so other programs' files are never read here.
        if (IsOwn(p.ImagePath) || _kidsCtrl.Any(a => a.Matches(p, file))) return new(false, null, "KidsCtrl itself", DecisionLevel.Own, [], "KidsCtrl");
        if (!AppliesToUser(p.UserSid)) return new(false, null, "user not in scope", DecisionLevel.OutOfScope, []);

        if (Protected.Contains(WinPath.FileName(p.ImagePath)) && WinPath.IsAdminOnlyFolder(p.ImagePath) && IsGenuineMicrosoft(p, file))
            return new(false, null, "protected Windows process", DecisionLevel.Protected, []);

        foreach (var u in _blockedUtilities)
            if (u.Matches(p, file, out var why))
                return new(true, null, $"{u.Label} is a built-in utility the parent has blocked ({why})", DecisionLevel.Utility, [], u.Label);

        return (Decide(p, file, _programRules, DecisionLevel.Program) ?? StartedByAllowed(p))
               ?? BuiltInAllow(p, file)
               ?? Decide(p, file, _publisherRules, DecisionLevel.Publisher)
               ?? InstalledByWindows(p)
               ?? (DefaultAction == RuleAction.Block
                   ? new(true, null, "no rule allows it, and new programs are blocked", DecisionLevel.Default, [])
                   : new(false, null, "no rule matches it, and new programs are allowed", DecisionLevel.Default, []));
    }

    /// <summary>
    /// An allow rule on a parent process (<see cref="ProgramRule.AllowChildren"/>). It counts as a rule on the program,
    /// so it beats publisher rules, but a block rule on the program itself still wins. Unknown parents never match.
    /// </summary>
    Decision? StartedByAllowed(ProgramFacts p)
    {
        if (_childRules.Count == 0 || p.Ancestors?.Value is not { Count: > 0 } above) return null;
        for (int level = 0; level < above.Count && level < MaxLevelsUp; level++)
        {
            var a = above[level];
            if (a.Facts.ImagePath is not { } path) continue;
            foreach (var r in _childRules)
                if (Matches(r, a.Facts, a.File, out _))
                {
                    var why = $"started by '{path}'" + (level == 0 ? "" : $" {level + 1} levels up") + ", which it allows with what that starts";
                    return new(false, r, $"allowed by {r} ({why})", DecisionLevel.Program, [new RuleMatch(r, why, Above: true)]);
                }
        }
        return null;
    }

    /// <summary>KidsCtrl's built-in allow list covers it, whatever decides it (step 4 on its own).</summary>
    public bool BuiltInAllows(ProgramFacts p, Func<FileFacts> fileFacts) =>
        p.ImagePath != null && BuiltInAllow(p, new Lazy<FileFacts>(() => fileFacts() ?? FileFacts.Unknown)) != null;

    Decision? BuiltInAllow(ProgramFacts p, Lazy<FileFacts> file) =>
        _builtInAllow.FirstOrDefault(a => a.Matches(p, file)) is { } a
            ? new(false, null, $"part of {a.Description} (KidsCtrl's built-in rules)", DecisionLevel.BuiltIn, [], a.Description, a.Installs)
            : null;

    public const string WindowsLabel = "Installed by Windows";

    Decision? InstalledByWindows(ProgramFacts p) =>
        p.PackageFamilyName is string pfn && _windowsPackages.Contains(pfn)
            ? new(false, null, "a Store app that comes with Windows",
                DecisionLevel.Windows, [], WindowsLabel)
            : null;

    static Decision? Decide(ProgramFacts p, Lazy<FileFacts> file, List<ProgramRule> rules, DecisionLevel level)
    {
        List<RuleMatch>? matches = null;
        foreach (var r in rules)
            if (Matches(r, p, file, out var why)) (matches ??= new()).Add(new RuleMatch(r, why));
        if (matches is null) return null;
        if (matches.Any(m => m.Rule.Source is RuleSource.Parent or RuleSource.Request))
            matches.RemoveAll(m => m.Rule.Source == RuleSource.Safety);

        var block = matches.FirstOrDefault(m => m.Rule.Action == RuleAction.Block);
        if (block != null)
        {
            var lost = matches.FirstOrDefault(m => m.Rule.Action == RuleAction.Allow);
            var note = lost is null ? "" : $"; block wins over [{lost.Rule}] at the same level";
            return new(true, block.Rule, block.Why + note, level, matches);
        }
        var allow = matches[0];
        return new(false, allow.Rule, $"allowed by {allow.Rule} ({allow.Why})", level, matches);
    }

    static bool IsGenuineMicrosoft(ProgramFacts p, Lazy<FileFacts> file)
    {
        if (p.PackageFamilyName is string pfn &&
            MicrosoftPackagePublishers.Any(pub => pfn.EndsWith(pub, StringComparison.OrdinalIgnoreCase)))
            return true;
        var fi = file.Value;
        return fi.IsSigned && fi.Signer != null &&
               fi.Signer.Values("O").Any(o => o.Equals("Microsoft Corporation", StringComparison.OrdinalIgnoreCase));
    }

    public static bool Matches(ProgramRule r, ProgramFacts p, Lazy<FileFacts> file, out string why)
    {
        why = "";
        var v = r.Value.Trim();
        var path = p.ImagePath!;
        var name = WinPath.FileName(path);
        switch (r.Type)
        {
            case RuleType.Name:
                if (Glob.IsMatch(v, name)) { why = $"file name '{name}'"; return true; }
                var orig = file.Value.OriginalFileName;
                if (orig != null && Glob.IsMatch(v, orig)) { why = $"OriginalFileName '{orig}' (renamed copy of '{orig}')"; return true; }
                return false;

            case RuleType.Path:
                if (Glob.IsMatch(WinPath.Normalize(v), WinPath.Normalize(path))) { why = $"path '{path}'"; return true; }
                return false;

            case RuleType.Package:
                if (p.PackageFamilyName != null && Glob.IsMatch(v, p.PackageFamilyName))
                {
                    why = $"package '{p.PackageFamilyName}'{(p.PackageFromPath ? " (from install folder)" : "")}";
                    return true;
                }
                return false;

            case RuleType.Signer:
            {
                // Only a signature that Windows verified counts, so a self-signed certificate that claims any name never matches.
                var fi = file.Value;
                if (!fi.IsSigned || fi.Signer is null) return false;
                if (DnPattern.Matches(fi.Signer, v)) { why = $"signer '{fi.Signer.Dn}' (verified {fi.SignatureKind} signature)"; return true; }
                return false;
            }

            case RuleType.Conditions:
                return r.Conditions != null && r.Conditions.Matches(p, file, out why);

            case RuleType.Issuer:
            {
                // The issuer comes from the verified chain, not the issuer name written inside the signer's certificate.
                var fi = file.Value;
                if (!fi.IsSigned || fi.Issuer is null) return false;
                if (DnPattern.Matches(fi.Issuer, v)) { why = $"issuer '{fi.Issuer.Dn}' (verified {fi.SignatureKind} signature)"; return true; }
                return false;
            }
        }
        return false;
    }
}
