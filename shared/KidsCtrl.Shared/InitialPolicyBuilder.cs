namespace KidsCtrl.Shared;

/// <summary>What a newly paired PC starts with.</summary>
public static class PolicyDefaults
{
    /// <summary>Nothing is closed until the parent switches the PC to enforce.</summary>
    public const PolicyMode Mode = PolicyMode.Audit;
    /// <summary>The first scan allows every program it finds, so "block" means "block new programs".</summary>
    public const RuleAction DefaultAction = RuleAction.Block;
    /// <summary>A user that is always in scope, so that the parent page evaluates rules as a child would get them.</summary>
    public const string ChildPlaceholderSid = "S-1-5-21-0-0-0-1000";
}

/// <summary>The first policy for a PC, built from its first scan.</summary>
public sealed class InitialPolicy
{
    public List<ProgramRule> Rules { get; } = new();
    /// <summary>The standard (non-administrator) accounts.</summary>
    public List<string> ChildSids { get; } = new();
}

/// <summary>
/// Turns the first inventory into rules that allow everything already installed. Each app gets the rule that the
/// Allow… dialog recommends (<see cref="RuleChoices"/>):
///   - a Store app: its package. Microsoft's publisher ID (*_8wekyb3d8bbwe) is never wildcarded, because it includes games.
///   - a signed program: its install folder with its publisher. Never a publisher alone, because Microsoft signs games too.
///   - an unsigned program: its admin-only install folder, otherwise the file itself.
///   - a program without its own folder (Desktop, Downloads): the file, with its publisher when signed.
/// Windows and its apps need no rule: the built-in rules allow them (<see cref="BuiltInRules"/>).
/// </summary>
public static class InitialPolicyBuilder
{
    public const string KidsCtrlFolder = @"C:\Program Files\KidsCtrl\";

    /// <param name="anyAccount">
    /// Synced settings: a program in an account's profile gets a rule for that place in any account's profile
    /// (<see cref="WinPath.AnyAccount"/>).
    /// </param>
    public static InitialPolicy Build(IEnumerable<InventoryItem> programs, IEnumerable<DeviceUser> users, bool anyAccount = false)
    {
        var result = new InitialPolicy();
        // The children chosen in the setup window (or by the parent) when known, else the standard accounts.
        result.ChildSids.AddRange(users.Where(u => u.IsChild ?? u.IsChildByDefault).Select(u => u.Sid));
        var children = result.ChildSids.ToHashSet(StringComparer.OrdinalIgnoreCase);

        var items = programs
            .Where(p => !string.IsNullOrWhiteSpace(p.Path) && !WinPath.IsUnder(p.Path, KidsCtrlFolder))
            // Per-user installs count only for a child, so a parent's own apps do not widen what the children can run.
            // With no child accounts yet, every profile counts.
            .Where(p => p.ProfileSid is null || children.Count == 0 || children.Contains(p.ProfileSid))
            .GroupBy(p => WinPath.Normalize(p.Path), StringComparer.OrdinalIgnoreCase).Select(g => g.First())
            .ToList();

        var builtIn = new ProgramMatcher(new ProgramSettings { DefaultAction = RuleAction.Block });
        var remaining = items.Where(i => builtIn.Evaluate(i.ToProgramFacts(PolicyDefaults.ChildPlaceholderSid), i.ToFileFacts).Block);

        // One rule per app: the programs whose recommended rule is the same one.
        var apps = new Dictionary<string, (RuleChoice Choice, List<InventoryItem> Covered)>();
        foreach (var i in remaining.OrderBy(i => i.Path, StringComparer.OrdinalIgnoreCase))
        {
            if (RuleChoices.For(i, RuleAction.Allow, anyAccount).FirstOrDefault(c => c.Recommended) is not { } choice) continue;
            if (apps.TryGetValue(choice.Rule.MatchKey, out var app)) app.Covered.Add(i);
            else apps[choice.Rule.MatchKey] = (choice, [i]);
        }
        // An admin-only folder rule for unsigned programs covers that folder's signed programs too: one rule per app.
        foreach (var folder in apps.Values.Where(a => a.Choice.Rule.Type == RuleType.Path && Glob.HasWildcards(a.Choice.Rule.Value)).ToList())
            foreach (var (key, signed) in apps.Where(a => a.Value.Choice.Rule is { Type: RuleType.Conditions, Conditions.Paths: [var p] }
                                                          && p.Equals(folder.Choice.Rule.Value, StringComparison.OrdinalIgnoreCase)).ToList())
            {
                folder.Covered.AddRange(signed.Covered);
                apps.Remove(key);
            }
        foreach (var (choice, covered) in apps.Values.OrderBy(a => a.Choice.Kind == "package" ? 0 : 1)
                     .ThenBy(a => Name(a.Covered), StringComparer.OrdinalIgnoreCase).ThenBy(a => a.Choice.Rule.MatchKey, StringComparer.Ordinal))
        {
            var rule = choice.Rule;
            rule.Source = RuleSource.Scan;
            rule.Description = Describe(covered) + (choice.Warning is null ? "" : $" ({choice.Warning})");
            result.Rules.Add(rule);
        }
        return result;
    }

    /// <summary>The Store app's or install folder's name, or one file's own title.</summary>
    static string Name(List<InventoryItem> covered) => covered.Count == 1 ? covered[0].Title
        : AppFolders.Of(covered[0].Path, covered[0].PackageFamilyName, covered[0].DisplayName).Name;

    static string Describe(List<InventoryItem> covered)
    {
        static string Few(List<string> xs, int max) => xs.Count <= max ? string.Join(", ", xs) : string.Join(", ", xs.Take(max)) + $" and {xs.Count - max} more";
        if (covered.Count == 1) return $"{covered[0].Title} — {covered[0].Path}";
        var names = covered.Select(i => i.Title).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var paths = covered.Select(i => i.Path).ToList();
        return $"{Name(covered)}: {Few(names, 8)} — {Few(paths, 4)}";
    }

    public static Policy Compose(string deviceId, long revision, PolicyMode mode, RuleAction defaultAction,
        IEnumerable<string> childSids, IEnumerable<ProgramRule> rules, WebSettings web, YouTubeSettings youTube,
        IReadOnlyDictionary<string, bool>? utilities = null, DowntimeSettings? downtime = null, FamilySettings? family = null,
        LogSettings? logging = null) => new()
    {
        Schema = Policy.CurrentSchema,
        Revision = revision,
        DeviceId = deviceId,
        IssuedAt = DateTimeOffset.UtcNow,
        Mode = mode,
        Programs = new ProgramSettings
        {
            AllUsers = false,
            Users = childSids.ToList(),
            DefaultAction = defaultAction,
            Rules = rules.ToList(),
            Utilities = BuiltInRules.Current.EffectiveUtilities(utilities),
        },
        Web = web,
        YouTube = youTube,
        Downtime = downtime,
        Family = family,
        Logging = logging ?? LogSettings.Default,
    };

    /// <summary>Nothing changes in the browsers until the parent sets something, except that Firefox's Troubleshoot Mode is off.</summary>
    public static WebSettings DefaultWeb() => new() { DisableBrowserDoh = false };
}
