using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace KidsCtrl.Shared;

/// <summary>
/// Reads the KidsCtrl extension's version from an .xpi and from a Firefox profile, so that the tray knows whether a
/// running Firefox needs a restart to install a new version.
/// </summary>
public static class FirefoxExtension
{
    /// <summary>The manifest's browser_specific_settings.gecko.id.</summary>
    public const string Id = "ytguard@kidsctrl.local";

    /// <summary>
    /// From the .xpi's manifest.json, which can have // comment lines. Nulls when missing. Throws when the file is not a
    /// zip with a readable manifest.
    /// </summary>
    public static (string? Id, string? Version) ReadXpi(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        using var stream = zip.GetEntry("manifest.json")?.Open();
        var manifest = stream is null ? null : JsonNode.Parse(stream, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
        return (Text(manifest?["browser_specific_settings"]?["gecko"]?["id"]), Text(manifest?["version"]));
    }

    /// <summary>Null when it is missing, unreadable or another add-on.</summary>
    public static string? XpiVersion(string path)
    {
        try { return ReadXpi(path) is (Id, { Length: > 0 } version) ? version : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or InvalidOperationException) { return null; }
    }

    /// <summary>
    /// The profiles in profiles.ini under <paramref name="firefoxDir"/> (%APPDATA%\Mozilla\Firefox, shared by every
    /// edition) and any under its Profiles folder.
    /// </summary>
    public static List<string> ProfileDirs(string firefoxDir)
    {
        var dirs = new List<string>();
        void Add(string dir)
        {
            dir = Path.GetFullPath(dir);
            if (Directory.Exists(dir) && !dirs.Contains(dir, StringComparer.OrdinalIgnoreCase)) dirs.Add(dir);
        }
        try
        {
            var ini = Path.Combine(firefoxDir, "profiles.ini");
            if (File.Exists(ini))
            {
                // [ProfileN] sections: Path=, and IsRelative=1 when it is under firefoxDir (written with '/').
                string? path = null;
                bool relative = false, profile = false;
                void Flush()
                {
                    if (profile && !string.IsNullOrWhiteSpace(path))
                        Add(relative ? Path.Combine(firefoxDir, path.Replace('/', Path.DirectorySeparatorChar)) : path);
                    path = null;
                    relative = false;
                }
                foreach (var raw in File.ReadLines(ini))
                {
                    var line = raw.Trim();
                    if (line.StartsWith('['))
                    {
                        Flush();
                        profile = line.StartsWith("[Profile", StringComparison.OrdinalIgnoreCase);
                    }
                    else if (line.StartsWith("Path=", StringComparison.OrdinalIgnoreCase)) path = line[5..].Trim();
                    else if (line.StartsWith("IsRelative=", StringComparison.OrdinalIgnoreCase)) relative = line[11..].Trim() == "1";
                }
                Flush();
            }
            var profiles = Path.Combine(firefoxDir, "Profiles");
            if (Directory.Exists(profiles))
                foreach (var dir in Directory.EnumerateDirectories(profiles)) Add(dir);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        return dirs;
    }

    /// <summary>
    /// From the profile's extensions.json, which Firefox rewrites within seconds of a change. Null when missing or unreadable.
    /// </summary>
    public static string? InstalledVersion(string profileDir)
    {
        try
        {
            using var file = File.OpenRead(Path.Combine(profileDir, "extensions.json"));
            if (JsonNode.Parse(file)?["addons"] is not JsonArray addons) return null;
            return addons.Where(a => Text(a?["id"]) == Id).Select(a => Text(a?["version"])).OfType<string>()
                .OrderByDescending(v => v, Comparer<string>.Create(CompareVersions)).FirstOrDefault();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { return null; }
    }

    /// <summary>
    /// Compares add-on versions as Firefox does (0.8.0 &lt; 0.8.1 &lt; 0.10.0, missing parts are 0). A part with letters
    /// after its number ("1b2") sorts by the number, then the rest as text.
    /// </summary>
    public static int CompareVersions(string a, string b)
    {
        var x = a.Split('.');
        var y = b.Split('.');
        for (int i = 0; i < Math.Max(x.Length, y.Length); i++)
        {
            var (n1, rest1) = Part(i < x.Length ? x[i] : "0");
            var (n2, rest2) = Part(i < y.Length ? y[i] : "0");
            if (n1 != n2) return n1.CompareTo(n2);
            // "1" is newer than "1b2" (a pre-release), as in Firefox.
            if (rest1 != rest2) return rest1.Length == 0 ? 1 : rest2.Length == 0 ? -1 : string.CompareOrdinal(rest1, rest2);
        }
        return 0;
    }

    static (long Number, string Suffix) Part(string s)
    {
        int digits = 0;
        while (digits < s.Length && char.IsAsciiDigit(s[digits])) digits++;
        long.TryParse(s.AsSpan(0, Math.Min(digits, 18)), out var n);
        return (n, s[digits..]);
    }

    static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
