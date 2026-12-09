using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using KidsCtrl.Shared;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace KidsCtrl.Agent;

/// <summary>
/// The KidsCtrl extension's Firefox native-messaging host. Firefox starts kidsctrl-agent.exe as the user, with this
/// manifest's path and the extension's ID as arguments. They talk over stdin/stdout: a 4-byte little-endian length, then
/// UTF-8 JSON. The host relays the extension's settings from the service's pipe, now and on every change, because Firefox
/// reads its policies only at start. The other way, it carries the child's asks and parent approvals.
/// </summary>
[SupportedOSPlatform("windows")]
public static class NativeHost
{
    /// <summary>For runtime.connectNative, and the registry key's name.</summary>
    public const string Name = "kidsctrl.ytguard";
    public const string ManifestFile = "kidsctrl-ytguard-host.json";
    const string HostKey = @"SOFTWARE\Mozilla\NativeMessagingHosts\" + Name;
    const int MaxMessage = 1024 * 1024;

    /// <summary>Firefox starts the host with the manifest's path and the extension's ID.</summary>
    public static bool IsInvocation(string[] args) =>
        args.Length >= 1 && args[0].EndsWith(".json", StringComparison.OrdinalIgnoreCase) && args.Contains(BrowserPolicies.ExtensionId);

    /// <summary>The manifest next to the agent, and Firefox's registry entry for it (64- and 32-bit views).</summary>
    public static void Register(string installDir, string agentExe)
    {
        var manifest = Path.Combine(installDir, ManifestFile);
        File.WriteAllText(manifest, JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["name"] = Name,
            ["description"] = "KidsCtrl: live settings for the KidsCtrl YouTube extension",
            ["path"] = agentExe,
            ["type"] = "stdio",
            ["allowed_extensions"] = new[] { BrowserPolicies.ExtensionId },
        }, new JsonSerializerOptions { WriteIndented = true }));
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var key = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view).CreateSubKey(HostKey, true);
            key.SetValue("", manifest);
        }
    }

    public static void Unregister()
    {
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            try { RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view).DeleteSubKeyTree(HostKey, false); } catch { }
    }

    public static int Run()
    {
        var stdout = Console.OpenStandardOutput();
        var stdin = Console.OpenStandardInput();
        using var stop = new CancellationTokenSource();
        var writeLock = new object();
        void Send(object message)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(message, KcJson.Options);
            try
            {
                lock (writeLock)
                {
                    stdout.Write(BitConverter.GetBytes(bytes.Length));
                    stdout.Write(bytes);
                    stdout.Flush();
                }
            }
            catch (IOException) { stop.Cancel(); }   // Firefox closed the connection
        }

        // Firefox closes stdin when the extension disconnects or Firefox exits, and this host then ends too.
        _ = Task.Run(() =>
        {
            var header = new byte[4];
            try
            {
                while (ReadExactly(stdin, header))
                {
                    var length = BitConverter.ToInt32(header);
                    var body = new byte[Math.Max(0, length)];
                    if (length is <= 0 or > MaxMessage || !ReadExactly(stdin, body)) break;
                    try { Forward(JsonDocument.Parse(body).RootElement, Send); }
                    catch (JsonException ex) { LogToService(LogLevels.Warn, "A message from the Firefox extension couldn't be read: " + ex.Message); }
                }
            }
            catch (IOException) { }
            stop.Cancel();
        });

        while (!stop.IsCancellationRequested)
        {
            try { RelayAsync(Send, stop.Token).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { break; }
            catch (Exception) { /* the service is restarting or not installed: try again */ }
            _service = null;
            Send(new { type = "status", connected = false });
            try { Task.Delay(TimeSpan.FromSeconds(5), stop.Token).GetAwaiter().GetResult(); } catch (OperationCanceledException) { break; }
        }
        return 0;
    }

    /// <summary>Where the extension's messages go, while connected.</summary>
    static volatile StreamWriter? _service;
    static readonly SemaphoreSlim ServiceWrite = new(1, 1);

    /// <summary>
    /// One message from the extension: { type: "ask", ref, ask, note }, { type: "approve", ref, ask, scope, password }, a
    /// log line, a site check or web activity. The service answers { type: "result", ref, ok, message }. Without the
    /// service, the host answers itself.
    /// </summary>
    static void Forward(JsonElement m, Action<object> send)
    {
        string? Str(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var type = Str(m, "type");
        var reference = Str(m, "ref");
        // { type: "log", level, message }: for the PC's debugging log.
        if (type == "log")
        {
            if (LogLevels.Normalize(Str(m, "level")) is { } level && Str(m, "message") is { Length: > 0 } text)
                LogToService(level, "Extension: " + LogLimits.Clip(text, LogLimits.MaxMessage));
            return;
        }
        // { type: "checkSite", ref, host }: is the site in a blocked category? Answered as { type: "siteVerdict", ref, blocked }
        // (null: could not find out).
        if (type == "checkSite")
        {
            if (!ToService(new TrayMessage { Type = TrayMessage.CheckSite, Ref = reference, Site = Str(m, "host") }))
                send(new { type = "siteVerdict", @ref = reference, blocked = (bool?)null });
            return;
        }
        // { type: "aiSite", ref, host }: in Cloudflare's AI category? Answered as { type: "aiSite", ref, ai } (null: unknown).
        if (type == "aiSite")
        {
            if (!ToService(new TrayMessage { Type = TrayMessage.AiSiteCheck, Ref = reference, Site = Str(m, "host") }))
                send(new { type = "aiSite", @ref = reference, ai = (bool?)null });
            return;
        }
        // { type: "chatLink", ref }: answered as { type: "result", ref, ok, url, message }.
        if (type == "chatLink")
        {
            if (!ToService(new TrayMessage { Type = TrayMessage.ChatLink, Ref = reference }))
                send(new { type = "result", @ref = reference, ok = false, message = "Error, KidsCtrl isn't running right now. Try again in a moment." });
            return;
        }
        // { type: "siteInfo", ref, host }: for the block page. Answered as { type: "siteInfo", ref, info } (no info: unknown).
        if (type == "siteInfo")
        {
            if (!ToService(new TrayMessage { Type = TrayMessage.SiteInfoType, Ref = reference, Site = Str(m, "host") }))
                send(new { type = "siteInfo", @ref = reference });
            return;
        }
        // { type: "activity", sites: [{host, pages, seconds, blocked}], searches: [{time, engine, query}] }: the user's web
        // activity since the last one. The service keeps it only for children.
        if (type == "activity")
        {
            WebActivity? activity = null;
            try { activity = m.Deserialize<WebActivity>(KcJson.Options); } catch (JsonException) { }
            if (activity != null) ToService(new TrayMessage { Type = TrayMessage.WebActivityType, WebActivity = activity });
            return;
        }
        // { type: "askTime", ref, category } or { type: "addTime", ref, category, minutes, password }: the limit page's
        // buttons. Answered as { type: "result", ref, ok, message }.
        if (type is "askTime" or "addTime")
        {
            var limit = new LimitAsk { CategoryId = Str(m, "category") ?? "" };
            int? minutes = m.TryGetProperty("minutes", out var mv) && mv.TryGetInt32(out var mi) ? mi : null;
            var timeMsg = type == "askTime" ? new TrayMessage { Type = TrayMessage.AskTime, Ref = reference, Limit = limit }
                : new TrayMessage { Type = TrayMessage.AddTime, Ref = reference, Limit = limit, Minutes = minutes, Password = Str(m, "password") };
            if (!ToService(timeMsg)) send(new { type = "result", @ref = reference, ok = false, message = "Error, KidsCtrl isn't running right now. Try again in a moment." });
            return;
        }
        if (type is not ("ask" or "approve") || !m.TryGetProperty("ask", out var a)) return;
        var ask = new YouTubeAsk
        {
            VideoId = Str(a, "videoId") ?? "", Title = Str(a, "title"), ChannelId = Str(a, "channelId"), ChannelHandle = Str(a, "channelHandle"),
            ChannelName = Str(a, "channelName"), Scope = Str(a, "scope") == YouTubeAsk.ScopeChannel ? YouTubeAsk.ScopeChannel : YouTubeAsk.ScopeVideo,
        };
        TrayMessage msg;
        if (type == "ask") msg = new TrayMessage { Type = TrayMessage.AskYouTube, Ref = reference, YouTube = ask, Note = Str(m, "note") };
        else
        {
            ask.ApprovedOnPc = Str(m, "scope") == YouTubeAsk.ScopeChannel ? YouTubeAsk.ScopeChannel : YouTubeAsk.ScopeVideo;
            msg = new TrayMessage { Type = TrayMessage.ApproveYouTube, Ref = reference, YouTube = ask, Password = Str(m, "password") };
        }
        if (!ToService(msg)) send(new { type = "result", @ref = reference, ok = false, message = "Error, KidsCtrl isn't running right now. Try again in a moment." });
    }

    /// <summary>False when not connected.</summary>
    static bool ToService(TrayMessage msg)
    {
        if (_service is not { } service) return false;
        ServiceWrite.Wait();
        try { service.WriteLine(msg.ToJson()); return true; }
        catch (IOException) { return false; }
        finally { ServiceWrite.Release(); }
    }

    /// <summary>Dropped when the service is not connected.</summary>
    static void LogToService(string level, string message)
    {
        if (_service is not { } service) return;
        ServiceWrite.Wait();
        try { service.WriteLine(new TrayMessage { Type = TrayMessage.Log, Level = level, Message = message }.ToJson()); }
        catch (IOException) { }
        finally { ServiceWrite.Release(); }
    }

    /// <summary>Says hello as the extension's host, then passes on settings, asks and answers.</summary>
    static async Task RelayAsync(Action<object> send, CancellationToken ct)
    {
        using var pipe = new NamedPipeClientStream(".", TrayMessage.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(5000, ct);
        // Believe only the service in session 0, not a program that pretends to be it while the service is stopped.
        if (!GetNamedPipeServerSessionId(pipe.SafePipeHandle, out var session) || session != 0) return;
        using var reader = new StreamReader(pipe, new UTF8Encoding(false));
        var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
        await writer.WriteLineAsync(new TrayMessage { Type = TrayMessage.Hello, Role = TrayMessage.RoleExtension, TrayVersion = Util.Version }.ToJson().AsMemory(), ct);
        _service = writer;
        send(new { type = "status", connected = true });
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            var msg = TrayMessage.Parse(line);
            switch (msg?.Type)
            {
                case TrayMessage.ExtensionConfigType when msg.Extension != null: send(new { type = "config", config = msg.Extension }); break;
                case TrayMessage.YouTubeAsks: send(new { type = "asks", asks = msg.Asks ?? new() }); break;
                case TrayMessage.Result: send(new { type = "result", @ref = msg.Ref, ok = msg.Ok == true, message = msg.Message, url = msg.Url }); break;
                case TrayMessage.AiSiteCheck: send(new { type = "aiSite", @ref = msg.Ref, ai = msg.SiteBlocked }); break;
                case TrayMessage.SiteVerdict: send(new { type = "siteVerdict", @ref = msg.Ref, blocked = msg.SiteBlocked }); break;
                case TrayMessage.SiteInfoType: send(new { type = "siteInfo", @ref = msg.Ref, info = msg.SiteInfo }); break;
            }
        }
    }

    static bool ReadExactly(Stream s, byte[] buffer)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = s.Read(buffer, read, buffer.Length - read);
            if (n == 0) return false;
            read += n;
        }
        return true;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetNamedPipeServerSessionId(SafePipeHandle pipe, out uint sessionId);
}
