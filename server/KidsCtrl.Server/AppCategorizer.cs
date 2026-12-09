using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using KidsCtrl.Server.Storage;
using KidsCtrl.Shared;

namespace KidsCtrl.Server;

/// <summary>
/// "Use AI to categorize programs": the AI sorts each app into a <see cref="ProgramCategories"/> kind, with a one-sentence
/// description and its website, once for all PCs. It works in the background while <see cref="On"/>, one app at a time:
/// the backlog with a <see cref="BacklogGap"/> pause after each lookup, and a new install <see cref="InstallWait"/> after
/// its last file, ahead of the backlog. A decision model picks the kind, and a chat model with a JSON schema gives the rest.
/// </summary>
public sealed class AppCategorizer(Store store, OpenRouterApi api, AiChat ai, PolicyService policy, ServerOptions options, ILogger<AppCategorizer> log)
    : BackgroundService
{
    /// <summary>The parent's switch ("1" when on), and the last refusal from OpenRouter until a lookup works.</summary>
    public const string Setting = "ai_categorize", ErrorSetting = "ai_categorize_error";
    public const string DecisionModel = "typesafe/jev-1.14", DescribeModel = AiChat.DefaultModel;
    public const string DecisionsPath = "/api/alpha/decisions";
    public static readonly TimeSpan InstallWait = TimeSpan.FromMinutes(3), BacklogGap = TimeSpan.FromMinutes(1), RetryAfter = TimeSpan.FromHours(6),
        PauseAfterError = TimeSpan.FromHours(1);
    static readonly TimeSpan Every = TimeSpan.FromSeconds(15), IdleGap = TimeSpan.FromHours(1);
    const int MaxOtherFiles = 15, MaxDescription = 300, MaxWebsite = 300;

    /// <summary>A minute after the last lookup ended, or an hour after the backlog was found empty.</summary>
    DateTimeOffset _nextBacklog = DateTimeOffset.MinValue;
    /// <summary>After OpenRouter refused (or was not reached), nothing is asked until then.</summary>
    DateTimeOffset _pausedUntil = DateTimeOffset.MinValue;
    readonly SemaphoreSlim _round = new(1, 1);
    DateTimeOffset Now => options.Time.GetUtcNow();

    public static bool On(Store store, Tx? tx = null) => store.GetSetting(Setting, tx) != null && AiChat.Status(store, tx).IsOn;

    /// <summary>Only with the server's option (<see cref="Policy.HashPrograms"/>).</summary>
    public static bool HashPrograms(ServerOptions options, Store store, Tx? tx = null) => options.UseHashToEnrichPgrmData && On(store, tx);

    /// <summary>As the shared Programs list groups it (the key app_info uses).</summary>
    public static AppFolder AppOf(InventoryItem item) => AppFolders.Of(WinPath.AnyAccount(item.Path), item.PackageFamilyName, item.DisplayName);

    /// <summary>The backlog and a pause after an error start over now.</summary>
    public void Retry() => _nextBacklog = _pausedUntil = DateTimeOffset.MinValue;

    /// <summary>Their apps go ahead of the backlog once the install settles.</summary>
    public void Installed(IEnumerable<InventoryItem> items)
    {
        if (!On(store)) return;
        var due = Now + InstallWait;
        foreach (var key in items.Select(i => AppOf(i).Key).Distinct()) store.SetAppDue(key, due);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        ProgramCategories.SeedDefaultLimits(store);
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await Task.Delay(Every, options.Time, stoppingToken); } catch (OperationCanceledException) { return; }
            try { await RunOnceAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { log.LogWarning(ex, "Categorizing programs with AI failed"); }
        }
    }

    /// <summary>Every new install whose wait is over, then one backlog app when its minute has passed.</summary>
    public async Task RunOnceAsync(CancellationToken ct)
    {
        await _round.WaitAsync(ct);
        try { await RoundAsync(ct); }
        finally { _round.Release(); }
    }

    async Task RoundAsync(CancellationToken ct)
    {
        var now = Now;
        if (!On(store) || now < _pausedUntil) return;
        var due = store.DueApps(now);
        bool backlog = now >= _nextBacklog;
        if (due.Count == 0 && !backlog) return;
        var apps = Apps();
        foreach (var key in due)
        {
            if (!On(store) || Now < _pausedUntil) return;
            if (apps.TryGetValue(key, out var app)) await CategorizeAsync(app, ct);
            else store.ClearAppDue(key);
        }
        // A new install's lookup counts too: the backlog waits a minute after it.
        if (Now < _nextBacklog || !On(store) || Now < _pausedUntil) return;
        var known = store.AllAppInfo();
        var next = apps.Values.Where(a => known.GetValueOrDefault(a.Key) is not { } i || i.At is null && i.Due is null && (i.TriedAt is null || now - i.TriedAt >= RetryAfter))
            .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
        // Every app is known, so do not read every PC's programs again each minute.
        if (next is null) _nextBacklog = now + IdleGap;
        else await CategorizeAsync(next, ct);
    }

    /// <summary>Each place once.</summary>
    public sealed record App(string Key, string Name, string Folder, string? PackageFamilyName, List<InventoryItem> Files);

    /// <summary>
    /// The apps on every PC's Programs list, by key. Only real apps: an install folder, a Store package, or a single file
    /// elsewhere (not a whole Downloads folder).
    /// </summary>
    Dictionary<string, App> Apps()
    {
        var apps = new Dictionary<string, App>(StringComparer.Ordinal);
        var folders = new Dictionary<string, AppFolder>(StringComparer.Ordinal);
        foreach (var pc in store.ListDevices())
        {
            var matcher = policy.ChildMatcher(pc);
            foreach (var row in store.GetInventory(pc.Id))
            {
                if (!PolicyService.ShownToParent(policy.Evaluate(matcher, row.Item), matcher, row.Item)) continue;
                var folder = AppOf(row.Item);
                folders.TryAdd(folder.Key, folder);
                if (!apps.TryGetValue(folder.Key, out var app))
                    apps[folder.Key] = app = new App(folder.Key, folder.Name, folder.Folder, folder.PackageFamilyName, []);
                var any = WinPath.AnyAccount(row.Item.Path);
                if (!app.Files.Any(f => WinPath.AnyAccount(f.Path).Equals(any, StringComparison.OrdinalIgnoreCase))) app.Files.Add(row.Item);
            }
        }
        foreach (var (key, f) in folders)
            if (!f.RuleFolder && f.PackageFamilyName is null && apps[key].Files.Count > 1) apps.Remove(key);
        return apps;
    }

    /// <summary>
    /// An .exe named like the app (steam.exe in Steam), else its biggest .exe (an uninstaller is small), else any file.
    /// </summary>
    public static InventoryItem MainFile(App app)
    {
        static string Letters(string s) => new(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        var name = Letters(app.Name);
        return app.Files.Where(f => f.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(f => Letters(Path.GetFileNameWithoutExtension(f.FileName)) is { Length: > 0 } n && name.Length > 0 && (name.Contains(n) || n.Contains(name)))
            .ThenByDescending(f => f.Size).FirstOrDefault() ?? app.Files[0];
    }

    /// <summary>
    /// The app's name and folder, the main program's details, hash and signature, and its other file names. Paths in a
    /// profile name no account.
    /// </summary>
    public static JsonObject Facts(App app)
    {
        var main = MainFile(app);
        var facts = new JsonObject
        {
            ["app_name"] = app.Name,
            ["install_folder"] = WinPath.AnyAccount(app.Folder),
            ["main_program"] = new JsonObject
            {
                ["path"] = WinPath.AnyAccount(main.Path),
                ["file_description"] = main.DisplayName,
                ["product_name"] = main.ProductName,
                ["company"] = main.CompanyName,
                ["version"] = main.FileVersion,
                ["original_file_name"] = main.OriginalFileName,
                ["sha1"] = main.Sha1,
                ["signature"] = main.SignatureStatus,
                ["signed_by"] = main.SignatureStatus == "Valid" ? main.Signer?.Dn : null,
                ["certificate_issuer"] = main.SignatureStatus == "Valid" ? main.Issuer?.Dn : null,
            },
        };
        if (app.PackageFamilyName is { } pfn) facts["store_package"] = pfn;
        var others = app.Files.Where(f => f != main).Select(f => f.FileName).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxOtherFiles).ToArray();
        if (others.Length > 0) facts["other_files"] = new JsonArray(others.Select(n => (JsonNode)n).ToArray());
        return facts;
    }

    /// <summary>One choice question, with the kinds as its options.</summary>
    public static JsonObject DecisionRequest(JsonObject facts) => new()
    {
        ["model"] = DecisionModel,
        ["state"] = facts,
        ["questions"] = new JsonObject
        {
            ["category"] = new JsonObject
            {
                ["type"] = "choice",
                ["instructions"] = "Which kind of Windows software is this installed app? Judge by its name, publisher, signature, " +
                                   "file names and install folder. Choose built_in only for parts of Windows itself that Windows needs to " +
                                   "work. Choose other only when no other kind fits.",
                ["criteria"] = new JsonObject(ProgramCategories.All.Select(c =>
                    KeyValuePair.Create(c.Key, (JsonNode?)$"{c.Name}: {c.Covers} Examples: {c.Examples}."))),
            },
        },
    };

    /// <summary>Answered as JSON (structured outputs).</summary>
    public static JsonObject DescribeRequest(JsonObject facts) => new()
    {
        ["model"] = DescribeModel,
        ["messages"] = new JsonArray(
            new JsonObject
            {
                ["role"] = "system",
                ["content"] = "You identify Windows programs for parents. From the facts about one installed app, write what the program " +
                              "is and what people use it for, in one plain sentence of at most 25 words. Also give the address of the " +
                              "program's official homepage or main website, starting with https://. If you do not know the program, " +
                              "describe it from the facts and leave the website empty. Never guess a website.",
            },
            new JsonObject { ["role"] = "user", ["content"] = facts.ToJsonString() }),
        ["response_format"] = new JsonObject
        {
            ["type"] = "json_schema",
            ["json_schema"] = new JsonObject
            {
                ["name"] = "program",
                ["strict"] = true,
                ["schema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["description"] = new JsonObject { ["type"] = "string", ["description"] = "One sentence: what the program is." },
                        ["website"] = new JsonObject { ["type"] = "string", ["description"] = "The official homepage (https://...), or empty when unknown." },
                    },
                    ["required"] = new JsonArray("description", "website"),
                    ["additionalProperties"] = false,
                },
            },
        },
        // Only providers that keep to the schema.
        ["provider"] = new JsonObject { ["require_parameters"] = true },
    };

    /// <summary>The kind and how sure the model is. A refused question counts as Other.</summary>
    public static (int Category, double? Confidence) ReadDecision(JsonNode answer)
    {
        var a = answer["answers"]?["category"];
        if (a?["type"]?.ToString() == "refusal") return (ProgramCategories.Other, null);
        var choice = a?["choice"]?.ToString();
        var category = ProgramCategories.All.FirstOrDefault(c => c.Key == choice)
            ?? throw new OpenRouterException("The decision model gave no category" + (choice is null ? "." : $" (it answered “{choice}”)."));
        return (category.Id, a?["confidence"] is JsonValue v && v.TryGetValue(out double conf) ? conf : null);
    }

    /// <summary>One line of at most <see cref="MaxDescription"/> characters, and an http(s) website, or nulls.</summary>
    public static (string? Description, string? Website) ReadDescription(JsonNode answer)
    {
        JsonNode? json = null;
        try { json = JsonNode.Parse(answer["choices"]?[0]?["message"]?["content"]?.ToString() ?? ""); } catch (JsonException) { }
        if (json is not JsonObject) throw new OpenRouterException("The description model's answer wasn't the JSON it was asked for.");
        var text = string.Join(' ', (json["description"]?.ToString() ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var description = text.Length == 0 ? null : text.Length > MaxDescription ? text[..MaxDescription].TrimEnd() + "…" : text;
        var site = json["website"]?.ToString().Trim();
        var website = site is { Length: > 0 and <= MaxWebsite } && Uri.TryCreate(site, UriKind.Absolute, out var uri)
                      && uri.Scheme is "https" or "http" && uri.Host.Contains('.') && !site.Any(char.IsWhiteSpace) ? uri.AbsoluteUri : null;
        return (description, website);
    }

    /// <summary>A failure is kept too, and the app is tried again later.</summary>
    async Task CategorizeAsync(App app, CancellationToken ct)
    {
        if (store.GetSetting(AiChat.KeySetting) is not { } key) return;
        var facts = Facts(app);
        try { await AskAsync(app, key, facts, ct); }
        // The backlog's pause starts when the lookup ends, however long the models took.
        finally { if (_nextBacklog < Now + BacklogGap) _nextBacklog = Now + BacklogGap; }
    }

    async Task AskAsync(App app, string key, JsonObject facts, CancellationToken ct)
    {
        try
        {
            var (category, confidence) = ReadDecision(await api.SendAsync(key, HttpMethod.Post, DecisionsPath, DecisionRequest(facts), ct));
            var (description, website) = ReadDescription(await api.SendAsync(key, HttpMethod.Post, "chat/completions", DescribeRequest(facts), ct));
            store.SetAppInfo(app.Key, category, confidence, description, website, DecisionModel + " + " + DescribeModel, Now);
            store.DeleteSetting(ErrorSetting);
            log.LogInformation("AI categorized {App} as {Category}", app.Name, ProgramCategories.Get(category)!.Name);
        }
        catch (Exception ex) when (ex is OpenRouterException or HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            store.SetAppError(app.Key, ex.Message, Now);
            log.LogWarning("AI couldn't categorize {App}: {Error}", app.Name, ex.Message);
            // OpenRouter refused the call or was not reached: the next app would fail the same way, so pause for an hour.
            // An answer without a usable category or JSON (no HTTP status) is about this app only.
            if (ex is not OpenRouterException { Status: null })
            {
                _pausedUntil = Now + PauseAfterError;
                store.SetSetting(ErrorSetting, KcJson.Serialize(new KeyStatus(KeyStatus.Refused, ex.Message, Now)));
            }
            if (ex is OpenRouterException { Status: HttpStatusCode.Unauthorized } refused) await ai.NoteRefusalAsync(refused);
        }
    }
}
