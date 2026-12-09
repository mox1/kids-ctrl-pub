using System.Net.WebSockets;
using System.Text;

namespace KidsCtrl.Shared;

/// <summary>Reads whole text messages from a WebSocket (server hub and agent).</summary>
public static class WsText
{
    /// <summary>Null when the socket closes or a message is larger than <paramref name="maxBytes"/>.</summary>
    public static async Task<string?> ReceiveAsync(WebSocket ws, byte[] buffer, int maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        while (true)
        {
            var r = await ws.ReceiveAsync(buffer, ct);
            if (r.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buffer, 0, r.Count);
            if (ms.Length > maxBytes) return null;
            if (r.EndOfMessage) return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }
    }
}

/// <summary>
/// Messages on the agent's WebSocket (GET /api/v1/agent/ws). One flat shape: each type uses some of the fields.
/// Readers ignore unknown types and fields. The socket only nudges: data is always fetched over REST, so the next poll
/// repairs a missed message.
/// </summary>
public sealed class WsMessage
{
    /// <summary>agent → server: the first message after connecting.</summary>
    public const string Hello = "hello";
    /// <summary>server → agent: the reply to hello, with the newest policy revision.</summary>
    public const string Welcome = "welcome";
    /// <summary>server → agent: fetch the new policy revision.</summary>
    public const string PolicyChanged = "policyChanged";
    /// <summary>server → agent: a parent answered an unblock request.</summary>
    public const string RequestDecided = "requestDecided";
    /// <summary>server → agent: scan the installed programs again (<see cref="ReportOnly"/>).</summary>
    public const string Rescan = "rescan";
    /// <summary>server → agent: post the PC's own log files (POST agent/log-files), for a parent's bug report.</summary>
    public const string SendLogFiles = "sendLogFiles";
    /// <summary>agent → server: the status changed.</summary>
    public const string Status = "status";
    public const string Ping = "ping";
    public const string Pong = "pong";

    public string Type { get; set; } = "";
    public long? Revision { get; set; }
    public string? RequestId { get; set; }
    public RequestStatus? RequestStatus { get; set; }
    public string? Message { get; set; }
    /// <summary>requestDecided for YouTube: what the parent allowed (video or channel).</summary>
    public string? Scope { get; set; }
    /// <summary>requestDecided for a program allowed for a while: until when.</summary>
    public DateTimeOffset? Until { get; set; }
    /// <summary>rescan: send the results for the parent to review instead of adding them to the PC's programs.</summary>
    public bool? ReportOnly { get; set; }
    public AgentStatus? AgentStatus { get; set; }
    public string? ServerVersion { get; set; }
    public string? ApiVersion { get; set; }

    public string ToJson() => KcJson.Serialize(this);
    public static WsMessage? Parse(string json)
    {
        try { return KcJson.Deserialize<WsMessage>(json); }
        catch (System.Text.Json.JsonException) { return null; }
    }
}

/// <summary>Service ↔ tray messages: one JSON object per line on the named pipe \\.\pipe\KidsCtrl.Agent.</summary>
public sealed class TrayMessage
{
    public const string PipeName = "KidsCtrl.Agent";

    // tray → service
    /// <summary>First message: the tray's version. The service answers with Status.</summary>
    public const string Hello = "hello";
    /// <summary>The child clicked "Ask parents to unblock" on a block card.</summary>
    public const string AskParents = "askParents";
    /// <summary>Setup (elevated administrator only): pair this PC with a server.</summary>
    public const string Register = "register";
    public const string GetStatus = "getStatus";
    /// <summary>"uninstall" (elevated administrator only): tell the server, then answer <see cref="UninstallReady"/>.</summary>
    public const string PrepareUninstall = "prepareUninstall";
    /// <summary>
    /// An install over a running version (elevated administrator only): the stop that follows is KidsCtrl's own update,
    /// not tampering. Answered with <see cref="UpdateReady"/>.
    /// </summary>
    public const string PrepareUpdate = "prepareUpdate";
    /// <summary>Every few seconds: the session's taskbar windows, the window in front and the idle time (<see cref="UsageSample"/>).</summary>
    public const string Usage = "usage";
    /// <summary>The downtime screen's "Unlock with password": <see cref="Password"/> and <see cref="Minutes"/> or <see cref="Until"/>.</summary>
    public const string UnlockWithPassword = "unlockWithPassword";
    /// <summary>Checks the family's unlock password (<see cref="Password"/>). Answered with <see cref="UnlockResult"/>.</summary>
    public const string CheckPassword = "checkPassword";
    /// <summary>The tray's Disable: <see cref="Password"/>, and <see cref="Minutes"/> or none (until turned back on). Answered with <see cref="UnlockResult"/>.</summary>
    public const string TurnOff = "turnOff";
    /// <summary>The tray's Enable: KidsCtrl is on again at once, without a password.</summary>
    public const string TurnOn = "turnOn";
    /// <summary>The downtime screen's "Ask to unlock": <see cref="Minutes"/> asked for and the child's <see cref="Note"/>.</summary>
    public const string AskUnlock = "askUnlock";
    /// <summary>The downtime screen, every 2 s: whether the session shows it (<see cref="OnTop"/>).</summary>
    public const string DowntimeShown = "downtimeShown";
    /// <summary>The audio that the downtime screen muted (<see cref="AudioSessions"/>), so that it can be unmuted later.</summary>
    public const string AudioMuted = "audioMuted";
    /// <summary>The setup window: this PC's accounts and whether Firefox is installed. Answered with <see cref="SetupType"/>.</summary>
    public const string GetSetup = "getSetup";
    /// <summary>The setup window (elevated administrators only): set Windows' time zone to the family's. Answered with <see cref="Result"/>.</summary>
    public const string SetTimeZone = "setTimeZone";
    /// <summary>
    /// A block card's "Temporarily allow": a parent at the PC allows <see cref="BlockId"/> until downtime with the
    /// family's unlock password. Answered with <see cref="AllowResult"/>.
    /// </summary>
    public const string AllowWithPassword = "allowWithPassword";
    /// <summary>
    /// "Add time with password" for the category in <see cref="Limit"/>. Answered with <see cref="UnlockResult"/> (the
    /// tray) or <see cref="Result"/> with <see cref="Ref"/> (Firefox's host).
    /// </summary>
    public const string AddTime = "addTime";
    /// <summary>Firefox's limit page: "Ask for more time" for the category in <see cref="Limit"/>. Answered with <see cref="Result"/>.</summary>
    public const string AskTime = "askTime";
    /// <summary>
    /// A problem from the tray, the downtime screen or the Firefox host for the PC's debugging log. The service logs it
    /// like its own. Not answered. A one-shot sender (no hello) names its <see cref="Role"/>.
    /// </summary>
    public const string Log = "log";

    // service → tray
    public const string StatusType = "status";
    /// <summary>A program was closed in this tray's session.</summary>
    public const string Blocked = "blocked";
    public const string RequestUpdate = "requestUpdate";
    public const string RegisterResult = "registerResult";
    public const string UninstallReady = "uninstallReady";
    public const string UpdateReady = "updateReady";
    public const string Error = "error";
    /// <summary>Downtime changed for this session (<see cref="Downtime"/>).</summary>
    public const string DowntimeType = "downtime";
    /// <summary>The answer to <see cref="UnlockWithPassword"/>: <see cref="Ok"/> and a <see cref="Message"/>.</summary>
    public const string UnlockResult = "unlockResult";
    /// <summary>
    /// To the downtime screen: downtime is over. To a tray: close, and the service starts the new version.
    /// </summary>
    public const string Exit = "exit";
    /// <summary>The answer to <see cref="AllowWithPassword"/>: <see cref="Ok"/>, a <see cref="Message"/> and <see cref="Until"/>.</summary>
    public const string AllowResult = "allowResult";
    /// <summary>The answer to <see cref="GetSetup"/> (<see cref="Setup"/>).</summary>
    public const string SetupType = "setup";
    /// <summary>The Firefox extension's settings (<see cref="Extension"/>), sent to its native-messaging host on hello and on every change.</summary>
    public const string ExtensionConfigType = "extensionConfig";
    /// <summary>A plain answer: <see cref="Ok"/> and a <see cref="Message"/>.</summary>
    public const string Result = "result";
    /// <summary>Where the session user's time limits stand today (<see cref="Limits"/>), for the warnings.</summary>
    public const string LimitsType = "limits";
    /// <summary>
    /// A category's time ran out: ask these processes (<see cref="Pids"/>) to close, so that a game can save. The guard
    /// ends what still runs <see cref="LimitRules.CloseGrace"/> later.
    /// </summary>
    public const string CloseWindows = "closeWindows";

    // Firefox extension's native-messaging host <-> service: YouTube asks
    /// <summary>host → service: the child's "Ask a parent" for a video (<see cref="YouTube"/>, <see cref="Note"/>). Answered with <see cref="YouTubeAsks"/>.</summary>
    public const string AskYouTube = "askYouTube";
    /// <summary>host → service: a parent approves on the PC with the unlock password (ApprovedOnPc = the scope). Answered with <see cref="Result"/>.</summary>
    public const string ApproveYouTube = "approveYouTube";
    /// <summary>service → host: the user's recent YouTube asks, after hello, an ask, and every answer.</summary>
    public const string YouTubeAsks = "youTubeAsks";
    /// <summary>
    /// host → service: is <see cref="Site"/> in a category that the PC's filter blocks? Answered with <see cref="SiteVerdict"/>
    /// and the same <see cref="Ref"/>.
    /// </summary>
    public const string CheckSite = "checkSite";
    /// <summary>
    /// service → host: <see cref="SiteBlocked"/> true or false, or null when the PC cannot find out (no category filter,
    /// or Cloudflare cannot be reached).
    /// </summary>
    public const string SiteVerdict = "siteVerdict";
    /// <summary>host → service: the user's <see cref="WebActivity"/> since the last one.</summary>
    public const string WebActivityType = "webActivity";
    /// <summary>
    /// host → service: the server's categories for <see cref="Site"/>, for the block page. The answer has the same type
    /// and <see cref="Ref"/>, with <see cref="SiteInfo"/> (null when the server cannot say).
    /// </summary>
    public const string SiteInfoType = "siteInfo";
    /// <summary>
    /// kidsctrl-tray --chat or the extension's AI-Chat page → service: a sign-in address for the AI chat page. Answered
    /// with <see cref="Result"/>: <see cref="Url"/>, or <see cref="Ok"/> false and a <see cref="Message"/>.
    /// </summary>
    public const string ChatLink = "chatLink";
    /// <summary>
    /// host → service: is <see cref="Site"/> in Cloudflare's Artificial Intelligence category? Answered with the same type
    /// and <see cref="Ref"/>: <see cref="SiteBlocked"/> true, false, or null (not known yet).
    /// </summary>
    public const string AiSiteCheck = "aiSite";

    /// <summary>Who says <see cref="Hello"/>: the tray (default) or the downtime screen.</summary>
    public const string RoleTray = "tray";
    public const string RoleDowntime = "downtime";
    /// <summary>The setup window (kidsctrl-tray --setup): not the session's tray.</summary>
    public const string RoleSetup = "setup";
    /// <summary>The Firefox extension's native-messaging host (kidsctrl-agent.exe, started by Firefox).</summary>
    public const string RoleExtension = "extension";

    public string Type { get; set; } = "";

    public string? BlockId { get; set; }
    public string? Note { get; set; }
    public string? ServerUrl { get; set; }
    public string? PairingCode { get; set; }
    public string? TrayVersion { get; set; }
    public string? Role { get; set; }
    /// <summary>log: info, warn or error.</summary>
    public string? Level { get; set; }
    public string? Password { get; set; }
    public int? Minutes { get; set; }
    public DateTimeOffset? Until { get; set; }
    public bool? OnTop { get; set; }
    public List<string>? AudioSessions { get; set; }
    /// <summary>Register: the SIDs of the accounts ticked as children in the setup window.</summary>
    public List<string>? Children { get; set; }
    public bool? InstallExtension { get; set; }
    public bool? InstallFirefox { get; set; }

    public TrayStatus? Status { get; set; }
    public BlockNotice? Block { get; set; }
    public RequestUpdate? Request { get; set; }
    public bool? Ok { get; set; }
    public string? Message { get; set; }
    public UsageSample? UsageSample { get; set; }
    public DowntimeNotice? Downtime { get; set; }
    public SetupInfo? Setup { get; set; }
    public ExtensionConfig? Extension { get; set; }
    /// <summary>askYouTube / approveYouTube: the video asked for.</summary>
    public YouTubeAsk? YouTube { get; set; }
    /// <summary>youTubeAsks: the user's recent asks.</summary>
    public List<YouTubeAskState>? Asks { get; set; }
    /// <summary>Matches an answer to the host's question (the extension's own ID for it).</summary>
    public string? Ref { get; set; }
    public string? Site { get; set; }
    /// <summary><see cref="SiteVerdict"/>: blocked by its category, allowed, or null (unknown). <see cref="AiSiteCheck"/>: an AI website.</summary>
    public bool? SiteBlocked { get; set; }
    public WebActivity? WebActivity { get; set; }
    public SiteInfo? SiteInfo { get; set; }
    /// <summary><see cref="AddTime"/>, <see cref="AskTime"/>: the category.</summary>
    public LimitAsk? Limit { get; set; }
    public List<LimitState>? Limits { get; set; }
    public List<int>? Pids { get; set; }
    /// <summary><see cref="ChatLink"/>'s answer: the chat page with a one-time code.</summary>
    public string? Url { get; set; }

    public string ToJson() => KcJson.Serialize(this);
    public static TrayMessage? Parse(string json)
    {
        try { return KcJson.Deserialize<TrayMessage>(json); }
        catch (System.Text.Json.JsonException) { return null; }
    }

    /// <summary>In characters. Far more than any message needs.</summary>
    public const int MaxLine = 1024 * 1024;

    /// <summary>
    /// The next line, or null at the end. A line longer than <see cref="MaxLine"/> throws <see cref="InvalidDataException"/>,
    /// so that a client cannot make the service hold an endless line in memory.
    /// </summary>
    public static async Task<string?> ReadLineAsync(TextReader reader, CancellationToken ct)
    {
        var line = new StringBuilder();
        var c = new char[1];
        while (await reader.ReadAsync(c, ct) > 0)
        {
            if (c[0] == '\n') return line.ToString().TrimEnd('\r');
            if (line.Length == MaxLine) throw new InvalidDataException($"A line on the pipe was longer than {MaxLine} characters.");
            line.Append(c[0]);
        }
        return line.Length > 0 ? line.ToString() : null;
    }
}

public sealed class TrayStatus
{
    public bool Registered { get; set; }
    /// <summary>The server no longer knows this PC: it must be set up again.</summary>
    public bool Removed { get; set; }
    public bool Connected { get; set; }
    /// <summary>Why the last try to reach the server failed (null once it works).</summary>
    public string? LastError { get; set; }
    public string? ServerUrl { get; set; }
    public string? DeviceName { get; set; }
    public long Revision { get; set; }
    public PolicyMode? Mode { get; set; }
    /// <summary>KidsCtrl is turned off on this PC (nothing is blocked) until <see cref="OffUntil"/> or until it is turned back on.</summary>
    public bool Off { get; set; }
    public DateTimeOffset? OffUntil { get; set; }
    /// <summary>Whether the rules apply to the user of this tray's session.</summary>
    public bool RulesApplyToYou { get; set; }
    public string AgentVersion { get; set; } = "";
    /// <summary>When build.sh built the agent (null for other builds).</summary>
    public DateTimeOffset? AgentBuildDate { get; set; }
    /// <summary>Recent blocks and requests in this session, newest first.</summary>
    public List<BlockNotice> Recent { get; set; } = new();
    /// <summary>A scan of the installed programs is running.</summary>
    public bool Scanning { get; set; }
    public DateTimeOffset? LastScan { get; set; }
    public int ProgramCount { get; set; }
    /// <summary>
    /// The session user's screen time today in seconds, when KidsCtrl counts it. The tray shows it so that the child sees
    /// what the parents see.
    /// </summary>
    public long? ScreenTimeToday { get; set; }
    /// <summary>IANA name and Windows name, once the server's policy gives it.</summary>
    public string? FamilyTimeZone { get; set; }
    public string? FamilyTimeZoneName { get; set; }
    /// <summary>Windows' time zone now (display name), and whether it is the family's (null while unknown).</summary>
    public string? TimeZoneName { get; set; }
    public bool? TimeZoneMatches { get; set; }
    /// <summary>
    /// The extension version that Firefox must install, and since when (null when Firefox gets none). The tray restarts
    /// a Firefox that started before then, so that it installs it.
    /// </summary>
    public string? FirefoxExtensionVersion { get; set; }
    public DateTimeOffset? FirefoxExtensionSince { get; set; }
}

/// <summary>What the setup window asks before pairing: who uses this PC, and whether Firefox is there.</summary>
public sealed class SetupInfo
{
    /// <summary>Empty when they cannot be read.</summary>
    public List<DeviceUser> Accounts { get; set; } = new();
    /// <summary>Firefox (release, Developer Edition or Nightly) is installed for everyone.</summary>
    public bool FirefoxInstalled { get; set; }
}

/// <summary>
/// The Firefox extension's live settings, sent over native messaging, so that the extension enforces a change at once.
/// Firefox reads its enterprise policies only when it starts. Same names as the extension's own config.
/// </summary>
public sealed class ExtensionConfig
{
    public bool EnableYouTube { get; set; }
    public bool EnableYouTubeMusic { get; set; }
    public bool AllowYouTubeMusicVideos { get; set; }
    /// <summary>For extension 0.8 and older.</summary>
    public bool BlockMainSite => !EnableYouTube;
    public string ChannelMode { get; set; } = "off";
    public List<string> Channels { get; set; } = new();
    public List<string> AllowedVideos { get; set; } = new();
    public bool BlockShorts { get; set; }
    /// <summary>off | moderate | strict.</summary>
    public string RestrictedMode { get; set; } = RestrictedModes.Off;
    /// <summary>A domain covers its subdomains.</summary>
    public List<string> BlockedSites { get; set; } = new();
    public List<string> AllowedSites { get; set; } = new();
    public long Revision { get; set; }
    /// <summary>A parent at the PC can allow a video in the ask window.</summary>
    public bool UnlockPasswordSet { get; set; }
    /// <summary>A site that the lists do not decide is checked with the agent ("checkSite") before it opens.</summary>
    public bool CategoryCheck { get; set; }
    /// <summary>Count the user's web activity and send it to the agent (child accounts only).</summary>
    public bool Activity { get; set; }
    /// <summary>A used-up category blocks its sites with the limit page.</summary>
    public List<ExtensionLimit> Limits { get; set; } = new();
    /// <summary>AI chatbot websites go to AI-Chat (only in the children's Firefox).</summary>
    public AiRedirect? AiRedirect { get; set; }
}

/// <summary>A time-limit category as the Firefox extension sees it.</summary>
public sealed class ExtensionLimit
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public List<string> Sites { get; set; } = new();
    /// <summary>Today's time is used up, so its websites are blocked.</summary>
    public bool Reached { get; set; }
    /// <summary>The user's latest ask for more time today.</summary>
    public LocalRequestState? Ask { get; set; }
    public string? AskMessage { get; set; }
}

/// <summary>One of a user's YouTube asks as the extension shows it: waiting, allowed (video or channel) or not.</summary>
public sealed class YouTubeAskState
{
    public string RequestId { get; set; } = "";
    public string VideoId { get; set; } = "";
    public string? ChannelKey { get; set; }
    public string? ChannelName { get; set; }
    public string? Title { get; set; }
    public string Scope { get; set; } = YouTubeAsk.ScopeVideo;
    public LocalRequestState State { get; set; }
    /// <summary>For an approval: video or channel.</summary>
    public string? Allowed { get; set; }
    /// <summary>The parent's note, or why it could not be sent.</summary>
    public string? Message { get; set; }
    public DateTimeOffset Created { get; set; }
    public DateTimeOffset Updated { get; set; }
}

/// <summary>What the downtime screen and the tray's warnings show for one session.</summary>
public sealed class DowntimeNotice
{
    public DowntimeState State { get; set; } = new();
    /// <summary>
    /// The schedule's offset from UTC now, in minutes. The screen shows the parent's times, not the time zone that Windows
    /// was changed to.
    /// </summary>
    public int ClockOffsetMinutes { get; set; }
    public bool PasswordSet { get; set; }
    /// <summary>Too many wrong passwords: refused until then.</summary>
    public DateTimeOffset? PasswordLockedUntil { get; set; }
    /// <summary>The PC is paired, so "Ask to unlock" can reach a parent (later, if offline now).</summary>
    public bool CanAsk { get; set; }
    public bool Connected { get; set; }
    public UnlockAsk? Ask { get; set; }
    /// <summary>Muted for downtime in this session, still to be unmuted.</summary>
    public List<string>? MutedAudio { get; set; }
}

public sealed class UnlockAsk
{
    public string RequestId { get; set; } = "";
    public DateTimeOffset Time { get; set; }
    public LocalRequestState State { get; set; }
    public int? Minutes { get; set; }
    /// <summary>The parent's answer, or what went wrong.</summary>
    public string? Message { get; set; }
}

/// <summary>What the block card shows.</summary>
public sealed class BlockNotice
{
    public string BlockId { get; set; } = "";
    public DateTimeOffset Time { get; set; }
    public string Path { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string? Publisher { get; set; }
    /// <summary>From the file's version resource.</summary>
    public string? Version { get; set; }
    public string? AppUserModelId { get; set; }
    /// <summary>The matcher's technical reason. The card shows <see cref="Why"/>.</summary>
    public string Reason { get; set; } = "";
    /// <summary>In the child's words, for example "It's new on this PC, and your parents haven't allowed it yet."</summary>
    public string? Why { get; set; }
    /// <summary>The card offers "Temporarily allow".</summary>
    public bool PasswordSet { get; set; }
    public RequestUpdate? Request { get; set; }
    /// <summary>The parent process in words ("VC_redist.x86 (Microsoft Corporation)"), when known.</summary>
    public string? StartedBy { get; set; }
    /// <summary>The category's time limit is used up: the card asks for more time instead.</summary>
    public LimitAsk? Limit { get; set; }
}

/// <summary>
/// Where an unblock request stands on the PC, from the child's click until the answer reaches them. The server's view is
/// <see cref="RequestStatus"/>.
/// </summary>
public enum LocalRequestState
{
    /// <summary>Queued on the PC. The server has not confirmed it yet (for example, the PC is offline).</summary>
    Sending,
    /// <summary>The server has it. The parents have not answered.</summary>
    Waiting,
    /// <summary>Approved, but the policy revision that allows the program is not applied yet. The child is told when it is.</summary>
    Approving,
    Approved,
    Denied,
    /// <summary>It could not be delivered (refused by the server, or the PC was paired again).</summary>
    Failed,
}

public sealed class RequestUpdate
{
    public string BlockId { get; set; } = "";
    public string RequestId { get; set; } = "";
    public LocalRequestState State { get; set; } = LocalRequestState.Sending;
    /// <summary>The parent's note, or what went wrong.</summary>
    public string? Message { get; set; }
    public string Path { get; set; } = "";
    /// <summary>So that the tray can show the answer on a new card if the child closed the old one.</summary>
    public string? DisplayName { get; set; }
    public string? AppUserModelId { get; set; }
    /// <summary>Allowed for a while, not by a rule: until when.</summary>
    public DateTimeOffset? Until { get; set; }
    /// <summary>Allowed on this PC with the parent password.</summary>
    public bool OnPc { get; set; }
}
