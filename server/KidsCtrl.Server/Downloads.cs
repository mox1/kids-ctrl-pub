using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using KidsCtrl.Shared;

namespace KidsCtrl.Server;

/// <summary>
/// The client downloads at https://&lt;server&gt;/download, without sign-in, so a parent never signs in to the parent page
/// on a child's PC: KidsCtrl-Setup-&lt;version&gt;.exe and the Firefox extension. They come from the downloads folder next
/// to the server. A name without a version works too, and the newest build is offered. Nothing in them is secret, because
/// pairing still needs a code. The extension's update_url names this server's <see cref="UpdateManifestName"/>, so
/// Firefox installs a newer build from here by itself.
/// </summary>
public sealed class Downloads(ServerOptions options, ILogger<Downloads> log)
{
    /// <param name="Kind">setup or extension.</param>
    /// <param name="Signed">Mozilla signed the extension, so every Firefox installs it. An unsigned one needs Developer Edition.</param>
    public sealed record FileView(string Name, string Kind, string Title, string Description, long Size, string Sha256, bool Signed, string Url);

    /// <param name="Name">The stem, then an optional "-" and version (with "-hb" after it from the hosted build), then the suffix.</param>
    sealed record Known(Regex Name, string Kind, string Title, string Description, bool Signed, string ContentType);

    static Regex Named(string stem, string suffix) => new($@"^{Regex.Escape(stem)}(?:-(?<v>[0-9][0-9A-Za-z.]{{0,30}})(?:-hb)?)?{Regex.Escape(suffix)}$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // In order of preference: the signed extension wins over the unsigned one.
    static readonly Known[] Files =
    [
        new(Named("KidsCtrl-Setup", ".exe"), "setup", "KidsCtrl for the child's PC",
            "Run it on the child's PC as an administrator. " +
            "Have a pairing code from the parent page ready.", false, "application/vnd.microsoft.portable-executable"),
        new(Named("kidsctrl-ytguard", ".xpi"), "extension", "KidsCtrl YouTube extension for Firefox",
            "KidsCtrl installs it into Firefox for you. Download it only to install it by hand.", true, "application/x-xpinstall"),
        new(Named("kidsctrl-ytguard", "-unsigned.xpi"), "extension", "KidsCtrl YouTube extension for Firefox (unsigned)",
            "Not signed by Mozilla yet: only Firefox Developer Edition, Nightly or ESR with signature checks turned off accept it. " +
            "KidsCtrl installs it into Firefox by itself.", false, "application/x-xpinstall"),
    ];

    public string Folder => options.DownloadsDir ?? Path.Combine(AppContext.BaseDirectory, "downloads");

    static readonly Regex HostShape = new(@"^[A-Za-z0-9]([A-Za-z0-9.-]{0,251}[A-Za-z0-9])?$");

    /// <summary>
    /// For example "KidsCtrl-Setup-0.16.0 (server DESKTOP-ABC1234, port 9000).exe", with the address the child's PC just
    /// used (the Host header). The setup reads it from its own file name, because Windows does not mark files downloaded
    /// from the Local Intranet zone with their origin. Odd names (an IPv6 address...) get the plain name.
    /// </summary>
    public static string SetupFileName(string name, HostString host)
    {
        var h = host.Host;
        if (string.IsNullOrEmpty(h) || !HostShape.IsMatch(h)) return name;
        var stem = Path.GetFileNameWithoutExtension(name);
        return host.Port is { } port and not 443 ? $"{stem} (server {h}, port {port}).exe" : $"{stem} (server {h}).exe";
    }

    void Served(string name) => log.LogInformation("Download: {Name}", name);
    void UpdateChecked(string version) => log.LogDebug("Extension update check: offering {Version}", version);

    /// <summary>The extension's manifest.json names it as update_url.</summary>
    public const string UpdateManifestName = "kidsctrl-ytguard-updates.json";

    /// <summary>The add-on ID and version from the manifest inside the .xpi, and the SHA-256.</summary>
    public sealed record ExtensionBuild(string Id, string Version, string Sha256, string Path)
    {
        /// <summary>Names the version in the address, so that a cache cannot hand out an older build under it.</summary>
        public string VersionedName => $"kidsctrl-ytguard-{Version}.xpi";
    }

    static readonly Regex VersionShape = new(@"^[0-9][0-9a-z.]{0,30}$");
    readonly Dictionary<string, (DateTime Mtime, long Size, ExtensionBuild? Build)> _builds = new();

    /// <summary>
    /// The signed build when there is one. The manifest is read once per version of the file. Null when there is none or
    /// it cannot be read.
    /// </summary>
    public ExtensionBuild? Extension()
    {
        if (List().FirstOrDefault(f => f.Kind == "extension") is not { } offered) return null;
        var path = Path.Combine(Folder, offered.Name);
        var info = new FileInfo(path);
        lock (_builds)
        {
            if (_builds.TryGetValue(path, out var b) && b.Mtime == info.LastWriteTimeUtc && b.Size == info.Length) return b.Build;
            ExtensionBuild? build = null;
            try
            {
                var (id, version) = FirefoxExtension.ReadXpi(path);
                if (id is { Length: > 0 } && version != null && VersionShape.IsMatch(version))
                    build = new ExtensionBuild(id, version, offered.Sha256, path);
                else log.LogWarning("The extension {Name} has no add-on ID or version Firefox could update to", offered.Name);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or InvalidOperationException)
            {
                log.LogWarning("Could not read the extension {Name}'s manifest: {Error}", offered.Name, ex.Message);
            }
            _builds[path] = (info.LastWriteTimeUtc, info.Length, build);
            return build;
        }
    }

    /// <summary>
    /// Offers <paramref name="build"/> at its versioned address, with its hash. Firefox installs it when it is newer than
    /// the installed version, and only when Mozilla signed it.
    /// </summary>
    public static string UpdateManifest(ExtensionBuild build, string baseUrl) => new JsonObject
    {
        ["addons"] = new JsonObject
        {
            [build.Id] = new JsonObject
            {
                ["updates"] = new JsonArray(new JsonObject
                {
                    ["version"] = build.Version,
                    ["update_link"] = baseUrl.TrimEnd('/') + "/download/" + build.VersionedName,
                    ["update_hash"] = "sha256:" + build.Sha256,
                }),
            },
        },
    }.ToJsonString(new JsonSerializerOptions { WriteIndented = true });

    readonly Dictionary<string, (DateTime Mtime, long Size, string Sha)> _hashes = new();

    /// <summary>
    /// The newest build of each kind (by the version in its name, and one without counts as the oldest), and one extension,
    /// preferably the signed one.
    /// </summary>
    List<(Known Known, string Name)> Offered()
    {
        string[] names;
        try { names = Directory.GetFiles(Folder).Select(Path.GetFileName).OfType<string>().ToArray(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
        var offered = new List<(Known Known, string Name)>();
        foreach (var f in Files)
        {
            if (f.Kind == "extension" && offered.Any(x => x.Known.Kind == "extension")) continue;
            var newest = names.Select(n => f.Name.Match(n)).Where(m => m.Success)
                .OrderByDescending(m => Version.TryParse(m.Groups["v"].Value, out var v) ? v : new Version())
                .ThenBy(m => m.Value, StringComparer.Ordinal).FirstOrDefault();
            if (newest != null) offered.Add((f, newest.Value));
        }
        return offered;
    }

    /// <summary><see cref="Offered"/>, with each file's size and SHA-256.</summary>
    public List<FileView> List() => Offered().Select(o =>
    {
        var path = Path.Combine(Folder, o.Name);
        var info = new FileInfo(path);
        return new FileView(o.Name, o.Known.Kind, o.Known.Title, o.Known.Description, info.Length, Hash(path, info), o.Known.Signed, "/download/" + o.Name);
    }).ToList();

    /// <summary>Null when there is none or its name has no version.</summary>
    public ClientUpdate? Setup() =>
        List().FirstOrDefault(f => f.Kind == "setup") is { } f && Version.TryParse(Files[0].Name.Match(f.Name).Groups["v"].Value, out var v)
            ? new ClientUpdate { Version = v.ToString(), Url = f.Url, Sha256 = f.Sha256 } : null;

    /// <summary>Computed once per version of the file.</summary>
    string Hash(string path, FileInfo info)
    {
        lock (_hashes)
        {
            if (_hashes.TryGetValue(path, out var h) && h.Mtime == info.LastWriteTimeUtc && h.Size == info.Length) return h.Sha;
            using var s = File.OpenRead(path);
            var sha = Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();
            _hashes[path] = (info.LastWriteTimeUtc, info.Length, sha);
            return sha;
        }
    }

    public static void Map(WebApplication app)
    {
        // The page that lists them, also reachable as /download/.
        app.MapGet("/download", () => Results.Redirect("/download.html"));
        app.MapGet("/download/files", (Downloads d) => Results.Ok(new DownloadsView(ApiVersion.ProductVersion.ToString(), d.List())))
            .RequireRateLimiting("download");
        // The server's own certificate authority, to trust on a parent's computer or phone.
        app.MapGet("/download/kidsctrl-ca.crt", (ServerKeys keys) => keys.Ca is { } ca
            ? Results.File(ca.Der, "application/x-x509-ca-cert", "kidsctrl-ca.crt") : Results.NotFound()).RequireRateLimiting("download");
        // Firefox checks the extension's update_url about once a day from the child's PC, and installs a newer build from
        // the address it names. The address is the one Firefox asked at.
        app.MapGet("/download/" + UpdateManifestName, (HttpContext ctx, Downloads d) =>
        {
            if (d.Extension() is not { } build) return Results.NotFound();
            ctx.Response.Headers.CacheControl = "no-cache";
            d.UpdateChecked(build.Version);
            return Results.Text(UpdateManifest(build, $"{ctx.Request.Scheme}://{ctx.Request.Host}"), "application/json");
        }).RequireRateLimiting("download");
        app.MapGet("/download/{name}", (string name, HttpContext ctx, Downloads d) =>
        {
            // The extension at its versioned address (the update manifest's update_link).
            if (d.Extension() is { } build && name.Equals(build.VersionedName, StringComparison.OrdinalIgnoreCase))
            {
                d.Served(build.VersionedName);
                return Results.File(build.Path, "application/x-xpinstall", build.VersionedName, enableRangeProcessing: true);
            }
            // Only what the page lists, not an older build left in the folder.
            var (f, file) = d.Offered().FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (file is null || !File.Exists(Path.Combine(d.Folder, file))) return Results.NotFound();
            d.Served(file);
            var saveAs = f.Kind == "setup" ? SetupFileName(file, ctx.Request.Host) : file;
            return Results.File(Path.Combine(d.Folder, file), f.ContentType, saveAs, enableRangeProcessing: true);
        }).RequireRateLimiting("download");
    }
}

/// <summary>/download/files: what the download page lists.</summary>
sealed record DownloadsView(string ServerVersion, List<Downloads.FileView> Files);
