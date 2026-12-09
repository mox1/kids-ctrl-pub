using System.Text.Json.Serialization;

namespace KidsCtrl.Shared;

/// <summary>
/// The URL carries the major version (/api/v1/...). The KidsCtrl-Api-Version header, sent both ways, carries
/// major.minor. Minor versions only add things, and readers ignore unknown fields and message types, so an older agent
/// keeps working with a newer server.
/// </summary>
public static class ApiVersion
{
    public const int Major = 1;
    public const int Minor = 24;
    public const string Header = "KidsCtrl-Api-Version";
    /// <summary>Sent with every agent request, so that the server can turn away agents that are too old.</summary>
    public const string AgentVersionHeader = "KidsCtrl-Agent-Version";
    public const string Prefix = "/api/v1";
    public static string Current => $"{Major}.{Minor}";
    /// <summary>Older agents get 426 Upgrade Required.</summary>
    public static readonly Version MinAgentVersion = new(0, 4, 0);
    public static readonly Version ProductVersion =
        typeof(ApiVersion).Assembly.GetName().Version is { } v ? new Version(v.Major, v.Minor, Math.Max(0, v.Build)) : new Version(0, 0, 0);
    /// <summary>From Directory.Build.props when build.sh built this program. Null for other builds.</summary>
    public static readonly DateTimeOffset? BuildDate =
        typeof(ApiVersion).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
            .Cast<System.Reflection.AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "BuildDate")?.Value is { } d
        && DateTimeOffset.TryParse(d, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var built)
            ? built.ToUniversalTime() : null;
}

/// <summary>GET /api/version: never versioned, so that any client can find out what the server speaks.</summary>
public sealed class VersionInfo
{
    public string Product { get; set; } = "KidsCtrl";
    public string ServerVersion { get; set; } = "";
    public List<int> SupportedMajorVersions { get; set; } = new();
    public string ApiVersion { get; set; } = "";
    public string MinAgentVersion { get; set; } = "";
    public List<string> Features { get; set; } = new();
}

// ------------------------------------------------------------------ pairing

/// <summary>Pairing step 1: the agent sends a fresh random nonce, and the server proves it knows the pairing code.</summary>
public sealed class EnrollProofRequest
{
    public string Nonce { get; set; } = "";
}

public sealed class EnrollProofResponse
{
    /// <summary>One HMAC per valid pairing code (see <see cref="Pairing.Proof"/>).</summary>
    public List<string> Proofs { get; set; } = new();
    public string ServerVersion { get; set; } = "";
}

/// <summary>Pairing step 2, sent only after the proof is good: the code is exchanged for credentials.</summary>
public sealed class EnrollRequest
{
    public string Code { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public string AgentVersion { get; set; } = "";
    public OsInfo? Os { get; set; }
    /// <summary>
    /// The PC's accounts with the children ticked (<see cref="DeviceUser.IsChild"/>), so that the first policy allows
    /// what each child already has installed. Null = the server decides (standard accounts).
    /// </summary>
    public List<DeviceUser>? Users { get; set; }
    public bool? InstallYouTubeExtension { get; set; }
    /// <summary>
    /// Asked only where Firefox is missing. true = install it and block the other browsers. false = neither. Null = Firefox
    /// is there: other browsers are blocked.
    /// </summary>
    public bool? InstallFirefox { get; set; }
}

public sealed class EnrollResponse
{
    public string DeviceId { get; set; } = "";
    /// <summary>The server keeps only its hash.</summary>
    public string Token { get; set; } = "";
    /// <summary>SubjectPublicKeyInfo, base64. It signs every policy for this device.</summary>
    public string PolicyPublicKey { get; set; } = "";
    public string PolicyKeyId { get; set; } = "";
}

// ------------------------------------------------------------------ inventory

/// <summary>The first report is full. Later ones carry changes only.</summary>
public sealed class InventoryReport
{
    /// <summary>true: everything (the server marks missing programs as removed). false: changes only.</summary>
    public bool Full { get; set; }
    /// <summary>
    /// A rescan for the parent to review: the server keeps it as the PC's latest scan results and leaves the program list
    /// alone.
    /// </summary>
    public bool ReportOnly { get; set; }
    public DateTimeOffset ScannedAt { get; set; }
    public List<InventoryItem> Programs { get; set; } = new();
    public List<string> Removed { get; set; } = new();
    /// <summary>Null = unchanged.</summary>
    public List<DeviceUser>? Users { get; set; }
    public OsInfo? Os { get; set; }
    public List<BrowserInfo>? Browsers { get; set; }
    /// <summary>
    /// The Store packages that Windows installs for every account (provisioned). Their programs are allowed when no rule
    /// decides them. Null = unchanged.
    /// </summary>
    public List<string>? WindowsPackages { get; set; }
}

/// <summary>One program file, with everything rules can match on.</summary>
public sealed class InventoryItem
{
    public string Path { get; set; } = "";
    /// <summary>The package's display name, file description or product name.</summary>
    public string? DisplayName { get; set; }
    public string? ProductName { get; set; }
    public string? CompanyName { get; set; }
    public string? FileVersion { get; set; }
    public string? OriginalFileName { get; set; }
    public long Size { get; set; }
    public DateTimeOffset? Modified { get; set; }
    /// <summary>Lower-case hex. Null until the low-priority hasher reaches the file, and for Store packages.</summary>
    public string? Sha1 { get; set; }
    public string SignatureStatus { get; set; } = "Unknown";
    public string? SignatureKind { get; set; }
    public CertName? Signer { get; set; }
    public CertName? Issuer { get; set; }
    public string? PackageFamilyName { get; set; }
    /// <summary>For packaged apps: the ID that Windows starts the app with ("shell:AppsFolder\ID").</summary>
    public string? AppUserModelId { get; set; }
    /// <summary>How it was found: programFiles, userFolder, uninstall, startMenu, package, running, launch.</summary>
    public string Source { get; set; } = "scan";
    /// <summary>The file is in a folder that a standard user can write to.</summary>
    public bool UserWritable { get; set; }
    /// <summary>For a per-user install inside a profile folder: that account's SID.</summary>
    public string? ProfileSid { get; set; }
    /// <summary>
    /// Part of an install that the parent allowed (<see cref="InstallReport.Id"/>): the installer, or a program it
    /// installed. Such a program is not "new" for the parent.
    /// </summary>
    public string? InstallId { get; set; }
    /// <summary>
    /// The last time it ran, this rule allowed it because the rule's program started it (<see cref="ProgramRule.AllowChildren"/>).
    /// Only the PC knows the parent process, so the server shows that rule's decision, and the program is not "new".
    /// </summary>
    public string? StartedByRuleId { get; set; }

    [JsonIgnore]
    public string FileName => WinPath.FileName(Path);

    [JsonIgnore]
    public string Title => DisplayName ?? ProductName ?? FileName;

    public FileFacts ToFileFacts() => new()
    {
        OriginalFileName = OriginalFileName,
        SignatureStatus = SignatureStatus,
        SignatureKind = SignatureKind,
        Signer = SignatureStatus == "Valid" ? Signer : null,
        Issuer = SignatureStatus == "Valid" ? Issuer : null,
    };

    /// <summary>The program as if <paramref name="userSid"/> started it.</summary>
    public ProgramFacts ToProgramFacts(string? userSid) => new()
    {
        ImagePath = Path, PackageFamilyName = PackageFamilyName, UserSid = userSid,
    };
}

/// <summary>
/// POST /api/v1/agent/installs: what an installer that the parent allowed installed. The agent allows it already; the
/// server turns <see cref="Rules"/> into <see cref="RuleSource.Installer"/> rules and shows the install as one app.
/// Sent again with the same <see cref="Id"/> when the install finds more: an install's rules are replaced as a whole.
/// </summary>
public sealed class InstallReport
{
    public string Id { get; set; } = "";
    public InventoryItem Installer { get; set; } = new();
    /// <summary>The new uninstall entry's name, else the installer's product name ("Epic Games Launcher").</summary>
    public string? Name { get; set; }
    public string? UserSid { get; set; }
    public string? UserName { get; set; }
    /// <summary>"rule" (a rule or an approved request), "temporary" (until downtime) or "password".</summary>
    public string AllowedBy { get; set; } = "rule";
    public DateTimeOffset Started { get; set; }
    /// <summary>Null while it still runs.</summary>
    public DateTimeOffset? Ended { get; set; }
    /// <summary>The install folders it created, each ending in '\'.</summary>
    public List<string> Folders { get; set; } = new();
    /// <summary>Their InstallId is <see cref="Id"/>.</summary>
    public List<ProgramRule> Rules { get; set; } = new();
    public List<string> Programs { get; set; } = new();
}

public sealed class InstallAccepted
{
    /// <summary>Null: nothing changed.</summary>
    public long? Revision { get; set; }
}

public sealed class DeviceUser
{
    public string Sid { get; set; } = "";
    public string Name { get; set; } = "";
    public bool IsAdmin { get; set; }
    public bool Disabled { get; set; }
    /// <summary>Set only by the setup window at pairing.</summary>
    public bool? IsChild { get; set; }

    /// <summary>Until the parent decides otherwise, the standard accounts in use are the children.</summary>
    [JsonIgnore]
    public bool IsChildByDefault => !IsAdmin && !Disabled;
}

public sealed class OsInfo
{
    public string Product { get; set; } = "";
    public string? Edition { get; set; }
    public string? DisplayVersion { get; set; }
    public string? Build { get; set; }
    public string? ComputerName { get; set; }
}

public sealed class BrowserInfo
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public string? Version { get; set; }
}

// ------------------------------------------------------------------ events

public static class EventTypes
{
    public const string Block = "block";
    /// <summary>Audit mode: a program would have been closed.</summary>
    public const string WouldBlock = "wouldBlock";
    public const string KillFailed = "killFailed";
    /// <summary>Something changed the agent's protected settings folder or its data.</summary>
    public const string Tamper = "tamper";
    public const string AgentStarted = "agentStarted";
    public const string AgentStopped = "agentStopped";
    public const string PolicyApplied = "policyApplied";
    public const string ScanFinished = "scanFinished";
    public const string Error = "error";
    public const string Uninstalled = "uninstalled";
    /// <summary>The PC switched to the server's name from Settings.</summary>
    public const string ServerAddressChanged = "serverAddressChanged";
    /// <summary>
    /// Downtime on the PC. <see cref="AgentEvent.Reason"/> says what happened (<see cref="DowntimeEvents"/>).
    /// </summary>
    public const string Downtime = "downtime";
    /// <summary>An allowed program started an install. <see cref="AgentEvent.Message"/> says how it was recognized.</summary>
    public const string InstallerDetected = "installerDetected";
    /// <summary>A category's time ran out, or a parent at the PC added time. <see cref="AgentEvent.Message"/> says which.</summary>
    public const string Limit = "limit";
}

/// <summary>The Reason of a <see cref="EventTypes.Downtime"/> event.</summary>
public static class DowntimeEvents
{
    public const string Started = "started";
    public const string Ended = "ended";
    public const string PasswordUnlock = "passwordUnlock";
    public const string WrongPassword = "wrongPassword";
    public const string ScreenFailed = "screenFailed";
    public const string TimeZoneChanged = "timeZoneChanged";
}

public sealed class AgentEvent
{
    /// <summary>Chosen by the agent, so that sending an event twice is harmless.</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Type { get; set; } = "";
    public DateTimeOffset Time { get; set; } = DateTimeOffset.UtcNow;
    public string? Path { get; set; }
    public string? DisplayName { get; set; }
    public string? Publisher { get; set; }
    public string? PackageFamilyName { get; set; }
    public string? UserSid { get; set; }
    public string? UserName { get; set; }
    public string? RuleId { get; set; }
    public string? RuleText { get; set; }
    public string? Reason { get; set; }
    public string? Message { get; set; }
    public long? Revision { get; set; }
    /// <summary>The parent process path, when it could be read.</summary>
    public string? StartedBy { get; set; }
    /// <summary>Repeats folded into this event (audit mode reports a program once per day).</summary>
    public int Count { get; set; } = 1;
    /// <summary>The rule's notifications are muted (<see cref="ProgramRule.IsMuted"/>): no card was shown.</summary>
    public bool? Muted { get; set; }
}

public sealed class EventBatch
{
    public List<AgentEvent> Events { get; set; } = new();
}

public sealed class EventBatchResult
{
    public int Accepted { get; set; }
    public int Duplicates { get; set; }
}

// ------------------------------------------------------------------ unblock requests

[JsonConverter(typeof(CamelEnum<RequestStatus>))]
public enum RequestStatus { Pending, Approved, Denied }

public static class RequestKinds
{
    /// <summary>Unblock a program. A request without a kind is this one.</summary>
    public const string Program = "program";
    /// <summary>Use the PC during downtime.</summary>
    public const string Unlock = "unlock";
    /// <summary>Watch a YouTube video or channel (the Firefox extension's "Ask a parent").</summary>
    public const string YouTube = "youtube";
    /// <summary>More time for a category whose time limit is used up.</summary>
    public const string Time = "time";
}

/// <summary>The time-limit category that a card, a request or the Firefox limit page is about.</summary>
public sealed class LimitAsk
{
    public string CategoryId { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>
    /// A parent at the PC already gave this many minutes with the unlock password, so the server records the request as
    /// approved. Null = an ask.
    /// </summary>
    public int? AddedOnPc { get; set; }
}

/// <summary>
/// A YouTube video a child asked to watch in Firefox. The parent allows the video, the whole channel, or says no.
/// </summary>
public sealed class YouTubeAsk
{
    public const string ScopeVideo = "video", ScopeChannel = "channel";

    public string VideoId { get; set; } = "";
    public string? Title { get; set; }
    /// <summary>The permanent ID (UC...), when the extension found it.</summary>
    public string? ChannelId { get; set; }
    public string? ChannelHandle { get; set; }
    public string? ChannelName { get; set; }
    /// <summary><see cref="ScopeVideo"/> or <see cref="ScopeChannel"/>. The parent decides either way.</summary>
    public string Scope { get; set; } = ScopeVideo;
    /// <summary>
    /// A parent approved it on the PC with the unlock password (video or channel): the PC allows it at once, and the
    /// server adds it to the lists and records the request as approved.
    /// </summary>
    public string? ApprovedOnPc { get; set; }

    /// <summary>The permanent ID when known, else the handle.</summary>
    [JsonIgnore]
    public string? ChannelKey => !string.IsNullOrWhiteSpace(ChannelId) ? ChannelId : !string.IsNullOrWhiteSpace(ChannelHandle) ? ChannelHandle : null;

    public static bool IsVideoId(string? id) => id is { Length: 11 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>
    /// Allows the video or channel in <paramref name="yt"/>. Returns what changed, or null for nothing.
    /// </summary>
    public string? AllowIn(YouTubeSettings yt, string scope)
    {
        if (scope == ScopeChannel && ChannelKey is { } key)
        {
            var names = new[] { ChannelId, ChannelHandle }.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!.Trim()).ToList();
            if (yt.ChannelMode == "allowlist")
            {
                if (yt.Channels.Any(c => names.Contains(c.Trim(), StringComparer.OrdinalIgnoreCase))) return null;
                yt.Channels.Add(key);
                return $"channel {ChannelName ?? key} allowed";
            }
            if (yt.ChannelMode == "blocklist")
                return yt.Channels.RemoveAll(c => names.Contains(c.Trim(), StringComparer.OrdinalIgnoreCase)) > 0
                    ? $"channel {ChannelName ?? key} no longer blocked" : null;
            return null;
        }
        if (!IsVideoId(VideoId) || yt.AllowedVideos.Contains(VideoId)) return null;
        yt.AllowedVideos.Add(VideoId);
        return $"video {Title ?? VideoId} allowed";
    }
}

/// <summary>"Ask parents": to unblock a program, or (<see cref="Kind"/> unlock) to use the PC during downtime.</summary>
public sealed class UnblockRequest
{
    /// <summary>Chosen by the agent, so that a retry after a network error does not create a second request.</summary>
    public string Id { get; set; } = "";
    /// <summary><see cref="RequestKinds"/>. Null = program.</summary>
    public string? Kind { get; set; }
    /// <summary>For an unlock: the minutes the child asks for. The parent decides.</summary>
    public int? Minutes { get; set; }
    public DateTimeOffset Time { get; set; }
    public string? UserSid { get; set; }
    public string? UserName { get; set; }
    /// <summary>The child's optional "why do you need it?".</summary>
    public string? Note { get; set; }
    public string? BlockedByRuleId { get; set; }
    public string? BlockedByRuleText { get; set; }
    public string? Reason { get; set; }
    /// <summary>Empty for an unlock.</summary>
    public InventoryItem Program { get; set; } = new();
    /// <summary>The parent process, when it could be read, so that the parent can allow what it starts.</summary>
    public InventoryItem? StartedBy { get; set; }
    public YouTubeAsk? YouTube { get; set; }
    /// <summary>For more time: the category. <see cref="Program"/> is the program that was closed, if any.</summary>
    public LimitAsk? Limit { get; set; }
    /// <summary>
    /// A parent already allowed the program on the PC with the unlock password, until this time. The server records the
    /// request as answered and tells the parents. No rule is made.
    /// </summary>
    public DateTimeOffset? AllowedOnPcUntil { get; set; }

    [JsonIgnore]
    public bool IsUnlock => Kind == RequestKinds.Unlock;

    [JsonIgnore]
    public bool IsYouTube => Kind == RequestKinds.YouTube;

    [JsonIgnore]
    public bool IsTime => Kind == RequestKinds.Time;

    /// <summary>Not downtime, YouTube or more time.</summary>
    [JsonIgnore]
    public bool IsProgram => !IsUnlock && !IsYouTube && !IsTime;
}

public sealed class RequestState
{
    public string Id { get; set; } = "";
    public RequestStatus Status { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
    /// <summary>For approvals: the policy revision with the allowing rule. The agent applies it before it tells the child.</summary>
    public long? PolicyRevision { get; set; }
    public string? Message { get; set; }
    /// <summary>For an approved YouTube request: video or channel.</summary>
    public string? Scope { get; set; }
    /// <summary>
    /// For a program allowed for a while: until when. No rule goes with it. The PC keeps it in memory until then, until
    /// downtime, or until a restart.
    /// </summary>
    public DateTimeOffset? Until { get; set; }
}

/// <summary>
/// <c>PUT agent/off</c>: the tray's Disable (a parent typed the unlock password on the PC) or Enable. Answered with the
/// <see cref="RevisionChange"/> that carries it.
/// </summary>
public sealed class PcTurnOff
{
    /// <summary>True: off until <see cref="Until"/> (null = until turned back on). False: back on.</summary>
    public bool Off { get; set; }
    public DateTimeOffset? Until { get; set; }
    /// <summary>"PC\name".</summary>
    public string? UserName { get; set; }
}

public sealed record RevisionChange(long Revision);

// ------------------------------------------------------------------ status

/// <summary>Sent on connect and whenever it changes.</summary>
public sealed class AgentStatus
{
    public string AgentVersion { get; set; } = "";
    public string ApiVersion { get; set; } = "";
    public DateTimeOffset StartedAt { get; set; }
    public long AppliedRevision { get; set; }
    public PolicyMode? Mode { get; set; }
    public bool GuardRunning { get; set; }
    /// <summary>Rules this agent cannot evaluate, for example a newer rule type. They are skipped.</summary>
    public List<UnsupportedRule> UnsupportedRules { get; set; } = new();
    /// <summary>Sessions where the tray app is connected.</summary>
    public List<TraySession> Trays { get; set; } = new();
    public DateTimeOffset? LastScan { get; set; }
    public bool Scanning { get; set; }
    /// <summary>While <see cref="Scanning"/>: when the scan started and how many programs it checked so far.</summary>
    public DateTimeOffset? ScanStarted { get; set; }
    public int? ScanChecked { get; set; }
    public string? LastError { get; set; }
    public ZoneInfo? TimeZone { get; set; }
    /// <summary>With unlocks given on the PC. Null = no downtime.</summary>
    public DowntimeState? Downtime { get; set; }
    public FamilyStatus? Family { get; set; }
    /// <summary>For each child signed in today. Null = no limits.</summary>
    public List<LimitState>? Limits { get; set; }
    public bool? FirefoxInstalled { get; set; }
    /// <summary>See <see cref="Policy.InstallFirefoxAt"/>.</summary>
    public bool? FirefoxInstalling { get; set; }
    /// <summary>Null after an install that worked.</summary>
    public string? FirefoxError { get; set; }
}

/// <summary>The PC's side of the policy's <see cref="FamilySettings"/>.</summary>
public sealed class FamilyStatus
{
    /// <summary>Null while the family's zone is unknown or has no Windows equivalent.</summary>
    public bool? TimeZoneMatches { get; set; }
    /// <summary>For example "Central Standard Time".</summary>
    public string? FamilyTimeZoneWindowsId { get; set; }
    /// <summary>The last <see cref="FamilySettings.FixTimeZoneAt"/> that the PC acted on.</summary>
    public DateTimeOffset? TimeZoneFixedAt { get; set; }
    public string? TimeZoneFixError { get; set; }
    /// <summary>host:port.</summary>
    public string? ServerAddress { get; set; }
    /// <summary>Why the PC keeps its old address instead of the server's name.</summary>
    public string? AddressProblem { get; set; }
}

public sealed class UnsupportedRule
{
    public string? Id { get; set; }
    public string Text { get; set; } = "";
    public string Reason { get; set; } = "";
}

public sealed class TraySession
{
    public uint SessionId { get; set; }
    public string? UserName { get; set; }
    public string? UserSid { get; set; }
}

// ------------------------------------------------------------------ AI chat

/// <summary>Someone on the PC opened AI-Chat. The account comes from the service, never the page.</summary>
public sealed class ChatLinkRequest
{
    public string UserSid { get; set; } = "";
    public string? UserName { get; set; }
}

/// <summary>A one-time code (2 minutes) that the chat page at /chat/ exchanges for a sign-in as that PC and account.</summary>
public sealed class ChatLinkResponse
{
    public string Code { get; set; } = "";
}
