using System.Text.RegularExpressions;
using KidsCtrl.Server.Storage;
using KidsCtrl.Shared;

namespace KidsCtrl.Server;

// Request bodies and response views of the parent API. JSON names are camelCase.

// ------------------------------------------------------------------ request bodies

/// <summary>Code: from the authenticator app, for a parent with two-step sign-in.</summary>
public sealed record LoginBody(string? Email, string? Password, string? Code = null);

/// <summary>The first-run form: the server's first administrator.</summary>
public sealed record SetupBody(string? Email, string? Password);

/// <summary>The sign-in page's Reset password: emails a link to choose a new password, if a parent has that email.</summary>
public sealed record ResetRequestBody(string? Email);
/// <summary>The form that the emailed link opens (a reset or an invitation): the link's token and the new password.</summary>
public sealed record ResetConfirmBody(string? Token, string? Password, string? Code = null);
/// <summary>Settings › Parents: invite a parent by email.</summary>
public sealed record InviteBody(string? Email);

public sealed class ServerSettingsPatch
{
    /// <summary>"host" or "host:port". Empty clears it.</summary>
    public string? Hostname { get; set; }
    /// <summary>An IANA time zone ID.</summary>
    public string? TimeZone { get; set; }
    public bool? OnboardingDone { get; set; }
    /// <summary>
    /// True: all PCs share one set of rules, website and downtime settings. It can be set only once, before the wizard
    /// is finished and before any PC is paired.
    /// </summary>
    public bool? SyncSettings { get; set; }
    /// <summary>Keep every PC at this server's version.</summary>
    public bool? AutoUpdate { get; set; }
}

/// <summary>A new email to sign in with, and the parent's password.</summary>
public sealed record AccountPatch(string? Email, string? Password);
public sealed record ViewModeBody(string? Mode);
public sealed record ProgramPathBody(string? Path);
public sealed record PasswordChange(string? Current, string? Password);
/// <summary>Settings › Account: two-step sign-in on (password and the first code) or off (password).</summary>
public sealed record MfaBody(string? Password, string? Code = null);
/// <summary>Turn on…: the key to type into an app, and the otpauth:// URI that the QR code holds.</summary>
public sealed record MfaSetupView(string Key, string Uri);

public sealed class DevicePatch
{
    public string? Name { get; set; }
    public PolicyMode? Mode { get; set; }
    public RuleAction? DefaultAction { get; set; }
    public WebSettings? Web { get; set; }
    public YouTubeSettings? YouTube { get; set; }
    /// <summary>By utility ID: true = blocked. IDs left out keep their setting.</summary>
    public Dictionary<string, bool>? Utilities { get; set; }
    /// <summary>Unlock fields are ignored here.</summary>
    public DowntimeSettings? Downtime { get; set; }
    /// <summary>The whole category list. Extra time is ignored here.</summary>
    public LimitSettings? Limits { get; set; }
    public LogSettings? Logging { get; set; }
    public bool? BlockOtherBrowsers { get; set; }
}

public sealed record UserPatch(bool IsChild);

public sealed record PathsBody(List<string> Paths);

public sealed class RuleBody
{
    public RuleAction Action { get; set; } = RuleAction.Unknown;
    public RuleType Type { get; set; } = RuleType.Unknown;
    public string Value { get; set; } = "";
    /// <summary>Used by conditions rules (the rule builder).</summary>
    public RuleConditions? Conditions { get; set; }
    public bool? AllowChildren { get; set; }
    /// <summary>Null = the default for the rule.</summary>
    public bool? Muted { get; set; }
    public string? Description { get; set; }
    /// <summary>Program paths this rule was made for. They stop being listed as new.</summary>
    public List<string>? ForPrograms { get; set; }
    /// <summary>Rules to remove so that the new rule takes effect.</summary>
    public List<string>? RemoveRuleIds { get; set; }
}

public sealed class DecisionBody
{
    /// <summary>"approve" or "deny".</summary>
    public string Decision { get; set; } = "";
    public RuleType RuleType { get; set; } = RuleType.Unknown;
    public string? RuleValue { get; set; }
    /// <summary>The allow rule for an approved program. Wins over RuleType/RuleValue.</summary>
    public RuleBody? Rule { get; set; }
    public string? Message { get; set; }
    /// <summary>Rules to remove so that the approval takes effect.</summary>
    public List<string>? RemoveRuleIds { get; set; }
    /// <summary>An unlock approval: for Minutes, or Until a time.</summary>
    public int? Minutes { get; set; }
    public DateTimeOffset? Until { get; set; }
    /// <summary>A YouTube approval: "video" or "channel". Default: what the child asked for.</summary>
    public string? Scope { get; set; }
}

public sealed class UnlockBody
{
    public int? Minutes { get; set; }
    public DateTimeOffset? Until { get; set; }
    public string? Note { get; set; }
}

/// <summary>Neither Minutes nor Until: off until a parent turns KidsCtrl back on.</summary>
public sealed class TurnOffBody
{
    public int? Minutes { get; set; }
    public DateTimeOffset? Until { get; set; }
}

public sealed class UpdateClientBody
{
    public bool AtDowntime { get; set; }
}

public sealed class LockBody
{
    public int? Minutes { get; set; }
    public DateTimeOffset? At { get; set; }
}

public sealed record UnlockPasswordBody(string? Password);

/// <summary>Marks Ids, or All (of DeviceId, or everywhere), as read. Via: panel, page, tab, browser or push.</summary>
public sealed record ReadBody(List<string>? Ids, bool? All, string? DeviceId, string? Via);

public sealed record ViaBody(string? Via);

/// <summary>A notification's quick action (approve, deny, approveVideo, approveChannel, fixTimeZone) and where it was pressed.</summary>
public sealed record ActBody(string? Action, string? Via);

public sealed record EnabledBody(bool Enabled);

/// <summary>A browser's push subscription, as PushSubscription.toJSON() gives it.</summary>
public sealed record SubscribeBody(string? Endpoint, SubscribeKeys? Keys, string? UserAgent);
public sealed record SubscribeKeys(string? P256dh, string? Auth);

// ------------------------------------------------------------------ views

/// <summary>
/// FirstRun: the server has no account yet. OnboardingNeeded: the welcome wizard is not done and no PC is paired.
/// Synced: all PCs share one set of settings.
/// </summary>
/// <param name="Email">The signed-in parent's.</param>
/// <param name="ViewMode">simple or advanced.</param>
/// <param name="ResetByEmail">The server can email password reset links (<see cref="Mail.On"/>).</param>
public sealed record SessionView(bool LoggedIn, string? Email, bool FirstRun, bool OnboardingNeeded, string ServerVersion,
    string ApiVersion, string Fingerprint, bool SelfSigned, bool Synced = false, string? ViewMode = null, bool ResetByEmail = false,
    bool FirstParentOnCli = false);

/// <summary>Settings › Parents. CanInvite: the server can send email.</summary>
public sealed record ParentsView(bool CanInvite, List<ParentView> Parents);
/// <param name="Me">The parent who asks.</param>
/// <param name="Invited">Invited, and has not chosen a password yet.</param>
public sealed record ParentView(long Id, string Email, DateTimeOffset Created, bool Me, bool Invited);

/// <summary>Help › Report a problem. On: this server has --diag-api-key. Email: the parent's, for the reply.</summary>
public sealed record DiagnosticsView(bool On, string? Email);
public sealed record ReportBody(string? Description, string? Email);
/// <param name="Id">The number diag.kidsctrl.com gave the report, for the parent to quote.</param>
public sealed record ReportSent(string Id);

/// <param name="SyncOpen">The Synced choice can still change: the wizard is not done and no PC is paired.</param>
/// <param name="BuildDate">When build.sh built this server (null for other builds).</param>
/// <param name="AutoUpdateProblem">Why PCs do not update automatically. Also set when AutoUpdate is off.</param>
public sealed record ServerSettingsView(string? Hostname, string? ServerAddress, int Port, string TimeZone, string ServerTimeZone,
    DateTimeOffset ServerTime, string Email, string ServerVersion, string Fingerprint, bool SelfSigned, string DataDir,
    bool Synced = false, bool SyncOpen = false, DateTimeOffset? BuildDate = null, bool AutoUpdate = true, string? AutoUpdateProblem = null,
    bool Mfa = false);

/// <summary>Level: debug, info, warn or error. Lines: the last <see cref="RecentLog.Keep"/> lines, oldest first.</summary>
public sealed record ServerLogView(string Level, int Keep, string[] Lines);
public sealed record ServerLogBody(string? Level);

/// <summary>Both in PEM text.</summary>
public sealed record CertificateBody(string? Certificate, string? PrivateKey);

/// <summary>
/// InUse: "uploaded", "own" (from the server's own certificate authority) or "commandLine" (--cert, which Settings
/// cannot change). Notes: problems for the parent, such as an expiry date or a name that is not covered.
/// </summary>
public sealed record CertificateSettingsView(string InUse, string? ExpectedName, CertificateView? Uploaded,
    CertificateView Current, string? CommandLinePath, List<string> Notes);

/// <summary>No private key. KeyFingerprint: SHA-256 of the public key. Chain: how many more certificates came with it.</summary>
public sealed record CertificateView(string Subject, string Issuer, List<string> Names, DateTimeOffset NotBefore, DateTimeOffset NotAfter,
    string KeyFingerprint, int Chain, int DaysLeft);

/// <summary>The page's status bar. PcsOnline: the PCs that checked in within the last 30 minutes.</summary>
/// <param name="Week">The family's allowed times for the sidebar's day ribbon. Null unless settings are synced and downtime is on.</param>
public sealed record StatusView(DateTimeOffset ServerTime, string TimeZone, int PcsOnline, int PcsTotal, List<StatusProblem> Problems, string Version,
    List<StatusPc> Pcs, Dictionary<string, List<string>>? Week);

public sealed record StatusPc(string Id, string Name, bool Online);

/// <summary>Level: "error" or "warning". DeviceId links to a PC, Page to a page (for example "house/rules").</summary>
public sealed record StatusProblem(string Level, string Text, string? DeviceId = null, string? Page = null);

/// <summary>
/// SelfSigned: browsers must trust the server's own certificate authority (CaFingerprint) for background notifications.
/// ContactProblem: why pushes cannot work yet (no usable email).
/// </summary>
public sealed record PushConfigView(bool Enabled, string PublicKey, bool SelfSigned, string? CaFingerprint, string? ContactProblem, List<PushSubscriptionView> Subscriptions);

public sealed record PushSubscriptionView(long Id, string Endpoint, string Service, string? UserAgent, DateTimeOffset Created, DateTimeOffset? LastSent, string? LastError);

/// <summary>A test notification and what each browser's push service answered.</summary>
public sealed record TestNotificationView(string Id, int Browsers, List<PushOutcome> Pushes);

public sealed record PairingCodeView(long Id, string Code, DateTimeOffset Expires);

public sealed record DeviceSummaryView(
    string Id, string Name, bool Online, DateTimeOffset? LastSeen, DateTimeOffset Created, string? AgentVersion, OsInfo? Os,
    PolicyMode Mode, RuleAction DefaultAction, long AppliedRevision, long LatestRevision, int PendingRequests, int NewPrograms,
    int Alerts, DateTimeOffset? LastScan, bool InitialPolicy, AgentStatus? Status, List<string> Children, DowntimeState? Downtime,
    DateTimeOffset? ProgramsChanged = null, TurnedOff? Off = null, bool OffSupported = false, string? MinOffVersion = null,
    DateTimeOffset? FirefoxAskedAt = null);
// Off: KidsCtrl is turned off on the PC (no Until = until a parent turns it back on).
// FirefoxAskedAt: when a parent last asked KidsCtrl to install Firefox there.

/// <param name="Client">The PC's KidsCtrl version compared with the server's setup.</param>
public sealed record DeviceSettingsView(PolicyMode Mode, RuleAction DefaultAction, WebSettings Web, YouTubeSettings YouTube, List<UtilityView> Utilities,
    LogSettings Logging, bool LogsSupported, CategoryFilterView Categories, bool WebSupported, ClientUpdateView Client, bool BlockOtherBrowsers);

/// <param name="Available">The version the server's setup installs; null when its downloads have no setup with a version in its name.</param>
/// <param name="Newer">The server's setup is newer than the PC's KidsCtrl: the page offers Update client.</param>
/// <param name="Pending">The parent's update request the PC hasn't carried out yet.</param>
/// <param name="Supported">The PC's KidsCtrl updates itself (<paramref name="MinVersion"/> or later).</param>
/// <param name="Auto">The server updates the PC by itself (Settings › KidsCtrl updates is on and works).</param>
public sealed record ClientUpdateView(string? Available, bool Newer, ClientUpdate? Pending, bool Supported, string MinVersion, bool Auto = false);

/// <summary>Cloudflare's categories (from the account, or the built-in copy) and the default "Always blocked" list.</summary>
public sealed record WebCategoriesView(List<WebCategory> Categories, List<int> AlwaysBlockedDefaults, bool FromAccount);

/// <summary>The family's Cloudflare account (the token is never sent back), every PC's filter, and site category lookups.</summary>
public sealed record CloudflareView(string? AccountId, bool TokenSet, KeyStatus Status, List<CloudflareDeviceView> Devices, SiteLookupView SiteLookups);
/// <param name="State">off, ok or error (see Message).</param>
public sealed record SiteLookupView(string State, string? Message, DateTimeOffset? At, int Known, int Waiting);
public sealed record CloudflareDeviceView(string DeviceId, string Name, CategoryFilterView Filter);
public sealed record CloudflareBody(string? AccountId, string? Token);

/// <summary>Web activity of one child, or of every child, over a range of days on the PC's calendar.</summary>
public sealed record WebActivityView(List<WebAccountView> Accounts, string? UserSid, string From, string To, List<SiteView> Sites,
    List<SearchView> Searches, DateTimeOffset? Updated, bool Supported, SiteLookupView SiteLookups,
    List<VideoView>? Videos = null, List<VideoView>? Music = null, bool VideosSupported = false, List<CategoryUsageView>? LimitCategories = null);
/// <param name="Days">On how many of the days asked for it was played.</param>
public sealed record VideoView(string VideoId, string? Title, string? Channel, string? Artist, string? Album, long Seconds, string LastDay,
    DateTimeOffset? Last, int Days, string Url);
/// <summary>A website's activity, with its Cloudflare categories and whether the PC blocks it now.</summary>
/// <param name="FirstDay">The first day this site was visited, as far back as activity is kept. The tab marks new sites with it.</param>
/// <param name="Lookup">known (Categories; empty = Cloudflare has none), waiting, failed, or off (Cloudflare is not set up).</param>
/// <param name="Status">allowed, blocked, or unknown (it depends on categories not known yet).</param>
/// <param name="StatusWhy">Why, in a few words (null when nothing in particular decides it).</param>
public sealed record SiteView(string Host, long Pages, long Seconds, long Blocked, string LastDay, DateTimeOffset? Last, string FirstDay,
    List<SiteCategoryView> Categories, string Lookup, string Status, string? StatusWhy);
public sealed record SiteCategoryView(int Id, string Name, string? Parent);

/// <summary>Whether the PC blocks a website now, and what the parent can change (see <see cref="SiteChoices"/>).</summary>
/// <param name="Note">What no choice here changes (an always-blocked category), or null.</param>
public sealed record SiteChoicesView(string Host, string Status, string? StatusWhy, List<SiteChoiceView> Choices, string? Note);
/// <param name="Id">What to send back to make the change, for example allow-site or block-category:100.</param>
/// <param name="Verb">allow or block.</param>
public sealed record SiteChoiceView(string Id, string Verb, string Label, string Detail);
public sealed record SiteChoiceBody(string? Choice);
public sealed record WebAccountView(string Sid, string? Name);
public sealed record SearchView(DateTimeOffset Time, string? UserName, string Engine, string Query);

public sealed record LogView(DateTimeOffset Time, DateTimeOffset Received, string Level, string Source, string Message);

/// <summary>Lines are newest first.</summary>
public sealed record LogsView(List<LogView> Lines, LogSettings Settings, int Kept, bool Supported);

/// <summary>What a utility matches stays internal.</summary>
public sealed record UtilityView(string Id, string Label, string Description, bool BlockByDefault, bool Blocked)
{
    public static List<UtilityView> For(DeviceRow d)
    {
        var effective = BuiltInRules.Current.EffectiveUtilities(d.Utilities);
        return BuiltInRules.Current.Utilities.Select(u => new UtilityView(u.Id, u.Label, u.Description, u.BlockByDefault, effective[u.Id])).ToList();
    }
}

public sealed record DeviceView(DeviceSummaryView Summary, List<UserRow> Users, DeviceSettingsView Settings, List<BrowserInfo>? Browsers, DowntimeView Downtime,
    LimitsView Limits);

/// <summary>Today is yyyy-MM-dd on the limits' clock. ExtraChoices are minutes (1440 = the rest of the day).</summary>
public sealed record LimitsView(LimitSettings Settings, string Today, List<LimitState> States, List<ExtraTime> ExtraToday, List<int> ExtraChoices,
    bool AgentSupported, string MinAgentVersion);

/// <summary>Minutes: 1440 = the rest of the day.</summary>
public sealed record AddTimeBody(string UserSid, string CategoryId, int Minutes);

/// <summary>
/// The Downtime tab. The state comes from the PC, or from the schedule when the PC is offline. "Now" is minutes since
/// Monday 00:00 on the schedule's clock. A lock end of null means no downtime within a week: the lock lasts until a parent ends it.
/// </summary>
public sealed record DowntimeView(
    DowntimeSettings Schedule, DowntimeState? State, bool StateFromPc, ZoneInfo? PcTimeZone, int NowMinuteOfWeek,
    int ClockOffsetMinutes, bool PasswordSet, bool AgentSupported, string MinAgentVersion,
    bool LockSupported = false, string? MinLockVersion = null, DateTimeOffset? LockEnd = null);

public sealed record FamilySettingsView(bool UnlockPasswordSet);

/// <summary>What the rules decide for a program, as a child would get it.</summary>
/// <param name="Kept">The deciding rule is a block KidsCtrl kept when a PC joined synced settings.</param>
/// <param name="Overridden">The IDs of the other rules that matched at the deciding level.</param>
// No Decision.Reason: the page does not show it, and it is a long sentence on each of thousands of programs.
public sealed record DecisionView(bool Block, string? RuleId, string RuleText, DecisionLevel Level, string? RuleSentence, RuleSource? RuleSource,
    KeptBlock? Kept = null, List<string>? Overridden = null)
{
    public static DecisionView From(Decision d, IReadOnlyDictionary<string, RuleOrigin>? origins = null) =>
        new(d.Block, d.Rule?.Id, d.RuleText, d.Level, d.Rule is { } r ? KidsCtrl.Shared.RuleText.Sentence(r) : null, d.Rule?.Source,
            d.Rule?.Id is { } id && origins != null && origins.TryGetValue(id, out var o) ? o.Kept : null,
            d.Overridden.Select(x => x.Id).OfType<string>().ToList() is { Count: > 0 } lost ? lost : null);
}

/// <summary>One PC's copy of a program on the shared Programs list (synced settings).</summary>
public sealed record ProgramOnPcView(string DeviceId, string Name, string Path, bool IsNew, bool Block);

/// <summary>
/// One program file. LastRun, SafetyLevel and About are not filled in yet. Used: seconds in front over the last 30 days.
/// </summary>
public sealed record ProgramView(
    string Path, string Title, string FileName, string? Publisher, string? CompanyName, string? FileVersion, string SignatureStatus,
    string? PackageFamilyName, string Source, bool UserWritable, bool IsNew, bool Removed, DateTimeOffset FirstSeen, DateTimeOffset LastSeen,
    DecisionView Decision, DateTimeOffset? LastRun, long? Used, string? SafetyLevel, string? About, List<ProgramOnPcView>? On = null);
// On: for the shared Programs list (synced settings), each PC that has the program and what the rules decide there.
// Path and Decision then come from one of them (a PC that blocks it, if any), IsNew means new on any PC, and Used is the sum.

/// <summary>
/// An app on the Programs tab: the files in one install folder or Store package, or everything that one allowed install
/// brought (<paramref name="InstallId"/>). RuleFolder: a rule on the whole folder makes sense (not for Downloads, a profile...).
/// </summary>
public sealed record ProgramGroupView(string Key, string Name, string Folder, bool RuleFolder, string? PackageFamilyName, string? Publisher,
    int Allowed, int Blocked, int New, long? Used, DateTimeOffset? LastRun, List<ProgramView> Programs,
    string? InstallId = null, string? InstalledBy = null, List<string>? Folders = null, DateTimeOffset? Installed = null,
    List<string>? AppKeys = null, AppInfoView? Info = null);
// AppKeys: for an install, the apps its programs belong to (LimitApp.Key), without broad folders such as Downloads.
// Null for other groups, whose Key is the app. Info: null until the AI describes the app.

/// <summary>
/// What the AI said about an app (<see cref="AppCategorizer"/>). BuiltIn: Windows needs it, so it gets no time limit.
/// At null: not yet. Error: why the last try failed.
/// </summary>
public sealed record AppInfoView(int? Category, string? Kind, bool BuiltIn, string? Description, string? Website, DateTimeOffset? At, string? Error)
{
    public static AppInfoView From(AppInfoRow r) => new(r.Category, ProgramCategories.Get(r.Category)?.Name, r.Category == ProgramCategories.BuiltIn,
        r.Description, r.Website, r.At, r.At is null ? r.Error : null);
}

/// <summary>
/// Hidden: programs that KidsCtrl's built-in policy decides, left out of the list. Categorize: the AI fills in what each app is.
/// </summary>
public sealed record ProgramListView(List<ProgramGroupView> Groups, int Programs, int Hidden, bool Categorize);

/// <summary>A scan's programs that are not on the PC's list. Hidden: how many the built-in policy decides.</summary>
public sealed record ScanResultsView(DateTimeOffset ScannedAt, List<ScanResultView> Programs, int Hidden);
public sealed record ScanResultView(string Path, string Title, string App, string? Publisher, string? FileVersion, DecisionView Decision);

/// <summary>
/// The Allow… / Block… dialog for a program: the choices, each with how many programs on the PC it covers, and the
/// rule builder's starting points (Presets).
/// </summary>
/// <param name="Current">The rule that decides the program the other way now, which the parent can change instead.</param>
public sealed record ChoicesView(List<ChoiceView> Choices, List<RuleSuggestion> Presets, string? NoPublisherRule, RuleProgramView Program,
    ChoiceView? Current = null);

/// <param name="Matches">How many listed programs it covers. Null for a rule on a parent process, which only the PC knows.</param>
public sealed record ChoiceView(string Kind, string Label, ProgramRule Rule, bool Recommended, string? Warning, string Sentence, int? Matches);

public sealed record RuleProgramView(string Path, string Title, string? Publisher, string? Signer, string? Issuer, string? PackageFamilyName,
    string AppFolder, bool AppFolderUsable, bool AdminOnlyFolder, string SignatureStatus);

/// <summary>
/// The rule builder's check of a draft rule: issues (errors stop saving, warnings need the parent's OK), and what it
/// does on this PC.
/// </summary>
public sealed record RuleCheckView(List<RuleIssue> Issues, string Sentence, ProgramRule Rule, int Matches, int Allowed, int Blocked, int Changes,
    List<RuleEffectView> Examples, string? Replaces);

/// <summary>A program that a draft rule matches: what it is now and what it would be.</summary>
/// <param name="Pc">The PC it is on, when the rule is checked against several (synced settings).</param>
public sealed record RuleEffectView(string Path, string Title, bool BlockedNow, bool BlockedAfter, string DecidedBy, string? Pc = null);

public sealed record RequestProgramView(
    string Path, string Title, string FileName, string? Publisher, string? CompanyName, string SignatureStatus, string? PackageFamilyName, string? FileVersion)
{
    public static RequestProgramView From(InventoryItem p) =>
        new(p.Path, p.Title, p.FileName, p.ToFileFacts().Signer?.DisplayName, p.CompanyName, p.SignatureStatus, p.PackageFamilyName, p.FileVersion);
}

/// <summary>
/// A child's request: to unblock a program (Program is set), to unlock during downtime (Kind "unlock"), or to watch a
/// YouTube video or channel (Kind "youtube").
/// </summary>
public sealed record RequestView(
    string Id, string DeviceId, string? DeviceName, DateTimeOffset Created, RequestStatus Status, DateTimeOffset? DecidedAt, string? Message,
    long? PolicyRevision, string? User, string? Note, string? BlockedBy, string? Reason, RequestProgramView? Program, string Kind, int? Minutes,
    DowntimeState? Downtime, YouTubeAsk? YouTube = null, string? ChannelMode = null, string? Scope = null,
    DateTimeOffset? Until = null, bool OnPc = false, RequestProgramView? StartedBy = null, LimitAsk? Limit = null);
// Until: a program allowed for a while without a rule. OnPc: allowed with the parent password on the PC.
// StartedBy: the program that started the one asked for, when the PC could read it.

public sealed record RequestDetailView(RequestView Request, ChoicesView? Options);

public sealed record EventView(AgentEvent Event, DateTimeOffset Received);

/// <summary>A rule on the Rules tab, as a sentence and as compact text.</summary>
/// <param name="Origin">Synced settings: the PC the rule came from.</param>
/// <param name="Kept">Synced settings: KidsCtrl made this block when a PC joined, to keep what another PC blocked.</param>
public sealed record RuleView(string? Id, RuleAction Action, RuleType Type, string Value, RuleConditions? Conditions, string? Description,
    RuleSource Source, string Sentence, string Text, string? InstallId = null, string? Origin = null, KeptBlock? Kept = null, bool? AllowChildren = null,
    bool Muted = false)
{
    /// <param name="r">Its <see cref="Muted"/> is the value in force (the default resolved).</param>
    public static RuleView From(ProgramRule r) => new(r.Id, r.Action, r.Type, r.Value, r.Conditions, r.Description, r.Source, RuleText.Sentence(r), r.ToString(), r.InstallId,
        AllowChildren: r.AllowChildren, Muted: r.IsMuted);

    public static RuleView From(ProgramRule r, IReadOnlyDictionary<string, RuleOrigin> origins) =>
        r.Id != null && origins.TryGetValue(r.Id, out var o) ? From(r) with { Origin = o.DeviceName, Kept = o.Kept } : From(r);
}

/// <summary>
/// The family's shared Websites, YouTube and Downtime settings (synced settings), with each PC's state, and how many
/// blocks kept when a PC joined still wait for a parent's review.
/// </summary>
public sealed record SharedView(WebSettings Web, YouTubeSettings YouTube, DowntimeView Downtime, List<SharedDeviceView> Devices, int KeptToReview,
    LimitSettings Limits, bool BlockOtherBrowsers);

public sealed record SharedDeviceView(DeviceSummaryView Summary, CategoryFilterView Categories, bool WebSupported, bool DowntimeSupported);

public sealed record RevisionSummaryView(long Revision, DateTimeOffset Created, string Reason);

public sealed record RevisionView(long Revision, DateTimeOffset Created, string Reason, Policy Policy);

public sealed record RuleChange(ProgramRule Rule, long Revision);

/// <summary>Revision and Rule are set for an approval.</summary>
public sealed record DecisionOutcome(RequestStatus Status, long? Revision = null, ProgramRule? Rule = null, DateTimeOffset? Until = null);

/// <summary>A rule that keeps a program blocked, reported when an approval would not take effect.</summary>
public sealed record BlockerView(string? Id, string Text, string? Description);

public sealed record UpdatedCount(int Updated);

/// <summary>Times are seconds. Week is the 7 days that end today.</summary>
public sealed record UsagePersonView(
    string DeviceId, string DeviceName, string UserSid, string UserName, bool IsChild, long Today, long Week,
    string? TopProgram, long TopProgramUsed, string? LastDay);

/// <summary>
/// One account's screen time over a range of days, in seconds. Hours: per hour of the day, summed over the range.
/// </summary>
public sealed record UsageReportView(
    string DeviceId, string DeviceName, string? UserSid, string? UserName, string From, string To, long Screen, long Untracked,
    List<UsageDayView> Days, long[] Hours, List<UsageProgramView> Programs, DateTimeOffset? Updated, List<CategoryUsageView>? Categories = null);

/// <summary>
/// A time-limit category's share of a report: its programs' time in use and open, or its websites' time and visits.
/// </summary>
public sealed record CategoryUsageView(string Id, string Name, long Seconds, long Open, long Visits, int Members);

/// <summary>Getting started (<see cref="Onboarding"/>). Complete: every step is done, or the parent hid the panel.</summary>
public sealed record OnboardingView(bool Show, bool Hidden, bool Complete, bool TourDone, List<OnboardingStep> Steps, List<OnboardingPc> Pcs, int Waiting);
/// <summary>Skipped: "Not for us". Blocked: the step needs a PC first.</summary>
public sealed record OnboardingStep(string Id, bool Done, bool Skipped = false, bool Blocked = false);
public sealed record OnboardingPc(string Id, string Name, bool HasChild, bool RulesOn);
public sealed record OnboardingFlagBody(string? Flag);

/// <summary>Screen and Untracked are seconds. Hours: 24 values, the day's ribbon.</summary>
public sealed record UsageDayView(string Day, long Screen, long Untracked, long[] Hours);

public sealed record UsageProgramView(string Title, List<string> Paths, string? Publisher, long Used, long Open, long[] Days, long[] Hours);

// ------------------------------------------------------------------ errors and validation

/// <summary>A parent's request that can't be carried out. <see cref="AdminProblemFilter"/> turns it into problem+json.</summary>
public sealed class AdminException(int status, string message, IDictionary<string, object?>? extensions = null) : Exception(message)
{
    public int Status { get; } = status;
    public IDictionary<string, object?>? Extensions { get; } = extensions;

    public static AdminException NotFound(string what) => new(404, $"{what} not found.");
    public static AdminException BadRequest(string why) => new(400, why);
    public static AdminException Conflict(string why, IDictionary<string, object?>? extensions = null) => new(409, why, extensions);
}

/// <summary>
/// Refuses changes that only the Advanced view offers while the parent uses the Simple view, so that an old tab or link
/// cannot make them.
/// </summary>
public sealed class AdvancedOnlyFilter(Store store) : IEndpointFilter
{
    public const string Message = "This is in the Advanced view. Switch the View at the top to Advanced to change it.";

    public ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next) =>
        IsSimple(context.HttpContext, store) ? throw new AdminException(403, Message) : next(context);

    public static bool IsSimple(HttpContext ctx, Store store) =>
        long.TryParse(ctx.User.FindFirst(AdminEndpoints.AccountClaim)?.Value, out var id) && store.GetParent(id)?.ViewMode == ViewModes.Simple;
}

public sealed class AdminProblemFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try { return await next(context); }
        catch (AdminException ex) { return Results.Problem(ex.Message, statusCode: ex.Status, extensions: ex.Extensions); }
    }
}

/// <summary>Checks and tidies what the parent sends: rules, website lists and YouTube settings.</summary>
public static class AdminValidation
{
    /// <summary>
    /// Tidies and checks a rule from the parent. A rule that can never match, or that contradicts itself, is refused.
    /// Warnings are for the rule builder (<see cref="RuleCheck"/>).
    /// </summary>
    public static ProgramRule Rule(RuleBody b, RuleSource source = RuleSource.Parent)
    {
        var rule = RuleChoices.Simplify(new ProgramRule
        {
            Action = b.Action, Type = b.Type, Value = (b.Value ?? "").Trim(), Source = source,
            Conditions = b.Type == RuleType.Conditions ? b.Conditions ?? new RuleConditions() : null,
            Description = b.Description?.Trim() is { Length: > 0 } desc ? (desc.Length > 2000 ? desc[..2000] : desc) : null,
            AllowChildren = b.AllowChildren == true ? true : null,
            Muted = b.Action == RuleAction.Block ? b.Muted : null,
        });
        if (RuleCheck.Check(rule).FirstOrDefault(i => i.Level == RuleIssue.Error) is { } error) throw AdminException.BadRequest(error.Message);
        return rule;
    }

    public static void Web(WebSettings w)
    {
        static List<string> CleanDomains(List<string> list)
        {
            var result = new List<string>();
            foreach (var raw in list)
            {
                var d = raw.Trim();
                // A pasted link: keep its host name.
                if (d.Contains("://") && Uri.TryCreate(d, UriKind.Absolute, out var uri)) d = uri.IdnHost;
                else if (d.IndexOf('/') is var slash and > 0) d = d[..slash];
                d = d.Trim('.').ToLowerInvariant();
                // Every entry covers its subdomains already, so "*.example.com" is example.com. "*" alone is every site.
                if (d.StartsWith("*.")) d = d[2..];
                // A pasted link is usually www.site.com: keep the whole site, or site.com and m.site.com stay open.
                if (d.StartsWith("www.") && d.IndexOf('.', 4) > 0) d = d[4..];
                if (d.Length == 0) continue;
                if (d != "*" && (d.Length > 253 || d.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '-'))))
                    throw AdminException.BadRequest($"“{raw.Trim()}” isn't a domain. Enter one per line, like youtube.com (subdomains are included), or * for every website.");
                result.Add(d);
            }
            return result.Distinct().ToList();
        }
        w.BlockedDomains = CleanDomains(w.BlockedDomains);
        w.AllowedDomains = CleanDomains(w.AllowedDomains);
        static List<int> CleanCategories(List<int>? ids, string what)
        {
            var list = (ids ?? []).Distinct().ToList();
            if (list.Count > 500 || list.Any(id => id is <= 0 or > 100_000)) throw AdminException.BadRequest($"{what} must be Cloudflare category IDs.");
            return list;
        }
        w.BlockedCategories = CleanCategories(w.BlockedCategories, "blockedCategories");
        w.AllowedCategories = CleanCategories(w.AllowedCategories, "allowedCategories");
        w.AlwaysBlockedCategories = CleanCategories(w.AlwaysBlockedCategories, "alwaysBlockedCategories");
    }

    public static void YouTube(YouTubeSettings y)
    {
        y.ChannelMode = (y.ChannelMode ?? "off").ToLowerInvariant();
        if (y.ChannelMode is not ("off" or "allowlist" or "blocklist")) throw AdminException.BadRequest("channelMode must be off, allowlist or blocklist.");
        y.RestrictedMode = (y.RestrictedMode ?? RestrictedModes.Off).ToLowerInvariant();
        if (y.RestrictedMode is not (RestrictedModes.Off or RestrictedModes.Moderate or RestrictedModes.Strict))
            throw AdminException.BadRequest("restrictedMode must be off, moderate or strict.");
        y.Channels = y.Channels.Select(c => c.Trim()).Where(c => c.Length is > 0 and <= 200).Distinct().ToList();
        y.AllowedVideos = y.AllowedVideos.Select(v => v.Trim()).Where(v => v.Length > 0).Distinct().ToList();
        if (y.AllowedVideos.FirstOrDefault(v => v.Length != 11 || v.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))) is { } bad)
            throw AdminException.BadRequest($"“{bad}” isn't a YouTube video link or ID (an ID is 11 characters, like dQw4w9WgXcQ).");
        if (y.ExtensionXpiPath is { Length: > 260 }) throw AdminException.BadRequest("extensionXpiPath is too long.");
    }

    /// <summary>
    /// The parent's utility switches after a change: known IDs only, and only where they differ from the default, so a
    /// PC the parent never changed follows a newer version's defaults.
    /// </summary>
    public static Dictionary<string, bool> Utilities(IReadOnlyDictionary<string, bool> current, Dictionary<string, bool> patch)
    {
        var result = new Dictionary<string, bool>(current);
        foreach (var (id, blocked) in patch)
        {
            var u = BuiltInRules.Current.Utility(id) ?? throw AdminException.BadRequest($"“{id}” isn't a built-in utility.");
            if (blocked == u.BlockByDefault) result.Remove(u.Id);
            else result[u.Id] = blocked;
        }
        return result;
    }

    public static string? Message(string? message) => message?.Trim() is { Length: > 0 } m ? (m.Length > 500 ? m[..500] : m) : null;

    static readonly Regex ZoneId = new(@"^[A-Za-z0-9 _+\-/().,']{1,100}$", RegexOptions.CultureInvariant);

    /// <summary>Tidies the week. With no time zone sent, it uses the PC's own.</summary>
    public static DowntimeSettings Downtime(DowntimeSettings d, ZoneInfo? pcZone)
    {
        Dictionary<string, List<string>> week;
        try { week = DowntimeRules.NormalizeWeek(d.Week); }
        catch (FormatException ex) { throw AdminException.BadRequest(ex.Message); }
        static string? Clean(string? s) => s?.Trim() is { Length: > 0 } t ? t : null;
        var clean = new DowntimeSettings
        {
            Enabled = d.Enabled, TimeZone = Clean(d.TimeZone), TimeZoneIana = Clean(d.TimeZoneIana), TimeZoneName = Clean(d.TimeZoneName), Week = week,
        };
        if (clean.TimeZone is null && clean.TimeZoneIana is null && pcZone is { Id.Length: > 0 })
            (clean.TimeZone, clean.TimeZoneIana, clean.TimeZoneName) = (pcZone.Id, pcZone.Iana, pcZone.Name);
        foreach (var z in new[] { clean.TimeZone, clean.TimeZoneIana })
            if (z != null && !ZoneId.IsMatch(z)) throw AdminException.BadRequest($"“{z}” isn't a time zone.");
        if (clean.TimeZoneName is { Length: > 200 }) clean.TimeZoneName = clean.TimeZoneName[..200];
        return clean;
    }

    static readonly System.Text.RegularExpressions.Regex CategoryId = new("^[a-z0-9_]{1,40}$");

    /// <summary>Tidies and checks the Time limits categories. A new category gets an ID.</summary>
    public static LimitSettings Limits(LimitSettings l)
    {
        if (l.Categories.Count > LimitRules.MaxCategories) throw AdminException.BadRequest($"At most {LimitRules.MaxCategories} time limits.");
        var clean = new LimitSettings();
        foreach (var c in l.Categories)
        {
            var name = (c.Name ?? "").Trim();
            if (name.Length is 0 or > LimitRules.MaxName) throw AdminException.BadRequest($"A time limit's name must be 1 to {LimitRules.MaxName} characters.");
            var id = c.Id is { Length: > 0 } given && CategoryId.IsMatch(given) ? given : "lc_" + Guid.NewGuid().ToString("N")[..12];
            if (clean.Categories.Any(x => x.Id == id)) id = "lc_" + Guid.NewGuid().ToString("N")[..12];
            var week = new Dictionary<string, int>();
            foreach (var (day, minutes) in c.Week ?? new())
            {
                if (!DowntimeRules.Days.Contains(day)) throw AdminException.BadRequest($"“{day}” isn't a day (mon … sun).");
                if (minutes is < 0 or > LimitRules.RestOfDay) throw AdminException.BadRequest($"{name}: a day's limit must be 0 to 1440 minutes.");
                week[day] = minutes;
            }
            if ((c.Apps ?? []).Count > LimitRules.MaxApps || (c.Sites ?? []).Count > LimitRules.MaxSites)
                throw AdminException.BadRequest($"{name}: at most {LimitRules.MaxApps} apps and {LimitRules.MaxSites} websites.");
            var apps = (c.Apps ?? []).Where(a => a.Key is { Length: > 0 and <= 1000 })
                .Select(a => new LimitApp { Key = a.Key.Trim().ToLowerInvariant(), Name = (a.Name ?? "").Trim() is { Length: > 0 } n ? n[..Math.Min(n.Length, 200)] : a.Key })
                .DistinctBy(a => a.Key).ToList();
            var sites = new List<string>();
            foreach (var entry in c.Sites ?? [])
            {
                if (string.IsNullOrWhiteSpace(entry)) continue;
                var site = LimitRules.Site(entry) ?? throw AdminException.BadRequest($"{name}: “{entry.Trim()}” isn't a website.");
                if (!sites.Contains(site)) sites.Add(site);
            }
            clean.Categories.Add(new LimitCategory { Id = id, Name = name, Week = week, Apps = apps, Sites = sites });
        }
        return clean;
    }

    /// <summary>When an unlock ends: "minutes" from now or "until" a time, within <see cref="DowntimeRules.MaxUnlock"/>.</summary>
    public static DateTimeOffset UnlockUntil(int? minutes, DateTimeOffset? until, DateTimeOffset now)
    {
        if (minutes is null == until is null) throw AdminException.BadRequest("Say how long: minutes, or until a time.");
        var end = minutes is { } m
            ? (m >= 1 ? now.AddMinutes(m) : throw AdminException.BadRequest("Unlock for at least one minute."))
            : until!.Value;
        if (end <= now) throw AdminException.BadRequest("That time has already passed.");
        if (end > now + DowntimeRules.MaxUnlock) throw AdminException.BadRequest($"Unlock for at most {DowntimeRules.MaxUnlock.TotalHours:0} hours at a time.");
        return end;
    }

    public static readonly TimeSpan MaxLockDelay = TimeSpan.FromHours(24);

    /// <summary>Until when "Turn off" lasts: some minutes from now, a time, or null (until turned back on).</summary>
    public static DateTimeOffset? TurnOffUntil(int? minutes, DateTimeOffset? until, DateTimeOffset now)
    {
        if (minutes != null && until != null) throw AdminException.BadRequest("Give minutes or an end time, not both.");
        var end = minutes is { } m ? (m > 0 ? now.AddMinutes(m) : throw AdminException.BadRequest("Turn it off for at least a minute.")) : until;
        if (end is { } e && e <= now) throw AdminException.BadRequest("That time has already passed.");
        if (end is { } far && far > now + TurnedOff.Longest)
            throw AdminException.BadRequest($"Choose at most {TurnedOff.Longest.TotalDays:0} days, or turn it off until you turn it back on.");
        return end;
    }

    public static DateTimeOffset LockFrom(int? minutes, DateTimeOffset? at, DateTimeOffset now)
    {
        if (minutes is null == at is null) throw AdminException.BadRequest("Say when: in some minutes (0 = now), or at a time.");
        var from = minutes is { } m
            ? (m >= 0 ? now.AddMinutes(m) : throw AdminException.BadRequest("Choose now or a time to come."))
            : at!.Value;
        if (from < now.AddMinutes(-1)) throw AdminException.BadRequest("That time has already passed.");
        if (from > now + MaxLockDelay) throw AdminException.BadRequest($"Lock within the next {MaxLockDelay.TotalHours:0} hours.");
        return from < now ? now : from;
    }

    static readonly Regex EmailShape = new(@"^[^@\s]+@[^@\s]+\.[^@\s]+$", RegexOptions.CultureInvariant);
    // A DNS name (labels of letters, digits and hyphens) or an IP address, optionally with a port.
    static readonly Regex HostnameShape = new(@"^(\[[0-9A-Fa-f:.]+\]|[A-Za-z0-9]([A-Za-z0-9-]{0,62})(\.[A-Za-z0-9]([A-Za-z0-9-]{0,62}))*)(:\d{1,5})?$",
        RegexOptions.CultureInvariant);

    public const int MinParentPassword = 8;

    /// <summary>The email a parent signs in with: required, and only ASCII, because parents are matched with SQLite's
    /// COLLATE NOCASE, which ignores the case of A-Z only (JÖRG@ and jörg@ would be two parents).</summary>
    public static string ParentEmail(string? email) => Email(email) is not { } e ? throw AdminException.BadRequest("Type an email address.")
        : System.Text.Ascii.IsValid(e) ? e : throw AdminException.BadRequest("Use an email address without letters such as é or ö.");

    public static string ParentPassword(string? password)
    {
        if (password is null || password.Length < MinParentPassword) throw AdminException.BadRequest($"Use a password of at least {MinParentPassword} characters.");
        if (password.Length > 200) throw AdminException.BadRequest("That password is too long.");
        return password;
    }

    public static string ViewMode(string? mode) => mode is ViewModes.Simple or ViewModes.Advanced ? mode
        : throw AdminException.BadRequest("The view is simple or advanced.");

    /// <summary>
    /// Null when empty. It must be at an internet domain because Web Push sends it as the server's contact
    /// (see <see cref="PushContactProblem"/>).
    /// </summary>
    public static string? Email(string? email)
    {
        var e = (email ?? "").Trim();
        if (e.Length == 0) return null;
        if (e.Length > 254 || !EmailShape.IsMatch(e)) throw AdminException.BadRequest("That doesn't look like an email address.");
        var domain = e[(e.LastIndexOf('@') + 1)..];
        if (!InternetDomain(domain))
            throw AdminException.BadRequest($"{domain} isn't an internet domain. Use a real email address: push services refuse others.");
        return e;
    }

    /// <summary>
    /// Why a parent's email can't be the contact address every push carries (VAPID's subject, RFC 8292), or null when it
    /// can. Push services check it: Apple's refuses one at localhost, an IP address or a home-network name (403
    /// BadJwtToken), so browser notifications with KidsCtrl closed need an email at an internet domain. An account from
    /// before 0.38 without an email has its old username here.
    /// </summary>
    public static string? PushContactProblem(string email)
    {
        var at = email.LastIndexOf('@');
        if (at <= 0 || !InternetDomain(email[(at + 1)..]))
            return $"Push services refuse your email address ({email}). Use a real address under Settings › Your account.";
        return null;
    }

    // Top-level names that only mean something on a home or company network, or are reserved for tests.
    static readonly HashSet<string> LocalTopLevel = new(StringComparer.OrdinalIgnoreCase)
        { "localhost", "local", "localdomain", "home", "lan", "internal", "intranet", "corp", "private", "invalid", "test", "example", "arpa" };

    static bool InternetDomain(string domain)
    {
        var d = domain.Trim().TrimEnd('.');
        if (d.StartsWith('[') || System.Net.IPAddress.TryParse(d, out _)) return false;
        var labels = d.Split('.');
        var top = labels[^1];
        return labels.Length >= 2 && labels.All(l => l.Length > 0) && !LocalTopLevel.Contains(top)
            && (top.StartsWith("xn--", StringComparison.OrdinalIgnoreCase) || (top.Length >= 2 && top.All(char.IsAsciiLetter)));
    }

    /// <summary>The server's name, like kidsctrl.home or kidsctrl.home:9000, or an IP address; empty = none.</summary>
    public static string? Hostname(string? hostname)
    {
        var h = (hostname ?? "").Trim();
        if (h.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) h = h[8..];
        h = h.TrimEnd('/');
        if (h.Length == 0) return null;
        if (h.Length > 253 || !HostnameShape.IsMatch(h))
            throw AdminException.BadRequest("Enter just the server's name or address, like kidsctrl.home or kidsctrl.home:9000.");
        if (h.LastIndexOf(':') is var c and > 0 && !h.EndsWith(']') && (!int.TryParse(h[(c + 1)..], out var port) || port is < 1 or > 65535))
            throw AdminException.BadRequest("The port must be 1 to 65535.");
        return h;
    }

    public static string TimeZone(string? id)
    {
        var z = (id ?? "").Trim();
        if (!PolicyService.IsIanaZone(z)) throw AdminException.BadRequest("Choose a time zone from the list, like America/Chicago.");
        return z;
    }

    public static string UnlockPassword(string? password)
    {
        if (password is null || password.Length < DowntimeRules.MinPasswordLength)
            throw AdminException.BadRequest($"The unlock password needs at least {DowntimeRules.MinPasswordLength} characters (a PIN is fine).");
        if (password.Length > DowntimeRules.MaxPasswordLength) throw AdminException.BadRequest("That password is too long.");
        return password;
    }
}
