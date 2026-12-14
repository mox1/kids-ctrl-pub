using System.Net;
using System.Net.Security;
using System.Threading.RateLimiting;
using KidsCtrl.Server.Storage;
using KidsCtrl.Shared;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.FileProviders;

namespace KidsCtrl.Server;

public static class ServerApp
{
    static long _lastLimitLog;
    /// <summary>The YouTube tiles show pictures from YouTube's image servers.</summary>
    static readonly string YouTubePictures = string.Join(' ', YouTubeInfo.PictureHosts.Select(h => "https://" + h));
    /// <summary>For the routes an agent calls with its device token, counted per PC.</summary>
    public const string AgentLimit = "agent";
    /// <summary>install.bat creates it. Its account is NT SERVICE\KidsCtrlServer.</summary>
    public const string WindowsServiceName = "KidsCtrlServer";

    /// <summary>Created owner-only if needed, and migrated.</summary>
    public static Database OpenDatabase(ServerOptions o)
    {
        Directory.CreateDirectory(o.DataDir);
        ServerKeys.SecureDirectory(o.DataDir);
        var db = new Database(Path.Combine(o.DataDir, "server.db"));
        db.Migrate();
        return db;
    }

    /// <summary>HTTPS on the configured port, the APIs, the WebSocket hub and the parent's page.</summary>
    public static WebApplication Build(ServerOptions o)
    {
        var keys = ServerKeys.Load(o);
        var db = OpenDatabase(o);
        var settings = new Store(db);
        keys.UpdateNames(settings.GetSetting(PolicyService.HostnameSetting));
        var recentLog = new RecentLog();
        if (settings.GetSetting(RecentLog.LevelSetting) is { } level && RecentLog.Levels.ContainsKey(level)) recentLog.Level = level;

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
        // Under Windows' service manager, tells it when the server runs and stops. Otherwise (and on Linux) it does
        // nothing. Added before the log providers are replaced, because a service logs to its --log file.
        builder.Services.AddWindowsService(w => w.ServiceName = WindowsServiceName);
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(c => { c.SingleLine = true; c.TimestampFormat = "yyyy-MM-dd HH:mm:ss "; });
        if (o.LogFile is { } logFile) builder.Logging.AddProvider(logFile);
        builder.Logging.AddProvider(recentLog);
        // Read at each message, so that a level picked in Settings works at once.
        builder.Logging.AddFilter(recentLog.Allows);
        var recentErrors = new RecentErrors(o.Time);
        builder.Logging.AddProvider(recentErrors);

        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MaxRequestBodySize = BodyLimits.Default;
            // One certificate for every connection (ServerKeys), looked up each time, so that a pasted or renewed
            // certificate takes over without a restart. Kestrel adds ALPN itself.
            void Https(ListenOptions l) => l.UseHttps(new TlsHandshakeCallbackOptions
            {
                OnConnection = _ => ValueTask.FromResult(new SslServerAuthenticationOptions { ServerCertificateContext = keys.TlsContext }),
            });
            if (o.LoopbackOnly) k.Listen(IPAddress.Loopback, o.Port, Https);
            else k.ListenAnyIP(o.Port, Https);
        });

        var s = builder.Services;
        s.AddSingleton(o);
        s.AddSingleton(keys);
        s.AddSingleton(db);
        s.AddSingleton<Store>();
        s.AddSingleton(new WrongCodes(o.Time));
        s.AddSingleton<AgentHub>();
        s.AddSingleton<PolicyService>();
        s.AddSingleton(recentErrors);
        s.AddSingleton(recentLog);
        s.AddSingleton<UsageReports>();
        s.AddSingleton<Downloads>();
        s.AddSingleton<WebPush>();
        s.AddSingleton<Notifications>();
        s.AddSingleton<CloudflareApi>();
        s.AddSingleton<YouTubeInfo>();
        s.AddSingleton<GatewaySync>();
        s.AddHostedService(sp => sp.GetRequiredService<GatewaySync>());
        s.AddSingleton<SiteClassifier>();
        s.AddSingleton<OpenRouterApi>();
        s.AddSingleton<AiChat>();
        s.AddSingleton<CodeLab>();
        s.AddHostedService(sp => sp.GetRequiredService<CodeLab>());
        s.AddSingleton<AppCategorizer>();
        s.AddHostedService(sp => sp.GetRequiredService<AppCategorizer>());
        s.AddHostedService(sp => sp.GetRequiredService<SiteClassifier>());
        s.AddHostedService<Maintenance>();
        s.AddSingleton<Diagnostics>();
        s.AddSingleton<Mail>();
        s.AddSingleton<AutoUpdate>();
        s.AddHostedService(sp => sp.GetRequiredService<AutoUpdate>());
        s.ConfigureHttpJsonOptions(j => KcJson.Configure(j.SerializerOptions));
        s.AddProblemDetails();

        var dpKeys = Directory.CreateDirectory(Path.Combine(o.DataDir, "dp-keys"));
        ServerKeys.SecureDirectory(dpKeys.FullName);
        s.AddDataProtection().PersistKeysToFileSystem(dpKeys).SetApplicationName("KidsCtrl");
        var auth = s.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme);
        ChatEndpoints.AddChatCookie(auth);
        auth.AddCookie(c =>
        {
            c.Cookie.Name = "kidsctrl";
            c.Cookie.HttpOnly = true;
            c.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            c.Cookie.SameSite = SameSiteMode.Strict;
            c.ExpireTimeSpan = TimeSpan.FromDays(7);
            c.SlidingExpiration = true;
            c.Events.OnRedirectToLogin = ctx => { ctx.Response.StatusCode = 401; return Task.CompletedTask; };
            c.Events.OnRedirectToAccessDenied = ctx => { ctx.Response.StatusCode = 403; return Task.CompletedTask; };
            // A session ends when its account is gone or its password changed since.
            c.Events.OnValidatePrincipal = async ctx =>
            {
                var store = ctx.HttpContext.RequestServices.GetRequiredService<Store>();
                var account = long.TryParse(ctx.Principal?.FindFirst(AdminEndpoints.AccountClaim)?.Value, out var id) ? store.GetParent(id) : null;
                if (account is null || ctx.Principal?.FindFirst(AdminEndpoints.PasswordVersionClaim)?.Value != account.PasswordVersion.ToString())
                {
                    ctx.RejectPrincipal();
                    await ctx.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                }
            };
        });
        s.AddAuthorization(a =>
        {
            a.AddPolicy("parent", p => p.RequireAuthenticatedUser());
            // Only the chat page's own cookie: a parent's sign-in does not open a child's chats, nor the other way round.
            a.AddPolicy(ChatEndpoints.Policy, p => p.AddAuthenticationSchemes(ChatEndpoints.Scheme).RequireAuthenticatedUser());
        });
        s.AddRateLimiter(r =>
        {
            r.RejectionStatusCode = 429;
            // Say why, so that the sign-in page and the pairing window can show it.
            r.OnRejected = async (rejected, _) =>
            {
                // Logged at most once a minute, so that a flood of tries does not flood the log.
                var now = DateTime.UtcNow.Ticks;
                var last = Interlocked.Read(ref _lastLimitLog);
                if (now - last > TimeSpan.TicksPerMinute && Interlocked.CompareExchange(ref _lastLimitLog, now, last) == last)
                    rejected.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("KidsCtrl.Server.Limits")
                        .LogWarning("Too many attempts from {Address} ({Path}); refused for a while (logged at most once a minute)",
                            rejected.HttpContext.Connection.RemoteIpAddress, rejected.HttpContext.Request.Path);
                // The chat's sign-in tells someone without a good code nothing, not even that they tried too often.
                if (rejected.HttpContext.Request.Path == ChatEndpoints.SignInPath)
                {
                    rejected.HttpContext.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                if (rejected.Lease.TryGetMetadata(MetadataName.RetryAfter, out var after))
                    rejected.HttpContext.Response.Headers.RetryAfter = ((int)Math.Ceiling(after.TotalSeconds)).ToString();
                await Results.Problem(rejected.HttpContext.Items.ContainsKey(DeviceAuth.ItemKey)
                        ? "Too many requests from this PC. It tries again by itself."
                        : "Too many attempts from this address. Wait a few minutes and try again.", statusCode: 429)
                    .ExecuteAsync(rejected.HttpContext);
            };
            static string Ip(HttpContext ctx) => ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            r.AddPolicy("login", ctx => RateLimitPartition.GetFixedWindowLimiter(Ip(ctx),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(5) }));
            // Reset password: each one can email a parent (Mail also limits each parent, from any address).
            r.AddPolicy("reset", ctx => RateLimitPartition.GetFixedWindowLimiter(Ip(ctx),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = Mail.ResetsPerWindow, Window = Mail.ResetWindow }));
            r.AddPolicy("enroll", ctx => RateLimitPartition.GetFixedWindowLimiter(Ip(ctx),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(10) }));
            // Every click on AI-Chat uses a code, and a family behind a proxy shares an address.
            r.AddPolicy("chat-code", ctx => RateLimitPartition.GetFixedWindowLimiter(Ip(ctx),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 60, Window = TimeSpan.FromMinutes(10) }));
            // Help › Report a problem: each report is an email to KidsCtrl's makers.
            r.AddPolicy("report", ctx => RateLimitPartition.GetFixedWindowLimiter(Ip(ctx),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 5, Window = TimeSpan.FromHours(1) }));
            // Enough for a family, not for someone pulling 90 MB in a loop.
            r.AddPolicy("download", ctx => RateLimitPartition.GetFixedWindowLimiter(Ip(ctx),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(10) }));
            // A paired PC, by its token, not by address: a family's PCs share one, and one faulty PC must not crowd out
            // the others. Several times what a PC sends when it catches up after days offline.
            r.AddPolicy(AgentLimit, ctx => ctx.Items[DeviceAuth.ItemKey] is DeviceRow pc
                ? RateLimitPartition.GetFixedWindowLimiter("pc:" + pc.Id,
                    _ => new FixedWindowRateLimiterOptions { PermitLimit = 600, Window = TimeSpan.FromMinutes(1) })
                : RateLimitPartition.GetFixedWindowLimiter(Ip(ctx),
                    _ => new FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(1) }));
        });

        var app = builder.Build();
        keys.Log = app.Services.GetRequiredService<ILogger<ServerKeys>>();
        if (keys.UploadedLoadError is { } uploadError)
            keys.Log.LogError("The HTTPS certificate saved from Settings ({File}) can't be used, so the server serves a certificate of its own instead: {Error}",
                Path.Combine(o.DataDir, ServerKeys.UploadedFile), uploadError);
        if (keys.DeletedOwnAtStart)
            keys.Log.LogInformation("Deleted the server's own certificate and certificate authority: the certificate from Settings replaces them");
        // With --port 0 (tests) Kestrel picks a free port. Record it, because the server tells PCs its address.
        app.Lifetime.ApplicationStarted.Register(() =>
        {
            if (o.Port == 0 && app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
                    .Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()?.Addresses.FirstOrDefault() is { } address)
                o.Port = new Uri(address).Port;
        });
        app.UseExceptionHandler();
        app.Use(async (ctx, next) =>
        {
            var h = ctx.Response.Headers;
            h.XContentTypeOptions = "nosniff";
            h["Referrer-Policy"] = "no-referrer";
            h.XFrameOptions = "DENY";
            h.ContentSecurityPolicy = "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data: " + YouTubePictures + "; " +
                                      // The Code Lab's WebSocket: not every browser counts wss: as 'self'.
                                      $"connect-src 'self' wss://{ctx.Request.Host}; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
            if (ctx.Request.Path.StartsWithSegments("/api"))
            {
                h[ApiVersion.Header] = ApiVersion.Current;
                h.CacheControl = "no-store";
            }
            await next();
        });
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });
        // Before the limits, so that behind a --proxy they count each visitor, not the proxy.
        Proxies.Use(app, o);
        // Before the limits and routes, so that an agent request is refused or tied to its PC before its body is read.
        app.UseMiddleware<DeviceAuth>();
        app.UseRateLimiter();
        app.UseAuthentication();
        // Before authorization (its 401) and the files: the chat page and its API are a bare 404 without the chat cookie.
        app.Use(ChatEndpoints.Gate);
        app.UseAuthorization();

        var site = new ManifestEmbeddedFileProvider(typeof(ServerApp).Assembly, "wwwroot");
        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = site });
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = site,
            OnPrepareResponse = f => f.Context.Response.Headers.CacheControl = "no-cache",
        });

        app.MapGet("/api/version", () => new VersionInfo
        {
            ServerVersion = ApiVersion.ProductVersion.ToString(),
            SupportedMajorVersions = [ApiVersion.Major],
            ApiVersion = ApiVersion.Current,
            MinAgentVersion = ApiVersion.MinAgentVersion.ToString(),
            Features = ["pairing-proof-v1", "policy-signing-v1", "websocket-push", "unblock-requests", "inventory-delta", "usage-v1", "downtime-v1", "family-v1",
                        "rule-conditions-v1", "youtube-requests-v1", "notifications-v1", "installs-v1", "web-activity-v1", "web-categories-v1", "time-limits-v1", "ai-chat-v1", "code-lab-v1"],
        });
        AgentEndpoints.Map(app);
        AdminEndpoints.Map(app);
        ChatEndpoints.Map(app);
        Downloads.Map(app);
        return app;
    }
}

/// <summary>
/// The most a request body can hold. Kestrel refuses a longer one (413) before anything parses it. <see cref="Default"/>
/// holds for every route that does not name another with <see cref="MaxBody"/>. The larger limits are all behind a
/// device token.
/// </summary>
public static class BodyLimits
{
    public const long Default = 1024 * 1024;
    /// <summary>Sign-in, first run, pairing.</summary>
    public const long Anonymous = 64 * 1024;
    /// <summary>Events, hourly totals, log lines, an install.</summary>
    public const long Batch = 8 * 1024 * 1024;
    /// <summary>Up to <see cref="AgentEndpoints.MaxInventory"/> programs.</summary>
    public const long Inventory = 32 * 1024 * 1024;

    sealed class Limit(long bytes) : IRequestSizeLimitMetadata
    {
        public long? MaxRequestBodySize => bytes;
    }

    /// <summary>Instead of <see cref="Default"/>. Routing applies it before the route runs.</summary>
    public static TBuilder MaxBody<TBuilder>(this TBuilder builder, long bytes) where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new Limit(bytes));
}

/// <summary>Hourly: deletes expired pairing codes and old activity. At start: the safety defaults.</summary>
public sealed class Maintenance(Store store, PolicyService policy, ServerOptions options, ILogger<Maintenance> log) : BackgroundService
{
    public static readonly TimeSpan EventRetention = TimeSpan.FromDays(180);
    /// <summary>A year and a bit, so that a parent can compare with the same weeks last year.</summary>
    public static readonly TimeSpan UsageRetention = TimeSpan.FromDays(400);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Once at start: paired PCs get this version's safety defaults.
        try { await policy.EnsureSafetyDefaultsAsync(); }
        catch (Exception ex) { log.LogWarning(ex, "Adding the safety defaults failed"); }
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = options.Time.GetUtcNow();
                store.PurgeExpiredPairingCodes(now);
                var pruned = store.PruneEvents(now - EventRetention);
                store.PruneNotifications(now - EventRetention);
                if (pruned > 0) log.LogInformation("Deleted {Count} events older than {Days} days", pruned, EventRetention.TotalDays);
                // AI chats without a message for as long as screen time is kept, with their pictures.
                store.PruneChats(now - UsageRetention);
                var prunedUsage = store.PruneUsage(UsageRules.Day((now - UsageRetention).UtcDateTime));
                if (prunedUsage > 0) log.LogInformation("Deleted {Count} screen-time rows older than {Days} days", prunedUsage, UsageRetention.TotalDays);
            }
            catch (Exception ex) { log.LogWarning(ex, "Maintenance failed"); }
            try { await Task.Delay(TimeSpan.FromHours(1), stoppingToken); } catch (OperationCanceledException) { }
        }
    }
}
