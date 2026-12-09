using System.Text.Json.Serialization;

namespace KidsCtrl.Shared;

/// <summary>A Cloudflare domain category (top-level or a subcategory).</summary>
public sealed class WebCategory
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    /// <summary>A Gateway security category (matched with dns.security_category), not a content category.</summary>
    public bool Security { get; set; }
    /// <summary>
    /// Cloudflare's class for the category on the account (free, premium, blocked, removalPending, noBlock). Null for the
    /// built-in copy.
    /// </summary>
    public string? Class { get; set; }
    public string? Description { get; set; }
    public List<WebCategory> Subcategories { get; set; } = new();
}

/// <summary>
/// Cloudflare's domain categories: the built-in copy (web-categories.json) or the account's list. The server turns a PC's
/// chosen categories into a Cloudflare Gateway rule (GatewaySync), and the PC asks that rule about each new site.
/// </summary>
public sealed class WebCategoryCatalog
{
    const string ResourceName = "KidsCtrl.Shared.web-categories.json";

    /// <summary>It and its subcategories are security categories.</summary>
    public const int SecurityThreatsId = 21;

    public List<WebCategory> Categories { get; set; } = new();
    /// <summary>Blocked by default in both filter modes. A top-level ID covers its subcategories.</summary>
    public List<int> AlwaysBlocked { get; set; } = new();

    /// <summary>The compiled-in copy of Cloudflare's published list.</summary>
    public static WebCategoryCatalog BuiltIn { get; } = Load();

    static WebCategoryCatalog Load()
    {
        using var stream = typeof(WebCategoryCatalog).Assembly.GetManifestResourceStream(ResourceName)
                           ?? throw new InvalidOperationException($"{ResourceName} is missing from {typeof(WebCategoryCatalog).Assembly.GetName().Name}.");
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    }

    /// <summary>Checks for unique IDs, names, and default categories that exist.</summary>
    public static WebCategoryCatalog Parse(string json)
    {
        var catalog = KcJson.Deserialize<WebCategoryCatalog>(json) ?? throw new FormatException("The category list is empty.");
        catalog.MarkSecurity();
        var ids = new HashSet<int>();
        foreach (var c in catalog.All())
        {
            if (c.Id <= 0 || !ids.Add(c.Id)) throw new FormatException($"Category without a unique id: {c.Id} ({c.Name}).");
            if (string.IsNullOrWhiteSpace(c.Name)) throw new FormatException($"Category {c.Id} has no name.");
        }
        if (catalog.AlwaysBlocked.FirstOrDefault(id => !ids.Contains(id)) is var missing and > 0)
            throw new FormatException($"Default category {missing} isn't in the list.");
        return catalog;
    }

    /// <summary>
    /// A catalog from an account's categories, with the built-in defaults it still has. Security categories are marked the
    /// way Gateway matches them, and the built-in description wins where there is one.
    /// </summary>
    public static WebCategoryCatalog FromAccount(List<WebCategory> categories)
    {
        var catalog = new WebCategoryCatalog { Categories = categories };
        foreach (var c in catalog.All())
            if (BuiltIn.Find(c.Id)?.Description is { Length: > 0 } description) c.Description = description;
        catalog.MarkSecurity();
        var ids = catalog.All().Select(c => c.Id).ToHashSet();
        catalog.AlwaysBlocked = BuiltIn.AlwaysBlocked.Where(ids.Contains).ToList();
        return catalog;
    }

    void MarkSecurity()
    {
        foreach (var c in Categories)
        {
            if (c.Id == SecurityThreatsId) c.Security = true;
            foreach (var s in c.Subcategories) s.Security |= c.Security;
        }
    }

    public IEnumerable<WebCategory> All() => Categories.SelectMany(c => c.Subcategories.Prepend(c));

    public WebCategory? Find(int id) => All().FirstOrDefault(c => c.Id == id);

    /// <summary>
    /// The IDs that Gateway is asked about for a choice of categories. "Security threats" is a group, so only its
    /// subcategories go. Unknown IDs are kept as content IDs, so that a new Cloudflare category still works.
    /// </summary>
    public (SortedSet<int> Content, SortedSet<int> Security) Expand(IEnumerable<int> chosen)
    {
        var content = new SortedSet<int>();
        var security = new SortedSet<int>();
        foreach (var id in chosen)
        {
            var top = Categories.FirstOrDefault(c => c.Id == id);
            if (top != null)
            {
                var target = top.Security ? security : content;
                if (!top.Security || top.Subcategories.Count == 0) target.Add(top.Id);
                foreach (var s in top.Subcategories) target.Add(s.Id);
            }
            else if (Find(id) is { } sub) (sub.Security ? security : content).Add(sub.Id);
            else content.Add(id);
        }
        return (content, security);
    }
}

/// <summary>
/// What a PC's category filter asks Cloudflare Gateway. Allow-all mode: block the always-blocked and blocked categories.
/// Block-all mode: block the always-blocked ones and everything not in an allowed category. The parent's own website
/// lists are checked on the PC first, so they win.
/// </summary>
public sealed record CategoryRuleSet(bool BlockAll, SortedSet<int> BlockedContent, SortedSet<int> BlockedSecurity, SortedSet<int> AllowedContent)
{
    /// <summary>Null when the categories would not change anything.</summary>
    public static CategoryRuleSet? For(WebSettings web, WebCategoryCatalog catalog)
    {
        bool blockAll = web.BlocksAll;
        var (blockedContent, blockedSecurity) = catalog.Expand(web.AlwaysBlockedCategories.Concat(blockAll ? [] : web.BlockedCategories));
        var (allowedContent, _) = catalog.Expand(blockAll ? web.AllowedCategories : []);
        // Allowed content categories do not override always-blocked ones (an Education site that is also Adult Themes).
        allowedContent.ExceptWith(blockedContent);
        if (blockAll ? allowedContent.Count == 0 : blockedContent.Count + blockedSecurity.Count == 0) return null;
        return new CategoryRuleSet(blockAll, blockedContent, blockedSecurity, allowedContent);
    }

    /// <summary>
    /// The Gateway DNS rule's traffic expression (wirefilter) for one DNS location. Gateway answers blocked queries with
    /// 0.0.0.0 (A) and :: (AAAA) while the rule's block page is off.
    /// </summary>
    public string Traffic(string locationId)
    {
        var parts = new List<string>();
        if (BlockedContent.Count > 0) parts.Add($"any(dns.content_category[*] in {{{string.Join(' ', BlockedContent)}}})");
        if (BlockedSecurity.Count > 0) parts.Add($"any(dns.security_category[*] in {{{string.Join(' ', BlockedSecurity)}}})");
        if (BlockAll) parts.Add($"not(any(dns.content_category[*] in {{{string.Join(' ', AllowedContent)}}}))");
        return $"dns.location in {{\"{locationId}\"}} and ({string.Join(" or ", parts)})";
    }
}

/// <summary>
/// The PC's own DNS-over-HTTPS address at Cloudflare Gateway, whose rule answers 0.0.0.0 for a blocked category. Set
/// once the PC's Gateway rule is in place. Null = no category filter.
/// </summary>
public sealed class CategoryFilter
{
    /// <summary>https://{location}.cloudflare-gateway.com/dns-query</summary>
    public string DohUrl { get; set; } = "";
    /// <summary>Changes with the rule, so the PC forgets answers it kept for an older version.</summary>
    public string Version { get; set; } = "";
    /// <summary>When Gateway got this version. Gateway takes a while to apply a change everywhere.</summary>
    public DateTimeOffset Since { get; set; }
    /// <summary>A site the PC cannot check is blocked in block-all mode and allowed in allow-all mode.</summary>
    public bool BlockAll { get; set; }

    /// <summary>Answers within this time after <see cref="Since"/> are not kept: the old rule can still answer.</summary>
    [JsonIgnore] public static readonly TimeSpan Settling = TimeSpan.FromMinutes(2);
    [JsonIgnore] public static readonly TimeSpan KeepAnswers = TimeSpan.FromHours(24);
}

/// <summary>
/// What the server knows about a website, for KidsCtrl's block page: its most specific Cloudflare categories and which
/// of them this PC blocks.
/// </summary>
public sealed class SiteInfo
{
    public string Host { get; set; } = "";
    /// <summary>known, looking (the server is finding out), none (no category, or a home-network name), off (Cloudflare is not set up).</summary>
    public string State { get; set; } = "";
    public List<SiteCategoryInfo> Categories { get; set; } = new();
    /// <summary>Block-all mode, and none of this site's categories is allowed.</summary>
    public bool NotAllowed { get; set; }
}

public sealed class SiteCategoryInfo
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string? Parent { get; set; }
    /// <summary>By its blocked or always-blocked categories.</summary>
    public bool Blocked { get; set; }
    public bool AlwaysBlocked { get; set; }
}
