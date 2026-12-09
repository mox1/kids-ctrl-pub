using System.Text.Json;
using System.Text.Json.Nodes;
using KidsCtrl.Shared;
using Microsoft.Win32;

namespace KidsCtrl.Agent;

/// <summary>
/// Website blocking through each browser's enterprise policies (HKLM\SOFTWARE\Policies\...). The block is at navigation
/// level, so a page can still load resources from a blocked host. That keeps music.youtube.com working while youtube.com
/// is blocked.
/// </summary>
public static class BrowserPolicies
{
    public const string ExtensionId = FirefoxExtension.Id;

    sealed record Chromium(string Name, string KeyPath, string PrivateModeValue, string[] Extra);

    static readonly Chromium[] ChromiumBrowsers =
    {
        new("Chrome", @"SOFTWARE\Policies\Google\Chrome", "IncognitoModeAvailability", Array.Empty<string>()),
        new("Edge", @"SOFTWARE\Policies\Microsoft\Edge", "InPrivateModeAvailability", Array.Empty<string>()),
        new("Brave", @"SOFTWARE\Policies\BraveSoftware\Brave", "IncognitoModeAvailability", new[] { "TorDisabled" }),
    };

    const string FirefoxKey = @"SOFTWARE\Policies\Mozilla\Firefox";

    // Every value or subkey KidsCtrl can create, so that "remove" deletes only its own. ForceYouTubeRestrict is listed only
    // so that it gets deleted.
    static readonly string[] ChromiumValues = { "DnsOverHttpsMode", "ForceYouTubeRestrict", "IncognitoModeAvailability", "InPrivateModeAvailability", "TorDisabled",
                                                 "StartupBoostEnabled", "BackgroundModeEnabled" };
    static readonly string[] ChromiumSubkeys = { "URLBlocklist", "URLAllowlist" };
    static readonly string[] FirefoxValues = { "DisablePrivateBrowsing", "DisableSafeMode", "ExtensionSettings" };
    static readonly string[] FirefoxSubkeys = { "WebsiteFilter", "DNSOverHTTPS", @"3rdparty\Extensions\" + ExtensionId };

    static RegistryKey Hklm => RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);

    /// <summary>
    /// Writes only what is in use, so a PC where the parent set nothing shows no "managed by your organization" notice.
    /// Values KidsCtrl does not own are left alone. Needs administrator rights. <paramref name="always"/>: the websites
    /// that always open, exceptions in every browser that blocks anything. <paramref name="firefoxDefault"/>: the other
    /// browsers are blocked, so Firefox becomes the default browser (<see cref="DefaultBrowser"/>).
    /// </summary>
    public static void Apply(Policy cfg, IReadOnlyCollection<string> always, Action<string> log, bool firefoxDefault = false)
    {
        try { DefaultBrowser.Apply(firefoxDefault, log); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { log("Default browser: " + ex.Message); }
        // The rules close Edge, so stop the hidden Edge at sign-in that the guard would close.
        bool edgeBlocked = SafetyDefaults.BlocksEdge(cfg);
        var web = cfg.Web;
        var yt = cfg.YouTube;
        var (blocked, allowed) = web.BrowserLists(always);
        bool filtering = blocked.Count > 0 || allowed.Count > 0;
        bool chromiumInUse = filtering || web.DisableBrowserDoh || web.DisablePrivateBrowsing;
        // The YouTube switches do not count: they matter only where the extension is installed, which counts already.
        // Their defaults block, so they would write Firefox's policy on every PC.
        bool youTubeInUse = yt.ChannelMode is not ("off" or "") || yt.Channels.Count > 0 || yt.AllowedVideos.Count > 0 ||
                            yt.BlockShorts || yt.RestrictedMode is not (RestrictedModes.Off or "") || yt.InstallExtension ||
                            !string.IsNullOrWhiteSpace(yt.ExtensionXpiPath);
        bool aiRedirect = cfg.AiRedirect != null;
        bool firefoxInUse = filtering || web.DisableBrowserDoh || web.DisablePrivateBrowsing || web.DisableFirefoxSafeMode || youTubeInUse || aiRedirect;

        foreach (var b in ChromiumBrowsers)
        {
            bool edgeOff = edgeBlocked && b.Name == "Edge";
        // Nothing to write and no key yet: do not create one.
            using var key = chromiumInUse || edgeOff ? Hklm.CreateSubKey(b.KeyPath, true) : Hklm.OpenSubKey(b.KeyPath, true);
            if (key is null) continue;
            // Chromium format: "youtube.com" matches the host and all subdomains.
            WriteList(key, "URLBlocklist", blocked);
            WriteList(key, "URLAllowlist", allowed);
            SetOrDelete(key, "DnsOverHttpsMode", web.DisableBrowserDoh ? "off" : null);
            key.DeleteValue("ForceYouTubeRestrict", false);
            SetOrDelete(key, b.PrivateModeValue, web.DisablePrivateBrowsing ? 1 : null);
            // Brave's Tor windows would get around the website filter, so they are off while anything is filtered.
            foreach (var extra in b.Extra) SetOrDelete(key, extra, filtering || web.DisablePrivateBrowsing ? 1 : null);
            if (b.Name == "Edge")
            {
                SetOrDelete(key, "StartupBoostEnabled", edgeOff ? 0 : null);
                SetOrDelete(key, "BackgroundModeEnabled", edgeOff ? 0 : null);
            }
            log($"{b.Name,-7} HKLM\\{b.KeyPath}: {blocked.Count} blocked, {allowed.Count} allowed, DoH {(web.DisableBrowserDoh ? "off" : "unchanged")}" +
                (edgeOff ? ", startup boost and background mode off (Edge is blocked)" : ""));
        }

        using (var ff = firefoxInUse ? Hklm.CreateSubKey(FirefoxKey, true) : Hklm.OpenSubKey(FirefoxKey, true))
        {
            if (ff != null)
            {
                // The KidsCtrl extension filters live, but Firefox reads its WebsiteFilter only at start, so an open Firefox
                // would keep blocking what KidsCtrl unblocked. So it is written only for a Firefox without the extension.
                // It takes WebExtension match patterns for the domain and its subdomains.
                bool extension = ExtensionWanted(yt);
                ff.DeleteSubKeyTree("WebsiteFilter", false);
                if (!extension && (blocked.Count > 0 || allowed.Count > 0))
                {
                    using var wf = ff.CreateSubKey("WebsiteFilter", true);
                    WriteList(wf, "Block", blocked.SelectMany(FirefoxPatterns).ToList());
                    WriteList(wf, "Exceptions", allowed.SelectMany(FirefoxPatterns).ToList());
                }
                if (extension && filtering) log("Firefox: websites are filtered by the KidsCtrl extension");

                ff.DeleteSubKeyTree("DNSOverHTTPS", false);
                if (web.DisableBrowserDoh)
                {
                    using var doh = ff.CreateSubKey("DNSOverHTTPS", true);
                    doh.SetValue("Enabled", 0, RegistryValueKind.DWord);
                    doh.SetValue("Locked", 1, RegistryValueKind.DWord);
                }

                SetOrDelete(ff, "DisablePrivateBrowsing", web.DisablePrivateBrowsing ? 1 : null);
                // In HKLM it counts as Group Policy, which Firefox needs to ignore the Shift key at start too.
                SetOrDelete(ff, "DisableSafeMode", web.DisableFirefoxSafeMode ? 1 : null);
                // AI chatbots go to AI-Chat, so Firefox's own AI chatbot sidebar (Firefox 144+) is off too.
                using (var ai = aiRedirect ? ff.CreateSubKey("GenerativeAI", true) : ff.OpenSubKey("GenerativeAI", true))
                    if (ai != null) SetOrDelete(ai, "Chatbot", aiRedirect ? 0 : null);
                if (!aiRedirect && ff.OpenSubKey("GenerativeAI") is { } left)
                    using (left) if (left.ValueCount == 0 && left.SubKeyCount == 0) ff.DeleteSubKey("GenerativeAI", false);

                // The extension reads these via browser.storage.managed when Firefox starts and whenever the service cannot
                // be reached. Its live settings come from the service.
                ff.DeleteSubKeyTree(@"3rdparty\Extensions\" + ExtensionId, false);
                if (youTubeInUse)
                {
                    using var ext = ff.CreateSubKey(@"3rdparty\Extensions\" + ExtensionId, true);
                    ext.SetValue("config", JsonSerializer.Serialize(new
                    {
                        enableYouTube = yt.EnableYouTube,
                        enableYouTubeMusic = yt.EnableYouTubeMusic,
                        allowYouTubeMusicVideos = yt.AllowYouTubeMusicVideos,
                        blockMainSite = yt.BlockMainSite,   // extension 0.8 and older
                        channelMode = yt.ChannelMode,
                        channels = yt.Channels,
                        allowedVideos = yt.AllowedVideos,
                        blockShorts = yt.BlockShorts,
                        restrictedMode = yt.RestrictedMode,
                        blockedSites = web.EffectiveBlocked(always),
                        allowedSites = web.EffectiveAllowed(always),
                    }), RegistryValueKind.String);
                }

                // Force-install the bundled .xpi when the parent chose it, or a supplied one. Release Firefox installs only
                // Mozilla-signed builds.
                string? installUrl = null;
                if (ForcedXpi(yt) is { } full)
                {
                    installUrl = new Uri(full).AbsoluteUri; // file:///C:/...
                    log($"Force-installing the YouTube extension from {installUrl}{(File.Exists(full) ? "" : " (the file doesn't exist yet)")}");
                }
                SetExtensionSettings(ff, installUrl, log);
                log($"Firefox HKLM\\{FirefoxKey}: {blocked.Count} blocked, {allowed.Count} allowed, DoH {(web.DisableBrowserDoh ? "disabled+locked" : "unchanged")}, YouTube extension settings {(youTubeInUse ? "written" : "none")}");
            }
        }
        log("Restart each browser for changes to take effect; check chrome://policy, edge://policy, brave://policy and about:policies.");
    }

    public static void Remove(Action<string> log)
    {
        DefaultBrowser.Apply(false, log);
        foreach (var b in ChromiumBrowsers)
        {
            using (var key = Hklm.OpenSubKey(b.KeyPath, true))
            {
                if (key == null) continue;
                foreach (var v in ChromiumValues) key.DeleteValue(v, false);
                foreach (var k in ChromiumSubkeys) key.DeleteSubKeyTree(k, false);
            }
            DeleteIfEmpty(b.KeyPath);
            log($"{b.Name}: removed policies");
        }
        using (var ff = Hklm.OpenSubKey(FirefoxKey, true))
        {
            if (ff != null)
            {
                foreach (var v in FirefoxValues.Where(v => v != "ExtensionSettings")) ff.DeleteValue(v, false);
                foreach (var k in FirefoxSubkeys) ff.DeleteSubKeyTree(k, false);
                SetExtensionSettings(ff, null, log);
                log("Firefox: removed policies");
            }
        }
        DeleteIfEmpty(FirefoxKey + @"\3rdparty\Extensions");
        DeleteIfEmpty(FirefoxKey + @"\3rdparty");
        DeleteIfEmpty(FirefoxKey);
        log("Restart the browsers for the change to take effect.");
    }

    static void SetOrDelete(RegistryKey key, string name, object? value)
    {
        if (value is null) key.DeleteValue(name, false);
        else key.SetValue(name, value, value is int ? RegistryValueKind.DWord : RegistryValueKind.String);
    }

    /// <summary>
    /// One JSON value for every extension: only KidsCtrl's own entry is added (<paramref name="installUrl"/> set) or
    /// removed (null). Other entries are kept.
    /// </summary>
    static void SetExtensionSettings(RegistryKey ff, string? installUrl, Action<string> log)
    {
        JsonObject? settings;
        try { settings = ff.GetValue("ExtensionSettings") is string json ? JsonNode.Parse(json) as JsonObject : new JsonObject(); }
        catch (JsonException) { settings = null; }
        if (settings is null)
        {
            if (installUrl is null) return; // unreadable, and nothing of ours to put in: leave it alone
            log("The existing Firefox ExtensionSettings policy couldn't be read and was replaced.");
            settings = new JsonObject();
        }
        if (installUrl is null)
        {
            if (!settings.Remove(ExtensionId)) return;
        }
        else
        {
            settings[ExtensionId] = new JsonObject
            {
                ["installation_mode"] = "force_installed",
                ["install_url"] = installUrl,
                ["private_browsing"] = true,
            };
        }
        if (settings.Count == 0) ff.DeleteValue("ExtensionSettings", false);
        else ff.SetValue("ExtensionSettings", settings.ToJsonString(), RegistryValueKind.String);
    }

    /// <summary>Only when it has no values and no subkeys.</summary>
    static void DeleteIfEmpty(string path)
    {
        try
        {
            using (var key = Hklm.OpenSubKey(path))
                if (key is null || key.ValueCount > 0 || key.SubKeyCount > 0) return;
            Hklm.DeleteSubKey(path, false);
        }
        catch { /* not ours to worry about */ }
    }

    public static void Show()
    {
        Util.Head("Current browser policies (HKLM)");
        foreach (var path in ChromiumBrowsers.Select(b => b.KeyPath).Append(FirefoxKey))
        {
            using var key = Hklm.OpenSubKey(path);
            Console.WriteLine($"\nHKLM\\{path}{(key == null ? "  (not present)" : "")}");
            if (key != null) Dump(key, "  ");
        }
    }

    static void Dump(RegistryKey key, string indent)
    {
        foreach (var name in key.GetValueNames())
            Console.WriteLine($"{indent}{(name.Length == 0 ? "(default)" : name)} = {key.GetValue(name)}");
        foreach (var sub in key.GetSubKeyNames())
        {
            using var sk = key.OpenSubKey(sub);
            if (sk == null) continue;
            Console.WriteLine($"{indent}[{sub}]");
            Dump(sk, indent + "  ");
        }
    }

    /// <summary>The parent chose it, or a signed .xpi is given.</summary>
    static bool ExtensionWanted(YouTubeSettings yt) => yt.InstallExtension || !string.IsNullOrWhiteSpace(yt.ExtensionXpiPath);

    /// <summary>
    /// Full path, or null when Firefox gets none. Firefox reads install_url at every start and installs a newer version.
    /// It never downgrades.
    /// </summary>
    public static string? ForcedXpi(YouTubeSettings yt)
    {
        var xpi = !string.IsNullOrWhiteSpace(yt.ExtensionXpiPath) ? yt.ExtensionXpiPath : yt.InstallExtension ? BundledXpi() : null;
        return xpi is null ? null : Path.GetFullPath(xpi);
    }

    /// <summary>
    /// For a domain and its subdomains. "*" is every website. An address has no subdomains, and an IPv6 address gets no
    /// pattern at all.
    /// </summary>
    static string[] FirefoxPatterns(string domain) =>
        domain == "*" ? ["<all_urls>"]
        : domain.Contains(':') ? []
        : System.Net.IPAddress.TryParse(domain, out _) ? [$"*://{domain}/*"]
        : [$"*://{domain}/*", $"*://*.{domain}/*"];

    /// <summary>The Mozilla-signed build when there is one, else the unsigned build.</summary>
    static string BundledXpi()
    {
        var dir = Service.ServiceControl.InstallDir;
        var signed = Path.Combine(dir, "ytguard.xpi");
        return File.Exists(signed) ? signed : Path.Combine(dir, "ytguard-unsigned.xpi");
    }

    /// <summary>A subkey with values "1", "2"...</summary>
    static void WriteList(RegistryKey parent, string name, List<string> items)
    {
        parent.DeleteSubKeyTree(name, false);
        if (items.Count == 0) return;
        using var k = parent.CreateSubKey(name, true);
        for (int i = 0; i < items.Count; i++) k.SetValue((i + 1).ToString(), items[i], RegistryValueKind.String);
    }
}
