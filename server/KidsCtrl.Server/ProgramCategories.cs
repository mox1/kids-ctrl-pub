using KidsCtrl.Server.Storage;
using KidsCtrl.Shared;

namespace KidsCtrl.Server;

/// <summary>
/// A kind of Windows software for <see cref="AppCategorizer"/>. <see cref="Key"/> is the decision model's answer.
/// <see cref="Id"/> is what KidsCtrl stores.
/// </summary>
public sealed record ProgramCategory(int Id, string Key, string Name, string Covers, string Examples);

/// <summary>
/// The kinds of Windows software (program-cats.md): eleven for time limits, and Built-in (what Windows needs), which never
/// gets a time limit.
/// </summary>
public static class ProgramCategories
{
    public const int Other = 11, BuiltIn = 12;

    public static readonly IReadOnlyList<ProgramCategory> All =
    [
        new(1, "games", "Games & Game Platforms",
            "Installed games, game launchers and stores, emulators, and gaming add-ons such as mod managers and overlays.",
            "Steam, Epic Games, Battle.net, Minecraft, Roblox, Xbox app, emulators"),
        new(2, "web_browsers", "Web Browsers",
            "Any app whose main job is browsing the web. Kept separate because a browser can reach almost anything: video, games, social media, shopping.",
            "Chrome, Edge, Firefox, Opera GX, Brave"),
        new(3, "communication_social", "Communication & Social",
            "Chat, voice and video calls, email, and desktop apps for social networks.",
            "Discord, Teams, Zoom, Slack, WhatsApp, Telegram, Outlook, Thunderbird"),
        new(4, "media_entertainment", "Media & Entertainment",
            "Watching, listening and reading for fun: streaming apps, media players, music, e-readers, podcasts.",
            "Spotify, Netflix app, VLC, Plex, iTunes, Kindle, Twitch"),
        new(5, "productivity_office", "Productivity & Office",
            "Documents, spreadsheets, presentations, PDFs, notes, calendars, task managers, and work or business apps.",
            "Microsoft 365, LibreOffice, Adobe Acrobat, OneNote, Notion, QuickBooks"),
        new(6, "education_reference", "Education & Reference",
            "Learning apps, school software, typing tutors, dictionaries, maps, and math or science tools.",
            "Duolingo, GeoGebra, Anki, Typing.com, Google Earth"),
        new(7, "creative_design", "Creative & Design",
            "Making or editing images, video, audio, 3D models, music, and streams.",
            "Photoshop, GIMP, Blender, Premiere, DaVinci Resolve, Audacity, OBS, FL Studio, CAD tools"),
        new(8, "development_scripting", "Development & Scripting",
            "Code editors, compilers, scripting runtimes, terminals, and virtual machines. High-risk: these can run any code, including code that gets around restrictions.",
            "VS Code, Visual Studio, Python, Node.js, Git, PowerShell, WSL, VirtualBox"),
        new(9, "network_remote_file_sharing", "Network, Remote Access & File Sharing",
            "VPNs, proxies, Tor, remote desktop tools, and torrent or P2P clients. High-risk: these can get around web filters or let someone else control the PC.",
            "NordVPN, Tor Browser, AnyDesk, TeamViewer, qBittorrent"),
        new(10, "system_security_utilities", "System, Security & Utilities",
            "Windows components, drivers, hardware tools, antivirus, backup, file managers, archivers, updaters, and admin tools.",
            "7-Zip, Logitech G Hub, NVIDIA app"),
        new(Other, "other", "Other / Uncategorized",
            "Anything not yet classified: specialized line-of-business apps, rare tools, unknown programs.",
            "(fallback)"),
        new(BuiltIn, "built_in", "Built-in",
            "Things required for Windows to function properly.",
            "Explorer, Settings, Task Manager, Registry Editor, Defender"),
    ];

    public static ProgramCategory? Get(int? id) => All.FirstOrDefault(c => c.Id == id);

    /// <summary>The time limits new PCs start with, and the shared ones for synced settings.</summary>
    public const string DefaultLimitsSetting = "default_limits";

    /// <summary>
    /// On a new server (no parent account yet), the eleven categories become empty time limits for every PC paired later
    /// and for the shared settings. Done once.
    /// </summary>
    public static void SeedDefaultLimits(Store store)
    {
        if (store.CountParents() > 0 || store.GetSetting(DefaultLimitsSetting) != null) return;
        var limits = new LimitSettings
        {
            Categories = All.Where(c => c.Id != BuiltIn)
                .Select(c => new LimitCategory { Id = "lc_" + Guid.NewGuid().ToString("N")[..12], Name = c.Name }).ToList(),
        };
        var json = KcJson.Serialize(limits);
        if (store.GetSetting(Store.SharedLimitsSetting) is null) store.SetSetting(Store.SharedLimitsSetting, json);
        store.SetSetting(DefaultLimitsSetting, json);
    }
}
