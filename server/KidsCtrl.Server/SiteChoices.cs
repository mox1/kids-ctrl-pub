using KidsCtrl.Server.Storage;
using KidsCtrl.Shared;

namespace KidsCtrl.Server;

/// <summary>
/// What a parent can do about one website from the Web activity tab: allow or block the site, or its category, on that PC.
/// Each choice is a change to the PC's Websites settings. A choice is offered only when it really works: each is tried on
/// a copy of the settings with <see cref="SiteClassifier.StatusNow"/> first. Category choices need Cloudflare and the
/// site's categories.
/// </summary>
public static class SiteChoices
{
    sealed record Option(SiteChoiceView Choice, DevicePatch Patch);

    /// <summary>The site's status now, the choices, and a note on what no choice here can change.</summary>
    public static SiteChoicesView For(DeviceRow dev, string host, bool filterOn, bool cloudflareOn, List<int>? ids, WebCategoryCatalog catalog)
    {
        var (now, options, note) = Options(dev, host, filterOn, cloudflareOn, ids, catalog);
        return new SiteChoicesView(host, now.Blocked switch { true => "blocked", false => "allowed", null => "unknown" }, now.Why,
            options.Select(o => o.Choice).ToList(), note);
    }

    /// <summary>Null when the choice is not offered (any more).</summary>
    public static DevicePatch? Patch(DeviceRow dev, string host, string choice, bool filterOn, bool cloudflareOn, List<int>? ids, WebCategoryCatalog catalog) =>
        Options(dev, host, filterOn, cloudflareOn, ids, catalog).Options.FirstOrDefault(o => o.Choice.Id == choice)?.Patch;

    static (SiteStatus Now, List<Option> Options, string? Note) Options(DeviceRow dev, string host, bool filterOn, bool cloudflareOn, List<int>? ids,
        WebCategoryCatalog catalog)
    {
        var now = SiteClassifier.StatusNow(dev, host, filterOn, ids, catalog);
        var web = dev.Web;
        bool blockAll = web.BlocksAll;
        var options = new List<Option>();
        string? note = null;
        // The lists' names on the Websites tab, in this filter mode.
        string allowedList = blockAll ? "the allowed websites" : "the exceptions that are always allowed";
        string blockedList = blockAll ? "the exceptions that are always blocked" : "the blocked websites";
        const string Later = " Cloudflare takes a few minutes to apply it.";

        bool Covers(string d) => host == d || host.EndsWith("." + d, StringComparison.Ordinal) || "www." + host == d;
        bool Exact(string d) => host == d || "www." + host == d;
        static string Norm(string d) => d.Trim().Trim('.').ToLowerInvariant();
        WebSettings Changed(Action<WebSettings> change)
        {
            var copy = KcJson.Deserialize<WebSettings>(KcJson.Serialize(web))!;
            change(copy);
            return copy;
        }
        YouTubeSettings YouTubeChanged(Action<YouTubeSettings> change)
        {
            var copy = KcJson.Deserialize<YouTubeSettings>(KcJson.Serialize(dev.YouTube))!;
            change(copy);
            return copy;
        }
        // With Cloudflare set up, try with the categories on, because the PC's rule follows a category change.
        SiteStatus After(WebSettings? w, YouTubeSettings? yt = null) =>
            SiteClassifier.StatusNow(new DeviceRow { Web = w ?? web, YouTube = yt ?? dev.YouTube, Status = dev.Status }, host, filterOn || cloudflareOn, ids, catalog);
        void Offer(string id, bool block, string label, string detail, WebSettings? w, YouTubeSettings? yt = null)
        {
            if (After(w, yt).Blocked == block)
                options.Add(new(new SiteChoiceView(id, block ? "block" : "allow", label, detail), new DevicePatch { Web = w, YouTube = yt }));
        }

        // Not an IPv6 address or a name with a port.
        bool listable = host.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-');
        // A website that always opens: nothing on the Websites tab blocks it, so no choice is offered.
        if (now.Why == SiteClassifier.AlwaysAllowedWhy)
            return (now, options, "KidsCtrl always allows this website.");
        var named = ids is { Count: > 0 } && cloudflareOn ? SiteClassifier.MostSpecific(catalog, ids) : [];
        bool Matches(int entry) => ids != null && catalog.Expand([entry]) is var (content, security) && ids.Any(i => content.Contains(i) || security.Contains(i));
        string Name(int id) => catalog.Find(id)?.Name ?? "Category " + id;

        if (now.Blocked != false)
        {
            if (listable)
            {
                // Just the site: off the blocked list when it is there by name, else on the allowed list too, which wins over
                // everything but the YouTube switches.
                var unlisted = Changed(w => w.BlockedDomains.RemoveAll(d => Exact(Norm(d))));
                bool wasListed = unlisted.BlockedDomains.Count != web.BlockedDomains.Count;
                if (wasListed && After(unlisted).Blocked == false) Offer("allow-site", false, $"Allow {host}", $"Takes it off {blockedList}.", unlisted);
                else Offer("allow-site", false, $"Allow just {host}", $"Adds it to {allowedList}" + (wasListed ? $" and takes it off {blockedList}." : "."),
                    Changed(w => { w.BlockedDomains.RemoveAll(d => Exact(Norm(d))); w.AllowedDomains.Add(host); }));
            }
            if (!blockAll)
                foreach (var entry in web.BlockedCategories.Distinct().Where(Matches))
                    Offer("unblock-category:" + entry, false, $"Stop blocking {Name(entry)}",
                        (catalog.Find(entry)?.Subcategories.Count > 0 ? $"Every kind of website in {Name(entry)} opens again." : $"{Name(entry)} websites open again.") + Later,
                        Changed(w => w.BlockedCategories.RemoveAll(x => x == entry)));
            else
                foreach (var (c, parent) in named)
                    Offer("allow-category:" + c.Id, false, $"Allow {c.Name} websites",
                        $"Adds {c.Name}{(parent is null ? "" : " (in " + parent.Name + ")")} to the allowed categories." + Later,
                        Changed(w => w.AllowedCategories.Add(c.Id)));
            foreach (var d in web.BlockedDomains.Select(Norm).Where(d => d != "*" && Covers(d) && !Exact(d)).Distinct())
                Offer("unblock-site:" + d, false, $"Take {d} off {blockedList}", $"Also opens every other site under {d}.",
                    Changed(w => w.BlockedDomains.RemoveAll(x => Norm(x) == d)));
            if (!dev.YouTube.EnableYouTube && SiteClassifier.YouTubeHosts.Contains(host))
                Offer("allow-youtube", false, "Turn on YouTube", "Ticks “Enable YouTube” under YouTube on the Websites tab.", null,
                    YouTubeChanged(y => y.EnableYouTube = true));
            if (!dev.YouTube.EnableYouTubeMusic && host == SiteClassifier.YouTubeMusicHost)
                Offer("allow-youtube-music", false, "Turn on YouTube Music", "Ticks “Enable YouTube Music” under YouTube on the Websites tab.", null,
                    YouTubeChanged(y => y.EnableYouTubeMusic = true));
            // No choice here takes a category out of "Always blocked".
            if (ids != null && cloudflareOn)
            {
                var (alwaysContent, alwaysSecurity) = catalog.Expand(web.AlwaysBlockedCategories);
                var always = named.Where(x => alwaysContent.Contains(x.Category.Id) || alwaysSecurity.Contains(x.Category.Id)
                    || x.Parent is { } p && (alwaysContent.Contains(p.Id) || alwaysSecurity.Contains(p.Id))).Select(x => x.Category.Name).ToList();
                if (always.Count > 0)
                    note = $"{string.Join(", ", always)} {(always.Count == 1 ? "is" : "are")} always blocked on this PC. Allowing just this site opens it anyway.";
            }
        }
        if (now.Blocked != true)
        {
            // YouTube and YouTube Music have their own switches. Blocking the site by name would also block YouTube Music.
            int before = options.Count;
            if (dev.YouTube.EnableYouTube && SiteClassifier.YouTubeHosts.Contains(host))
                Offer("block-youtube", true, "Turn off YouTube", "Unticks “Enable YouTube” under YouTube on the Websites tab. YouTube Music stays as it is.", null,
                    YouTubeChanged(y => y.EnableYouTube = false));
            if (dev.YouTube.EnableYouTubeMusic && host == SiteClassifier.YouTubeMusicHost)
                Offer("block-youtube-music", true, "Turn off YouTube Music", "Unticks “Enable YouTube Music” under YouTube on the Websites tab.", null,
                    YouTubeChanged(y => y.EnableYouTubeMusic = false));
            if (listable && options.Count == before)
            {
                var unallowed = Changed(w => w.AllowedDomains.RemoveAll(d => Exact(Norm(d))));
                bool wasAllowed = unallowed.AllowedDomains.Count != web.AllowedDomains.Count;
                if (wasAllowed && After(unallowed).Blocked == true) Offer("block-site", true, $"Block {host}", $"Takes it off {allowedList}.", unallowed);
                else Offer("block-site", true, $"Block just {host}", $"Adds it to {blockedList}" + (wasAllowed ? $" and takes it off {allowedList}." : "."),
                    Changed(w => { w.AllowedDomains.RemoveAll(d => Exact(Norm(d))); w.BlockedDomains.Add(host); }));
            }
            if (!blockAll)
                foreach (var (c, parent) in named)
                    Offer("block-category:" + c.Id, true, $"Block {c.Name} websites",
                        $"Adds {c.Name}{(parent is null ? "" : " (in " + parent.Name + ")")} to the blocked categories." + Later,
                        Changed(w => w.BlockedCategories.Add(c.Id)));
            else
                foreach (var entry in web.AllowedCategories.Distinct().Where(Matches))
                    Offer("unallow-category:" + entry, true, $"Stop allowing {Name(entry)}",
                        (catalog.Find(entry)?.Subcategories.Count > 0 ? $"Every kind of website in {Name(entry)} is blocked again." : $"{Name(entry)} websites are blocked again.") + Later,
                        Changed(w => w.AllowedCategories.RemoveAll(x => x == entry)));
            // Allowed because a site above it is allowed (google.com for docs.google.com): only removing that blocks it.
            foreach (var d in web.AllowedDomains.Select(Norm).Where(d => Covers(d) && !Exact(d)).Distinct())
                Offer("unallow-site:" + d, true, $"Take {d} off {allowedList}", $"Also affects every other site under {d}.",
                    Changed(w => w.AllowedDomains.RemoveAll(x => Norm(x) == d)));
        }
        return (now, options, note);
    }
}
