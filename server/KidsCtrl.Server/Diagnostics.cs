using System.Collections.Concurrent;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using KidsCtrl.Server.Storage;
using KidsCtrl.Shared;

namespace KidsCtrl.Server;

/// <summary>
/// Help › Report a problem: the parent's words and a zip of the logs (the server's own, each PC's debugging log, and the
/// log files of each PC that is online) go to <see cref="Endpoint"/>, a Cloudflare Worker (diag-worker/) that emails
/// them on. Only with --diag-api-key (KIDSCTRL_DIAG_API_KEY), which the Worker checks: without it the Help page points
/// to GitHub's issues instead.
/// </summary>
public sealed class Diagnostics(ServerOptions options, Store store, RecentLog recentLog, AgentHub hub)
{
    /// <summary>The first agent that sends its log files when asked (<see cref="WsMessage.SendLogFiles"/>).</summary>
    public static readonly Version LogFilesAgentVersion = new(0, 35, 6);
    /// <summary>How long a package waits for the PCs' log files.</summary>
    public static readonly TimeSpan LogFilesWait = TimeSpan.FromSeconds(20);
    /// <summary>Only while a package waits for that PC: a PC cannot send files at other times.</summary>
    readonly ConcurrentDictionary<string, TaskCompletionSource<byte[]>> _waiting = new();
    public static readonly Uri Endpoint = new("https://diag.kidsctrl.com/");
    public const int MaxDescription = 20_000;
    /// <summary>A random ID for this server, made at the first report. The Worker allows one report per 4 hours per ID and per address.</summary>
    public const string InstallationSetting = "installation_id";
    static readonly Regex Unsafe = new("[^A-Za-z0-9_-]+", RegexOptions.CultureInvariant);

    readonly HttpClient _http = new(options.DiagHandler ?? new SocketsHttpHandler(), disposeHandler: options.DiagHandler is null)
    {
        Timeout = TimeSpan.FromSeconds(60),
    };

    public bool On => !string.IsNullOrWhiteSpace(options.DiagApiKey);

    /// <summary>A PC's zip of its log files arrived (POST agent/log-files).</summary>
    public void Received(string deviceId, byte[] zip)
    {
        if (_waiting.TryGetValue(deviceId, out var wait)) wait.TrySetResult(zip);
    }

    /// <summary>Asks each online PC that can for its log files, and waits up to <see cref="LogFilesWait"/> for them.</summary>
    async Task<Dictionary<string, byte[]>> LogFilesAsync(IEnumerable<string> deviceIds, CancellationToken ct)
    {
        var waits = deviceIds.ToDictionary(id => id, id => _waiting.GetOrAdd(id, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)));
        try
        {
            foreach (var id in waits.Keys) await hub.SendAsync(id, new WsMessage { Type = WsMessage.SendLogFiles });
            await Task.WhenAny(Task.WhenAll(waits.Values.Select(w => w.Task)), Task.Delay(LogFilesWait, ct));
            ct.ThrowIfCancellationRequested();
            return waits.Where(w => w.Value.Task.IsCompletedSuccessfully).ToDictionary(w => w.Key, w => w.Value.Task.Result);
        }
        finally
        {
            foreach (var w in waits) _waiting.TryRemove(w);
        }
    }

    bool AsksForFiles(DeviceRow d) =>
        hub.IsOnline(d.Id) && Version.TryParse(d.AgentVersion, out var v) && v >= LogFilesAgentVersion;

    /// <summary>
    /// about.txt (versions, the PCs), the server's log (the --log file and its .1, else the last lines in memory),
    /// pcs/&lt;name&gt;-&lt;id&gt;.log, each PC's debugging log as the server keeps it, and pcs/&lt;name&gt;-&lt;id&gt;-files.zip,
    /// the log files of each PC that sent them in time.
    /// </summary>
    public async Task<byte[]> PackageAsync(CancellationToken ct)
    {
        var devices = store.ListDevices();
        var asked = devices.Where(AsksForFiles).Select(d => d.Id).ToHashSet();
        var files = await LogFilesAsync(asked, ct);
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string name, string text)
            {
                using var w = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
                w.Write(text);
            }
            Add("about.txt", About(devices, asked, files));
            if (options.LogFile is { } file)
            {
                foreach (var path in new[] { file.FilePath + ".1", file.FilePath }.Where(File.Exists))
                {
                    // The log keeps writing to it.
                    using var from = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var to = zip.CreateEntry("server/" + Path.GetFileName(path)).Open();
                    from.CopyTo(to);
                }
            }
            else Add("server/recent.log", string.Join('\n', recentLog.Lines()) + '\n');
            foreach (var d in devices)
            {
                var name = $"pcs/{Unsafe.Replace(d.Name, "_")}-{d.Id[..Math.Min(8, d.Id.Length)]}";
                Add(name + ".log", PcLog(d));
                // As the PC sent it: never unpacked here.
                if (files.TryGetValue(d.Id, out var zipped))
                {
                    using var to = zip.CreateEntry(name + "-files.zip", CompressionLevel.NoCompression).Open();
                    to.Write(zipped);
                }
            }
        }
        return ms.ToArray();
    }

    string About(List<DeviceRow> devices, HashSet<string> asked, Dictionary<string, byte[]> files)
    {
        var built = ApiVersion.BuildDate is { } b ? $", built {b:yyyy-MM-dd HH:mm} UTC" : "";
        var sb = new StringBuilder()
            .AppendLine($"KidsCtrl server {ApiVersion.ProductVersion}{built} (API {ApiVersion.Current})")
            .AppendLine($"Package made {options.Time.GetUtcNow():u}")
            .AppendLine($"OS: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture}), .NET {Environment.Version}")
            .AppendLine($"Synced settings: {(store.Synced() ? "yes" : "no")}. Server log level: {recentLog.Level}. Log file: {(options.LogFile is null ? "none" : "yes")}")
            .AppendLine($"PCs: {devices.Count}");
        foreach (var d in devices)
            sb.AppendLine($"  {d.Name}: KidsCtrl {d.AgentVersion ?? "?"}, {d.Os?.Product} {d.Os?.DisplayVersion} ({d.Os?.Build}), " +
                          $"last seen {(d.LastSeen is { } seen ? seen.ToString("u") : "never")}, {KcJson.EnumName(d.Mode)}{(d.Off is null ? "" : ", turned off")}; " +
                          "log files: " + (files.ContainsKey(d.Id) ? "included" : asked.Contains(d.Id) ? $"no answer in {LogFilesWait.TotalSeconds:0} s"
                              : !hub.IsOnline(d.Id) ? "the PC is offline" : $"KidsCtrl older than {LogFilesAgentVersion}"));
        return sb.ToString();
    }

    string PcLog(DeviceRow d)
    {
        var logging = d.Logging ?? LogSettings.Default;
        var sb = new StringBuilder($"{d.Name} ({d.Id}): debugging log {(logging.Enabled ? "on, from " + logging.MinLevel : "off")}, oldest first\n");
        foreach (var l in store.ListLogs(d.Id, null, LogLimits.Kept).AsEnumerable().Reverse())
            sb.Append($"{l.Time:u} {l.Level} {l.Source}: {l.Message}\n");
        return sb.ToString();
    }

    string Installation()
    {
        if (store.GetSetting(InstallationSetting) is { Length: > 0 } id) return id;
        id = Guid.NewGuid().ToString("N");
        store.SetSetting(InstallationSetting, id);
        return id;
    }

    /// <summary>Sends the report with the package. Returns the number the Worker gave it.</summary>
    /// <exception cref="HttpRequestException">
    /// The Worker could not be reached, or refused it: then the message is the Worker's own words, and StatusCode its
    /// status (429: a report was sent in the last 4 hours).
    /// </exception>
    public async Task<string> SendAsync(string description, string? email, CancellationToken ct)
    {
        using var zip = new ByteArrayContent(await PackageAsync(ct));
        zip.Headers.ContentType = new("application/zip");
        // Quoted names, as browsers send them: .NET leaves them bare, and not every form parser takes that.
        zip.Headers.ContentDisposition = new("form-data") { Name = "\"package\"", FileName = "\"kidsctrl-diagnostics.zip\"" };
        using var form = new MultipartFormDataContent
        {
            { new StringContent(description), "\"description\"" },
            { new StringContent(email ?? ""), "\"email\"" },
            { new StringContent(ApiVersion.ProductVersion.ToString()), "\"version\"" },
            { new StringContent(Installation()), "\"installation\"" },
            zip,
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, Endpoint) { Content = form };
        req.Headers.Authorization = new("Bearer", options.DiagApiKey);
        using var resp = await _http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        string? Field(string name)
        {
            try { return JsonDocument.Parse(text).RootElement.GetProperty(name).GetString(); }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { return null; }
        }
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException(Field("error") ?? $"{Endpoint.Host} answered {(int)resp.StatusCode}: {(text.Length > 300 ? text[..300] + "…" : text)}",
                null, resp.StatusCode);
        return Field("id") ?? throw new HttpRequestException($"{Endpoint.Host} answered without a report number.");
    }
}
