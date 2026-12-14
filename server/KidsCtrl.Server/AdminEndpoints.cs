using System.Net;
using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using KidsCtrl.Server.Storage;
using KidsCtrl.Shared;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace KidsCtrl.Server;

/// <summary>
/// The parent's API for the web page, with cookie login. The endpoints read the request, call <see cref="PolicyService"/>
/// or the <see cref="Store"/>, and map the result to a view (AdminModels.cs). <see cref="AdminException"/> errors become
/// problem+json.
/// </summary>
public static class AdminEndpoints
{
    public const string CsrfHeader = "X-KidsCtrl";
    /// <summary>The account, and its password version at sign-in.</summary>
    public const string AccountClaim = "uid", PasswordVersionClaim = "pwv";

    public static void Map(WebApplication app)
    {
        var admin = app.MapGroup(ApiVersion.Prefix + "/admin").AddEndpointFilter<CsrfFilter>().AddEndpointFilter<AdminProblemFilter>();
        admin.MapGet("/session", Session);
        admin.MapPost("/login", Login).RequireRateLimiting("login").MaxBody(BodyLimits.Anonymous);
        admin.MapPost("/setup", Setup).RequireRateLimiting("login").MaxBody(BodyLimits.Anonymous);
        admin.MapPost("/password-reset", RequestReset).RequireRateLimiting("reset").MaxBody(BodyLimits.Anonymous);
        admin.MapPost("/password-reset/confirm", ConfirmReset).RequireRateLimiting("login").MaxBody(BodyLimits.Anonymous);
        admin.MapPost("/logout", (Func<HttpContext, Task<IResult>>)Logout);

        var api = admin.MapGroup("").RequireAuthorization("parent");
        api.MapGet("/pairing-codes", ListCodes);
        api.MapPost("/pairing-codes", CreateCode);
        api.MapDelete("/pairing-codes/{id:long}", DeleteCode);

        api.MapGet("/devices", ListDevices);
        api.MapGet("/devices/{id}", GetDevice);
        api.MapPatch("/devices/{id}", PatchDevice);
        api.MapDelete("/devices/{id}", DeleteDevice);
        api.MapPut("/devices/{id}/users/{sid}", PutUser);
        api.MapGet("/devices/{id}/programs", ListPrograms);
        api.MapPost("/devices/{id}/programs/seen", MarkSeen);
        api.MapGet("/devices/{id}/programs/choices", Choices);
        api.MapPost("/devices/{id}/programs/allow", AllowProgram);
        api.MapGet("/devices/{id}/rules", ListRules);
        api.MapPost("/devices/{id}/rules", AddRule).AddEndpointFilter<AdvancedOnlyFilter>();
        api.MapPost("/devices/{id}/rules/check", CheckRule).AddEndpointFilter<AdvancedOnlyFilter>();
        api.MapPut("/devices/{id}/rules/{ruleId}", UpdateRule).AddEndpointFilter<AdvancedOnlyFilter>();
        api.MapDelete("/devices/{id}/rules/{ruleId}", DeleteRule).AddEndpointFilter<AdvancedOnlyFilter>();
        api.MapGet("/devices/{id}/events", ListEvents);
        api.MapGet("/devices/{id}/logs", ListLogs);
        api.MapDelete("/devices/{id}/logs", ClearLogs).AddEndpointFilter<AdvancedOnlyFilter>();
        api.MapPost("/devices/{id}/alerts/seen", AlertsSeen);
        api.MapGet("/devices/{id}/policy/history", PolicyHistory);
        api.MapGet("/devices/{id}/policy/{revision:long}", PolicyRevision);
        api.MapPost("/devices/{id}/rescan", Rescan);
        api.MapGet("/devices/{id}/scan-results", GetScanResults);
        api.MapDelete("/devices/{id}/scan-results", DismissScanResults);
        api.MapGet("/devices/{id}/usage", DeviceUsage);
        api.MapGet("/devices/{id}/web", DeviceWeb);
        api.MapGet("/devices/{id}/web/sites/{host}", GetSiteChoices);
        api.MapPost("/devices/{id}/web/sites/{host}", ApplySiteChoice);
        api.MapGet("/web/categories", WebCategories);
        api.MapGet("/youtube/videos/{id}", YouTubeVideo);
        api.MapGet("/youtube/channels/{key}", YouTubeChannel);
        api.MapGet("/cloudflare", GetCloudflare);
        api.MapPut("/cloudflare", PutCloudflare);
        api.MapDelete("/cloudflare", DeleteCloudflare);
        api.MapGet("/usage", UsageOverview);
        api.MapPost("/devices/{id}/unlock", Unlock);
        api.MapPost("/devices/{id}/lock", Lock);
        api.MapDelete("/devices/{id}/lock", EndLock);
        api.MapPost("/devices/{id}/off", TurnOff);
        api.MapDelete("/devices/{id}/off", TurnOn);
        api.MapPost("/devices/{id}/update", UpdateClient).AddEndpointFilter<AdvancedOnlyFilter>();
        api.MapPost("/devices/{id}/limits/extra", AddTime);

        api.MapGet("/server-settings", GetServerSettings);
        api.MapPatch("/server-settings", PatchServerSettings);
        api.MapGet("/server-settings/certificate", GetCertificate);
        api.MapPut("/server-settings/certificate", PutCertificate);
        api.MapDelete("/server-settings/certificate", DeleteCertificate);
        api.MapGet("/server-settings/log", GetServerLog);
        api.MapPut("/server-settings/log", PutServerLog);
        api.MapGet("/diagnostics", (HttpContext ctx, Store store, Diagnostics diag) =>
            Results.Ok(new DiagnosticsView(diag.On, diag.On ? CurrentAccount(ctx, store).Email : null)));
        api.MapGet("/diagnostics/package", DiagnosticsPackage).RequireRateLimiting("download");
        api.MapPost("/diagnostics/report", SendReport).RequireRateLimiting("report");
        api.MapPatch("/account", PatchAccount).RequireRateLimiting("login");
        api.MapGet("/parents", ListParents);
        api.MapPost("/parents", InviteParent).RequireRateLimiting("login");
        api.MapDelete("/parents/{id:long}", RemoveParent);
        api.MapPut("/account/view-mode", PutViewMode);
        api.MapGet("/onboarding", (HttpContext ctx, Store store) => Results.Ok(Onboarding.View(store, CurrentAccount(ctx, store).Id)));
        api.MapPost("/onboarding/flags", SetOnboardingFlag);
        api.MapPost("/account/password", ChangePassword).RequireRateLimiting("login");
        api.MapPost("/account/mfa/start", StartMfa);
        api.MapPost("/account/mfa", TurnOnMfa).RequireRateLimiting("login");
        api.MapPost("/account/mfa/off", TurnOffMfa).RequireRateLimiting("login");
        api.MapGet("/status", Status);
        api.MapPost("/devices/{id}/fix-time-zone", FixTimeZone);
        api.MapPost("/devices/{id}/install-firefox", InstallFirefox);

        api.MapGet("/settings", FamilySettings);
        api.MapPut("/settings/unlock-password", SetUnlockPassword);
        api.MapDelete("/settings/unlock-password", RemoveUnlockPassword);

        // Synced settings (House rules).
        api.MapGet("/shared", GetShared);
        api.MapPatch("/shared", PatchShared);
        api.MapGet("/shared/programs", SharedPrograms);
        api.MapPost("/shared/programs/seen", SharedMarkSeen);
        api.MapGet("/shared/rules", SharedRules);
        api.MapPost("/shared/rules", SharedAddRule).AddEndpointFilter<AdvancedOnlyFilter>();
        api.MapPost("/shared/rules/check", SharedCheckRule).AddEndpointFilter<AdvancedOnlyFilter>();
        api.MapPut("/shared/rules/{ruleId}", SharedUpdateRule).AddEndpointFilter<AdvancedOnlyFilter>();
        api.MapDelete("/shared/rules/{ruleId}", SharedDeleteRule).AddEndpointFilter<AdvancedOnlyFilter>();
        api.MapPost("/shared/rules/{ruleId}/keep", SharedKeepRule).AddEndpointFilter<AdvancedOnlyFilter>();
        api.MapPost("/shared/rules/{ruleId}/allow", SharedAllowKept).AddEndpointFilter<AdvancedOnlyFilter>();

        api.MapGet("/requests", ListRequests);
        api.MapGet("/requests/{id}", GetRequest);
        api.MapPost("/requests/{id}/decision", Decide);

        api.MapGet("/notifications", ListNotifications);
        api.MapGet("/notifications/summary", NotificationSummary);
        api.MapGet("/notifications/{id}", GetNotification);
        api.MapPost("/notifications/read", ReadNotifications);
        api.MapPost("/notifications/{id}/delivered", Delivered);
        api.MapPost("/notifications/{id}/act", Act);

        api.MapGet("/push", PushConfig);
        api.MapPut("/push/enabled", SetPushEnabled);
        api.MapPost("/push/subscriptions", Subscribe);
        api.MapDelete("/push/subscriptions", Unsubscribe);
        api.MapPost("/push/test", TestNotification);

        ChatEndpoints.MapAdmin(api);
    }

    static DateTimeOffset Now(ServerOptions o) => o.Time.GetUtcNow();

    // ------------------------------------------------------------------ session

    /// <summary>No parent but paired PCs: the server was in use and lost its accounts, so the first-run form stays
    /// closed (whoever found the page first would get the PCs). The first parent then comes from set-password.</summary>
    static bool FirstParentOnCli(Store store) => store.CountParents() == 0 && store.CountDevices() > 0;

    const string FirstParentOnCliMessage = "Please set the first user on the command line.";

    static IResult Session(HttpContext ctx, Store store, ServerKeys keys, Mail mail)
    {
        bool loggedIn = ctx.User.Identity?.IsAuthenticated == true;
        var onCli = FirstParentOnCli(store);
        return Results.Ok(new SessionView(
            LoggedIn: loggedIn,
            Email: loggedIn ? ctx.User.Identity!.Name : null,
            FirstRun: !onCli && store.CountParents() == 0,
            FirstParentOnCli: onCli,
            OnboardingNeeded: loggedIn && store.GetSetting(PolicyService.OnboardingSetting) is null && store.ListDevices().Count == 0,
            ServerVersion: ApiVersion.ProductVersion.ToString(),
            ApiVersion: ApiVersion.Current,
            Fingerprint: Pairing.Fingerprint(keys.TlsKeyHash),
            SelfSigned: keys.SelfSigned,
            Synced: loggedIn && store.Synced(),
            ViewMode: loggedIn && long.TryParse(ctx.User.FindFirst(AccountClaim)?.Value, out var uid) ? store.GetParent(uid)?.ViewMode : null,
            ResetByEmail: mail.On));
    }

    // Used when the email is unknown (or the parent has no password yet), so that it takes as long as a wrong password.
    static readonly string DummyHash = PasswordHash.Create(Guid.NewGuid().ToString());

    /// <summary>Clipped and without control characters, so that what someone typed cannot add lines to the log.</summary>
    static string Typed(string? s) => new((s ?? "").Trim().Take(64).Select(ch => char.IsControl(ch) ? '?' : ch).ToArray());

    static async Task<IResult> Login(HttpContext ctx, LoginBody body, Store store, WrongCodes wrong, ServerOptions o, ILogger<LoginBody> log)
    {
        if (store.CountParents() == 0)
            throw AdminException.Conflict(FirstParentOnCli(store) ? FirstParentOnCliMessage : "This server has no account yet. Reload the page to create the administrator.");
        var account = string.IsNullOrWhiteSpace(body.Email) ? null : store.GetParentByEmail(body.Email.Trim());
        bool ok = PasswordHash.Verify(body.Password ?? "", account?.PasswordHash is { Length: > 0 } hash ? hash : DummyHash);
        if (account is null || !ok || string.IsNullOrEmpty(body.Password))
        {
            log.LogWarning("Failed sign-in as '{Email}' from {Address}", Typed(body.Email), ctx.Connection.RemoteIpAddress);
            throw new AdminException(401, "Wrong email or password.");
        }
        CheckCode(ctx, store, wrong, o, account, body.Code, log);
        await SignInAsync(ctx, account);
        log.LogInformation("{Email} signed in from {Address}", account.Email, ctx.Connection.RemoteIpAddress);
        return Results.NoContent();
    }

    /// <summary>
    /// Two-step sign-in: a parent who turned it on also gives the code from their app, and each code works once. Asked
    /// only after the password (or the emailed link) was right, so the answer tells nobody which accounts use it. 403, not
    /// 401, because the page treats 401 as "signed out".
    /// </summary>
    static void CheckCode(HttpContext ctx, Store store, WrongCodes wrong, ServerOptions o, ParentRow parent, string? code, ILogger log)
    {
        if (parent.MfaSecret is not { } secret) return;
        var needCode = new Dictionary<string, object?> { ["needCode"] = true };
        if (string.IsNullOrWhiteSpace(code)) throw new AdminException(403, "Type the 6-digit code from your authenticator app.", needCode);
        if (wrong.Locked(parent.Id))
            throw new AdminException(429, $"Too many wrong codes. Wait {WrongCodes.Window.TotalMinutes:0} minutes and try again.", needCode);
        if (Totp.Match(secret, code, Now(o), parent.MfaLastStep) is { } step && store.UseMfaStep(parent.Id, step))
        {
            wrong.Clear(parent.Id);
            return;
        }
        wrong.Add(parent.Id);
        log.LogWarning("Wrong two-step sign-in code for {Email} from {Address}", parent.Email, ctx.Connection.RemoteIpAddress);
        throw new AdminException(403, "That code is wrong or was already used. Type the newest code from your authenticator app.", needCode);
    }

    /// <summary>
    /// First run: creates the first administrator and signs them in. Open to whoever opens a new server's page first,
    /// and refused as soon as any account exists.
    /// </summary>
    static async Task<IResult> Setup(HttpContext ctx, SetupBody body, Store store, ServerOptions o, ILogger<SetupBody> log)
    {
        var email = AdminValidation.ParentEmail(body.Email);
        var password = AdminValidation.ParentPassword(body.Password);
        if (FirstParentOnCli(store)) throw AdminException.Conflict(FirstParentOnCliMessage);   // no parent can pair a PC meanwhile: no race
        // A new family starts with the Simple view, where Getting started runs.
        var account = store.AddFirstAdmin(email, PasswordHash.Create(password), Now(o), ViewModes.Simple)
                      ?? throw AdminException.Conflict("This server already has at least one Admin Account. Sign in instead.");
        log.LogInformation("First administrator created: {Email}, from {Address}", account.Email, ctx.Connection.RemoteIpAddress);
        await SignInAsync(ctx, account);
        return Results.NoContent();
    }

    /// <summary>
    /// 7 days, renewed while the parent uses the page, and kept when the browser closes, so that a notification's
    /// Allow / Say no buttons work after a browser restart.
    /// </summary>
    static Task SignInAsync(HttpContext ctx, ParentRow account) => ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
        new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, account.Email), new Claim(AccountClaim, account.Id.ToString()),
             new Claim(PasswordVersionClaim, account.PasswordVersion.ToString())],
            CookieAuthenticationDefaults.AuthenticationScheme)),
        new AuthenticationProperties { IsPersistent = true });

    /// <summary>The cookie was checked against this account on this request.</summary>
    static ParentRow CurrentAccount(HttpContext ctx, Store store) =>
        long.TryParse(ctx.User.FindFirst(AccountClaim)?.Value, out var id) && store.GetParent(id) is { } a ? a
            : throw new AdminException(401, "Signed out.");

    static async Task<IResult> Logout(HttpContext ctx)
    {
        await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return Results.NoContent();
    }

    // ------------------------------------------------------------------ server settings, account, status bar

    static IResult GetServerSettings(HttpContext ctx, Store store, PolicyService policy, ServerKeys keys, ServerOptions o, Downloads downloads)
    {
        var me = CurrentAccount(ctx, store);
        return Results.Ok(new ServerSettingsView(policy.Hostname(), policy.ServerAddress(), o.Port, policy.FamilyTimeZone(),
            PolicyService.ServerTimeZone(), Now(o), me.Email, ApiVersion.ProductVersion.ToString(),
            Pairing.Fingerprint(keys.TlsKeyHash), keys.SelfSigned, o.DataDir,
            Synced: store.Synced(),
            SyncOpen: store.SyncChoice() is null && store.GetSetting(PolicyService.OnboardingSetting) is null && store.ListDevices().Count == 0,
            BuildDate: ApiVersion.BuildDate, AutoUpdate: AutoUpdate.On(store), AutoUpdateProblem: AutoUpdate.Problem(store, downloads.Setup()),
            Mfa: me.MfaSecret != null));
    }

    // ------------------------------------------------------------------ the HTTPS certificate (Settings)

    static CertificateView View(X509Certificate2 c, IReadOnlyList<string> names, int chain, DateTimeOffset now) => new(
        c.GetNameInfo(X509NameType.SimpleName, false) is { Length: > 0 } cn ? cn : c.Subject,
        c.GetNameInfo(X509NameType.SimpleName, true) is { Length: > 0 } issuer ? issuer : c.Issuer,
        names.ToList(), new DateTimeOffset(c.NotBefore.ToUniversalTime()), new DateTimeOffset(c.NotAfter.ToUniversalTime()),
        Pairing.Fingerprint(Pairing.KeyHash(c)), chain, (int)Math.Floor((c.NotAfter.ToUniversalTime() - now.UtcDateTime).TotalDays));

    /// <summary>Which certificate every connection gets, and the one a parent pasted (never its key).</summary>
    static CertificateSettingsView CertificateSettings(ServerKeys keys, PolicyService policy, ServerOptions o)
    {
        var now = Now(o);
        var uploaded = keys.Uploaded;
        var notes = new List<string>();
        var expected = policy.Hostname() is { Length: > 0 } hostname ? PolicyService.HostOf(hostname) : null;
        if (keys.UploadedLoadError is { } loadError)
            notes.Add($"The saved certificate can't be used any more ({loadError}). Paste it again.");
        if (uploaded != null)
        {
            var left = uploaded.Certificate.NotAfter.ToUniversalTime() - now.UtcDateTime;
            if (left <= TimeSpan.Zero) notes.Add($"This certificate expired on {uploaded.Certificate.NotAfter.ToUniversalTime():yyyy-MM-dd}. Paste a new one.");
            else if (left < TimeSpan.FromDays(30)) notes.Add($"This certificate expires in {(int)left.TotalDays} day{((int)left.TotalDays == 1 ? "" : "s")} ({uploaded.Certificate.NotAfter.ToUniversalTime():yyyy-MM-dd}). Paste a new one before then.");
            if (uploaded.Certificate.NotBefore.ToUniversalTime() > now.UtcDateTime.AddMinutes(5))
                notes.Add($"This certificate isn't valid before {uploaded.Certificate.NotBefore.ToUniversalTime():yyyy-MM-dd HH:mm} UTC.");
            if (expected != null && !IPAddress.TryParse(expected, out _) && !uploaded.Covers(expected))
                notes.Add($"This certificate doesn't cover this server's name ({expected}).");
        }
        string inUse = keys.FromCommandLine ? "commandLine" : uploaded != null ? "uploaded" : "own";
        var current = keys.TlsCertificate;
        return new CertificateSettingsView(inUse, expected,
            uploaded is null ? null : View(uploaded.Certificate, uploaded.Names, uploaded.Chain.Count, now),
            View(current, current.Extensions.OfType<X509SubjectAlternativeNameExtension>().SelectMany(e => e.EnumerateDnsNames()).ToList(), 0, now),
            keys.FromCommandLine ? o.CertPath : null, notes);
    }

    static IResult GetCertificate(ServerKeys keys, PolicyService policy, ServerOptions o) =>
        Results.Ok(CertificateSettings(keys, policy, o));

    /// <summary>
    /// Saves a pasted certificate and private key (PEM) after it checks that they belong together and can serve this
    /// server. The next connection gets it, and the server's own certificate is deleted. The key is never sent back.
    /// </summary>
    static IResult PutCertificate(HttpContext ctx, CertificateBody body, Store store, ServerKeys keys, PolicyService policy, ServerOptions o, ILogger<ServerKeys> log)
    {
        var me = CurrentAccount(ctx, store);
        if (keys.FromCommandLine)
            throw AdminException.Conflict($"This server was started with --cert ({o.CertPath}), which always wins. Start it without --cert and --key to manage the certificate here.");
        PemCertificate saved;
        try { saved = keys.SetUploaded(body.Certificate, body.PrivateKey, Now(o)); }
        catch (CertificateProblemException ex) { throw AdminException.BadRequest(ex.Message); }
        var c = saved.Certificate;
        log.LogInformation("{Username} saved an HTTPS certificate from {Address}: {Subject}, issued by {Issuer}, for {Names}, valid until {NotAfter:yyyy-MM-dd}, key {Key}; with {Chain} more in its chain. Every connection gets it; the server's own certificate is deleted",
            me.Email, ctx.Connection.RemoteIpAddress, c.Subject, c.Issuer, string.Join(", ", saved.Names), c.NotAfter.ToUniversalTime(),
            Pairing.Fingerprint(saved.KeyHash), saved.Chain.Count);
        return Results.Ok(CertificateSettings(keys, policy, o));
    }

    static IResult DeleteCertificate(HttpContext ctx, Store store, ServerKeys keys, PolicyService policy, ServerOptions o, ILogger<ServerKeys> log)
    {
        var me = CurrentAccount(ctx, store);
        if (keys.RemoveUploaded())
            log.LogInformation("{Username} removed the HTTPS certificate from Settings, from {Address}: every connection gets a new certificate of the server's own, key {Key}",
                me.Email, ctx.Connection.RemoteIpAddress, Pairing.Fingerprint(keys.TlsKeyHash));
        return Results.Ok(CertificateSettings(keys, policy, o));
    }

    // ------------------------------------------------------------------ Help › Report a problem

    static async Task<IResult> DiagnosticsPackage(Diagnostics diag, ServerOptions o, CancellationToken ct) => diag.On
        ? Results.File(await diag.PackageAsync(ct), "application/zip", $"kidsctrl-diagnostics-{o.Time.GetUtcNow():yyyyMMdd-HHmm}.zip")
        : throw new AdminException(404, "This server does not send bug reports.");

    static async Task<IResult> SendReport(HttpContext ctx, ReportBody body, Diagnostics diag, Store store, ILogger<Diagnostics> log, CancellationToken ct)
    {
        if (!diag.On) throw new AdminException(404, "This server does not send bug reports.");
        var description = (body.Description ?? "").Trim();
        if (description.Length == 0) throw AdminException.BadRequest("Tell us what went wrong.");
        if (description.Length > Diagnostics.MaxDescription) throw AdminException.BadRequest($"Use at most {Diagnostics.MaxDescription:N0} characters.");
        var email = AdminValidation.Email(body.Email);
        var who = CurrentAccount(ctx, store).Email;
        try
        {
            var id = await diag.SendAsync(description, email, ct);
            log.LogInformation("{Username} sent bug report {Id} with the logs", who, id);
            return Results.Ok(new ReportSent(id));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            log.LogWarning("{Username}'s bug report could not be sent: {Error}", who, ex.Message);
            // 429: the Worker's one report per 4 hours, in its own words.
            throw ex is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests }
                ? new AdminException(429, ex.Message) : new AdminException(502, "The report could not be sent: " + ex.Message);
        }
    }

    static IResult GetServerLog(RecentLog log) => Results.Ok(new ServerLogView(log.Level, RecentLog.Keep, log.Lines()));

    /// <summary>At once and after restarts. info, the default, is not stored.</summary>
    static IResult PutServerLog(ServerLogBody body, RecentLog log, Store store)
    {
        var level = body.Level?.Trim().ToLowerInvariant();
        if (level is null || !RecentLog.Levels.ContainsKey(level)) throw AdminException.BadRequest("level must be debug, info, warn or error.");
        if (level == RecentLog.DefaultLevel) store.DeleteSetting(RecentLog.LevelSetting); else store.SetSetting(RecentLog.LevelSetting, level);
        log.Level = level;
        return GetServerLog(log);
    }

    /// <summary>
    /// Every PC acts on the server's name and the family's time zone, so a real change publishes a new revision for every PC.
    /// </summary>
    static async Task<IResult> PatchServerSettings(HttpContext ctx, ServerSettingsPatch body, Store store, PolicyService policy, ServerKeys keys, ILogger<AutoUpdate> log)
    {
        if (body.AutoUpdate is { } auto && auto != AutoUpdate.On(store))
        {
            if (auto) store.DeleteSetting(AutoUpdate.OffSetting); else store.SetSetting(AutoUpdate.OffSetting, "1");
            log.LogInformation("{Username} turned automatic KidsCtrl updates {State}", CurrentAccount(ctx, store).Email, auto ? "on" : "off");
            if (!auto) await policy.WithdrawAutoUpdatesAsync();
        }
        var changes = new List<string>();
        string? hostname = null;
        if (body.Hostname != null)
        {
            hostname = AdminValidation.Hostname(body.Hostname);
            if (!string.Equals(hostname, policy.Hostname(), StringComparison.OrdinalIgnoreCase))
                changes.Add(hostname is null ? "Server name removed" : $"Server name set to {hostname}");
        }
        string? zone = null;
        if (body.TimeZone != null)
        {
            zone = AdminValidation.TimeZone(body.TimeZone);
            if (zone != policy.FamilyTimeZone()) changes.Add($"Family time zone set to {zone}");
        }
        void Apply(Tx tx)
        {
            if (body.Hostname != null)
            {
                if (hostname is null) store.DeleteSetting(PolicyService.HostnameSetting, tx);
                else store.SetSetting(PolicyService.HostnameSetting, hostname, tx);
            }
            // Stored even when it equals the server's own zone, so that moving the server later does not move the family.
            if (zone != null) store.SetSetting(PolicyService.TimeZoneSetting, zone, tx);
            // Chosen once, in the wizard.
            if (body.SyncSettings is { } sync) policy.ChooseSync(sync, tx);
            if (body.OnboardingDone == true)
            {
                if (store.SyncChoice(tx) is null && store.GetSetting(PolicyService.OnboardingSetting, tx) is null && store.ListDevices(tx).Count == 0)
                    policy.ChooseSync(false, tx);
                store.SetSetting(PolicyService.OnboardingSetting, "1", tx);
            }
        }
        if (changes.Count > 0) await policy.PublishAllAsync(string.Join("; ", changes), Apply);
        else { using var tx = store.Begin(); Apply(tx); tx.Commit(); }
        // The server's own certificate covers its name. It is issued again with the same key, so PCs keep trusting it.
        if (body.Hostname != null) keys.UpdateNames(hostname);
        return Results.NoContent();
    }

    /// <summary>A new email to sign in with. It needs the password, because the email is where password resets go.</summary>
    static async Task<IResult> PatchAccount(HttpContext ctx, AccountPatch body, Store store, ILogger<AccountPatch> log)
    {
        var me = CurrentAccount(ctx, store);
        var email = AdminValidation.ParentEmail(body.Email);
        // Not 401: the page treats that as "signed out".
        if (!PasswordHash.Verify(body.Password ?? "", me.PasswordHash)) throw AdminException.BadRequest("The password isn't right.");
        if (!store.SetParentEmail(me.Id, email)) throw AdminException.Conflict($"Another parent signs in with {email}.");
        log.LogInformation("{Old} now signs in as {New}", me.Email, email);
        await SignInAsync(ctx, store.GetParent(me.Id)!);   // the session names the new email
        return Results.NoContent();
    }

    /// <summary>Getting started: "Looks good", "Not for us", the tour, "Don't show again".</summary>
    static IResult SetOnboardingFlag(HttpContext ctx, OnboardingFlagBody body, Store store)
    {
        var me = CurrentAccount(ctx, store);
        if (body.Flag is not { } flag || !Onboarding.Flags.Contains(flag)) throw AdminException.BadRequest("Unknown Getting started flag.");
        store.SetOnboardingFlag(me.Id, flag);
        return Results.Ok(Onboarding.View(store, me.Id));
    }

    static IResult PutViewMode(HttpContext ctx, ViewModeBody body, Store store)
    {
        store.SetParentViewMode(CurrentAccount(ctx, store).Id, AdminValidation.ViewMode(body.Mode));
        return Results.NoContent();
    }

    /// <summary>This session stays signed in. Every other one is signed out.</summary>
    static async Task<IResult> ChangePassword(HttpContext ctx, PasswordChange body, Store store, Mail mail, ServerOptions o, ILogger<Mail> log)
    {
        var me = CurrentAccount(ctx, store);
        // Not 401: the page treats that as "signed out".
        if (!PasswordHash.Verify(body.Current ?? "", me.PasswordHash)) throw AdminException.BadRequest("The current password isn't right.");
        store.SetParentPassword(me.Id, PasswordHash.Create(AdminValidation.ParentPassword(body.Password)));
        await SignInAsync(ctx, store.GetParent(me.Id)!);
        if (mail.On) SendLater(log, "the password-changed email to " + me.Email, () => mail.SendChangedAsync(me, Now(o), default));
        return Results.NoContent();
    }

    // ------------------------------------------------------------------ two-step sign-in

    /// <summary>Turn on…: a new secret for the QR code. It counts only once <see cref="TurnOnMfa"/> gets a code from it.</summary>
    static IResult StartMfa(HttpContext ctx, Store store)
    {
        var me = CurrentAccount(ctx, store);
        if (me.MfaSecret != null) throw AdminException.Conflict("Two-step sign-in is already on.");
        var secret = Totp.NewSecret();
        store.SetMfaPending(me.Id, secret);
        return Results.Ok(new MfaSetupView(Totp.Base32(secret), Totp.KeyUri(me.Email, secret)));
    }

    /// <summary>
    /// The password, so that a stolen session cannot lock the parent out, and a code, so that the app surely has the
    /// secret. The parent's other sessions are signed out. This one stays.
    /// </summary>
    static async Task<IResult> TurnOnMfa(HttpContext ctx, MfaBody body, Store store, ServerOptions o, ILogger<MfaBody> log)
    {
        var me = CurrentAccount(ctx, store);
        // Not 401: the page treats that as "signed out".
        if (!PasswordHash.Verify(body.Password ?? "", me.PasswordHash)) throw AdminException.BadRequest("The password isn't right.");
        if (me.MfaSecret != null) throw AdminException.Conflict("Two-step sign-in is already on.");
        if (me.MfaPending is not { } pending) throw AdminException.BadRequest("Close this window and click Turn on… again.");
        if (Totp.Match(pending, body.Code, Now(o), 0) is not { } step)
            throw AdminException.BadRequest("That code isn't right. Type the code that the app shows now.");
        if (!store.TurnOnMfa(me.Id, pending, step))
            throw AdminException.Conflict("Two-step sign-in was started again in another window. Finish it there.");
        await SignInAsync(ctx, store.GetParent(me.Id)!);
        log.LogInformation("{Email} turned on two-step sign-in, from {Address}", me.Email, ctx.Connection.RemoteIpAddress);
        return Results.NoContent();
    }

    static async Task<IResult> TurnOffMfa(HttpContext ctx, MfaBody body, Store store, ILogger<MfaBody> log)
    {
        var me = CurrentAccount(ctx, store);
        if (!PasswordHash.Verify(body.Password ?? "", me.PasswordHash)) throw AdminException.BadRequest("The password isn't right.");
        store.TurnOffMfa(me.Id);
        await SignInAsync(ctx, store.GetParent(me.Id)!);
        log.LogInformation("{Email} turned off two-step sign-in, from {Address}", me.Email, ctx.Connection.RemoteIpAddress);
        return Results.NoContent();
    }

    // ------------------------------------------------------------------ more parents, password reset by email

    /// <summary>Sends in the background, so that the answer neither waits for ZeptoMail nor shows whether an email went out.</summary>
    static void SendLater(ILogger log, string what, Func<Task> send) => _ = Task.Run(async () =>
    {
        try { await send(); log.LogInformation("Sent {What}", what); }
        catch (Exception ex) { log.LogWarning("Could not send {What}: {Error}", what, ex.Message); }
    });

    /// <summary>
    /// The sign-in page's Reset password. The answer is the same whether or not a parent has that email, so that nobody
    /// learns who has an account here. Each parent gets at most <see cref="Mail.ResetsPerWindow"/> links in
    /// <see cref="Mail.ResetWindow"/>; the "reset" limit counts each address.
    /// </summary>
    static IResult RequestReset(HttpContext ctx, ResetRequestBody body, Store store, Mail mail, ServerOptions o, ILogger<Mail> log)
    {
        if (!mail.On) throw new AdminException(404, "This server can't send email. Ask the person who runs it to set a new password.");
        var now = Now(o);
        var parent = string.IsNullOrWhiteSpace(body.Email) ? null : store.GetParentByEmail(body.Email.Trim());
        if (parent is null)
            log.LogInformation("Password reset asked for '{Email}' from {Address}: no parent has that email", Typed(body.Email), ctx.Connection.RemoteIpAddress);
        else if (store.CountPasswordResets(parent.Id, now - Mail.ResetWindow) >= Mail.ResetsPerWindow)
            log.LogWarning("Password reset asked for {Email} from {Address}: not sent, {Count} links went out in the last {Minutes} minutes",
                parent.Email, ctx.Connection.RemoteIpAddress, Mail.ResetsPerWindow, Mail.ResetWindow.TotalMinutes);
        else
            SendLater(log, "a password reset link to " + parent.Email, () => mail.SendLinkAsync(store, parent, now, null, default));
        return Results.NoContent();
    }

    /// <summary>The form that an emailed link opens: uses up the link, sets the password and signs the parent in.</summary>
    static async Task<IResult> ConfirmReset(HttpContext ctx, ResetConfirmBody body, Store store, Mail mail, WrongCodes wrong, ServerOptions o, ILogger<Mail> log)
    {
        var password = AdminValidation.ParentPassword(body.Password);
        var now = Now(o);
        const string Expired = "This link has expired or was already used. Ask for a new one on the sign-in page.";
        // The code before the link is used up: an email account alone does not get past two-step sign-in.
        CheckCode(ctx, store, wrong, o, store.PeekPasswordReset(body.Token, now) ?? throw AdminException.BadRequest(Expired), body.Code, log);
        var parent = store.UsePasswordReset(body.Token, now) ?? throw AdminException.BadRequest(Expired);
        store.SetParentPassword(parent.Id, PasswordHash.Create(password));
        log.LogInformation("{Email} chose a password with an emailed link, from {Address}", parent.Email, ctx.Connection.RemoteIpAddress);
        await SignInAsync(ctx, store.GetParent(parent.Id)!);
        // An invited parent chose their first password: nothing changed.
        if (parent.PasswordHash.Length > 0 && mail.On)
            SendLater(log, "the password-changed email to " + parent.Email, () => mail.SendChangedAsync(parent, now, default));
        return Results.NoContent();
    }

    /// <summary>Settings › Parents: every parent account. All of them are administrators.</summary>
    static IResult ListParents(HttpContext ctx, Store store, Mail mail)
    {
        var me = CurrentAccount(ctx, store);
        return Results.Ok(new ParentsView(mail.On,
            store.ListParents().Select(p => new ParentView(p.Id, p.Email, p.Created, p.Id == me.Id, p.PasswordHash.Length == 0)).ToList()));
    }

    /// <summary>Creates the parent's account without a password and emails them a link to choose one. Again: a new link.</summary>
    static async Task<IResult> InviteParent(HttpContext ctx, InviteBody body, Store store, Mail mail, ServerOptions o, ILogger<Mail> log, CancellationToken ct)
    {
        var me = CurrentAccount(ctx, store);
        var email = AdminValidation.ParentEmail(body.Email);
        if (!mail.On)
            throw AdminException.Conflict($"This server can't send email. On the server, run: kidsctrl-server set-password --email {email} --password <a password>");
        var now = Now(o);
        var parent = store.GetParentByEmail(email) ?? store.AddParent(email, "", now, ViewModes.Simple)
                     ?? throw AdminException.Conflict($"{email} was added just now. Reload the page.");
        if (parent.PasswordHash.Length > 0) throw AdminException.Conflict($"{parent.Email} is already a parent here.");
        try { await mail.SendLinkAsync(store, parent, now, me.Email, ct); }
        catch (HttpRequestException ex)
        {
            log.LogWarning("Could not send {Email} an invitation: {Error}", parent.Email, ex.Message);
            throw new AdminException(502, $"The invitation could not be sent: {ex.Message}");
        }
        log.LogInformation("{Me} invited {Email}", me.Email, parent.Email);
        return Results.NoContent();
    }

    /// <summary>Removes another parent's account and signs it out everywhere. Nobody removes themselves, so one parent always stays.</summary>
    static IResult RemoveParent(HttpContext ctx, long id, Store store, ILogger<Mail> log)
    {
        var me = CurrentAccount(ctx, store);
        if (id == me.Id) throw AdminException.Conflict("You can't remove yourself. Another parent can.");
        var parent = store.GetParent(id) ?? throw AdminException.NotFound("That parent");
        if (!store.DeleteParent(id, me.Id)) throw AdminException.Conflict("Another parent removed you just now.");
        log.LogInformation("{Me} removed the admin user: {Email}", me.Email, parent.Email);
        return Results.NoContent();
    }

    /// <summary>A PC counts as online when it checked in within this time.</summary>
    public static readonly TimeSpan OnlineWindow = TimeSpan.FromMinutes(30);

    static IResult Status(Store store, PolicyService policy, ServerOptions o, RecentErrors errors, ServerKeys keys)
    {
        var now = Now(o);
        var zone = policy.FamilyTimeZone();
        var devices = store.ListDevices();
        var problems = new List<StatusProblem>();
        foreach (var d in devices)
        {
            var family = d.Status?.Family;
            if (family?.TimeZoneMatches == false)
                problems.Add(new("warning", $"{d.Name}: Windows is set to {d.Status!.TimeZone?.Name ?? d.Status.TimeZone?.Id ?? "another time zone"}, not the family's time zone ({zone}).", d.Id));
            if (family?.TimeZoneFixError is { } fixError) problems.Add(new("warning", $"{d.Name}: couldn't set the time zone: {fixError}", d.Id));
            if (family?.AddressProblem is { } addressProblem) problems.Add(new("warning", $"{d.Name}: {addressProblem}", d.Id));
            if (d.Status?.FirefoxInstalled == false)
                problems.Add(new("warning", $"{d.Name}: Firefox isn't installed. Website filtering, including YouTube, works only in Firefox. Install it from Settings.", Page: "settings"));
            var alerts = store.CountAlerts(d.Id, d.AlertsSeen);
            if (alerts > 0) problems.Add(new("error", $"{d.Name}: {alerts} alert{(alerts == 1 ? "" : "s")}. See its Event log tab.", d.Id));
        }
        if (keys.Uploaded is { } uploaded)
        {
            var left = uploaded.Certificate.NotAfter.ToUniversalTime() - now.UtcDateTime;
            if (left <= TimeSpan.Zero) problems.Add(new("error", $"The HTTPS certificate expired on {uploaded.Certificate.NotAfter.ToUniversalTime():yyyy-MM-dd}. Paste a new one under Settings › HTTPS certificate, in the Advanced view."));
            else if (left < TimeSpan.FromDays(30)) problems.Add(new("warning", $"The HTTPS certificate expires in {(int)left.TotalDays} day{((int)left.TotalDays == 1 ? "" : "s")}. Paste a new one under Settings › HTTPS certificate, in the Advanced view."));
        }
        if (store.CountKeptToReview() is > 0 and var keptBlocks)
            problems.Add(new("warning", keptBlocks == 1
                ? "A program was kept blocked when a PC joined. See House rules › Rules."
                : $"{keptBlocks} programs were kept blocked when a PC joined. See House rules › Rules.",
                Page: "house/rules"));
        var recent = errors.Since(now - TimeSpan.FromDays(1));
        if (recent.Count > 0)
            problems.Add(new("error", $"{recent.Count} server error{(recent.Count == 1 ? "" : "s")} in the last 24 hours. Latest ({recent[^1].Time.ToUniversalTime():HH:mm} UTC): {recent[^1].Message}"));
        bool Online(DeviceRow d) => d.LastSeen is { } seen && now - seen <= OnlineWindow;
        var familyDowntime = store.Synced() ? store.GetShared().Downtime : null;
        return Results.Ok(new StatusView(now, zone, devices.Count(Online), devices.Count, problems, ApiVersion.ProductVersion.ToString(),
            devices.Select(d => new StatusPc(d.Id, d.Name, Online(d))).ToList(), familyDowntime is { Enabled: true } ? familyDowntime.Week : null));
    }

    static async Task<IResult> InstallFirefox(string id, PolicyService policy) =>
        Results.Ok(new RevisionChange(await policy.InstallFirefoxAsync(id)));

    static async Task<IResult> FixTimeZone(string id, PolicyService policy)
    {
        policy.Device(id);
        return Results.Ok(new RevisionChange(await policy.FixTimeZoneAsync(id)));
    }

    // ------------------------------------------------------------------ pairing codes

    static string Format(string normalized) => $"{normalized[..4]}-{normalized[4..8]}-{normalized[8..]}";

    static IResult ListCodes(Store store, ServerOptions o) =>
        Results.Ok(store.ActivePairingCodes(Now(o)).Select(c => new PairingCodeView(c.Id, Format(c.Code), c.Expires)).ToList());

    static IResult CreateCode(Store store, ServerOptions o)
    {
        var now = Now(o);
        store.PurgeExpiredPairingCodes(now);
        var code = Pairing.NewCode();
        var expires = now + Pairing.CodeLifetime;
        var id = store.AddPairingCode(Pairing.NormalizeCode(code), now, expires);
        return Results.Ok(new PairingCodeView(id, code, expires));
    }

    static IResult DeleteCode(long id, Store store) =>
        store.DeletePairingCode(id) ? Results.NoContent() : throw AdminException.NotFound("Pairing code");

    // ------------------------------------------------------------------ devices

    static DeviceSummaryView Summary(DeviceRow d, Store store, AgentHub hub, PolicyService policy) => new(
        d.Id, d.Name, hub.IsOnline(d.Id), d.LastSeen, d.Created, d.AgentVersion, d.Os, d.Mode, d.DefaultAction, d.AppliedRevision,
        LatestRevision: store.LatestRevision(d.Id),
        PendingRequests: store.CountPendingRequests(d.Id),
        NewPrograms: store.CountNewPrograms(d.Id),
        Alerts: store.CountAlerts(d.Id, d.AlertsSeen),
        d.LastScan, d.InitialPolicy, WithPartlyFollowed(d, policy),
        Children: store.GetUsers(d.Id).Where(u => u.IsChild).Select(u => u.Name).ToList(),
        Downtime: policy.DowntimeNow(d).State,
        ProgramsChanged: store.InventoryChanged(d.Id),
        Off: policy.IsOff(d) ? d.Off : null, OffSupported: PolicyService.OffSupported(d), MinOffVersion: PolicyService.OffAgentVersion.ToString(),
        FirefoxAskedAt: d.InstallFirefoxAt);

    /// <summary>Adds the rules the PC's agent follows only in part (too old for them).</summary>
    static AgentStatus? WithPartlyFollowed(DeviceRow d, PolicyService policy)
    {
        if (d.Status is not { } status || policy.PartlyFollowed(d) is not { Count: > 0 } partly) return d.Status;
        status.UnsupportedRules = status.UnsupportedRules.Concat(partly.Select(r => new UnsupportedRule
            { Id = r.Id, Text = r.ToString(), Reason = $"allows only the programs themselves: what they start needs KidsCtrl {PolicyService.ChildrenAgentVersion}" })).ToList();
        return status;
    }

    static IResult ListDevices(Store store, AgentHub hub, PolicyService policy) => Results.Ok(store.ListDevices().Select(d => Summary(d, store, hub, policy)).ToList());

    /// <summary>The first agent version that enforces downtime.</summary>
    static readonly Version DowntimeAgentVersion = new(0, 6, 0);

    static IResult GetDevice(string id, PolicyService policy, Store store, AgentHub hub, GatewaySync gateway, Downloads downloads, ServerOptions o)
    {
        var d = policy.Device(id);
        var setup = downloads.Setup();
        return Results.Ok(new DeviceView(Summary(d, store, hub, policy), store.GetUsers(id),
            new DeviceSettingsView(d.Mode, d.DefaultAction, d.Web, d.YouTube, UtilityView.For(d), d.Logging ?? LogSettings.Default,
                LogsSupported: Version.TryParse(d.AgentVersion, out var av) && av >= PolicyService.LogsAgentVersion,
                Categories: gateway.Status(d), WebSupported: av != null && av >= WebAgentVersion,
                Client: new ClientUpdateView(setup?.Version, av != null && setup?.DueFor(av, downtime: true) == true, PolicyService.PendingUpdate(d),
                    PolicyService.UpdateSupported(d),
                    PolicyService.UpdateAgentVersion.ToString(), Auto: AutoUpdate.Problem(store, setup) is null),
                BlockOtherBrowsers: policy.BlocksOtherBrowsers(id)),
            d.Browsers, Downtime(d, policy, store, o), Limits(d, policy, store)));
    }

    /// <summary>The first agent version with time limits.</summary>
    static readonly Version LimitsAgentVersion = new(0, 25, 0);

    /// <summary>
    /// The categories, today on the limits' clock, where each child stands today (as the PC last reported) and today's
    /// extra time.
    /// </summary>
    static LimitsView Limits(DeviceRow d, PolicyService policy, Store store)
    {
        var today = policy.LimitToday(d);
        var names = store.GetUsers(d.Id).ToDictionary(u => u.Sid, u => u.Name, StringComparer.OrdinalIgnoreCase);
        var states = (d.Status?.Limits ?? []).Where(_ => d.Limits != null).ToList();
        foreach (var s in states) s.UserName = s.UserSid is { } sid && names.TryGetValue(sid, out var n) ? n : s.UserName;
        return new LimitsView(d.Limits?.CategoriesOnly() ?? new LimitSettings(), today, states,
            d.LimitExtra.Where(e => e.Day == today).ToList(), LimitRules.ExtraChoices.ToList(),
            AgentSupported: Version.TryParse(d.AgentVersion, out var v) && v >= LimitsAgentVersion, MinAgentVersion: LimitsAgentVersion.ToString());
    }

    static async Task<IResult> AddTime(string id, AddTimeBody body, PolicyService policy) =>
        Results.Ok(new RevisionChange(await policy.AddTimeAsync(id, body.UserSid, body.CategoryId, body.Minutes)));

    /// <summary>The first agent version with the category filter and web activity.</summary>
    static readonly Version WebAgentVersion = new(0, 11, 0);

    static DowntimeView Downtime(DeviceRow d, PolicyService policy, Store store, ServerOptions o)
    {
        // Synced settings: the family's schedule, on the family's time zone.
        var schedule = policy.Schedule(d.Downtime ?? new DowntimeSettings());
        if (schedule.TimeZone is null && schedule.TimeZoneIana is null && d.Status?.TimeZone is { } pc)
            (schedule.TimeZone, schedule.TimeZoneIana, schedule.TimeZoneName) = (pc.Id, pc.Iana, pc.Name);
        var zone = DowntimeRules.Zone(schedule, TimeZoneInfo.Utc);
        var now = TimeZoneInfo.ConvertTime(Now(o), zone);
        var (state, fromPc) = policy.DowntimeNow(d);
        return new DowntimeView(schedule, state, fromPc, d.Status?.TimeZone,
            NowMinuteOfWeek: DowntimeRules.DayIndex(now.DayOfWeek) * 24 * 60 + now.Hour * 60 + now.Minute,
            ClockOffsetMinutes: (int)now.Offset.TotalMinutes,
            PasswordSet: store.GetSetting(PolicyService.UnlockPasswordSetting) != null,
            AgentSupported: Version.TryParse(d.AgentVersion, out var v) && v >= DowntimeAgentVersion,
            MinAgentVersion: DowntimeAgentVersion.ToString(),
            LockSupported: PolicyService.LockSupported(d), MinLockVersion: PolicyService.LockAgentVersion.ToString(),
            LockEnd: DowntimeRules.LockEnd(schedule, Now(o), TimeZoneInfo.Utc));
    }

    /// <summary>Newest first, from <paramref name="level"/> up (default: everything kept).</summary>
    static IResult ListLogs(string id, string? level, int? limit, Store store, PolicyService policy)
    {
        var d = policy.Device(id);
        var lines = store.ListLogs(id, LogLevels.Normalize(level), Math.Clamp(limit ?? LogLimits.Kept, 1, LogLimits.Kept))
            .Select(l => new LogView(l.Time, l.Received, l.Level, l.Source, l.Message)).ToList();
        return Results.Ok(new LogsView(lines, d.Logging ?? LogSettings.Default, LogLimits.Kept,
            Version.TryParse(d.AgentVersion, out var v) && v >= PolicyService.LogsAgentVersion));
    }

    static IResult ClearLogs(string id, Store store, PolicyService policy)
    {
        policy.Device(id);
        return Results.Ok(new UpdatedCount(store.ClearLogs(id)));
    }

    static async Task<IResult> PatchDevice(HttpContext ctx, string id, DevicePatch patch, PolicyService policy, GatewaySync gateway, Store store)
    {
        // The Simple view can change a PC's name, mode and house rules. Its technical settings are Advanced only.
        if ((patch.DefaultAction != null || patch.Utilities != null || patch.Logging != null) && AdvancedOnlyFilter.IsSimple(ctx, store))
            throw new AdminException(403, AdvancedOnlyFilter.Message);
        var revision = await policy.ChangeSettingsAsync(id, patch);
        // The PC's rule at Cloudflare follows the categories.
        if (patch.Web != null || patch.Name != null) gateway.Request();
        return revision is long r ? Results.Ok(new RevisionChange(r)) : Results.NoContent();
    }

    static async Task<IResult> DeleteDevice(string id, Store store, AgentHub hub, GatewaySync gateway)
    {
        if (!store.DeleteDevice(id)) throw AdminException.NotFound("PC");
        await hub.DisconnectAsync(id);
        gateway.Request();   // its Gateway location and rule go too
        return Results.NoContent();
    }

    static async Task<IResult> PutUser(string id, string sid, UserPatch body, PolicyService policy) =>
        Results.Ok(new RevisionChange(await policy.SetChildAsync(id, sid, body.IsChild)));

    // ------------------------------------------------------------------ programs

    /// <summary>In days.</summary>
    const int ProgramUsageDays = 30;

    /// <summary>
    /// Grouped by app: new first, then apps with something blocked, then by name. What KidsCtrl's built-in policy decides
    /// is only counted.
    /// </summary>
    static IResult ListPrograms(string id, bool? removed, Store store, PolicyService policy, ServerOptions o)
    {
        var (shown, hidden) = ProgramRows(policy.Device(id), removed == true, anyAccount: false, store.GetRuleOrigins(), store, policy, o);
        return Results.Ok(new ProgramListView(Grouped(shown, store.AllAppInfo()), shown.Count, hidden, AppCategorizer.On(store)));
    }

    /// <summary>
    /// A PC's listed programs, each with its app and install, and how many are not listed. <paramref name="anyAccount"/>:
    /// group apps in an account's profile as that place in any account's profile (the shared list).
    /// </summary>
    static (List<(AppFolder App, ProgramView View, InstallRow? Install)> Shown, int Hidden) ProgramRows(DeviceRow dev, bool removed, bool anyAccount,
        IReadOnlyDictionary<string, RuleOrigin> origins, Store store, PolicyService policy, ServerOptions o)
    {
        var id = dev.Id;
        var matcher = policy.ChildMatcher(dev);
        var today = DateOnly.FromDateTime(Now(o).UtcDateTime);
        var used = store.ProgramUsedTotals(id, today.AddDays(-ProgramUsageDays + 1).ToString("yyyy-MM-dd"));
        // An allowed install is one app: the installer and what it installed, wherever the files are.
        var installs = store.GetInstalls(id).ToDictionary(i => i.Report.Id, StringComparer.Ordinal);
        var installers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var i in installs.Values.OrderBy(i => i.Created)) installers[i.Report.Installer.Path] = i.Report.Id;
        // An install's own rules group its programs even when another rule decides them now.
        var installRules = installs.Count == 0 ? [] : store.GetRules(id).Where(r => r.Source == RuleSource.Installer && r.InstallId != null && r.IsSupported).ToList();
        var shown = new List<(AppFolder App, ProgramView View, InstallRow? Install)>();
        int hidden = 0;
        foreach (var row in store.GetInventory(id, removed))
        {
            var item = row.Item;
            var decision = policy.Evaluate(matcher, item);
            if (!PolicyService.ShownToParent(decision, matcher, item)) { hidden++; continue; }
            var view = new ProgramView(item.Path, item.Title, item.FileName, item.ToFileFacts().Signer?.DisplayName, item.CompanyName, item.FileVersion,
                item.SignatureStatus, item.PackageFamilyName, item.Source, item.UserWritable, row.IsNew, row.Removed, row.FirstSeen, row.LastSeen,
                DecisionView.From(decision, origins), row.LastRun, used.TryGetValue(item.Path, out var u) ? u : null, row.SafetyLevel, row.About);
            var installId = decision.Rule?.Source == RuleSource.Installer ? decision.Rule.InstallId
                : item.InstallId ?? installers.GetValueOrDefault(item.Path)
                  ?? installRules.FirstOrDefault(r => ProgramMatcher.Matches(r, item.ToProgramFacts(PolicyDefaults.ChildPlaceholderSid), new Lazy<FileFacts>(item.ToFileFacts), out _))?.InstallId;
            var install = installId != null && installs.TryGetValue(installId, out var inst) ? inst : null;
            shown.Add((AppFolders.Of(anyAccount ? WinPath.AnyAccount(item.Path) : item.Path, item.PackageFamilyName, item.DisplayName), view, install));
        }
        return (shown, hidden);
    }

    /// <summary>On the shared list, a program is blocked when any PC that has it blocks it.</summary>
    static bool IsBlocked(ProgramView p) => p.On?.Any(x => x.Block) ?? p.Decision.Block;

    /// <summary>The key that the AI's notes use (app_info).</summary>
    static string AnyAccountKey(string key) => key.StartsWith("package:", StringComparison.Ordinal) ? key : WinPath.AnyAccount(key).ToLowerInvariant();

    static List<ProgramGroupView> Grouped(IEnumerable<(AppFolder App, ProgramView View, InstallRow? Install)> shown, Dictionary<string, AppInfoRow> info) =>
        shown.GroupBy(x => x.Install is { } i ? "install:" + i.Report.Id : x.App.Key).Select(g =>
        {
            AppInfoView? Info(string? key) => key != null && info.TryGetValue(AnyAccountKey(key), out var row) ? AppInfoView.From(row) : null;
            var app = g.First().App;
            var install = g.First().Install;
            var programs = g.Select(x => x.View).OrderByDescending(p => p.IsNew).ThenBy(p => p.Path, StringComparer.OrdinalIgnoreCase).ToList();
            var publisher = programs.Select(p => p.Publisher).Where(p => p != null).GroupBy(p => p).OrderByDescending(x => x.Count()).FirstOrDefault()?.Key;
            var usedTotal = programs.Any(p => p.Used != null) ? programs.Sum(p => p.Used ?? 0) : (long?)null;
            if (install?.Report is { } r)
            {
                var folders = r.Folders.Count > 0 ? r.Folders : g.Select(x => x.App.Folder).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                // Its own Allow…/Block… offer the whole install.
                var appKeys = g.Where(x => x.App.RuleFolder || x.App.PackageFamilyName != null).Select(x => x.App.Key).Distinct().ToList();
                return new ProgramGroupView(g.Key, r.Name ?? r.Installer.Title, folders[0], true, null, publisher,
                    programs.Count(p => !IsBlocked(p)), programs.Count(IsBlocked), programs.Count(p => p.IsNew), usedTotal,
                    programs.Max(p => p.LastRun), programs, r.Id, r.Installer.FileName, folders, r.Started, appKeys, Info(appKeys.FirstOrDefault()));
            }
            return new ProgramGroupView(app.Key, app.Name, app.Folder, app.RuleFolder, app.PackageFamilyName, publisher,
                programs.Count(p => !IsBlocked(p)), programs.Count(IsBlocked), programs.Count(p => p.IsNew), usedTotal,
                programs.Max(p => p.LastRun), programs, Info: Info(app.Key));
        }).OrderByDescending(g => g.New > 0).ThenByDescending(g => g.Blocked > 0).ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToList();

    static IResult MarkSeen(string id, PathsBody body, Store store, PolicyService policy)
    {
        policy.Device(id);
        return Results.Ok(new UpdatedCount(store.MarkProgramsSeen(id, body.Paths)));
    }

    static IResult Choices(string id, string path, string? action, Store store, PolicyService policy)
    {
        policy.Device(id);
        var row = store.GetInventoryItem(id, path) ?? throw AdminException.NotFound("Program");
        var a = LenientEnumConverter<RuleAction>.Parse(action ?? "allow", RuleAction.Unknown);
        if (a == RuleAction.Unknown) throw AdminException.BadRequest("action must be allow or block.");
        return Results.Ok(policy.Choices(id, row.Item, a, current: true));
    }

    /// <summary>
    /// The Simple view's Allow on a blocked app: the dialog's recommended choice, for this PC or, with synced settings,
    /// for all of them.
    /// </summary>
    static async Task<IResult> AllowProgram(string id, ProgramPathBody body, Store store, PolicyService policy)
    {
        policy.Device(id);
        var row = store.GetInventoryItem(id, body.Path ?? "") ?? throw AdminException.NotFound("Program");
        var choice = policy.Choices(id, row.Item, RuleAction.Allow).Choices.FirstOrDefault(c => c.Recommended)
                     ?? throw AdminException.Conflict("There is no rule to suggest for this program. Switch the View to Advanced to choose one.");
        var rule = new RuleBody { Action = RuleAction.Allow, Type = choice.Rule.Type, Value = choice.Rule.Value, Conditions = choice.Rule.Conditions, AllowChildren = choice.Rule.AllowChildren };
        return Results.Ok(await policy.AddRuleAsync(store.Synced() ? null : id, rule));
    }

    /// <summary>Nothing is saved. <paramref name="ruleId"/>: the rule being edited.</summary>
    static IResult CheckRule(string id, string? ruleId, RuleBody body, PolicyService policy) => Results.Ok(policy.CheckRule(id, body, ruleId));

    // ------------------------------------------------------------------ rules

    static IResult ListRules(string id, Store store, PolicyService policy)
    {
        policy.Device(id);
        var origins = store.GetRuleOrigins();
        return Results.Ok(store.GetRules(id).Select(r => RuleView.From(r, origins)).ToList());
    }

    static async Task<IResult> AddRule(string id, RuleBody body, PolicyService policy) => Results.Ok(await policy.AddRuleAsync(id, body));

    static async Task<IResult> UpdateRule(string id, string ruleId, RuleBody body, PolicyService policy) =>
        Results.Ok(await policy.UpdateRuleAsync(id, ruleId, body));

    static async Task<IResult> DeleteRule(string id, string ruleId, PolicyService policy) =>
        Results.Ok(new RevisionChange(await policy.DeleteRuleAsync(id, ruleId)));

    // ------------------------------------------------------------------ activity and history

    static IResult ListEvents(string id, string? type, DateTimeOffset? before, int? limit, Store store, PolicyService policy)
    {
        policy.Device(id);
        return Results.Ok(store.ListEvents(id, string.IsNullOrEmpty(type) ? null : type, before, Math.Clamp(limit ?? 200, 1, 1000))
            .Select(r => new EventView(r.Event, r.Received)).ToList());
    }

    static IResult AlertsSeen(string id, Store store, PolicyService policy, ServerOptions o)
    {
        policy.Device(id);
        store.SetAlertsSeen(id, Now(o));
        return Results.NoContent();
    }

    static IResult PolicyHistory(string id, Store store, PolicyService policy)
    {
        policy.Device(id);
        return Results.Ok(store.ListRevisions(id, 200).Select(r => new RevisionSummaryView(r.Revision, r.Created, r.Reason)).ToList());
    }

    static IResult PolicyRevision(string id, long revision, Store store)
    {
        var row = store.GetRevision(id, revision) ?? throw AdminException.NotFound("Revision");
        var env = SignedPolicy.Parse(row.EnvelopeJson);
        var json = Encoding.UTF8.GetString(Convert.FromBase64String(env.Payload));
        return Results.Ok(new RevisionView(row.Revision, row.Created, row.Reason, Policy.Parse(json)));
    }

    /// <summary><paramref name="reportOnly"/>: show the results on the Programs tab instead of adding them to the PC's list as new.</summary>
    static async Task<IResult> Rescan(string id, bool? reportOnly, PolicyService policy, AgentHub hub)
    {
        policy.Device(id);
        if (!hub.IsOnline(id)) throw AdminException.Conflict("The PC is offline. Ask again when it's online.");
        await hub.SendAsync(id, new WsMessage { Type = WsMessage.Rescan, ReportOnly = reportOnly == true ? true : null });
        return Results.NoContent();
    }

    /// <summary>
    /// What the latest scan found that is not on the PC's list (204 when none). Like the list, it leaves out what the
    /// built-in policy decides.
    /// </summary>
    static IResult GetScanResults(string id, Store store, PolicyService policy)
    {
        var dev = policy.Device(id);
        if (store.GetScanResults(id) is not { } results) return Results.NoContent();
        var listed = store.GetInventory(id).Select(r => r.Item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var matcher = policy.ChildMatcher(dev);
        var programs = new List<ScanResultView>();
        int hidden = 0;
        foreach (var item in results.Programs.Where(p => !listed.Contains(p.Path)))
        {
            var decision = policy.Evaluate(matcher, item);
            if (!PolicyService.ShownToParent(decision, matcher, item)) { hidden++; continue; }
            programs.Add(new ScanResultView(item.Path, item.Title, AppFolders.Of(item.Path, item.PackageFamilyName, item.DisplayName).Name,
                item.ToFileFacts().Signer?.DisplayName ?? item.CompanyName, item.FileVersion, DecisionView.From(decision)));
        }
        return Results.Ok(new ScanResultsView(results.ScannedAt, programs.OrderBy(p => p.App, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.Path, StringComparer.OrdinalIgnoreCase).ToList(), hidden));
    }

    static IResult DismissScanResults(string id, Store store, PolicyService policy)
    {
        policy.Device(id);
        store.ClearScanResults(id);
        return Results.NoContent();
    }

    // ------------------------------------------------------------------ screen time

    /// <summary><paramref name="today"/> is the parent's local date, sent by the page.</summary>
    static IResult UsageOverview(string? today, UsageReports reports, ServerOptions o) =>
        Results.Ok(reports.Overview(today is null ? DateOnly.FromDateTime(Now(o).UtcDateTime) : UsageReports.ParseDay(today, "today")));

    static IResult DeviceUsage(string id, string? user, string? from, string? to, PolicyService policy, UsageReports reports, ServerOptions o)
    {
        var dev = policy.Device(id);
        var today = DateOnly.FromDateTime(Now(o).UtcDateTime);
        var end = to is null ? today : UsageReports.ParseDay(to, "to");
        var start = from is null ? end : UsageReports.ParseDay(from, "from");
        return Results.Ok(reports.Report(dev, user, start, end));
    }

    const int SearchesShown = 500;
    const int VideosShown = 200;
    /// <summary>The first agent version that counts YouTube videos and songs.</summary>
    static readonly Version VideosAgentVersion = new(0, 16, 0);

    /// <summary>
    /// Over the PC's days (default today): one account's activity when <paramref name="user"/> is given, else every child's.
    /// </summary>
    static async Task<IResult> DeviceWeb(string id, string? user, string? from, string? to, PolicyService policy, Store store, GatewaySync gateway,
        SiteClassifier classifier, ServerOptions o, CancellationToken ct)
    {
        var dev = policy.Device(id);
        var today = DateOnly.FromDateTime(Now(o).UtcDateTime);
        var end = to is null ? today : UsageReports.ParseDay(to, "to");
        var start = from is null ? end : UsageReports.ParseDay(from, "from");
        if (start > end) (start, end) = (end, start);
        string Day(DateOnly d) => d.ToString(UsageRules.DayFormat, System.Globalization.CultureInfo.InvariantCulture);
        // The PC's children first, then anyone else with activity in the last 90 days.
        var accounts = store.GetUsers(id).Where(u => u.IsChild).Select(u => new WebAccountView(u.Sid, u.Name)).ToList();
        foreach (var (sid, name) in store.WebAccounts(id, Day(today.AddDays(-90))))
            if (!accounts.Any(a => a.Sid.Equals(sid, StringComparison.OrdinalIgnoreCase))) accounts.Add(new WebAccountView(sid, name));
        var sid0 = string.IsNullOrEmpty(user) ? null : user;
        var totals = store.WebSites(id, sid0, Day(start), Day(end));
        var info = store.SiteInfo(totals.Select(t => t.Host));
        var catalog = (await gateway.CatalogAsync(ct)).Catalog;
        bool on = gateway.Account() != null;
        bool filterOn = on && store.GetGatewayDevice(id)?.Filter != null;
        var sites = totals.Select(t =>
        {
            var row = info.GetValueOrDefault(t.Host);
            var lookup = row?.Categories != null ? "known" : !on ? "off" : row?.Error != null ? "failed" : "waiting";
            var now = SiteClassifier.StatusNow(dev, t.Host, filterOn, row?.Categories, catalog);
            return new SiteView(t.Host, t.Pages, t.Seconds, t.Blocked, t.LastDay, t.Last, t.FirstDay, SiteCategories(catalog, row?.Categories), lookup,
                now.Blocked switch { true => "blocked", false => "allowed", null => "unknown" }, now.Why);
        }).ToList();
        var searches = store.WebSearches(id, sid0, Day(start), Day(end), SearchesShown)
            .Select(q => new SearchView(q.Time, q.UserName, q.Engine, q.Query)).ToList();
        var videos = store.WebVideos(id, sid0, Day(start), Day(end), VideosShown)
            .Select(x => (x.Kind, View: new VideoView(x.VideoId, x.Title, x.Channel, x.Artist, x.Album, x.Seconds, x.LastDay, x.Last, x.Days,
                (x.Kind == VideoKinds.Music ? "https://music.youtube.com/watch?v=" : "https://www.youtube.com/watch?v=") + x.VideoId))).ToList();
        var agent = Version.TryParse(dev.AgentVersion, out var v) ? v : null;
        return Results.Ok(new WebActivityView(accounts, sid0, Day(start), Day(end), sites, searches, store.WebUpdated(id),
            Supported: agent != null && agent >= WebAgentVersion, SiteLookups(store, classifier),
            Videos: videos.Where(x => x.Kind == VideoKinds.Video).Select(x => x.View).ToList(),
            Music: videos.Where(x => x.Kind == VideoKinds.Music).Select(x => x.View).ToList(),
            VideosSupported: agent != null && agent >= VideosAgentVersion,
            LimitCategories: LimitSiteCategories(dev, totals)));
    }

    /// <summary>
    /// Each category's websites: time and visits, each site in the categories of its most specific entry. Null when the PC
    /// has no categories.
    /// </summary>
    static List<CategoryUsageView>? LimitSiteCategories(DeviceRow dev, List<SiteTotal> totals)
    {
        if (dev.Limits is not { Categories.Count: > 0 } limits) return null;
        var owners = totals.Select(t => (Site: t, Categories: LimitRules.CategoriesOfHost(limits.Categories, t.Host).Select(c => c.Id).ToHashSet())).ToList();
        return limits.Categories.Select(c =>
        {
            var mine = owners.Where(o => o.Categories.Contains(c.Id)).Select(o => o.Site).ToList();
            return new CategoryUsageView(c.Id, c.Name, mine.Sum(t => t.Seconds), 0, mine.Sum(t => t.Pages + t.Blocked), mine.Count);
        }).ToList();
    }

    /// <summary>The most specific ones (a subcategory, not also its parent).</summary>
    static List<SiteCategoryView> SiteCategories(WebCategoryCatalog catalog, List<int>? ids) =>
        ids is null ? [] : SiteClassifier.MostSpecific(catalog, ids).Select(x => new SiteCategoryView(x.Category.Id, x.Category.Name, x.Parent?.Name)).ToList();

    /// <summary>Allow or block a website on this PC, or its category.</summary>
    static async Task<IResult> GetSiteChoices(string id, string host, PolicyService policy, Store store, GatewaySync gateway, CancellationToken ct)
    {
        var (dev, h, filterOn, cloudflareOn, ids, catalog) = await SiteFacts(id, host, policy, store, gateway, ct);
        return Results.Ok(SiteChoices.For(dev, h, filterOn, cloudflareOn, ids, catalog));
    }

    /// <summary>A change to the PC's Websites settings.</summary>
    static async Task<IResult> ApplySiteChoice(string id, string host, SiteChoiceBody body, PolicyService policy, Store store, GatewaySync gateway,
        CancellationToken ct)
    {
        var (dev, h, filterOn, cloudflareOn, ids, catalog) = await SiteFacts(id, host, policy, store, gateway, ct);
        var patch = SiteChoices.Patch(dev, h, body.Choice ?? "", filterOn, cloudflareOn, ids, catalog)
                    ?? throw AdminException.Conflict("That choice isn't available any more. Reload the page and try again.");
        await policy.ChangeSettingsAsync(id, patch);
        gateway.Request();   // the PC's rule at Cloudflare follows
        (dev, h, filterOn, cloudflareOn, ids, catalog) = await SiteFacts(id, host, policy, store, gateway, ct);
        return Results.Ok(SiteChoices.For(dev, h, filterOn, cloudflareOn, ids, catalog));
    }

    static async Task<(DeviceRow Dev, string Host, bool FilterOn, bool CloudflareOn, List<int>? Ids, WebCategoryCatalog Catalog)> SiteFacts(
        string id, string host, PolicyService policy, Store store, GatewaySync gateway, CancellationToken ct)
    {
        var dev = policy.Device(id);
        var h = WebActivityRules.Host(host) ?? throw AdminException.BadRequest("That isn't a website's name.");
        // A refused token: the PC's filter stays on, but no choice can change its categories.
        bool cloudflareOn = GatewaySync.Status(store).IsOn;
        bool filterOn = gateway.Account() != null && store.GetGatewayDevice(id)?.Filter != null;
        var ids = store.SiteInfo([h]).GetValueOrDefault(h)?.Categories;
        return (dev, h, filterOn, cloudflareOn, ids, (await gateway.CatalogAsync(ct)).Catalog);
    }

    static SiteLookupView SiteLookups(Store store, SiteClassifier classifier)
    {
        var (known, waiting) = store.SiteInfoCounts();
        var st = classifier.Status;
        return new SiteLookupView(st.State, st.Message, st.At, known, waiting);
    }

    // ------------------------------------------------------------------ Cloudflare (website categories)

    static async Task<IResult> WebCategories(GatewaySync gateway, CancellationToken ct)
    {
        var (catalog, fromAccount) = await gateway.CatalogAsync(ct);
        return Results.Ok(new WebCategoriesView(catalog.Categories, catalog.AlwaysBlocked, fromAccount));
    }

    static async Task<IResult> YouTubeVideo(string id, YouTubeInfo youTube, CancellationToken ct) =>
        YouTubeInfo.VideoId().IsMatch(id) ? Results.Ok(await youTube.VideoAsync(id, ct))
            : throw AdminException.BadRequest($"“{id}” isn't a YouTube video ID (an ID is 11 characters, like dQw4w9WgXcQ).");

    static async Task<IResult> YouTubeChannel(string key, YouTubeInfo youTube, CancellationToken ct) =>
        YouTubeInfo.ChannelKey().IsMatch(key) ? Results.Ok(await youTube.ChannelAsync(key, ct))
            : throw AdminException.BadRequest($"“{key}” isn't a YouTube channel ID (UC…) or @handle.");

    static IResult GetCloudflare(Store store, GatewaySync gateway, SiteClassifier classifier) => Results.Ok(CloudflareStatus(store, gateway, classifier));

    static CloudflareView CloudflareStatus(Store store, GatewaySync gateway, SiteClassifier classifier) => new(
        store.GetSetting(GatewaySync.AccountSetting), store.GetSetting(GatewaySync.TokenSetting) != null, GatewaySync.Status(store),
        store.ListDevices().Select(d => new CloudflareDeviceView(d.Id, d.Name, gateway.Status(d))).ToList(), SiteLookups(store, classifier));

    /// <summary>
    /// Saves the Cloudflare account after Cloudflare accepts it, then sets up every PC's category filter. A missing token
    /// keeps the saved one. A missing account ID means the one account the token can use.
    /// </summary>
    static async Task<IResult> PutCloudflare(CloudflareBody body, Store store, GatewaySync gateway, CloudflareApi api, SiteClassifier classifier, CancellationToken ct)
    {
        var accountId = (body.AccountId ?? "").Trim();
        if (accountId.Length > 64 || !accountId.All(char.IsAsciiLetterOrDigit))
            throw AdminException.BadRequest("The account ID is the 32 letters and digits from your Cloudflare dashboard's address (or its Account Home › Account ID).");
        var token = (body.Token ?? "").Trim();
        if (token.Length == 0) token = store.GetSetting(GatewaySync.TokenSetting) ?? "";
        if (token.Length is 0 or > 200 || token.Any(char.IsWhiteSpace)) throw AdminException.BadRequest("Paste the API token (a long string of letters, digits, - and _).");
        try
        {
            if (accountId.Length == 0)
            {
                var accounts = await api.AccountsAsync(token, ct);
                if (accounts.Count == 0) throw AdminException.BadRequest("This token can't use any Cloudflare account. Give it Account › Zero Trust › Edit for your account.");
                if (accounts.Count > 1)
                    throw AdminException.BadRequest("This token can use several accounts: " + string.Join(", ", accounts.Select(x => $"{x.Name} ({x.Id})")) + ". Paste the ID of the one to use.");
                accountId = accounts[0].Id;
            }
            await api.CheckAsync(new CloudflareAccount(accountId, token), ct);
        }
        catch (CloudflareException ex) { throw AdminException.BadRequest(ex.Message); }
        catch (HttpRequestException ex) { throw AdminException.BadRequest("The server couldn't reach Cloudflare: " + ex.Message); }
        // Another account: delete the old one's objects (only forget them when Cloudflare refused its token).
        if (gateway.Account() is { } old && old.AccountId != accountId)
            await gateway.RemoveAllAsync(GatewaySync.Status(store).IsOn ? old : null, ct);
        store.SetSetting(GatewaySync.AccountSetting, accountId);
        store.SetSetting(GatewaySync.TokenSetting, token);
        store.DeleteSetting(GatewaySync.RefusedSetting);
        gateway.ForgetCatalog();
        await gateway.SyncAllAsync(ct);
        classifier.Request();
        return Results.Ok(CloudflareStatus(store, gateway, classifier));
    }

    /// <summary>
    /// Deletes every PC's location and rule at Cloudflare. With a refused token they are only forgotten here, and the
    /// parent deletes them on Cloudflare's dashboard.
    /// </summary>
    static async Task<IResult> DeleteCloudflare(Store store, GatewaySync gateway, SiteClassifier classifier, PolicyService policy, CancellationToken ct)
    {
        if (gateway.Account() is { } account && !await gateway.RemoveAllAsync(GatewaySync.Status(store).IsOn ? account : null, ct))
            throw AdminException.BadRequest("Some of KidsCtrl's locations and rules couldn't be deleted at Cloudflare (see each PC). Try again, or delete them on Cloudflare's dashboard (Gateway › Firewall policies, and Networks › Locations), then turn Cloudflare off again.");
        store.DeleteSetting(GatewaySync.AccountSetting);
        store.DeleteSetting(GatewaySync.TokenSetting);
        store.DeleteSetting(GatewaySync.RefusedSetting);
        gateway.ForgetCatalog();
        await AiChat.TurnOffCategoryAsync(store, policy, "Cloudflare was turned off");
        return Results.Ok(CloudflareStatus(store, gateway, classifier));
    }

    // ------------------------------------------------------------------ downtime

    static async Task<IResult> Unlock(string id, UnlockBody body, PolicyService policy, ServerOptions o) =>
        Results.Ok(new RevisionChange(await policy.UnlockAsync(id, AdminValidation.UnlockUntil(body.Minutes, body.Until, Now(o)), AdminValidation.Message(body.Note))));

    static async Task<IResult> Lock(string id, LockBody body, PolicyService policy, ServerOptions o) =>
        Results.Ok(new RevisionChange(await policy.LockAsync(id, AdminValidation.LockFrom(body.Minutes, body.At, Now(o)))));

    static async Task<IResult> EndLock(string id, PolicyService policy) => Results.Ok(new RevisionChange(await policy.EndLockAsync(id)));

    static async Task<IResult> TurnOff(string id, TurnOffBody body, PolicyService policy, ServerOptions o) =>
        Results.Ok(new RevisionChange(await policy.TurnOffAsync(id, AdminValidation.TurnOffUntil(body.Minutes, body.Until, Now(o)))));

    static async Task<IResult> TurnOn(string id, PolicyService policy) => Results.Ok(new RevisionChange(await policy.TurnOnAsync(id)));

    static async Task<IResult> UpdateClient(string id, UpdateClientBody body, PolicyService policy, Downloads downloads) =>
        Results.Ok(new RevisionChange(await policy.UpdateClientAsync(id, downloads.Setup(), body.AtDowntime)));

    static IResult FamilySettings(Store store) =>
        Results.Ok(new FamilySettingsView(UnlockPasswordSet: store.GetSetting(PolicyService.UnlockPasswordSetting) != null));

    static async Task<IResult> SetUnlockPassword(UnlockPasswordBody body, PolicyService policy) =>
        Results.Ok(new UpdatedCount(await policy.SetUnlockPasswordAsync(AdminValidation.UnlockPassword(body.Password))));

    static async Task<IResult> RemoveUnlockPassword(PolicyService policy) => Results.Ok(new UpdatedCount(await policy.SetUnlockPasswordAsync(null)));

    // ------------------------------------------------------------------ synced settings (House rules)

    static IResult GetShared(Store store, PolicyService policy, AgentHub hub, GatewaySync gateway, ServerOptions o)
    {
        var shared = policy.Shared();
        var schedule = policy.Schedule(shared.Downtime ?? new DowntimeSettings());
        var now = TimeZoneInfo.ConvertTime(Now(o), DowntimeRules.Zone(schedule, TimeZoneInfo.Utc));
        var downtime = new DowntimeView(schedule, null, false, null,
            NowMinuteOfWeek: DowntimeRules.DayIndex(now.DayOfWeek) * 24 * 60 + now.Hour * 60 + now.Minute,
            ClockOffsetMinutes: (int)now.Offset.TotalMinutes,
            PasswordSet: store.GetSetting(PolicyService.UnlockPasswordSetting) != null,
            AgentSupported: true, MinAgentVersion: DowntimeAgentVersion.ToString());
        var devices = store.ListDevices().Select(d =>
        {
            Version.TryParse(d.AgentVersion, out var v);
            return new SharedDeviceView(Summary(d, store, hub, policy), gateway.Status(d), v != null && v >= WebAgentVersion, v != null && v >= DowntimeAgentVersion);
        }).ToList();
        return Results.Ok(new SharedView(shared.Web, shared.YouTube, downtime, devices, store.CountKeptToReview(),
            shared.Limits?.CategoriesOnly() ?? new LimitSettings(), policy.BlocksOtherBrowsers(null)));
    }

    static async Task<IResult> PatchShared(DevicePatch patch, PolicyService policy, GatewaySync gateway)
    {
        var updated = await policy.ChangeSharedSettingsAsync(patch);
        if (patch.Web != null) gateway.Request();   // every PC's rule at Cloudflare follows
        return Results.Ok(new UpdatedCount(updated));
    }

    /// <summary>
    /// Every PC's programs as one list. A program on several PCs is one line (the same place in any account's profile
    /// counts as the same).
    /// </summary>
    static IResult SharedPrograms(bool? removed, Store store, PolicyService policy, ServerOptions o)
    {
        policy.Shared();
        var origins = store.GetRuleOrigins();
        var rows = new List<(DeviceRow Pc, AppFolder App, ProgramView View, InstallRow? Install)>();
        int hidden = 0;
        foreach (var pc in store.ListDevices())
        {
            var (shown, h) = ProgramRows(pc, removed == true, anyAccount: true, origins, store, policy, o);
            hidden += h;
            rows.AddRange(shown.Select(x => (pc, x.App, x.View, x.Install)));
        }
        var merged = rows.GroupBy(x => WinPath.AnyAccount(x.View.Path), StringComparer.OrdinalIgnoreCase).Select(g =>
        {
            // Shown as on a PC that blocks it, if one does, because that is what a parent must know.
            var lead = g.FirstOrDefault(x => x.View.Decision.Block);
            if (lead.View is null) lead = g.First();
            var view = lead.View with
            {
                IsNew = g.Any(x => x.View.IsNew), Removed = g.All(x => x.View.Removed),
                FirstSeen = g.Min(x => x.View.FirstSeen), LastSeen = g.Max(x => x.View.LastSeen), LastRun = g.Max(x => x.View.LastRun),
                Used = g.Any(x => x.View.Used != null) ? g.Sum(x => x.View.Used ?? 0) : null,
                On = g.Select(x => new ProgramOnPcView(x.Pc.Id, x.Pc.Name, x.View.Path, x.View.IsNew, x.View.Decision.Block)).ToList(),
            };
            return (lead.App, view, lead.Install);
        }).ToList();
        return Results.Ok(new ProgramListView(Grouped(merged, store.AllAppInfo()), merged.Count, hidden, AppCategorizer.On(store)));
    }

    /// <summary>Marks programs reviewed on every PC that has them.</summary>
    static IResult SharedMarkSeen(PathsBody body, Store store, PolicyService policy)
    {
        policy.Shared();
        return Results.Ok(new UpdatedCount(store.ListDevices().Sum(d => store.MarkProgramsSeen(d.Id, body.Paths))));
    }

    static IResult SharedRules(Store store, PolicyService policy)
    {
        policy.Shared();
        var origins = store.GetRuleOrigins();
        return Results.Ok(store.GetRules(null).Select(r => RuleView.From(r, origins)).ToList());
    }

    static async Task<IResult> SharedAddRule(RuleBody body, PolicyService policy)
    {
        policy.Shared();
        return Results.Ok(await policy.AddRuleAsync(null, body));
    }

    static IResult SharedCheckRule(string? ruleId, RuleBody body, PolicyService policy)
    {
        policy.Shared();
        return Results.Ok(policy.CheckRule(null, body, ruleId));
    }

    static async Task<IResult> SharedUpdateRule(string ruleId, RuleBody body, PolicyService policy)
    {
        policy.Shared();
        return Results.Ok(await policy.UpdateRuleAsync(null, ruleId, body));
    }

    static async Task<IResult> SharedDeleteRule(string ruleId, PolicyService policy)
    {
        policy.Shared();
        return Results.Ok(new RevisionChange(await policy.DeleteRuleAsync(null, ruleId)));
    }

    /// <summary>"Keep blocked" on a block kept when a PC joined.</summary>
    static IResult SharedKeepRule(string ruleId, PolicyService policy)
    {
        policy.MarkKeptReviewed(ruleId);
        return Results.NoContent();
    }

    /// <summary>"Allow on all PCs" on such a block: it goes, and the program is allowed everywhere.</summary>
    static async Task<IResult> SharedAllowKept(string ruleId, PolicyService policy) => Results.Ok(new UpdatedCount(await policy.AllowKeptAsync(ruleId)));

    // ------------------------------------------------------------------ unblock requests

    static RequestView View(RequestRow r, Store store, PolicyService policy)
    {
        var p = r.Request.Program;
        var dev = store.GetDevice(r.DeviceId);
        var unlock = r.Request.IsUnlock;
        var youtube = r.Request.IsYouTube;
        return new RequestView(r.Id, r.DeviceId, dev?.Name, r.Created, r.Status, r.DecidedAt, r.Message, r.PolicyRevision,
            User: r.Request.UserName, Note: r.Request.Note, BlockedBy: r.Request.BlockedByRuleText, Reason: r.Request.Reason,
            Program: unlock || youtube || (r.Request.IsTime && p.Path.Length == 0) ? null : RequestProgramView.From(p),
            Kind: unlock ? RequestKinds.Unlock : youtube ? RequestKinds.YouTube : r.Request.IsTime ? RequestKinds.Time : RequestKinds.Program, Minutes: r.Request.Minutes,
            Downtime: unlock && dev != null ? policy.DowntimeNow(dev).State : null,
            YouTube: r.Request.YouTube, ChannelMode: youtube ? dev?.YouTube.ChannelMode : null, Scope: r.Scope,
            Until: r.Until, OnPc: r.Request.AllowedOnPcUntil != null,
            StartedBy: r.Request.StartedBy is { } parent ? RequestProgramView.From(parent) : null, Limit: r.Request.Limit);
    }

    static IResult ListRequests(string? status, string? deviceId, int? limit, Store store, PolicyService policy)
    {
        RequestStatus? s = status is null or "all" ? null : Enum.TryParse<RequestStatus>(status, true, out var parsed) ? parsed : null;
        return Results.Ok(store.ListRequests(s, deviceId, Math.Clamp(limit ?? 100, 1, 500)).Select(r => View(r, store, policy)).ToList());
    }

    static IResult GetRequest(string id, Store store, PolicyService policy)
    {
        var r = store.GetRequest(id) ?? throw AdminException.NotFound("Request");
        return Results.Ok(new RequestDetailView(View(r, store, policy),
            !r.Request.IsProgram ? null : policy.Choices(r.DeviceId, r.Request.Program, RuleAction.Allow, r.Request.StartedBy)));
    }

    static async Task<IResult> Decide(HttpContext ctx, string id, DecisionBody body, PolicyService policy, Store store, ServerOptions o)
    {
        // The Simple view always uses the recommended rule, the same as the one-click Allow on a notification.
        if (body.Decision.Equals("approve", StringComparison.OrdinalIgnoreCase) && AdvancedOnlyFilter.IsSimple(ctx, store)
            && store.GetRequest(id) is { } req && !req.Request.IsYouTube && !req.Request.IsUnlock && !req.Request.IsTime)
        {
            var choice = policy.RuleChoicesFor(req.Request.Program, RuleAction.Allow, req.Request.StartedBy).FirstOrDefault(c => c.Recommended)
                         ?? throw AdminException.Conflict("There is no rule to suggest for this program. Switch the View to Advanced to choose one.");
            body.Rule = new RuleBody { Action = RuleAction.Allow, Type = choice.Rule.Type, Value = choice.Rule.Value, Conditions = choice.Rule.Conditions, AllowChildren = choice.Rule.AllowChildren };
            body.RuleType = RuleType.Unknown;
            body.RuleValue = null;
            body.RemoveRuleIds = null;
        }
        var outcome = await policy.DecideAsync(id, body);
        // Answering marks the request's notification as read.
        var me = CurrentAccount(ctx, store);
        store.MarkNotificationsRead(me.Id, store.NotificationsForRequest(id).Select(n => n.Id), "page", Now(o));
        return Results.Ok(outcome);
    }

    // ------------------------------------------------------------------ notifications

    static Func<RequestRow, RequestView> RequestViews(Store store, PolicyService policy) => r => View(r, store, policy);

    /// <param name="filter">all (default), open (waiting for an answer), unread, or questions (the children's requests).</param>
    static IResult ListNotifications(HttpContext ctx, string? deviceId, string? filter, DateTimeOffset? before, int? limit, Store store,
        PolicyService policy, Notifications notifications)
    {
        var me = CurrentAccount(ctx, store);
        var f = filter is "open" or "unread" or "questions" ? filter : "all";
        var rows = store.ListNotifications(me.Id, string.IsNullOrEmpty(deviceId) ? null : deviceId, f, before, Math.Clamp(limit ?? 50, 1, 200));
        return Results.Ok(rows.Select(n => notifications.View(n, me.Id, RequestViews(store, policy))).ToList());
    }

    /// <summary>The bell, polled every few seconds: counts, and the newest unread ones.</summary>
    static IResult NotificationSummary(HttpContext ctx, Store store, PolicyService policy, Notifications notifications)
    {
        var me = CurrentAccount(ctx, store);
        var (unread, open) = store.CountNotifications(me.Id);
        var latest = store.ListNotifications(me.Id, null, "unread", null, 10).OrderByDescending(n => n.Updated).ToList();
        return Results.Ok(new NotificationSummaryView(unread, open, latest.Select(n => notifications.View(n, me.Id)).ToList()));
    }

    static IResult GetNotification(HttpContext ctx, string id, Store store, PolicyService policy, Notifications notifications)
    {
        var me = CurrentAccount(ctx, store);
        var n = store.GetNotification(id, me.Id) ?? throw AdminException.NotFound("Notification");
        return Results.Ok(notifications.View(n, me.Id, RequestViews(store, policy)));
    }

    /// <summary>
    /// The listed notifications, or all (of one PC). Via: panel (the bell), page, browser (while the page was open) or push.
    /// </summary>
    static IResult ReadNotifications(HttpContext ctx, ReadBody body, Store store, ServerOptions o)
    {
        var me = CurrentAccount(ctx, store);
        var via = ReadVia(body.Via);
        int n = body.All == true ? store.MarkAllNotificationsRead(me.Id, body.DeviceId, via, Now(o))
            : store.MarkNotificationsRead(me.Id, (body.Ids ?? []).Take(500), via, Now(o));
        return Results.Ok(new UpdatedCount(n));
    }

    static string ReadVia(string? via) => via is "panel" or "page" or "browser" or "push" or "tab" ? via : "page";

    /// <summary>The service worker, or the page itself while it is open.</summary>
    static IResult Delivered(HttpContext ctx, string id, ViaBody body, Store store, ServerOptions o)
    {
        var me = CurrentAccount(ctx, store);
        store.MarkNotificationDelivered(me.Id, id, ReadVia(body.Via), Now(o));
        return Results.NoContent();
    }

    static async Task<IResult> Act(HttpContext ctx, string id, ActBody body, Store store, Notifications notifications)
    {
        var me = CurrentAccount(ctx, store);
        return Results.Ok(await notifications.ActAsync(id, body.Action ?? "", me.Id, ReadVia(body.Via)));
    }

    // ------------------------------------------------------------------ browser notifications (Web Push)

    static IResult PushConfig(HttpContext ctx, Store store, WebPush push, ServerKeys keys)
    {
        var me = CurrentAccount(ctx, store);
        return Results.Ok(new PushConfigView(me.NotifyBrowser, push.PublicKey, keys.SelfSigned, keys.CaFingerprint, AdminValidation.PushContactProblem(me.Email),
            store.PushSubscriptions(me.Id).Select(s => new PushSubscriptionView(s.Id, s.Endpoint, WebPush.ServiceName(s.Endpoint), s.UserAgent, s.Created, s.LastSent, s.LastError)).ToList()));
    }

    static IResult SetPushEnabled(HttpContext ctx, EnabledBody body, Store store)
    {
        var me = CurrentAccount(ctx, store);
        store.SetNotifyBrowser(me.Id, body.Enabled);
        return Results.NoContent();
    }

    /// <summary>
    /// Keeps the browser's push subscription. It needs a usable email, because every push names it as the server's
    /// contact and push services refuse pushes without one.
    /// </summary>
    static IResult Subscribe(HttpContext ctx, SubscribeBody body, Store store, ServerOptions o)
    {
        var me = CurrentAccount(ctx, store);
        if (AdminValidation.PushContactProblem(me.Email) is { } problem) throw AdminException.Conflict(problem);
        if (body.Endpoint is not { Length: > 0 and <= 2000 } endpoint || !Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
            throw AdminException.BadRequest("The browser's push subscription has no valid address (endpoint): reload the page and try again.");
        if (uri.Scheme != Uri.UriSchemeHttps)
            throw AdminException.BadRequest($"The browser's push subscription address isn't https ({uri.Scheme}:), and push services only take https.");
        if (body.Keys?.P256dh is not { Length: > 0 and <= 200 } p256dh || body.Keys.Auth is not { Length: > 0 and <= 100 } auth)
            throw AdminException.BadRequest("The browser's push subscription came without its keys (p256dh, auth): this browser can't get encrypted notifications.");
        try { if (WebPush.B64UrlDecode(p256dh).Length != 65 || WebPush.B64UrlDecode(auth).Length < 16) throw new FormatException(); }
        catch (FormatException) { throw AdminException.BadRequest("The browser's push subscription keys aren't valid (p256dh must be a P-256 public key, auth at least 16 bytes)."); }
        var ua = body.UserAgent is { } a ? (a.Length > 300 ? a[..300] : a) : ctx.Request.Headers.UserAgent.ToString();
        store.SavePushSubscription(me.Id, endpoint, p256dh, auth, ua, Now(o));
        return Results.NoContent();
    }

    static IResult Unsubscribe(HttpContext ctx, long? id, string? endpoint, Store store)
    {
        var me = CurrentAccount(ctx, store);
        if (id is null && string.IsNullOrEmpty(endpoint)) throw AdminException.BadRequest("Say which browser to turn notifications off for: id or endpoint.");
        store.DeletePushSubscription(me.Id, id, endpoint);
        return Results.NoContent();
    }

    /// <summary>Under the bell at once, and pushed to each of this parent's browsers.</summary>
    static async Task<IResult> TestNotification(HttpContext ctx, Store store, Notifications notifications)
    {
        var me = CurrentAccount(ctx, store);
        var (n, pushes) = await notifications.TestAsync(me);
        return Results.Ok(new TestNotificationView(n.Id, pushes.Count, pushes));
    }
}

/// <summary>
/// Changes need the X-KidsCtrl header. Only the page's own scripts can set custom headers, so another website cannot act
/// as the signed-in parent.
/// </summary>
public sealed class CsrfFilter : IEndpointFilter
{
    public ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var req = context.HttpContext.Request;
        // CONNECT: a WebSocket over HTTP/2, which a page cannot send to another site any more than a GET.
        if (!HttpMethods.IsGet(req.Method) && !HttpMethods.IsHead(req.Method) && !HttpMethods.IsConnect(req.Method) && req.Headers[AdminEndpoints.CsrfHeader] != "1")
            return ValueTask.FromResult<object?>(Results.Problem($"Missing {AdminEndpoints.CsrfHeader} header.", statusCode: 403));
        return next(context);
    }
}
