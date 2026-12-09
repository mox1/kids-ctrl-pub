using KidsCtrl.Server.Storage;
using KidsCtrl.Shared;

namespace KidsCtrl.Server;

/// <summary>Endpoints the agent calls: pairing (anonymous, rate-limited) and everything after it (device token).</summary>
public static class AgentEndpoints
{
    const int MaxBatch = 1000;
    public const int MaxInventory = 50_000;
    const int MaxUsageRows = 20_000;
    /// <summary>Two hours of the PC's clock share a label when daylight saving time ends.</summary>
    const long MaxSecondsPerHour = 7200;

    public static void Map(WebApplication app)
    {
        var enroll = app.MapGroup(ApiVersion.Prefix + "/enroll").RequireRateLimiting("enroll").MaxBody(BodyLimits.Anonymous);
        enroll.MapPost("/proof", Proof);
        enroll.MapPost("", Enroll);

        // DeviceAuth checks the token before a body is read. Each PC then has its own request allowance.
        var agent = app.MapGroup(ApiVersion.Prefix + "/agent").WithMetadata(DeviceRoute.Instance).RequireRateLimiting(ServerApp.AgentLimit);
        agent.MapGet("/policy", GetPolicy);
        agent.MapPut("/inventory", PutInventory).MaxBody(BodyLimits.Inventory);
        agent.MapPost("/events", PostEvents).MaxBody(BodyLimits.Batch);
        agent.MapPost("/requests", PostRequest);
        agent.MapGet("/requests/{id}", GetRequest);
        agent.MapPut("/status", PutStatus);
        agent.MapPut("/usage", PutUsage).MaxBody(BodyLimits.Batch);
        agent.MapPost("/logs", PostLogs).MaxBody(BodyLimits.Batch);
        agent.MapPost("/log-files", async (HttpContext ctx, Diagnostics diag) =>
        {
            using var body = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(body, ctx.RequestAborted);
            diag.Received(Device(ctx).Id, body.ToArray());
            return Results.NoContent();
        }).MaxBody(BodyLimits.Batch);
        agent.MapPost("/installs", PostInstall).MaxBody(BodyLimits.Batch);
        agent.MapGet("/sites/{host}", GetSite);
        agent.MapPut("/off", PutOff).AddEndpointFilter<AdminProblemFilter>();
        agent.MapPost("/chat-link", (HttpContext ctx, ChatLinkRequest body, AiChat ai) => ChatEndpoints.ChatLink(Device(ctx), body, ai))
            .AddEndpointFilter<AdminProblemFilter>();
        agent.MapGet("/ws", Socket);
    }

    /// <summary>Only <see cref="DeviceRoute"/> routes have one.</summary>
    static DeviceRow Device(HttpContext ctx) => ctx.Items[DeviceAuth.ItemKey] as DeviceRow
        ?? throw new InvalidOperationException($"{ctx.Request.Path} was reached without a device token check.");

    /// <summary>The tray's Disable (the PC checked the unlock password) or Enable, like the parent page's Turn off / Turn back on.</summary>
    static async Task<IResult> PutOff(HttpContext ctx, PcTurnOff body, PolicyService policy, ServerOptions options)
    {
        var dev = Device(ctx);
        body.UserName = Clip(body.UserName, 200);
        return Results.Ok(new RevisionChange(body.Off
            ? await policy.TurnOffAsync(dev.Id, AdminValidation.TurnOffUntil(null, body.Until, options.Time.GetUtcNow()), body)
            : await policy.TurnOnAsync(dev.Id, body)));
    }

    /// <summary>For the block page: the site's categories, and which of them this PC blocks.</summary>
    static async Task<IResult> GetSite(HttpContext ctx, string host, SiteClassifier classifier, CancellationToken ct) =>
        WebActivityRules.Host(host) is { } h
            ? Results.Ok(await classifier.InfoAsync(Device(ctx), h, ct))
            : Results.Problem("That isn't a website's name.", statusCode: 400);

    // ------------------------------------------------------------------ pairing

    static IResult Proof(EnrollProofRequest body, Store store, ServerKeys keys, ServerOptions options)
    {
        byte[] nonce;
        try { nonce = Convert.FromBase64String(body.Nonce); }
        catch (FormatException) { return Results.Problem("nonce must be base64", statusCode: 400); }
        if (nonce.Length is < 16 or > 64) return Results.Problem("nonce must be 16 to 64 bytes", statusCode: 400);
        // The proof covers the key of the certificate that every connection gets.
        var keyHash = keys.TlsKeyHash;
        var codes = store.ActivePairingCodes(options.Time.GetUtcNow()).Take(10);
        return Results.Ok(new EnrollProofResponse
        {
            Proofs = codes.Select(c => Convert.ToBase64String(Pairing.Proof(c.Code, keyHash, nonce))).ToList(),
            ServerVersion = ApiVersion.ProductVersion.ToString(),
        });
    }

    sealed class InvalidPairingCodeException : Exception;

    static async Task<IResult> Enroll(EnrollRequest body, Store store, ServerKeys keys, PolicyService policy, GatewaySync gateway, ServerOptions options, ILogger<PolicyService> log)
    {
        var now = options.Time.GetUtcNow();
        var code = Pairing.NormalizeCode(body.Code ?? "");
        IResult Invalid() => Results.Problem("This pairing code is not valid. Codes work once and expire after an hour; create a new one on the parent page.", statusCode: 403);
        if (code.Length != 12) return Invalid();

        var token = Tokens.New();
        var dev = new DeviceRow
        {
            Id = Store.NewId("pc"),
            Name = Clip(string.IsNullOrWhiteSpace(body.DeviceName) ? "PC" : body.DeviceName.Trim(), 100)!,
            TokenHash = Tokens.Hash(token),
            Created = now,
            AgentVersion = Clip(body.AgentVersion, 40),
            Os = body.Os,
        };
        // "Install the YouTube extension in Firefox" also allows youtube.com.
        if (body.InstallYouTubeExtension == true)
        {
            dev.YouTube.InstallExtension = true;
            dev.Web.AllowUnlisted(YouTubeSettings.Site);
        }
        // One transaction: the code is used up only together with the new PC and its revision 1 (no rules yet, the built-in
        // rules keep Windows allowed). The children ticked in the setup window count as the parent's choice, so the first
        // scan's rules cover what they already have. Without that choice, the standard accounts become the children.
        var users = body.Users?.Where(u => !string.IsNullOrWhiteSpace(u.Sid)).Take(500).ToList();
        try
        {
            await policy.PublishAsync(dev.Id, "PC paired", tx =>
            {
                if (!store.ConsumePairingCode(code, now, tx)) throw new InvalidPairingCodeException();
                store.AddDevice(dev, tx);
                // Synced settings: the extension switch is the family's, so a joining PC with it ticked turns it on for all.
                if (body.InstallYouTubeExtension == true && store.Synced(tx)) policy.TurnExtensionOn(tx);
                // "Install Firefox" is asked where Firefox is missing. Unticked, the other browsers stay allowed.
                if (body.InstallFirefox == true) policy.AskForFirefox(dev.Id, tx);
                else if (body.InstallFirefox == false && !store.Synced(tx)) store.SetSafetyDefaults(dev.Id, SafetyDefaults.Version, tx);
                if (users is { Count: > 0 })
                {
                    store.SyncUsers(dev.Id, users, tx);
                    foreach (var u in users.Where(u => u.IsChild != null)) store.SetChild(dev.Id, u.Sid, u.IsChild!.Value, tx);
                }
            });
        }
        catch (InvalidPairingCodeException) { return Invalid(); }
        log.LogInformation("Paired new PC {Name} as {Device}", dev.Name, dev.Id);
        gateway.Request();   // set up its category filter at Cloudflare now
        return Results.Ok(new EnrollResponse
        {
            DeviceId = dev.Id, Token = token, PolicyPublicKey = keys.PolicyPublicKey, PolicyKeyId = keys.PolicyKeyId,
        });
    }

    // ------------------------------------------------------------------ device endpoints

    static IResult GetPolicy(HttpContext ctx, Store store)
    {
        var dev = Device(ctx);
        var latest = store.GetRevision(dev.Id);
        if (latest is null) return Results.NotFound();
        var etag = $"\"rev-{latest.Revision}\"";
        if (ctx.Request.Headers.IfNoneMatch.ToString() == etag) return Results.StatusCode(304);
        ctx.Response.Headers.ETag = etag;
        return Results.Text(latest.EnvelopeJson, "application/json");
    }

    static async Task<IResult> PutInventory(HttpContext ctx, InventoryReport report, PolicyService policy, Notifications notifications, Store store,
        AppCategorizer categorizer)
    {
        if (report.Programs.Count > MaxInventory || report.Removed.Count > MaxInventory)
            return Results.Problem($"At most {MaxInventory} programs per report.", statusCode: 413);
        foreach (var p in report.Programs) Sanitize(p);
        report.Removed = report.Removed.Select(r => Clip(r, 1024)!).Where(r => r.Length > 0).ToList();
        if (report.Users != null)
            foreach (var u in report.Users) { u.Sid = Clip(u.Sid, 200) ?? ""; u.Name = Clip(u.Name, 200) ?? ""; }
        if (report.ReportOnly)
        {
            // A rescan for review: kept for the Programs tab. The PC's list, its "new" programs and its policy stay.
            var id = Device(ctx).Id;
            var listed = store.GetInventory(id).Select(r => r.Item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            store.SetScanResults(id, report.ScannedAt, report.Programs.Where(p => !listed.Contains(p.Path)).ToList());
            store.SetDeviceInventoryInfo(id, report.Os, report.Browsers, report.ScannedAt);
            return Results.Ok(new InventoryAnswer(0, null));
        }
        var (added, revision, shown, arrived) = await policy.ApplyInventoryAsync(Device(ctx), report);
        categorizer.Installed(arrived);
        if (report.Full) store.ClearScanResults(Device(ctx).Id);   // everything it found is on the list now
        var dev = policy.Device(Device(ctx).Id);
        if (shown.Count > 0) notifications.NewPrograms(dev, shown);
        notifications.RefreshNewPrograms(dev);
        return Results.Ok(new InventoryAnswer(added, revision));
    }

    /// <summary>
    /// An allowed install's report, with the allow rules the PC already enforces. The rules become the policy's,
    /// replacing an earlier report of the same install. The answer is the revision that carries them, which the PC fetches
    /// before it stops using its own copy.
    /// </summary>
    static async Task<IResult> PostInstall(HttpContext ctx, InstallReport report, PolicyService policy, Notifications notifications)
    {
        report.Id = Clip(report.Id, 64)?.Trim() ?? "";
        if (report.Id.Length == 0) return Results.Problem("An install needs an id.", statusCode: 400);
        if (report.Rules.Count > 50 || report.Programs.Count > MaxBatch || report.Folders.Count > 50)
            return Results.Problem("Too many rules, programs or folders in one install.", statusCode: 413);
        Sanitize(report.Installer);
        report.Name = Clip(report.Name, 300);
        report.UserSid = Clip(report.UserSid, 200);
        report.UserName = Clip(report.UserName, 200);
        report.AllowedBy = Clip(report.AllowedBy, 20) ?? "rule";
        report.Folders = report.Folders.Select(f => Clip(f, 1024)!).Where(f => f.Length > 0).ToList();
        report.Programs = report.Programs.Select(f => Clip(f, 1024)!).Where(f => f.Length > 0).ToList();
        foreach (var r in report.Rules) { r.Value = Clip(r.Value, 1024) ?? ""; r.Description = Clip(r.Description, 500); }
        var dev = Device(ctx);
        var (revision, first) = await policy.ApplyInstallAsync(dev, report);
        var fresh = policy.Device(dev.Id);
        notifications.Installed(fresh, report, first);
        notifications.RefreshNewPrograms(fresh);
        return Results.Ok(new InstallAccepted { Revision = revision });
    }

    /// <summary>
    /// The server keeps the newest <see cref="LogLimits.Kept"/> per PC. A line sent twice (same ID) is kept once.
    /// Malformed lines are skipped.
    /// </summary>
    static IResult PostLogs(HttpContext ctx, LogBatch batch, Store store, ServerOptions options)
    {
        if (batch.Entries.Count > LogLimits.MaxBatch) return Results.Problem($"At most {LogLimits.MaxBatch} lines per batch.", statusCode: 413);
        var now = options.Time.GetUtcNow();
        var lines = new List<LogEntry>();
        foreach (var e in batch.Entries)
        {
            if (string.IsNullOrWhiteSpace(e.Id) || e.Id.Length > 64 || LogLevels.Normalize(e.Level) is not { } level || string.IsNullOrWhiteSpace(e.Message)) continue;
            lines.Add(new LogEntry
            {
                Id = e.Id, Level = level, Source = LogLimits.Clip(e.Source?.Trim(), LogLimits.MaxSource),
                Message = LogLimits.Clip(e.Message.Trim(), LogLimits.MaxMessage),
                // A PC's clock can be off: never in the future.
                Time = e.Time > now ? now : e.Time,
            });
        }
        store.AddLogs(Device(ctx).Id, lines, now);
        return Results.NoContent();
    }

    static IResult PostEvents(HttpContext ctx, EventBatch batch, Store store, ServerOptions options, Notifications notifications)
    {
        if (batch.Events.Count > MaxBatch) return Results.Problem($"At most {MaxBatch} events per batch.", statusCode: 413);
        var events = batch.Events.Where(e => !string.IsNullOrWhiteSpace(e.Id) && !string.IsNullOrWhiteSpace(e.Type)).ToList();
        foreach (var e in events) Sanitize(e);
        var inserted = new List<AgentEvent>();
        var (ok, dup) = store.AddEvents(Device(ctx).Id, events, options.Time.GetUtcNow(), inserted: inserted);
        // Alerts become notifications once, even for a retried batch.
        if (inserted.Count > 0) notifications.Alerts(Device(ctx), inserted);
        return Results.Ok(new EventBatchResult { Accepted = ok, Duplicates = dup });
    }

    static async Task<IResult> PostRequest(HttpContext ctx, UnblockRequest req, Store store, ServerOptions options, PolicyService policy,
        Notifications notifications, ILogger<PolicyService> log)
    {
        if (string.IsNullOrWhiteSpace(req.Id) || req.Id.Length > 64) return Results.Problem("id is required (at most 64 characters)", statusCode: 400);
        var unlock = req.Kind == RequestKinds.Unlock;
        var youtube = req.Kind == RequestKinds.YouTube;
        var time = req.Kind == RequestKinds.Time;
        if (req.Kind is not (null or RequestKinds.Program or RequestKinds.Unlock or RequestKinds.YouTube or RequestKinds.Time))
            return Results.Problem("kind must be program, unlock, youtube or time", statusCode: 400);
        if (!unlock && !youtube && !time && string.IsNullOrWhiteSpace(req.Program.Path)) return Results.Problem("program.path is required", statusCode: 400);
        if (time && req.Limit is not { CategoryId.Length: > 0 and <= 64 }) return Results.Problem("limit.categoryId is required", statusCode: 400);
        if (time)
        {
            req.Limit!.Name = Clip(req.Limit.Name, LimitRules.MaxName) ?? "";
            req.Limit.AddedOnPc = req.Limit.AddedOnPc is >= 1 and <= LimitRules.RestOfDay ? req.Limit.AddedOnPc : null;
        }
        else req.Limit = null;
        if (youtube && (req.YouTube is null || !YouTubeAsk.IsVideoId(req.YouTube.VideoId))) return Results.Problem("youTube.videoId must be a YouTube video ID", statusCode: 400);
        if (unlock)
        {
            req.Program = new InventoryItem();
            req.Minutes = req.Minutes is { } m ? Math.Clamp(m, 1, (int)DowntimeRules.MaxUnlock.TotalMinutes) : null;
        }
        else req.Minutes = null;
        if (youtube)
        {
            var y = req.YouTube!;
            req.Program = new InventoryItem();
            y.Title = Clip(y.Title, 300); y.ChannelId = Clip(y.ChannelId, 100); y.ChannelHandle = Clip(y.ChannelHandle, 100); y.ChannelName = Clip(y.ChannelName, 200);
            y.Scope = y.Scope == YouTubeAsk.ScopeChannel ? YouTubeAsk.ScopeChannel : YouTubeAsk.ScopeVideo;
            y.ApprovedOnPc = y.ApprovedOnPc is YouTubeAsk.ScopeChannel or YouTubeAsk.ScopeVideo ? y.ApprovedOnPc : null;
        }
        else req.YouTube = null;
        if (unlock || youtube || time) req.StartedBy = null;
        else if (req.StartedBy != null) Sanitize(req.StartedBy);
        // Allowed on the PC with the parent password: only for programs, and never longer than such an allowance lasts.
        var now0 = options.Time.GetUtcNow();
        req.AllowedOnPcUntil = unlock || youtube || req.AllowedOnPcUntil is not { } onPcUntil ? null
            : onPcUntil < now0 + DowntimeRules.MaxTemporaryAllow + TimeSpan.FromMinutes(5) ? onPcUntil : now0 + DowntimeRules.MaxTemporaryAllow;
        Sanitize(req.Program);
        req.Note = Clip(req.Note, 500);
        req.UserName = Clip(req.UserName, 200);
        req.UserSid = Clip(req.UserSid, 200);
        req.BlockedByRuleId = Clip(req.BlockedByRuleId, 64);
        req.BlockedByRuleText = Clip(req.BlockedByRuleText, 1000);
        req.Reason = Clip(req.Reason, 1000);
        var dev = Device(ctx);
        var now = options.Time.GetUtcNow();
        var existed = store.GetRequestByAgentId(dev.Id, req.Id) != null;
        var row = store.AddRequest(dev.Id, req, now);
        if (unlock) log.LogInformation("Device {Device}: unlock request {Request} from {User}", dev.Id, row.Id, req.UserName);
        else if (youtube) log.LogInformation("Device {Device}: YouTube request {Request} for video {Video} ({Scope})", dev.Id, row.Id, req.YouTube!.VideoId, req.YouTube.Scope);
        else if (time) log.LogInformation("Device {Device}: more time asked for {Category} ({Request})", dev.Id, req.Limit!.Name, row.Id);
        else log.LogInformation("Device {Device}: unblock request {Request} for {Path}", dev.Id, row.Id, req.Program.Path);

        // A parent allowed it on the PC with the unlock password: record it and add it to the PC's YouTube lists. An
        // earlier ordinary ask for it is approved now.
        if (youtube && req.YouTube!.ApprovedOnPc is { } scope && row.Status == RequestStatus.Pending)
        {
            store.UpdateRequest(row.Id, req);
            row = store.GetRequest(row.Id)!;
            try { await policy.ApproveYouTubeAsync(row, scope, "Allowed on the PC with the unlock password", onPc: true); }
            catch (AdminException ex) { log.LogInformation("YouTube request {Request}: {Message}", row.Id, ex.Message); }
            notifications.AllowedOnPc(dev, row, scope);
            store.ResolveNotifications(row.Id, null, "approved", now);
            return Results.Ok(store.GetRequest(row.Id)!.ToState());
        }
        // A parent at the PC added time with the unlock password. The PC counts it itself, so only record the request as
        // answered and tell the parents. An earlier ask is answered now.
        if (time && req.Limit!.AddedOnPc is { } added && row.Status == RequestStatus.Pending)
        {
            store.UpdateRequest(row.Id, req);
            if (policy.RecordTimeAddedOnPc(store.GetRequest(row.Id)!, added)) notifications.TimeAddedOnPc(dev, store.GetRequest(row.Id)!, added);
            store.ResolveNotifications(row.Id, null, "approved", now);
            return Results.Ok(store.GetRequest(row.Id)!.ToState());
        }
        // A parent allowed the program on the PC with the unlock password: record it as answered until then (no rule) and
        // tell the parents. An earlier ask is answered now.
        if (req.AllowedOnPcUntil is { } until && row.Status == RequestStatus.Pending)
        {
            store.UpdateRequest(row.Id, req);
            if (policy.RecordAllowedOnPc(store.GetRequest(row.Id)!, until))
            {
                log.LogInformation("Device {Device}: {Path} allowed on the PC with the parent password until {Until}", dev.Id, req.Program.Path, until);
                notifications.ProgramAllowedOnPc(dev, store.GetRequest(row.Id)!, until);
            }
            return Results.Ok(store.GetRequest(row.Id)!.ToState());
        }
        if (!existed) notifications.RequestCreated(dev, row);
        return Results.Ok(row.ToState());
    }

    static IResult GetRequest(HttpContext ctx, string id, Store store)
    {
        var row = store.GetRequestByAgentId(Device(ctx).Id, id);
        return row is null ? Results.NotFound() : Results.Ok(row.ToState());
    }

    static IResult PutStatus(HttpContext ctx, AgentStatus status, Store store, Notifications notifications)
    {
        store.SetDeviceStatus(Device(ctx).Id, status);
        notifications.StatusReported(Device(ctx), status);
        return Results.NoContent();
    }

    /// <summary>
    /// Rows that cannot be right (a malformed day, an hour outside 0-23, no account or path) are skipped instead of the
    /// whole report. Times are capped at what an hour holds.
    /// </summary>
    static IResult PutUsage(HttpContext ctx, UsageReport report, Store store, ServerOptions options)
    {
        if (report.Screen.Count > MaxUsageRows || report.Programs.Count > MaxUsageRows || report.Sites.Count > MaxUsageRows || report.Searches.Count > MaxUsageRows
            || report.Videos.Count > MaxUsageRows)
            return Results.Problem($"At most {MaxUsageRows} rows of each kind per report.", statusCode: 413);
        static bool Valid(string day, int hour, string sid) => UsageRules.TryParseDay(day, out _) && hour is >= 0 and <= 23 && sid.Length is > 0 and <= 200;
        static long Seconds(long s) => Math.Clamp(s, 0, MaxSecondsPerHour);
        var clean = new UsageReport
        {
            Screen = report.Screen.Where(r => Valid(r.Day ?? "", r.Hour, r.UserSid ?? "")).Select(r => new ScreenTimeRow
            {
                Day = r.Day, Hour = r.Hour, UserSid = r.UserSid, UserName = Clip(r.UserName, 200), Active = Seconds(r.Active),
                Untracked = Math.Min(Seconds(r.Untracked), Seconds(r.Active)),
            }).ToList(),
            Programs = report.Programs.Where(r => Valid(r.Day ?? "", r.Hour, r.UserSid ?? "") && !string.IsNullOrWhiteSpace(r.Path)).Select(r => new ProgramTimeRow
            {
                Day = r.Day, Hour = r.Hour, UserSid = r.UserSid, Path = Clip(r.Path, 1024)!, Title = Clip(r.Title, 300),
                Used = Math.Min(Seconds(r.Used), Seconds(r.Open)), Open = Seconds(r.Open),
            }).ToList(),
            // The site's host as the activity keeps it, and the search words, clipped.
            Sites = report.Sites.Where(r => Valid(r.Day ?? "", r.Hour, r.UserSid ?? "") && WebActivityRules.Host(r.Host) != null).Select(r => new SiteTimeRow
            {
                Day = r.Day, Hour = r.Hour, UserSid = r.UserSid, UserName = Clip(r.UserName, 200), Host = WebActivityRules.Host(r.Host)!,
                Pages = Math.Clamp(r.Pages, 0, 100_000), Seconds = Seconds(r.Seconds), Blocked = Math.Clamp(r.Blocked, 0, 100_000),
                // A time in the future (a wrong clock on the PC) is not kept.
                Last = r.Last is { } l && l <= options.Time.GetUtcNow().AddMinutes(10) ? l : null,
            }).ToList(),
            Searches = report.Searches.Where(r => r.Id is { Length: > 0 and <= 64 } && Valid(r.Day ?? "", 0, r.UserSid ?? "")
                    && WebActivityRules.Clip(r.Engine, WebActivityRules.MaxEngine) != null && WebActivityRules.Clip(r.Query, WebActivityRules.MaxQuery) != null)
                .Select(r => new SearchRow
                {
                    Id = r.Id, Time = r.Time, Day = r.Day, UserSid = r.UserSid, UserName = Clip(r.UserName, 200),
                    Engine = WebActivityRules.Clip(r.Engine, WebActivityRules.MaxEngine)!.ToLowerInvariant(), Query = WebActivityRules.Clip(r.Query, WebActivityRules.MaxQuery)!,
                }).ToList(),
            // A day's total, at most what a day holds.
            Videos = report.Videos.Where(r => Valid(r.Day ?? "", 0, r.UserSid ?? "") && WebActivityRules.IsVideoId(r.VideoId) && WebActivityRules.VideoKind(r.Kind) != null)
                .Select(r => new VideoTimeRow
                {
                    Day = r.Day, UserSid = r.UserSid, UserName = Clip(r.UserName, 200), Kind = WebActivityRules.VideoKind(r.Kind)!, VideoId = r.VideoId,
                    Title = WebActivityRules.Clip(r.Title, WebActivityRules.MaxTitle), Channel = WebActivityRules.Clip(r.Channel, WebActivityRules.MaxName),
                    Artist = WebActivityRules.Clip(r.Artist, WebActivityRules.MaxName), Album = WebActivityRules.Clip(r.Album, WebActivityRules.MaxName),
                    Seconds = Math.Clamp(r.Seconds, 0, 24 * 3600), Last = r.Last is { } l && l <= options.Time.GetUtcNow().AddMinutes(10) ? l : null,
                }).ToList(),
        };
        using var tx = store.Begin();
        store.ApplyUsage(Device(ctx).Id, clean, options.Time.GetUtcNow(), tx);
        tx.Commit();
        return Results.NoContent();
    }

    static async Task<IResult> Socket(HttpContext ctx, AgentHub hub)
    {
        if (!ctx.WebSockets.IsWebSocketRequest) return Results.Problem("WebSocket upgrade required", statusCode: 400);
        using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
        await hub.RunAsync(Device(ctx).Id, ws, ctx.RequestAborted);
        return Results.Empty;
    }

    // ------------------------------------------------------------------ input limits

    static string? Clip(string? s, int max) => s is null ? null : s.Length <= max ? s : s[..max];

    static void Sanitize(InventoryItem p)
    {
        p.Path = Clip(p.Path, 1024) ?? "";
        p.DisplayName = Clip(p.DisplayName, 300);
        p.ProductName = Clip(p.ProductName, 300);
        p.CompanyName = Clip(p.CompanyName, 300);
        p.FileVersion = Clip(p.FileVersion, 100);
        p.OriginalFileName = Clip(p.OriginalFileName, 300);
        p.Sha1 = p.Sha1 is { Length: 40 } h && h.All(char.IsAsciiHexDigit) ? h.ToLowerInvariant() : null;
        p.PackageFamilyName = Clip(p.PackageFamilyName, 300);
        p.AppUserModelId = Clip(p.AppUserModelId, 500);
        p.SignatureStatus = Clip(p.SignatureStatus, 60) ?? "Unknown";
        p.InstallId = Clip(p.InstallId, 64);
        p.StartedByRuleId = Clip(p.StartedByRuleId, 64);
    }

    static void Sanitize(AgentEvent e)
    {
        e.Id = Clip(e.Id, 64)!;
        e.Type = Clip(e.Type, 40)!;
        e.Path = Clip(e.Path, 1024);
        e.DisplayName = Clip(e.DisplayName, 300);
        e.Message = Clip(e.Message, 2000);
        e.Reason = Clip(e.Reason, 1000);
        e.RuleText = Clip(e.RuleText, 1000);
        e.RuleId = Clip(e.RuleId, 64);
        e.Publisher = Clip(e.Publisher, 300);
        e.PackageFamilyName = Clip(e.PackageFamilyName, 300);
        e.UserSid = Clip(e.UserSid, 200);
        e.UserName = Clip(e.UserName, 200);
        e.StartedBy = Clip(e.StartedBy, 1024);
    }
}

/// <summary>Routes that only <see cref="DeviceAuth"/>-checked agents reach.</summary>
public sealed class DeviceRoute
{
    public static readonly DeviceRoute Instance = new();
}

/// <summary>
/// Checks the device token (Authorization: Bearer ...) and turns away agents that are too old. It is middleware ahead of
/// the rate limits, so it answers before the body is read: a caller without a valid token costs a hash and one lookup,
/// and the limits can tell the PCs apart.
/// </summary>
public sealed class DeviceAuth(RequestDelegate next, Store store, ServerOptions options, ILogger<DeviceAuth> log)
{
    public const string ItemKey = "kidsctrl.device";
    /// <summary>The server's tokens are 43 characters. A longer one is not worth a lookup.</summary>
    const int MaxToken = 200;

    public Task InvokeAsync(HttpContext http)
    {
        if (http.GetEndpoint()?.Metadata.GetMetadata<DeviceRoute>() is null) return next(http);
        return Refusal(http) is { } refusal ? refusal.ExecuteAsync(http) : next(http);
    }

    /// <summary>Null when the request carries a PC's token. The PC is then in the request's items.</summary>
    IResult? Refusal(HttpContext http)
    {
        var auth = http.Request.Headers.Authorization.ToString();
        if (!auth.StartsWith("Bearer ", StringComparison.Ordinal))
            return Results.Problem("Device token required.", statusCode: 401);
        var token = auth.AsSpan("Bearer ".Length).Trim();
        var dev = token.Length is > 0 and <= MaxToken ? store.GetDeviceByTokenHash(Tokens.Hash(token.ToString())) : null;
        if (dev is null) return Results.Problem("Unknown device token. The PC may have been removed; pair it again.", statusCode: 401);

        var agentVersion = http.Request.Headers[ApiVersion.AgentVersionHeader].ToString();
        if (agentVersion.Length > 40) agentVersion = agentVersion[..40];
        if (Version.TryParse(agentVersion, out var v) && v < ApiVersion.MinAgentVersion)
            return Results.Problem($"This agent ({v}) is too old for the server. Install version {ApiVersion.MinAgentVersion} or newer.",
                statusCode: 426, extensions: new Dictionary<string, object?> { ["minAgentVersion"] = ApiVersion.MinAgentVersion.ToString() });

        http.Items[ItemKey] = dev;
        var now = options.Time.GetUtcNow();
        if (agentVersion.Length > 0 && dev.AgentVersion != null && agentVersion != dev.AgentVersion && store.SetAgentVersion(dev.Id, agentVersion))
            log.LogInformation("{Pc} ({Id}) now runs KidsCtrl {Version} (it ran {Was})", dev.Name, dev.Id, agentVersion, dev.AgentVersion);
        if (dev.LastSeen is null || now - dev.LastSeen > TimeSpan.FromSeconds(30) || (agentVersion.Length > 0 && agentVersion != dev.AgentVersion))
            store.TouchDevice(dev.Id, now, agentVersion.Length > 0 ? agentVersion : null);
        return null;
    }
}

/// <summary>The answer to an inventory: how many programs are new, and the policy revision it made, if any.</summary>
sealed record InventoryAnswer(int NewPrograms, long? PolicyRevision);
