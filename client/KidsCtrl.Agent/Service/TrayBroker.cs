using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using KidsCtrl.Agent.Core;
using KidsCtrl.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace KidsCtrl.Agent.Service;

/// <summary>What the tray broker asks of the service.</summary>
public interface ITrayHost
{
    TrayStatus BuildTrayStatus(uint sessionId, string? userSid);
    /// <summary>"Ask parents to unblock" on a block card.</summary>
    LocalRequest? AskParents(string blockId, string? note, uint sessionId);
    /// <summary>Only reached when the caller holds an elevated administrator token.</summary>
    Task<(bool Ok, string Message)> RegisterAsync(string serverUrl, string code, List<string>? children, bool? installExtension, bool? installFirefox);
    /// <summary>The PC's accounts, and whether Firefox is there.</summary>
    SetupInfo GetSetup();
    /// <summary>Elevated administrators only. Null = done.</summary>
    string? SetTimeZone();
    /// <summary>Null before the first policy.</summary>
    ExtensionConfig? ExtensionConfig(string? userSid);
    /// <summary>Blocked, allowed, or null (no filter, or no answer).</summary>
    Task<bool?> CheckSiteAsync(string? site, CancellationToken ct);
    /// <summary>Cloudflare's Artificial Intelligence category: true, false, or null (not known yet).</summary>
    Task<bool?> IsAiSiteAsync(string? site, CancellationToken ct);
    /// <summary>Kept for children only.</summary>
    void WebActivity(uint sessionId, string? userSid, string? userName, WebActivity activity);
    /// <summary>For the block page. Null when the server cannot say.</summary>
    Task<SiteInfo?> SiteInfoAsync(string site, CancellationToken ct);
    /// <summary>Tells the server before "kidsctrl-agent uninstall" removes the service. Elevated administrators only.</summary>
    Task PrepareUninstallAsync();
    /// <summary>"kidsctrl-agent install" is about to stop the service to update it. Elevated administrators only.</summary>
    void PrepareUpdate();
    void UsageSampled(uint sessionId, UsageSample sample);
    /// <summary>Null when downtime does not concern its user.</summary>
    DowntimeNotice? DowntimeNotice(uint sessionId, string? userSid);
    Task<(bool Ok, string Message)> UnlockWithPasswordAsync(uint sessionId, string? userSid, string? userName, string? password, int? minutes, DateTimeOffset? until);
    /// <summary>Counts toward the wrong-password wait.</summary>
    Task<(bool Ok, string Message)> CheckPasswordAsync(uint sessionId, string? userSid, string? userName, string? password);
    /// <summary>Off for <paramref name="minutes"/> (null: until turned back on).</summary>
    Task<(bool Ok, string Message)> TurnOffAsync(uint sessionId, string? userSid, string? userName, string? password, int? minutes);
    void TurnOn(uint sessionId, string? userName);
    /// <summary>Null when downtime does not concern the session's user.</summary>
    LocalRequest? AskUnlock(uint sessionId, string? userSid, string? userName, int? minutes, string? note);
    void DowntimeShown(uint sessionId, bool onTop);
    /// <summary>To unmute later.</summary>
    void AudioMuted(uint sessionId, List<string> audioSessions);
    /// <summary>Returns why it cannot be asked, or null.</summary>
    string? AskYouTube(uint sessionId, string? userSid, string? userName, YouTubeAsk ask, string? note);
    Task<(bool Ok, string Message)> ApproveYouTubeAsync(uint sessionId, string? userSid, string? userName, string? password, YouTubeAsk ask);
    List<YouTubeAskState> YouTubeAsks(string? userSid);
    /// <summary>From a pipe client (its <paramref name="role"/>), already rate-limited.</summary>
    void ClientLog(string role, uint sessionId, string? userName, string level, string message);
    /// <summary>Allows the closed program until downtime. The request is the answered ask.</summary>
    Task<(bool Ok, string Message, LocalRequest? Request)> AllowWithPasswordAsync(string blockId, string? password, uint sessionId);
    /// <summary>Empty when none apply.</summary>
    List<LimitState> LimitStates(string? userSid);
    /// <summary>Returns why it cannot be asked, or null.</summary>
    string? AskTime(uint sessionId, string? userSid, string? userName, LimitAsk limit);
    /// <summary><paramref name="blockId"/>: the card's block, if any.</summary>
    Task<(bool Ok, string Message)> AddTimeAsync(uint sessionId, string? userSid, string? userName, string? password, LimitAsk limit, int? minutes, string? blockId);
    /// <summary>The chat page's address with a one-time sign-in for the session's user, or why not.</summary>
    Task<(string? Url, string? Error)> ChatLinkAsync(string? userSid, string? userName, CancellationToken ct);
}

/// <summary>For <see cref="TrayKeeper"/>.</summary>
public sealed record TrayClient(uint SessionId, int Pid, string? Version, string? UserSid);

/// <summary>
/// The named pipe \\.\pipe\KidsCtrl.Agent: JSON lines between the SYSTEM service and each session's tray, downtime screen
/// and Firefox host. Its ACL gives SYSTEM and Administrators full control, authenticated users read/write, and denies
/// network access. Block cards go to the session where the program was closed. Request answers go to the asking user's
/// trays in any session, so they arrive after a sign-out too. Setup and uninstall need an elevated administrator token.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class TrayBroker(ITrayHost host, ILogger log) : IDisposable
{
    sealed class Client(NamedPipeServerStream pipe, uint sessionId, int pid, string? userName, string? userSid, StreamWriter writer)
    {
        public NamedPipeServerStream Pipe { get; } = pipe;
        public uint SessionId { get; } = sessionId;
    /// <summary>GetNamedPipeClientProcessId, 0 if unknown.</summary>
        public int Pid { get; } = pid;
    /// <summary>From its hello.</summary>
        public string? Version { get; set; }
    /// <summary>Until hello, a client's role is not known.</summary>
        public bool Greeted { get; set; }
    /// <summary>Lines left this minute, so that a client cannot flood the PC's log.</summary>
        public int LogBudget = LogLinesPerMinute;
        public long LogMinute;
    /// <summary>Left this minute. The extension sends one a minute.</summary>
        public int ActivityBudget = ActivityPerMinute;
        public long ActivityMinute;
    /// <summary>Left this minute. Block pages ask a few times each.</summary>
        public int SiteInfoBudget = SiteInfoPerMinute;
        public long SiteInfoMinute;
    /// <summary>Looked up once, when the tray connects.</summary>
        public string? UserName { get; } = userName;
        public string? UserSid { get; } = userSid;
        public StreamWriter Writer { get; } = writer;
        public SemaphoreSlim WriteLock { get; } = new(1, 1);
    /// <summary>From its hello.</summary>
        public string Role { get; set; } = TrayMessage.RoleTray;
        public bool IsDowntimeScreen => Role == TrayMessage.RoleDowntime;
        public bool IsExtension => Role == TrayMessage.RoleExtension;
    /// <summary>Not the downtime screen, the setup window or Firefox's host.</summary>
        public bool IsTray => Greeted && Role == TrayMessage.RoleTray;
    }

    readonly ConcurrentDictionary<Guid, Client> _clients = new();
    const int LogLinesPerMinute = 20;
    const int ActivityPerMinute = 4;
    const int SiteInfoPerMinute = 30;

    /// <summary>The server's status shows where trays run.</summary>
    public event Action? ClientsChanged;
    CancellationTokenSource? _cts;
    Task? _acceptLoop;

    public void Start()
    {
        _cts = new CancellationTokenSource();
        _acceptLoop = Task.Run(() => AcceptLoop(_cts.Token));
        log.LogInformation("Tray pipe listening: \\\\.\\pipe\\{Name}", TrayMessage.PipeName);
    }

    public void Dispose()
    {
        _cts?.Cancel();
        foreach (var c in _clients.Values) try { c.Pipe.Dispose(); } catch { }
        _clients.Clear();
        _cts?.Dispose();
    }

    static PipeSecurity BuildSecurity()
    {
        var security = new PipeSecurity();
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var authenticated = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
        var network = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);
        security.AddAccessRule(new PipeAccessRule(system, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(admins, PipeAccessRights.FullControl, AccessControlType.Allow));
        // Any signed-in user's tray can read and write. Network connections are denied.
        security.AddAccessRule(new PipeAccessRule(authenticated, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(network, PipeAccessRights.FullControl, AccessControlType.Deny));
        return security;
    }

    async Task AcceptLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                pipe = NamedPipeServerStreamAcl.Create(TrayMessage.PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.WriteThrough, 0, 0, BuildSecurity());
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Could not create the tray pipe");
                try { await Task.Delay(2000, ct); } catch { }
                continue;
            }
            try
            {
                await pipe.WaitForConnectionAsync(ct);
                _ = Task.Run(() => ServeAsync(pipe, ct), ct);
            }
            catch (OperationCanceledException) { pipe.Dispose(); break; }
            catch (Exception ex) { log.LogWarning("Accepting a connection on the tray pipe failed: {Error}", ex.Message); pipe.Dispose(); }
        }
    }

    async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        uint sessionId = Native.GetNamedPipeClientSessionId(pipe.SafePipeHandle, out var s) ? s : 0;
        int pid = Native.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var p) ? (int)p : 0;
        var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = false };
        var client = new Client(pipe, sessionId, pid, Native.SessionString(sessionId, Native.WTSUserName), SessionUserSid(sessionId), writer);
        _clients[id] = client;
        ClientsChanged?.Invoke();
        try
        {
            using var reader = new StreamReader(pipe, Encoding.UTF8, false, 1024, leaveOpen: true);
            while (pipe.IsConnected && !ct.IsCancellationRequested)
            {
                var line = await TrayMessage.ReadLineAsync(reader, ct);
                if (line is null) break;
                var msg = TrayMessage.Parse(line);
                if (msg != null) await HandleAsync(client, msg, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (Exception ex) { log.LogWarning("A connection on the tray pipe (session {Session}) failed: {Error}", sessionId, ex.Message); }
        finally
        {
            _clients.TryRemove(id, out _);
            try { pipe.Dispose(); } catch { }
            ClientsChanged?.Invoke();
        }
    }

    async Task HandleAsync(Client client, TrayMessage msg, CancellationToken ct)
    {
        switch (msg.Type)
        {
            case TrayMessage.Hello when msg.Role == TrayMessage.RoleExtension:
                // The Firefox extension's host: the extension's settings, now and on change, and the user's YouTube asks.
                client.Role = TrayMessage.RoleExtension;
                client.Greeted = true;
                if (host.ExtensionConfig(client.UserSid) is { } config) await SendAsync(client, new TrayMessage { Type = TrayMessage.ExtensionConfigType, Extension = config }, ct);
                await SendAsync(client, new TrayMessage { Type = TrayMessage.YouTubeAsks, Asks = host.YouTubeAsks(client.UserSid) }, ct);
                break;

            case TrayMessage.AskYouTube when client.IsExtension && msg.YouTube != null:
            {
                var error = host.AskYouTube(client.SessionId, client.UserSid, client.UserName, msg.YouTube, msg.Note);
                await SendAsync(client, new TrayMessage { Type = TrayMessage.Result, Ref = msg.Ref, Ok = error is null, Message = error }, ct);
                BroadcastYouTubeAsks(client.UserSid);
                break;
            }

            case TrayMessage.CheckSite when client.IsExtension:
            {
                // Asking Cloudflare can take a moment, so not on the read loop.
                var reference = msg.Ref;
                var site = msg.Site;
                _ = Task.Run(async () =>
                {
                    bool? blocked = null;
                    try { blocked = await host.CheckSiteAsync(site, ct); }
                    catch (Exception ex) { log.LogWarning("Checking {Site} against the category filter failed: {Error}", site, ex.Message); }
                    await SendAsync(client, new TrayMessage { Type = TrayMessage.SiteVerdict, Ref = reference, Site = site, SiteBlocked = blocked }, ct);
                }, ct);
                break;
            }

            case TrayMessage.AiSiteCheck when client.IsExtension:
            {
                // The server may have to be asked, so not on the read loop either.
                var reference = msg.Ref;
                var site = msg.Site;
                _ = Task.Run(async () =>
                {
                    bool? ai = null;
                    try { ai = await host.IsAiSiteAsync(site, ct); }
                    catch (Exception ex) { log.LogWarning("Checking whether {Site} is an AI website failed: {Error}", site, ex.Message); }
                    await SendAsync(client, new TrayMessage { Type = TrayMessage.AiSiteCheck, Ref = reference, Site = site, SiteBlocked = ai }, ct);
                }, ct);
                break;
            }

            case TrayMessage.SiteInfoType when client.IsExtension && msg.Site is { Length: > 0 }:
            {
                var minute = Environment.TickCount64 / 60_000;
                if (client.SiteInfoMinute != minute) { client.SiteInfoMinute = minute; client.SiteInfoBudget = SiteInfoPerMinute; }
                var reference = msg.Ref;
                var site = msg.Site;
                if (client.SiteInfoBudget-- <= 0) { await SendAsync(client, new TrayMessage { Type = TrayMessage.SiteInfoType, Ref = reference }, ct); break; }
                _ = Task.Run(async () =>
                {
                    SiteInfo? info = null;
                    try { info = await host.SiteInfoAsync(site, ct); }
                    catch (Exception ex) { log.LogWarning("Asking the server about {Site} failed: {Error}", site, ex.Message); }
                    await SendAsync(client, new TrayMessage { Type = TrayMessage.SiteInfoType, Ref = reference, SiteInfo = info }, ct);
                }, ct);
                break;
            }

            case TrayMessage.WebActivityType when client.IsExtension && msg.WebActivity != null:
            {
                var minute = Environment.TickCount64 / 60_000;
                if (client.ActivityMinute != minute) { client.ActivityMinute = minute; client.ActivityBudget = ActivityPerMinute; }
                if (client.ActivityBudget-- > 0) host.WebActivity(client.SessionId, client.UserSid, client.UserName, msg.WebActivity);
                else if (client.ActivityBudget == -1) log.LogWarning("Firefox's host in session {Session} sends too much web activity; the rest of this minute's is dropped", client.SessionId);
                break;
            }

            case TrayMessage.AskTime when client.IsExtension && msg.Limit != null:
            {
                var error = host.AskTime(client.SessionId, client.UserSid, client.UserName, msg.Limit);
                await SendAsync(client, new TrayMessage { Type = TrayMessage.Result, Ref = msg.Ref, Ok = error is null, Message = error }, ct);
                break;
            }

            case TrayMessage.AddTime when msg.Limit != null:
            {
                var (ok, message) = await host.AddTimeAsync(client.SessionId, client.UserSid, client.UserName, msg.Password, msg.Limit, msg.Minutes, msg.BlockId);
                // Firefox's host matches answers by Ref. The tray waits for an UnlockResult, like its other password popups.
                await SendAsync(client, client.IsExtension ? new TrayMessage { Type = TrayMessage.Result, Ref = msg.Ref, Ok = ok, Message = message }
                    : new TrayMessage { Type = TrayMessage.UnlockResult, Ok = ok, Message = message }, ct);
                break;
            }

            case TrayMessage.ChatLink:
            {
                // For the session's signed-in user, whoever's program asked.
                var (url, error) = await host.ChatLinkAsync(client.UserSid, client.UserName, ct);
                await SendAsync(client, new TrayMessage { Type = TrayMessage.Result, Ref = msg.Ref, Ok = url != null, Url = url, Message = error }, ct);
                break;
            }

            case TrayMessage.ApproveYouTube when client.IsExtension && msg.YouTube != null:
            {
                var (ok, message) = await host.ApproveYouTubeAsync(client.SessionId, client.UserSid, client.UserName, msg.Password, msg.YouTube);
                await SendAsync(client, new TrayMessage { Type = TrayMessage.Result, Ref = msg.Ref, Ok = ok, Message = message }, ct);
                if (ok) BroadcastYouTubeAsks(client.UserSid);
                break;
            }

            case TrayMessage.Hello:
                if (msg.Role is TrayMessage.RoleDowntime or TrayMessage.RoleSetup) client.Role = msg.Role;
                client.Version = msg.TrayVersion;
                client.Greeted = true;
                await SendAsync(client, new TrayMessage { Type = TrayMessage.StatusType, Status = host.BuildTrayStatus(client.SessionId, client.UserSid) }, ct);
                await SendDowntime(client, ct);
                if (client.IsTray && host.LimitStates(client.UserSid) is { Count: > 0 } limits)
                    await SendAsync(client, new TrayMessage { Type = TrayMessage.LimitsType, Limits = limits }, ct);
                ClientsChanged?.Invoke();
                break;

            case TrayMessage.GetStatus:
                await SendAsync(client, new TrayMessage { Type = TrayMessage.StatusType, Status = host.BuildTrayStatus(client.SessionId, client.UserSid) }, ct);
                break;

            case TrayMessage.UnlockWithPassword:
            {
                var (ok, message) = await host.UnlockWithPasswordAsync(client.SessionId, client.UserSid, client.UserName, msg.Password, msg.Minutes, msg.Until);
                await SendAsync(client, new TrayMessage { Type = TrayMessage.UnlockResult, Ok = ok, Message = message }, ct);
                await SendDowntime(client, ct);
                break;
            }

            case TrayMessage.CheckPassword:
            {
                var (ok, message) = await host.CheckPasswordAsync(client.SessionId, client.UserSid, client.UserName, msg.Password);
                await SendAsync(client, new TrayMessage { Type = TrayMessage.UnlockResult, Ok = ok, Message = message }, ct);
                break;
            }

            case TrayMessage.TurnOff:
            {
                var (ok, message) = await host.TurnOffAsync(client.SessionId, client.UserSid, client.UserName, msg.Password, msg.Minutes);
                await SendAsync(client, new TrayMessage { Type = TrayMessage.UnlockResult, Ok = ok, Message = message }, ct);
                break;
            }

            case TrayMessage.TurnOn:
                host.TurnOn(client.SessionId, client.UserName);
                break;

            case TrayMessage.AskUnlock:
                if (host.AskUnlock(client.SessionId, client.UserSid, client.UserName, msg.Minutes, msg.Note) is null)
                    await SendAsync(client, new TrayMessage { Type = TrayMessage.Error, Message = "Downtime doesn't apply to this account." }, ct);
                else BroadcastDowntime(client.UserSid);
                break;

            case TrayMessage.DowntimeShown when client.IsDowntimeScreen:
                host.DowntimeShown(client.SessionId, msg.OnTop == true);
                break;

            case TrayMessage.AudioMuted when msg.AudioSessions != null:
                host.AudioMuted(client.SessionId, msg.AudioSessions.Take(200).ToList());
                break;

            case TrayMessage.AskParents when !string.IsNullOrEmpty(msg.BlockId):
                var req = host.AskParents(msg.BlockId, msg.Note, client.SessionId);
                if (req != null) await SendAsync(client, new TrayMessage { Type = TrayMessage.RequestUpdate, Request = req.ToUpdate() }, ct);
                else await SendAsync(client, new TrayMessage { Type = TrayMessage.Error, BlockId = msg.BlockId, Message = "Error, try opening the program again." }, ct);
                break;

            case TrayMessage.AllowWithPassword when !string.IsNullOrEmpty(msg.BlockId):
            {
                var (ok, message, allowed) = await host.AllowWithPasswordAsync(msg.BlockId, msg.Password, client.SessionId);
                await SendAsync(client, new TrayMessage { Type = TrayMessage.AllowResult, BlockId = msg.BlockId, Ok = ok, Message = message, Until = allowed?.Until }, ct);
                if (allowed != null) NotifyRequest(allowed); // the user's other trays (and the menu) see it allowed
                break;
            }

            case TrayMessage.Log when msg.Message is { Length: > 0 } && LogLevels.Normalize(msg.Level) is { } level:
            {
                var minute = Environment.TickCount64 / 60_000;
                if (client.LogMinute != minute) { client.LogMinute = minute; client.LogBudget = LogLinesPerMinute; }
                // A one-shot line (no hello first) names its role in the message. It is only a label for the log.
                var role = client.Greeted ? client.Role
                    : msg.Role is TrayMessage.RoleTray or TrayMessage.RoleDowntime or TrayMessage.RoleSetup or TrayMessage.RoleExtension ? msg.Role : client.Role;
                if (client.LogBudget-- > 0) host.ClientLog(role, client.SessionId, client.UserName, level, msg.Message);
                else if (client.LogBudget == -1) log.LogWarning("{Role} in session {Session} sends too many log lines; the rest of this minute's are dropped", client.Role, client.SessionId);
                break;
            }

            case TrayMessage.Register:
                await HandleRegister(client, msg, ct);
                break;

            case TrayMessage.GetSetup:
                await SendAsync(client, new TrayMessage { Type = TrayMessage.SetupType, Setup = host.GetSetup() }, ct);
                break;

            case TrayMessage.SetTimeZone:
            {
                var error = CallerIsElevatedAdmin(client) ? host.SetTimeZone() : "Changing the time zone needs administrator approval.";
                await SendAsync(client, new TrayMessage { Type = TrayMessage.Result, Ok = error is null, Message = error }, ct);
                break;
            }

            case TrayMessage.Usage when msg.UsageSample != null:
                host.UsageSampled(client.SessionId, msg.UsageSample);
                break;

            case TrayMessage.PrepareUninstall:
            {
                // Ok: the service did its part. Otherwise the uninstall cleans up Windows' policies itself.
                bool elevated = CallerIsElevatedAdmin(client);
                if (elevated) await host.PrepareUninstallAsync();
                await SendAsync(client, new TrayMessage { Type = TrayMessage.UninstallReady, Ok = elevated }, ct);
                break;
            }

            case TrayMessage.PrepareUpdate:
                if (CallerIsElevatedAdmin(client)) host.PrepareUpdate();
                await SendAsync(client, new TrayMessage { Type = TrayMessage.UpdateReady }, ct);
                break;
        }
    }

    async Task HandleRegister(Client client, TrayMessage msg, CancellationToken ct)
    {
        if (!CallerIsElevatedAdmin(client))
        {
            await SendAsync(client, new TrayMessage { Type = TrayMessage.RegisterResult, Ok = false, Message = "Setting up this PC needs administrator approval." }, ct);
            return;
        }
        if (string.IsNullOrWhiteSpace(msg.ServerUrl) || string.IsNullOrWhiteSpace(msg.PairingCode))
        {
            await SendAsync(client, new TrayMessage { Type = TrayMessage.RegisterResult, Ok = false, Message = "The server address and pairing code are both needed." }, ct);
            return;
        }
        var (ok, message) = await host.RegisterAsync(msg.ServerUrl.Trim(), msg.PairingCode.Trim(), msg.Children, msg.InstallExtension, msg.InstallFirefox);
        await SendAsync(client, new TrayMessage { Type = TrayMessage.RegisterResult, Ok = ok, Message = message }, ct);
        if (ok) BroadcastStatus();
    }

    static string? SessionUserSid(uint sessionId) => Native.SessionUserSid(sessionId);

    /// <summary>Impersonates the pipe client.</summary>
    bool CallerIsElevatedAdmin(Client client)
    {
        try
        {
            bool result = false;
            client.Pipe.RunAsClient(() =>
            {
                using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
                var principal = new WindowsPrincipal(identity);
                // identity owns AccessToken, so do not dispose it here.
                result = principal.IsInRole(WindowsBuiltInRole.Administrator) && Native.IsElevated(identity.AccessToken);
            });
            return result;
        }
        catch (Exception ex) { log.LogWarning("Could not check the tray caller's rights: {Error}", ex.Message); return false; }
    }

    // ------------------------------------------------------------------ pushing to the tray

    /// <summary>To its session's trays only. False when no tray is connected there.</summary>
    public bool NotifyBlocked(BlockRecord block)
    {
        var trays = _clients.Values.Where(c => c.SessionId == block.SessionId && c.IsTray).ToList();
        foreach (var client in trays) _ = SendAsync(client, new TrayMessage { Type = TrayMessage.Blocked, Block = block.Notice }, CancellationToken.None);
        return trays.Count > 0;
    }

    /// <summary>For <see cref="TrayKeeper"/>.</summary>
    public List<TrayClient> Trays() => _clients.Values.Where(c => c.IsTray).Select(c => new TrayClient(c.SessionId, c.Pid, c.Version, c.UserSid)).ToList();

    /// <summary>KidsCtrl is being removed.</summary>
    public void SendExitToTrays()
    {
        foreach (var client in _clients.Values.Where(c => c.IsTray))
            _ = SendAsync(client, new TrayMessage { Type = TrayMessage.Exit }, CancellationToken.None);
    }

    /// <summary>An upgrade replaces it with the new version.</summary>
    public void SendExitToTray(int pid)
    {
        foreach (var client in _clients.Values.Where(c => c.IsTray && c.Pid == pid))
            _ = SendAsync(client, new TrayMessage { Type = TrayMessage.Exit }, CancellationToken.None);
    }

    /// <summary>To the asking user's trays wherever they are signed in, else the original session.</summary>
    public void NotifyRequest(LocalRequest req)
    {
        var msg = new TrayMessage { Type = TrayMessage.RequestUpdate, Request = req.ToUpdate() };
        var targets = _clients.Values.Where(c => c.IsTray && req.UserSid != null && string.Equals(c.UserSid, req.UserSid, StringComparison.OrdinalIgnoreCase)).ToList();
        if (targets.Count == 0) targets = _clients.Values.Where(c => c.IsTray && c.SessionId == req.SessionId).ToList();
        foreach (var client in targets) _ = SendAsync(client, msg, CancellationToken.None);
    }

    async Task SendDowntime(Client client, CancellationToken ct)
    {
        if (host.DowntimeNotice(client.SessionId, client.UserSid) is { } notice)
            await SendAsync(client, new TrayMessage { Type = TrayMessage.DowntimeType, Downtime = notice }, ct);
    }

    /// <summary>Every tray and downtime screen, or only <paramref name="userSid"/>'s.</summary>
    public void BroadcastDowntime(string? userSid = null)
    {
        foreach (var client in _clients.Values)
            if (userSid is null || string.Equals(client.UserSid, userSid, StringComparison.OrdinalIgnoreCase))
                _ = SendDowntime(client, CancellationToken.None);
    }

    /// <summary>Downtime is over there.</summary>
    public void SendExit(uint sessionId)
    {
        foreach (var client in _clients.Values.Where(c => c.SessionId == sessionId && c.IsDowntimeScreen))
            _ = SendAsync(client, new TrayMessage { Type = TrayMessage.Exit }, CancellationToken.None);
    }

    public void BroadcastStatus()
    {
        foreach (var client in _clients.Values.Where(c => !c.IsExtension))
            _ = SendAsync(client, new TrayMessage { Type = TrayMessage.StatusType, Status = host.BuildTrayStatus(client.SessionId, client.UserSid) }, CancellationToken.None);
    }

    /// <summary>Their Firefox hosts get the list again.</summary>
    public void BroadcastYouTubeAsks(string? userSid)
    {
        var targets = _clients.Values.Where(c => c.IsExtension && string.Equals(c.UserSid, userSid, StringComparison.OrdinalIgnoreCase)).ToList();
        if (targets.Count == 0) return;
        var asks = host.YouTubeAsks(userSid);
        foreach (var client in targets)
            _ = SendAsync(client, new TrayMessage { Type = TrayMessage.YouTubeAsks, Asks = asks }, CancellationToken.None);
    }

    /// <summary>A new policy can take an approval back, so every user's Firefox gets its asks again.</summary>
    public void BroadcastYouTubeAsks()
    {
        foreach (var user in _clients.Values.Where(c => c.IsExtension).Select(c => c.UserSid).Distinct(StringComparer.OrdinalIgnoreCase).ToList())
            BroadcastYouTubeAsks(user);
    }

    /// <summary>Their trays warn before the time runs out.</summary>
    public void SendLimits(string userSid, List<LimitState> states)
    {
        foreach (var client in _clients.Values.Where(c => c.IsTray && string.Equals(c.UserSid, userSid, StringComparison.OrdinalIgnoreCase)))
            _ = SendAsync(client, new TrayMessage { Type = TrayMessage.LimitsType, Limits = states }, CancellationToken.None);
    }

    /// <summary>The session's trays ask these processes to close, like their close button.</summary>
    public void CloseWindows(uint sessionId, List<int> pids)
    {
        foreach (var client in _clients.Values.Where(c => c.IsTray && c.SessionId == sessionId))
            _ = SendAsync(client, new TrayMessage { Type = TrayMessage.CloseWindows, Pids = pids }, CancellationToken.None);
    }

    /// <summary>Every Firefox host gets the settings for its user.</summary>
    public void BroadcastExtensionConfig()
    {
        foreach (var client in _clients.Values.Where(c => c.IsExtension))
            if (host.ExtensionConfig(client.UserSid) is { } config)
                _ = SendAsync(client, new TrayMessage { Type = TrayMessage.ExtensionConfigType, Extension = config }, CancellationToken.None);
    }

    static async Task SendAsync(Client client, TrayMessage msg, CancellationToken ct)
    {
        await client.WriteLock.WaitAsync(ct);
        try
        {
            await client.Writer.WriteLineAsync(msg.ToJson().AsMemory(), ct);
            await client.Writer.FlushAsync(ct);
        }
        catch { /* the read loop will notice a dropped client */ }
        finally { client.WriteLock.Release(); }
    }

    /// <summary>For the server's status. Firefox's host is not a tray.</summary>
    public IEnumerable<TraySession> Sessions() => _clients.Values.Where(c => c.IsTray).Select(c => new TraySession
    {
        SessionId = c.SessionId, UserName = c.UserName, UserSid = c.UserSid,
    }).DistinctBy(t => t.SessionId);
}
