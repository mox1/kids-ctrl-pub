namespace KidsCtrl.Shared;

/// <summary>
/// The rules compiled in from builtin-rules.json: allow rules for what Windows needs, the built-in utilities that a
/// parent switches on or off, and the websites that always open. They are never in the policy and not shown to the
/// parent. The policy only says which utilities are blocked. The file explains each rule.
/// </summary>
public sealed class BuiltInRules
{
    const string ResourceName = "KidsCtrl.Shared.builtin-rules.json";

    public List<BuiltInAllow> Allow { get; set; } = new();
    /// <summary>Allowed for everyone before any other rule (<see cref="DecisionLevel.Own"/>).</summary>
    public List<BuiltInAllow> KidsCtrl { get; set; } = new();
    public List<BuiltInUtility> Utilities { get; set; } = new();
    /// <summary>They open whatever the website settings say (<see cref="AlwaysAllowedSites"/>).</summary>
    public List<BuiltInWebsite> Websites { get; set; } = new();

    public static BuiltInRules Current { get; } = Load();

    static BuiltInRules Load()
    {
        using var stream = typeof(BuiltInRules).Assembly.GetManifestResourceStream(ResourceName)
                           ?? throw new InvalidOperationException($"{ResourceName} is missing from {typeof(BuiltInRules).Assembly.GetName().Name}.");
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    }

    /// <summary>A mistake in the document must fail the build's tests, not a PC.</summary>
    public static BuiltInRules Parse(string json)
    {
        var rules = KcJson.Deserialize<BuiltInRules>(json) ?? throw new FormatException("The built-in rules are empty.");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in rules.Allow.Concat(rules.KidsCtrl))
        {
            if (string.IsNullOrWhiteSpace(a.Id) || !ids.Add(a.Id)) throw new FormatException($"Built-in allow rule without a unique id: '{a.Id}'.");
            if (a.Paths is null && a.Packages is null) throw new FormatException($"Built-in allow rule '{a.Id}' needs paths or packages.");
            if (a.Paths?.Count == 0 || a.Signers?.Count == 0 || a.Packages?.Count == 0 || a.Names?.Count == 0)
                throw new FormatException($"Built-in allow rule '{a.Id}' has an empty list.");
        }
        foreach (var u in rules.Utilities)
        {
            if (string.IsNullOrWhiteSpace(u.Id) || !ids.Add(u.Id)) throw new FormatException($"Built-in utility without a unique id: '{u.Id}'.");
            if (string.IsNullOrWhiteSpace(u.Label)) throw new FormatException($"Built-in utility '{u.Id}' needs a label.");
            if (u.Names.Count == 0 && u.Packages.Count == 0 && u.UserPolicy is null) throw new FormatException($"Built-in utility '{u.Id}' needs names, packages or a userPolicy.");
            if (u.UserPolicy is { } up && (string.IsNullOrWhiteSpace(up.Key) || string.IsNullOrWhiteSpace(up.Value) || up.Data == 0 ||
                                           !up.Key.StartsWith(@"Software\Policies\", StringComparison.OrdinalIgnoreCase)))
                throw new FormatException($"Built-in utility '{u.Id}': a userPolicy needs a key under Software\\Policies, a value name and data other than 0.");
        }
        foreach (var w in rules.Websites)
        {
            if (string.IsNullOrWhiteSpace(w.Id) || !ids.Add(w.Id)) throw new FormatException($"Built-in website without a unique id: '{w.Id}'.");
            if (w.Domains.Count == 0) throw new FormatException($"Built-in website '{w.Id}' needs a domain.");
            // A plain lower-case name that covers its subdomains, as the website lists hold them.
            if (w.Domains.FirstOrDefault(d => !d.Contains('.') || d.StartsWith('.') || d.EndsWith('.') || !d.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '-')) is { } bad)
                throw new FormatException($"Built-in website '{w.Id}' has a domain that isn't a plain lower-case name: '{bad}'.");
        }
        return rules;
    }

    /// <summary>
    /// The built-in websites, plus the family's server under each address given (a URL, "host" or "host:port"), so that
    /// the PC always reaches the server's downloads and the parent's page. Unreadable addresses are skipped.
    /// </summary>
    public List<string> AlwaysAllowedSites(params string?[] servers) =>
        Websites.SelectMany(w => w.Domains).Concat(servers.Select(HostOf).OfType<string>()).Distinct().ToList();

    /// <summary>"https://Host:9000/", "host:9000" and "host" -> "host". An IPv6 address keeps its brackets.</summary>
    static string? HostOf(string? address)
    {
        if (string.IsNullOrWhiteSpace(address)) return null;
        var text = address.Trim();
        if (!Uri.TryCreate(text.Contains("://") ? text : "https://" + text, UriKind.Absolute, out var uri) || uri.Host.Length == 0) return null;
        return (uri.HostNameType == UriHostNameType.Dns ? uri.IdnHost : uri.Host).TrimEnd('.').ToLowerInvariant();
    }

    public BuiltInUtility? Utility(string id) => Utilities.FirstOrDefault(u => u.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    /// <summary>The parent's choice where there is one, otherwise the default. The server sends this in the policy.</summary>
    public Dictionary<string, bool> EffectiveUtilities(IReadOnlyDictionary<string, bool>? parentChoices) =>
        Utilities.ToDictionary(u => u.Id,
            u => parentChoices != null && parentChoices.TryGetValue(u.Id, out var blocked) ? blocked : u.BlockByDefault);
}

/// <summary>Every condition it has must hold. Within one, any value will do.</summary>
public sealed class BuiltInAllow
{
    public string Id { get; set; } = "";
    /// <summary>In the parent's words ("Windows"). The parent's page shows it as the deciding rule.</summary>
    public string Description { get; set; } = "";
    public List<string>? Paths { get; set; }
    /// <summary>Verified signers, for example "O=Microsoft Corporation".</summary>
    public List<string>? Signers { get; set; }
    public List<string>? Packages { get; set; }
    /// <summary>The file name, and the OriginalFileName when the file has one, must both match.</summary>
    public List<string>? Names { get; set; }
    /// <summary>See <see cref="WinPath.IsAdminOnlyFolder"/>.</summary>
    public bool AdminOnlyFolder { get; set; }
    /// <summary>With <see cref="Names"/>: a file without an OriginalFileName does not match, so renaming a program is not enough.</summary>
    public bool OriginalFileNameRequired { get; set; }
    /// <summary>An installer this rule allows starts an install (<see cref="Decision.StartsInstalls"/>).</summary>
    public bool Installs { get; set; }

    /// <summary>Cheap conditions first. The file is read only when they hold.</summary>
    public bool Matches(ProgramFacts p, Lazy<FileFacts> file)
    {
        var path = WinPath.Normalize(p.ImagePath!);
        if (Paths != null && !Paths.Any(g => Glob.IsMatch(g, path))) return false;
        if (Packages != null && (p.PackageFamilyName is not string pfn || !Packages.Any(g => Glob.IsMatch(g, pfn)))) return false;
        if (AdminOnlyFolder && !WinPath.IsAdminOnlyFolder(path)) return false;
        if (Names != null)
        {
            if (!Names.Any(g => Glob.IsMatch(g, WinPath.FileName(path)))) return false;
            var orig = file.Value.OriginalFileName;
            if (orig is null ? OriginalFileNameRequired : !Names.Any(g => Glob.IsMatch(g, orig))) return false;
        }
        if (Signers != null)
        {
            var fi = file.Value;
            if (!fi.IsSigned || fi.Signer is null || !Signers.Any(s => DnPattern.Matches(fi.Signer, s))) return false;
        }
        return true;
    }
}

/// <summary>Each domain with its subdomains.</summary>
public sealed class BuiltInWebsite
{
    public string Id { get; set; } = "";
    public string Description { get; set; } = "";
    public List<string> Domains { get; set; } = new();
}

/// <summary>A DWORD under a user's HKEY_CURRENT_USER\Software\Policies.</summary>
public sealed record UserPolicyValue(string Key, string Value, int Data);

/// <summary>A program a child could use to get around KidsCtrl, blocked or allowed by a switch on the parent's page.</summary>
public sealed class BuiltInUtility
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>Until the parent changes it.</summary>
    public bool BlockByDefault { get; set; }
    /// <summary>
    /// Blocked by a Windows policy instead of being closed (Command Prompt: DisableCMD), set in each child's
    /// HKEY_CURRENT_USER. Such a utility has no names, so the guard never matches it.
    /// </summary>
    public UserPolicyValue? UserPolicy { get; set; }
    /// <summary>Also matched against the OriginalFileName, so a renamed copy is caught.</summary>
    public List<string> Names { get; set; } = new();
    public List<string> Packages { get; set; } = new();

    public bool Matches(ProgramFacts p, Lazy<FileFacts> file, out string why)
    {
        why = "";
        var name = WinPath.FileName(p.ImagePath!);
        if (Names.Any(g => Glob.IsMatch(g, name))) { why = $"file name '{name}'"; return true; }
        if (p.PackageFamilyName is string pfn && Packages.Any(g => Glob.IsMatch(g, pfn))) { why = $"package '{pfn}'"; return true; }
        if (Names.Count > 0 && file.Value.OriginalFileName is string orig && Names.Any(g => Glob.IsMatch(g, orig)))
        {
            why = $"OriginalFileName '{orig}' (renamed copy of '{orig}')";
            return true;
        }
        return false;
    }
}
