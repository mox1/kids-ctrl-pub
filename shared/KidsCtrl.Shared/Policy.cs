using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace KidsCtrl.Shared;

public sealed class PolicyFormatException(string message) : Exception(message);

/// <summary>A parent's "Turn off KidsCtrl" on a PC (<see cref="Policy.Off"/>).</summary>
public sealed class TurnedOff
{
    public DateTimeOffset Since { get; set; }
    /// <summary>When KidsCtrl turns back on by itself. Null = when a parent turns it back on.</summary>
    public DateTimeOffset? Until { get; set; }

    /// <summary>The longest timed turn-off. Longer means until a parent turns it back on.</summary>
    public static readonly TimeSpan Longest = TimeSpan.FromDays(31);

    public bool InForceAt(DateTimeOffset now) => Until is null || now < Until;
}

/// <summary>A parent's "Update client" on a PC: the setup the server offers, and when to run it.</summary>
public sealed class ClientUpdate
{
    /// <summary>For example "0.24.1".</summary>
    public string Version { get; set; } = "";
    /// <summary>For example "/download/KidsCtrl-Setup-0.24.1.exe".</summary>
    public string Url { get; set; } = "";
    /// <summary>Hex. The PC runs only a download that matches it.</summary>
    public string Sha256 { get; set; } = "";
    /// <summary>Wait until downtime (or a parent's lock) locks the PC. False = right away.</summary>
    public bool AtDowntime { get; set; }
    /// <summary>With <see cref="AtDowntime"/>: also run as soon as nobody uses the PC.</summary>
    public bool WhenIdle { get; set; }
    /// <summary>The PC tries each request once.</summary>
    public DateTimeOffset RequestedAt { get; set; }

    /// <summary>Whether a PC that runs <paramref name="running"/> installs this now. Never an older or the same version.</summary>
    public bool DueFor(Version running, bool downtime, bool idle = false) =>
        System.Version.TryParse(Version, out var v) && v > running && (!AtDowntime || downtime || (WhenIdle && idle));
}

/// <summary>Server settings that every PC acts on.</summary>
public sealed class FamilySettings
{
    /// <summary>
    /// The address PCs use to reach the server ("host" or "host:port"). A PC switches to it only after it reaches the
    /// server there with the key it already trusts. Null = keep the address the PC was paired with.
    /// </summary>
    public string? ServerAddress { get; set; }
    /// <summary>An IANA ID (for example America/Chicago). Each PC reports whether Windows uses it.</summary>
    public string? TimeZone { get; set; }
    /// <summary>The last "Fix time zone!" press. A PC that has not acted on it yet sets Windows' time zone to <see cref="TimeZone"/>.</summary>
    public DateTimeOffset? FixTimeZoneAt { get; set; }
    /// <summary>
    /// The PBKDF2 hash of the family's unlock password, so that a parent at the PC can approve a YouTube ask there.
    /// Downtime has its own copy.
    /// </summary>
    public string? UnlockPasswordHash { get; set; }
}

/// <summary>
/// The document that tells one PC what to enforce. The server builds it from the parent's settings, signs it and
/// pushes it to the agent. The offline test mode (<c>kidsctrl-agent guard -f rules.json</c>) reads the same shape
/// from a file, where <c>schema</c>, <c>revision</c> and <c>mode</c> can be left out.
/// </summary>
public sealed class Policy
{
    public const int CurrentSchema = 1;

    /// <summary>Only additive changes happen within one schema.</summary>
    public int Schema { get; set; } = CurrentSchema;
    /// <summary>The agent never goes back to a lower revision.</summary>
    public long Revision { get; set; }
    /// <summary>The agent refuses a policy made for another PC.</summary>
    public string? DeviceId { get; set; }
    public DateTimeOffset? IssuedAt { get; set; }
    /// <summary>audit = only report what would be closed. enforce = close it. Missing means enforce (rules.json).</summary>
    public PolicyMode Mode { get; set; } = PolicyMode.Enforce;
    public ProgramSettings Programs { get; set; } = new();
    public WebSettings Web { get; set; } = new();
    public YouTubeSettings YouTube { get; set; } = new();
    /// <summary>Null = no downtime.</summary>
    public DowntimeSettings? Downtime { get; set; }
    public FamilySettings? Family { get; set; }
    /// <summary>Null = <see cref="LogSettings.Default"/>.</summary>
    public LogSettings? Logging { get; set; }
    /// <summary>
    /// The PC's Cloudflare Gateway address for category lookups. Null = no category filter. The categories are in <see cref="Web"/>.
    /// </summary>
    public CategoryFilter? Categories { get; set; }
    /// <summary>
    /// A parent turned KidsCtrl off on this PC. Null = on. While off, the PC applies <see cref="Lifted"/> instead, and
    /// goes back by itself at <see cref="TurnedOff.Until"/>.
    /// </summary>
    public TurnedOff? Off { get; set; }
    /// <summary>Null = no request. A request for a version that is not newer than the PC's is ignored.</summary>
    public ClientUpdate? Update { get; set; }
    /// <summary>Daily time limits by category, and the extra time parents gave. Null = none.</summary>
    public LimitSettings? Limits { get; set; }
    /// <summary>
    /// A parent saved an OpenRouter key: the PC shows the AI-Chat shortcut and pins it to the taskbar. Null = off.
    /// </summary>
    public bool? AiChat { get; set; }

    /// <summary>AI chatbot websites go to AI-Chat (with <see cref="AiChat"/> only). Null = off.</summary>
    public AiRedirect? AiRedirect { get; set; }

    /// <summary>
    /// The agent adds each program file's SHA-1 to its inventory, at the lowest priority. Set when AI categorizing is on
    /// and the server runs with --use-hash-to-enrich-pgrm-data true. Null = off.
    /// </summary>
    public bool? HashPrograms { get; set; }

    /// <summary>
    /// When a parent last asked KidsCtrl to install Firefox. The PC downloads Mozilla's installer and runs it silently,
    /// once per ask. Null = never asked.
    /// </summary>
    public DateTimeOffset? InstallFirefoxAt { get; set; }

    public bool IsOffAt(DateTimeOffset now) => Off?.InForceAt(now) == true;

    /// <summary>
    /// This policy with every restriction lifted, for while KidsCtrl is turned off. Recording (screen time, web activity,
    /// the debugging log) stays. A new kind of restriction must be lifted here too (PolicyTests.TurnedOffLiftsEveryRestriction).
    /// </summary>
    public Policy Lifted()
    {
        var p = KcJson.Deserialize<Policy>(KcJson.Serialize(this))!;
        p.Mode = PolicyMode.Audit;
        p.Programs.Utilities = new();
        p.Downtime = null;
        p.Limits = null;
        p.AiRedirect = null;
        p.Categories = null;
        p.Web.BlockedDomains = [];
        p.Web.BlockedCategories = [];
        p.Web.AllowedCategories = [];
        p.Web.AlwaysBlockedCategories = [];
        p.Web.DisableBrowserDoh = false;
        p.Web.DisablePrivateBrowsing = false;
        p.Web.DisableFirefoxSafeMode = false;
        var y = p.YouTube;
        (y.EnableYouTube, y.EnableYouTubeMusic, y.AllowYouTubeMusicVideos, y.BlockShorts) = (true, true, true, false);
        (y.ChannelMode, y.RestrictedMode) = ("off", RestrictedModes.Off);
        return p;
    }

    public static Policy Parse(string json)
    {
        Policy? parsed;
        try { parsed = KcJson.Deserialize<Policy>(json); }
        catch (JsonException ex) { throw new PolicyFormatException("Not a valid policy document: " + ex.Message); }
        return parsed ?? throw new PolicyFormatException("The policy document is empty.");
    }

    /// <summary>Reads a hand-written rules file and rejects anything this version can't evaluate.</summary>
    public static Policy LoadFile(string path)
    {
        if (!File.Exists(path)) throw new PolicyFormatException($"Rules file not found: {path}");
        var text = File.ReadAllText(path);
        Policy policy;
        try { policy = Parse(text); }
        catch (PolicyFormatException ex) { throw new PolicyFormatException($"Could not read {path}: {ex.Message}"); }
        // Unknown keys are ignored, so program settings at the top level would leave the file without rules. Name the mistake.
        if (MisplacedProgramKey(text) is { } key)
            throw new PolicyFormatException($"{path}: \"{key}\" belongs inside \"programs\", like this: " +
                "{ \"programs\": { \"defaultAction\": \"allow\", \"rules\": [ ... ] } }. See rules.sample.json.");
        foreach (var r in policy.Programs.Rules)
        {
            if (r.Type == RuleType.Unknown)
                throw new PolicyFormatException($"{path}: unknown program rule type. " +
                    "Valid types are: name, signer, issuer, package, path, conditions. (Hash rules were removed.)");
            if (r.Action == RuleAction.Unknown)
                throw new PolicyFormatException($"{path}: unknown rule action in [{r}]. Valid actions are: allow, block.");
            if (r.Type == RuleType.Conditions)
            {
                if (RuleCheck.Check(r).FirstOrDefault(i => i.Level == RuleIssue.Error) is { } issue)
                    throw new PolicyFormatException($"{path}: [{r}]: {issue.Message}");
            }
            else if (string.IsNullOrWhiteSpace(r.Value))
                throw new PolicyFormatException($"{path}: program rule of type '{KcJson.EnumName(r.Type)}' needs a value.");
        }
        return policy;
    }

    static string? MisplacedProgramKey(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            foreach (var p in doc.RootElement.EnumerateObject())
                if (p.Name.ToLowerInvariant() is "rules" or "defaultaction" or "users" or "allusers" or "utilities") return p.Name;
        }
        catch (JsonException) { }
        return null;
    }

    public string ToJson(bool indented = false) => KcJson.Serialize(this, indented);

    /// <summary>Rules this version can't evaluate (unknown type or action, or no value). The matcher skips them.</summary>
    [JsonIgnore]
    public IEnumerable<ProgramRule> UnsupportedRules => Programs.Rules.Where(r => !r.IsSupported);
}

public enum PolicyMode { Audit, Enforce }

public enum RuleAction { Block, Allow, Unknown = 99 }

public enum RuleType
{
    /// <summary>File name, for example "calc.exe". Also compared with the PE OriginalFileName.</summary>
    Name,
    /// <summary>
    /// The certificate that signed the file (embedded or catalog). Value is a name matched against CN or O
    /// ("Mozilla Corporation"), or fields that must all match ("O=Blizzard Entertainment, Inc., C=US").
    /// Only signatures that Windows verifies up to a trusted root count.
    /// </summary>
    Signer,
    /// <summary>
    /// The issuer of the signer's certificate, from the verified chain, for example
    /// "CN=Microsoft Windows Production PCA 2011, O=Microsoft Corporation". Same value forms as Signer.
    /// </summary>
    Issuer,
    /// <summary>Package Family Name, for example Microsoft.WindowsCalculator_8wekyb3d8bbwe.</summary>
    Package,
    /// <summary>Full path glob, for example C:\Games\*.</summary>
    Path,
    /// <summary>Several conditions that must all hold, in <see cref="ProgramRule.Conditions"/>.</summary>
    Conditions,
    /// <summary>A type from a newer server. It never matches and is reported to the server.</summary>
    Unknown = 99,
}

/// <summary>
/// Who created a rule. Safety: KidsCtrl's safety defaults. Installer: what an install that the parent allowed installed
/// (<see cref="ProgramRule.InstallId"/>).
/// </summary>
public enum RuleSource { Baseline, Scan, Parent, Request, Safety, Installer }

public sealed class ProgramRule
{
    /// <summary>Lets events, requests and the parent page refer to a rule.</summary>
    public string? Id { get; set; }
    public RuleAction Action { get; set; } = RuleAction.Block;
    public RuleType Type { get; set; }
    /// <summary>Empty for a <see cref="RuleType.Conditions"/> rule.</summary>
    public string Value { get; set; } = "";
    public RuleConditions? Conditions { get; set; }
    /// <summary>Shown to the parent.</summary>
    public string? Description { get; set; }
    public RuleSource Source { get; set; } = RuleSource.Parent;
    /// <summary>
    /// For an <see cref="RuleSource.Installer"/> rule: the agent's ID for the install, so that one install's rules are
    /// shown and replaced together.
    /// </summary>
    public string? InstallId { get; set; }
    /// <summary>
    /// An allow rule's "and any program it starts": allow the processes it starts too, up to
    /// <see cref="ProgramMatcher.MaxLevelsUp"/> levels down.
    /// </summary>
    public bool? AllowChildren { get; set; }

    [JsonIgnore]
    public bool AllowsChildren => AllowChildren == true && Action == RuleAction.Allow;

    /// <summary>
    /// A block rule's "Mute notifications": no card on the PC, but still logged. Null = the default: muted for the
    /// safety defaults only.
    /// </summary>
    public bool? Muted { get; set; }

    [JsonIgnore]
    public bool IsMuted => Action == RuleAction.Block && (Muted ?? Source == RuleSource.Safety);

    /// <summary>Old name for <see cref="Description"/>, still read.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Comment
    {
        get => null;
        set { if (Description is null) Description = value; }
    }

    [JsonIgnore]
    public bool IsSupported => Type != RuleType.Unknown && Action != RuleAction.Unknown &&
                               (Type == RuleType.Conditions ? Conditions is { HasAny: true, HasUnknown: false } && Conditions.Except is null or { Except: null, HasUnknown: false }
                                   : !string.IsNullOrWhiteSpace(Value));

    /// <summary>
    /// Rules on the program itself (name, path, package) beat rules on its publisher. A conditions rule is program-level
    /// when it has a path, name, package or parent-process condition.
    /// </summary>
    [JsonIgnore]
    public bool IsProgramLevel => Type is RuleType.Name or RuleType.Path or RuleType.Package ||
                                  Type == RuleType.Conditions && Conditions?.IsProgramLevel == true;

    /// <summary>The same for two rules that match the same thing (the action aside). A new rule replaces such a rule.</summary>
    [JsonIgnore]
    public string MatchKey => Type == RuleType.Conditions
        ? "conditions:" + KcJson.Serialize(Conditions?.Clean()).ToLowerInvariant()
        : KcJson.EnumName(Type) + ":" + Value.Trim().ToLowerInvariant();

    public override string ToString() => (Type == RuleType.Conditions
        ? $"{Action} {Conditions?.ToText()}"
        : $"{Action} {Type}={Regex.Replace(Value.Trim(), @"\s*\r?\n\s*", ", ")}") + (AllowsChildren ? " and what it starts" : "");
}

public sealed class ProgramSettings
{
    /// <summary>Local user names (offline rules.json) or SIDs (from the server).</summary>
    public List<string> Users { get; set; } = new();
    /// <summary>
    /// true = every signed-in account, administrators included. false = only Users, so an empty list means nobody (the
    /// server always sends false). Missing = true if Users is empty (rules.json).
    /// </summary>
    public bool? AllUsers { get; set; }
    /// <summary>
    /// For programs that no rule matches. "allow" (the default) makes the rules a blocklist. "block" makes them an
    /// allowlist. After the first scan every installed program has an allow rule, so "block" means "block new programs".
    /// </summary>
    public RuleAction DefaultAction { get; set; } = RuleAction.Allow;
    public List<ProgramRule> Rules { get; set; } = new();
    /// <summary>
    /// Built-in utilities (builtin-rules.json) by ID: true = blocked, before any rule. A utility that is not listed is
    /// not blocked.
    /// </summary>
    public Dictionary<string, bool>? Utilities { get; set; }

    [JsonIgnore]
    public bool AppliesToAllUsers => AllUsers ?? Users.Count == 0;
}

public sealed class WebSettings
{
    /// <summary>Blocked in every managed browser. "example.com" also covers its subdomains.</summary>
    public List<string> BlockedDomains { get; set; } = new();
    /// <summary>Exceptions that win over BlockedDomains, for example "music.youtube.com" while "youtube.com" is blocked.</summary>
    public List<string> AllowedDomains { get; set; } = new();
    /// <summary>Stops browsers from going around a system DNS filter.</summary>
    public bool DisableBrowserDoh { get; set; } = true;
    public bool DisablePrivateBrowsing { get; set; } = false;
    /// <summary>
    /// Firefox's DisableSafeMode policy. Troubleshoot Mode starts Firefox without extensions, so without the KidsCtrl
    /// website filter.
    /// </summary>
    public bool DisableFirefoxSafeMode { get; set; } = true;
    /// <summary>
    /// Cloudflare categories blocked while every website is allowed. A top-level category covers its subcategories.
    /// Kept while the filter blocks everything, for switching back.
    /// </summary>
    public List<int> BlockedCategories { get; set; } = new();
    /// <summary>Categories allowed while every website is blocked (<see cref="BlocksAll"/>).</summary>
    public List<int> AllowedCategories { get; set; } = new();
    /// <summary>
    /// Blocked in both modes ("Always blocked"). The default is <see cref="WebCategoryCatalog.AlwaysBlocked"/>.
    /// </summary>
    public List<int> AlwaysBlockedCategories { get; set; } = WebCategoryCatalog.BuiltIn.AlwaysBlocked.ToList();

    /// <summary>"Block all websites, except the ones I allow": "*" is on the blocked list.</summary>
    [JsonIgnore]
    public bool BlocksAll => BlockedDomains.Any(d => Norm(d) == "*");

    /// <summary>
    /// Other names a site's pages are served under, which a block of the site must cover too: YouTube's privacy-enhanced
    /// embeds (youtube-nocookie.com) play any video on any web page, so blocking youtube.com alone leaves them working.
    /// </summary>
    static readonly Dictionary<string, string[]> SameSite = new(StringComparer.OrdinalIgnoreCase)
    {
        ["youtube.com"] = ["youtube-nocookie.com"],
    };

    static string Norm(string d) => d.Trim().Trim('.').ToLowerInvariant();

    /// <summary>
    /// The exceptions: trimmed, lower case, no duplicates. With <paramref name="always"/>, the websites that always open
    /// are exceptions too.
    /// </summary>
    public List<string> EffectiveAllowed(IEnumerable<string>? always = null) =>
        AllowedDomains.Select(Norm).Where(d => d.Length > 0).Concat(always ?? []).Distinct().ToList();

    /// <summary>
    /// The parent's blocked list plus the other names of each blocked site (<see cref="SameSite"/>). A website that always
    /// opens, or a part of one, is never on it: Chromium lets the more specific entry win, so "login.microsoft.com" here
    /// would beat "microsoft.com" among the exceptions.
    /// </summary>
    public List<string> EffectiveBlocked(IReadOnlyCollection<string>? always = null)
    {
        var allowed = EffectiveAllowed();
        var blocked = BlockedDomains.Select(Norm).Where(d => d.Length > 0).ToList();
        foreach (var d in blocked.ToList())
            if (SameSite.TryGetValue(d, out var others))
                blocked.AddRange(others.Where(o => !allowed.Contains(o)));
        if (always != null) blocked.RemoveAll(d => always.Any(a => d == a || d.EndsWith("." + a, StringComparison.Ordinal)));
        return blocked.Distinct().ToList();
    }

    /// <summary>
    /// Allows a site unless a list already has a rule for it or a part of it. True when it was added.
    /// </summary>
    public bool AllowUnlisted(string site)
    {
        var d = Norm(site);
        bool Covers(string entry) { var e = Norm(entry); return e == d || e.EndsWith("." + d, StringComparison.Ordinal); }
        if (BlockedDomains.Any(Covers) || AllowedDomains.Any(Covers)) return false;
        AllowedDomains.Add(d);
        return true;
    }

    /// <summary>
    /// The lists for a browser's own website policy. The websites that always open are exceptions wherever something is
    /// blocked, but they alone are no reason to write a policy.
    /// </summary>
    public (List<string> Blocked, List<string> Allowed) BrowserLists(IReadOnlyCollection<string> always)
    {
        var blocked = EffectiveBlocked(always);
        return (blocked, blocked.Count > 0 ? EffectiveAllowed(always) : EffectiveAllowed());
    }
}

public sealed class YouTubeSettings
{
    /// <summary>
    /// Turning the extension on allows this site unless the website settings already have a rule for it. Otherwise
    /// "block all websites" or a blocked category would keep YouTube closed.
    /// </summary>
    public const string Site = "youtube.com";

    /// <summary>
    /// YouTube itself: www/m.youtube.com, youtu.be links and embedded players. YouTube Music has its own switch.
    /// </summary>
    public bool EnableYouTube { get; set; } = false;
    /// <summary>music.youtube.com.</summary>
    public bool EnableYouTubeMusic { get; set; } = true;
    /// <summary>
    /// Off: YouTube Music plays as sound only. The extension hides the picture, also in Firefox's picture-in-picture window.
    /// </summary>
    public bool AllowYouTubeMusicVideos { get; set; } = false;
    /// <summary>
    /// The opposite of <see cref="EnableYouTube"/>, kept for older agents and extensions and for old saved settings. It
    /// always agrees with EnableYouTube.
    /// </summary>
    public bool BlockMainSite { get => !EnableYouTube; set => EnableYouTube = !value; }
    /// <summary>off | allowlist | blocklist. Browsing is free. The channel decides whether a video can play.</summary>
    public string ChannelMode { get; set; } = "off";
    /// <summary>Channel IDs (UC...) and/or handles (@name).</summary>
    public List<string> Channels { get; set; } = new();
    /// <summary>Videos that can always play, for example approved by a parent.</summary>
    public List<string> AllowedVideos { get; set; } = new();
    public bool BlockShorts { get; set; } = false;
    /// <summary>
    /// off | moderate | strict. The extension adds the YouTube-Restrict header to every YouTube request, so YouTube's own
    /// menu cannot turn it off.
    /// </summary>
    public string RestrictedMode { get; set; } = RestrictedModes.Off;
    /// <summary>
    /// Firefox force-installs the KidsCtrl YouTube extension that comes with the agent (ExtensionSettings policy).
    /// </summary>
    public bool InstallExtension { get; set; }
    /// <summary>A signed .xpi on the PC that Firefox installs instead of the bundled one.</summary>
    public string? ExtensionXpiPath { get; set; }

    /// <summary>
    /// The extension's live settings. The websites that always open (<paramref name="always"/>) are among the allowed
    /// ones, which the extension opens before it looks at anything else.
    /// </summary>
    public ExtensionConfig ToExtensionConfig(WebSettings web, long revision, IReadOnlyCollection<string>? always = null) => new()
    {
        EnableYouTube = EnableYouTube, EnableYouTubeMusic = EnableYouTubeMusic, AllowYouTubeMusicVideos = AllowYouTubeMusicVideos, ChannelMode = ChannelMode, Channels = Channels.ToList(), AllowedVideos = AllowedVideos.ToList(),
        BlockShorts = BlockShorts, BlockedSites = web.EffectiveBlocked(always), AllowedSites = web.EffectiveAllowed(always), Revision = revision,
        RestrictedMode = RestrictedMode,
    };
}

/// <summary>YouTube's Restricted Mode levels, as the YouTube-Restrict header names them ("Moderate", "Strict").</summary>
public static class RestrictedModes
{
    public const string Off = "off";
    public const string Moderate = "moderate";
    public const string Strict = "strict";
}
