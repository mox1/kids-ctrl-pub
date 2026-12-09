using System.Net.WebSockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using KidsCtrl.Server.Storage;
using KidsCtrl.Shared;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace KidsCtrl.Server;

/// <param name="Off">While AI is off: what the child sees.</param>
public sealed record ChatSessionView(bool On, string? Name, string? PcName, string? Off = null);
public sealed record ChatSummaryView(string Id, string Title, DateTimeOffset Updated);
/// <param name="Kind">"help": the child pressed Help!.</param>
/// <param name="Code">The program the AI put in the Code Lab. For the parents, also the one the Code Lab sent with the child's message.</param>
/// <param name="Output">For the parents: the last Run's output sent with the child's message.</param>
public sealed record ChatMessageView(string Role, string Text, DateTimeOffset At, List<ChatImageInfo> Images, string? Kind = null, string? Code = null, string? Output = null);
/// <param name="Program">Null: none yet.</param>
public sealed record ChatView(string Id, string Title, DateTimeOffset Updated, List<ChatMessageView> Messages, string? Program = null);
/// <param name="Lab">Null while the Code Lab is closed.</param>
public sealed record ChatTextBody(string? Text, CodeLabContext? Lab = null);
/// <summary>Saved as the child types.</summary>
public sealed record ChatProgramBody(string? Program);
/// <summary>Empty when nothing was understood.</summary>
public sealed record ChatTranscriptView(string Text);

/// <param name="RedirectSites">AI chatbots go to AI-Chat (<see cref="AiSiteNames"/> says which).</param>
/// <param name="RedirectCategory">So do sites in Cloudflare's AI category. Needs <paramref name="Cloudflare"/>.</param>
/// <param name="On">Every AI feature works.</param>
/// <param name="Enabled">The parent's switch for every AI feature.</param>
/// <param name="KeySet">A key is saved, but it can be refused.</param>
/// <param name="Cloudflare">Website categories work.</param>
/// <param name="CategorizeError">Why the last lookup failed, until one works. Lookups pause for an hour after a failure.</param>
/// <param name="CodeLab">The Code Lab server's last health check (every 5 minutes).</param>
public sealed record AiSettingsView(bool On, bool Enabled, bool KeySet, KeyStatus Status, string Model, string DefaultModel, string SystemPrompt,
    string DefaultSystemPrompt, AiImageSettings Image, AiImageSettings DefaultImage, bool RedirectSites, bool RedirectCategory, bool Cloudflare,
    List<string> AiSiteNames, bool Categorize, int Categorized, KeyStatus? CategorizeError, CodeLabHealth CodeLab);
public sealed record AiEnabledBody(bool Enabled);
/// <summary>Null: unchanged.</summary>
public sealed record AiSettingsBody(string? Key, string? Model, string? SystemPrompt, AiImageSettings? Image, bool? RedirectSites = null, bool? RedirectCategory = null,
    bool? Categorize = null);
/// <summary>All-time spend in US dollars. Null: no key, or OpenRouter did not say.</summary>
public sealed record AiSpendView(double? Spent);
public sealed record ParentChatView(string Id, string DeviceId, string PcName, string? Account, string Title, DateTimeOffset Created,
    DateTimeOffset Updated, DateTimeOffset? Hidden, List<ChatMessageView>? Messages = null, string? Program = null);

/// <summary>
/// The child's chat page (/chat/) and its API exist only for a browser with the chat cookie (<see cref="Scheme"/>, one
/// PC and account). Anyone else gets a bare 404 (<see cref="Gate"/>). The cookie comes from a one-time code that the PC's
/// service fetched (agent/chat-link). The parents' routes are under /api/v1/admin/ai.
/// </summary>
public static class ChatEndpoints
{
    public const string Scheme = "chat", Policy = "chat", SignInPath = "/chat/signin";
    const string DeviceClaim = "device", SidClaim = "sid";

    /// <summary>A PC and an account. It ends when the PC is removed.</summary>
    public static void AddChatCookie(AuthenticationBuilder auth) => auth.AddCookie(Scheme, c =>
    {
        c.Cookie.Name = "kidsctrl-chat";
        c.Cookie.HttpOnly = true;
        c.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        c.Cookie.SameSite = SameSiteMode.Strict;
        c.ExpireTimeSpan = TimeSpan.FromDays(7);
        c.SlidingExpiration = true;
        c.Events.OnRedirectToLogin = ctx => { ctx.Response.StatusCode = 401; return Task.CompletedTask; };
        c.Events.OnRedirectToAccessDenied = ctx => { ctx.Response.StatusCode = 403; return Task.CompletedTask; };
        c.Events.OnValidatePrincipal = async ctx =>
        {
            var store = ctx.HttpContext.RequestServices.GetRequiredService<Store>();
            if (ctx.Principal?.FindFirst(DeviceClaim)?.Value is not { } id || store.GetDevice(id) is null)
            {
                ctx.RejectPrincipal();
                await ctx.HttpContext.SignOutAsync(Scheme);
            }
        };
    });

    /// <summary>
    /// Without a valid chat cookie, a bare 404 like an unknown address, so that nobody learns anything about the chat.
    /// Only <see cref="SignInPath"/> is open.
    /// </summary>
    public static async Task Gate(HttpContext ctx, RequestDelegate next)
    {
        var path = ctx.Request.Path;
        if ((path.StartsWithSegments("/chat") || path.StartsWithSegments(ApiVersion.Prefix + "/chat")) && path != SignInPath)
        {
            var auth = await ctx.AuthenticateAsync(Scheme);
            if (!auth.Succeeded)
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            ctx.User = auth.Principal;
        }
        await next(ctx);
    }

    public static void Map(WebApplication app)
    {
        // A page load, so there is no X-KidsCtrl header. A wrong, used or old code is a bare 404 too.
        app.MapGet(SignInPath, SignIn).RequireRateLimiting("chat-code");
        var chat = app.MapGroup(ApiVersion.Prefix + "/chat").AddEndpointFilter<CsrfFilter>().AddEndpointFilter<AdminProblemFilter>();
        var signed = chat.MapGroup("").RequireAuthorization(Policy);
        signed.MapGet("/session", Session);
        signed.MapGet("/chats", List);
        signed.MapPost("/chats", Start);
        signed.MapGet("/chats/{id}", Get);
        signed.MapPost("/chats/{id}/messages", Send);
        signed.MapDelete("/chats/{id}", Remove);
        signed.MapPost("/transcribe", Transcribe).MaxBody(MaxRecording);
        signed.MapGet("/images/{id}", ChildImage);
        signed.MapPut("/chats/{id}/program", SaveProgram);
        // A WebSocket: GET over HTTP/1.1, CONNECT over HTTP/2 (what browsers use on an HTTP/2 connection).
        signed.MapMethods("/run", [HttpMethods.Get, HttpMethods.Connect], Run);
    }

    /// <summary>Inside the admin group (signed-in parent, CSRF header).</summary>
    public static void MapAdmin(RouteGroupBuilder api)
    {
        api.MapGet("/ai", GetSettings);
        api.MapPut("/ai", PutSettings);
        api.MapDelete("/ai", TurnOff);
        api.MapPut("/ai/enabled", PutEnabled);
        api.MapGet("/ai/models", Models);
        api.MapGet("/ai/spend", Spend);
        api.MapGet("/ai/chats", ParentChats);
        api.MapGet("/ai/chats/{id}", ParentChat);
        api.MapGet("/ai/images/{id}", ParentImage);
    }

    /// <summary>A code for the account that opened AI-Chat on this PC. The service names the account.</summary>
    public static IResult ChatLink(DeviceRow dev, ChatLinkRequest body, AiChat ai)
    {
        if (!ai.On()) throw AdminException.Conflict(AiChat.OffMessage(ai.Status()));
        if (body.UserSid is not { Length: > 0 and <= 200 } sid) throw AdminException.BadRequest("Which account?");
        var name = body.UserName is { Length: > 0 } n ? n[..Math.Min(n.Length, 200)] : null;
        return Results.Ok(new ChatLinkResponse { Code = ai.NewCode(new ChatAccount(dev.Id, sid, name)) });
    }

    // ------------------------------------------------------------------ the child's page

    /// <summary><see cref="Gate"/> lets a request through only with a chat cookie.</summary>
    static ChatAccount Who(HttpContext ctx) =>
        ctx.User.FindFirst(DeviceClaim)?.Value is { } d && ctx.User.FindFirst(SidClaim)?.Value is { } s
            ? new ChatAccount(d, s, ctx.User.Identity?.Name) : throw new AdminException(404, "Not found.");

    static readonly Microsoft.Extensions.FileProviders.IFileInfo ChatPage =
        new Microsoft.Extensions.FileProviders.ManifestEmbeddedFileProvider(typeof(ServerApp).Assembly, "wwwroot").GetFileInfo("chat/index.html");

    /// <summary>
    /// GET /chat/signin?c=: a good code becomes the chat cookie (once, within 2 minutes). The answer is the chat page
    /// itself, not a redirect: Firefox counts a redirect as part of the visit that started on the extension's page and
    /// holds back the SameSite=Strict cookie. One page load also means Firefox's "Not Secure" flash shows once.
    /// </summary>
    static async Task<IResult> SignIn(HttpContext ctx, string? c, Store store, ServerOptions o)
    {
        var who = c is { Length: > 0 and <= 100 } ? store.TakeChatCode(AiChat.CodeHash(c), o.Time.GetUtcNow()) : null;
        if (who is null) return Results.NotFound();
        await ctx.SignInAsync(Scheme, new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, who.UserName ?? ""), new Claim(DeviceClaim, who.DeviceId), new Claim(SidClaim, who.UserSid)], Scheme)),
            new AuthenticationProperties { IsPersistent = true });
        ctx.Response.Headers.CacheControl = "no-store";
        return Results.Stream(ChatPage.CreateReadStream(), "text/html; charset=utf-8");
    }

    static IResult Session(HttpContext ctx, Store store, AiChat ai)
    {
        var who = Who(ctx);
        return Results.Ok(new ChatSessionView(ai.On(), who.UserName, store.GetDevice(who.DeviceId)?.Name, ai.On() ? null : AiChat.OffMessage(ai.Status())));
    }

    /// <summary>Only when it belongs to this account and the child has not removed it.</summary>
    static ChatRow Own(HttpContext ctx, Store store, string id) =>
        store.GetChat(id) is { Hidden: null } c && Who(ctx) is var who && c.DeviceId == who.DeviceId &&
        string.Equals(c.UserSid, who.UserSid, StringComparison.OrdinalIgnoreCase) ? c : throw AdminException.NotFound("Chat");

    /// <summary>The child gets only the programs the AI wrote. The parents also see what the Code Lab sent along.</summary>
    static List<ChatMessageView> Messages(Store store, string chatId, bool parent = false) =>
        store.GetChatMessages(chatId).Select(m => new ChatMessageView(m.Role, m.Text, m.At, m.Images, m.Kind,
            parent || m.Role == "assistant" ? m.Code : null, parent ? m.Output : null)).ToList();

    static ChatView View(Store store, ChatRow c) => new(c.Id, c.Title, c.Updated, Messages(store, c.Id), c.Program);

    static IResult List(HttpContext ctx, Store store)
    {
        var who = Who(ctx);
        return Results.Ok(store.ListChats(who.DeviceId, who.UserSid).Select(c => new ChatSummaryView(c.Id, c.Title, c.Updated)).ToList());
    }

    static IResult Get(HttpContext ctx, string id, Store store) => Results.Ok(View(store, Own(ctx, store, id)));

    static Task<IResult> Start(HttpContext ctx, ChatTextBody body, Store store, AiChat ai) => Answer(ctx, null, body, store, ai);

    static Task<IResult> Send(HttpContext ctx, string id, ChatTextBody body, Store store, AiChat ai) => Answer(ctx, Own(ctx, store, id).Id, body, store, ai);

    static async Task<IResult> Answer(HttpContext ctx, string? chatId, ChatTextBody body, Store store, AiChat ai)
    {
        var text = (body.Text ?? "").Trim();
        if (text.Length == 0) throw AdminException.BadRequest("Type a message first.");
        if (text.Length > AiChat.MaxMessage) throw AdminException.BadRequest($"That message is too long (at most {AiChat.MaxMessage} letters).");
        if (!ai.On()) throw AdminException.Conflict(AiChat.OffMessage(ai.Status()));
        var lab = body.Lab is { } l
            ? new CodeLabContext(LabText(l.Program, CodeLab.MaxProgram, "program"),
                l.Output is { } o ? Printable(o.Length > CodeLab.MaxOutput ? "…" + o[^CodeLab.MaxOutput..] : o) : null, l.Help)
            : null;
        try
        {
            // Not cancelled when the page goes away: the answer is kept and shows when the chat opens again.
            var id = await ai.SendAsync(Who(ctx), chatId, text, lab, CancellationToken.None);
            return Results.Ok(View(store, store.GetChat(id)!));
        }
        catch (OpenRouterException ex) { throw new AdminException(502, ai.ChildError(ex)); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { throw new AdminException(502, "The AI didn't answer. Try again in a moment."); }
    }

    // ------------------------------------------------------------------ the Code Lab

    /// <summary>"" when empty. Refused when too long or with control characters.</summary>
    static string LabText(string? text, int max, string what)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        if (text.Length > max) throw AdminException.BadRequest($"The {what} is too long (at most {max:N0} letters).");
        return CodeLab.Clean(text, max) ?? throw AdminException.BadRequest($"The {what} has characters that Python can't read. Delete them and try again.");
    }

    /// <summary>For the AI: tabs and new lines, no other control characters.</summary>
    static string Printable(string text) => new(text.ReplaceLineEndings("\n").Where(c => !char.IsControl(c) || c is '\n' or '\t').ToArray());

    /// <summary>Saved as the child types (empty: none).</summary>
    static IResult SaveProgram(HttpContext ctx, string id, ChatProgramBody body, Store store)
    {
        var chat = Own(ctx, store, id);
        var program = LabText(body.Program, CodeLab.MaxProgram, "program");
        store.SetChatProgram(chat.Id, program.Length > 0 ? program : null);
        return Results.NoContent();
    }

    /// <summary>
    /// A WebSocket that runs the program in a gVisor sandbox on the Code Lab server (<see cref="CodeLab"/>), like a
    /// terminal. The page sends {"program"}, then {"input"} per typed line. The server sends {"out"} and {"err"}, then
    /// {"end"} (<see cref="CodeRunEnd"/>) or {"error"}, and closes. Stop on the page ends the sandbox too.
    /// </summary>
    static async Task Run(HttpContext ctx, CodeLab lab, AiChat ai)
    {
        // A WebSocket carries no X-KidsCtrl header, so only a page of this server can open one. The cookie is SameSite=Strict too.
        if (!ctx.WebSockets.IsWebSocketRequest || !Uri.TryCreate(ctx.Request.Headers.Origin.ToString(), UriKind.Absolute, out var origin)
            || !string.Equals(origin.Host, ctx.Request.Host.Host, StringComparison.OrdinalIgnoreCase))
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        // One sender at a time, so that the output stays in order and the end comes last.
        Task Send(string name, JsonNode? value) => ws.SendAsync(Encoding.UTF8.GetBytes(new JsonObject { [name] = value }.ToJsonString()),
            WebSocketMessageType.Text, true, stop.Token);
        var typing = Task.CompletedTask;
        string? error = null;
        try
        {
            if (!ai.On()) throw AdminException.Conflict(AiChat.OffMessage(ai.Status()));
            var program = LabText(Text(await ReceiveAsync(ws, stop.Token), "program"), CodeLab.MaxProgram, "program");
            if (program.Length == 0) throw AdminException.BadRequest("Write a program first.");
            // The child's lines, until Stop closes the page's side.
            var input = Channel.CreateBounded<string>(new BoundedChannelOptions(100) { FullMode = BoundedChannelFullMode.DropWrite });
            typing = Task.Run(async () =>
            {
                try
                {
                    while (await ReceiveAsync(ws, stop.Token) is { } message)
                        if (Text(message, "input") is { Length: <= CodeLab.MaxInput } line && !line.Any(char.IsControl)) input.Writer.TryWrite(line);
                }
                catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or AdminException) { }
                stop.Cancel();
            });
            var end = await lab.RunAsync(Who(ctx), program, input.Reader, (text, isError) => Send(isError ? "err" : "out", text), stop.Token);
            await Send("end", JsonSerializer.SerializeToNode(end, KcJson.Info<CodeRunEnd>()));
        }
        catch (AdminException ex) { error = ex.Message; }
        catch (Exception ex) when (ex is WebSocketException || ex is OperationCanceledException && stop.IsCancellationRequested) { }
        try
        {
            if (error != null) await Send("error", error);
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException) { }
        // Cutting the connection before the page answers the close could lose the last messages, so wait for it (at most 5 s).
        if (typing.IsCompleted && ws.State == WebSocketState.CloseSent) typing = ReceiveAsync(ws, stop.Token);
        stop.CancelAfter(TimeSpan.FromSeconds(5));
        try { await typing; }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or AdminException) { }
    }

    /// <summary>Null: it closed. 128 KB holds the longest program, even with every letter escaped.</summary>
    static async Task<JsonNode?> ReceiveAsync(WebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[128 * 1024];
        for (int used = 0; ;)
        {
            if (used == buffer.Length) throw AdminException.BadRequest($"The program is too long (at most {CodeLab.MaxProgram:N0} letters).");
            var r = await ws.ReceiveAsync(buffer.AsMemory(used), ct);
            if (r.MessageType == WebSocketMessageType.Close) return null;
            used += r.Count;
            if (!r.EndOfMessage) continue;
            try { return JsonNode.Parse(buffer.AsSpan(0, used)) ?? new JsonObject(); }
            catch (JsonException) { throw AdminException.BadRequest("The page sent something the server can't read."); }
        }
    }

    /// <summary>Null: missing or not text.</summary>
    static string? Text(JsonNode? message, string name) =>
        (message as JsonObject)?[name] is JsonValue v && v.TryGetValue(out string? text) ? text : null;

    /// <summary>The page stops a recording after 2 minutes. Opus at Firefox's rates stays far below this.</summary>
    const long MaxRecording = 10 * 1024 * 1024;

    /// <summary>
    /// The recording as text, for when Firefox cannot recognize speech on the PC. The words go to the message box, not the chat.
    /// </summary>
    static async Task<IResult> Transcribe(HttpRequest req, AiChat ai, CancellationToken ct)
    {
        if (!ai.On()) throw AdminException.Conflict(AiChat.OffMessage(ai.Status()));
        var format = req.ContentType?.Split(';')[0].Trim().ToLowerInvariant() switch
        {
            "audio/webm" => "webm",
            "audio/ogg" => "ogg",
            _ => throw AdminException.BadRequest("Send the recording as WebM or Ogg audio."),
        };
        using var body = new MemoryStream();
        await req.Body.CopyToAsync(body, ct);
        if (body.Length == 0) throw AdminException.BadRequest("Nothing was recorded.");
        try { return Results.Ok(new ChatTranscriptView(await ai.TranscribeAsync(body.ToArray(), format, ct))); }
        catch (OpenRouterException ex) { throw new AdminException(502, ai.ChildError(ex)); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { throw new AdminException(502, "The words couldn't be written down. Try again in a moment."); }
    }

    static IResult Remove(HttpContext ctx, string id, Store store, ServerOptions o)
    {
        store.HideChat(Own(ctx, store, id).Id, o.Time.GetUtcNow());
        return Results.NoContent();
    }

    static IResult ChildImage(HttpContext ctx, string id, Store store)
    {
        var img = store.GetChatImage(id) ?? throw AdminException.NotFound("Picture");
        Own(ctx, store, img.ChatId);
        return Results.File(img.Data, img.Mime);
    }

    // ------------------------------------------------------------------ the parents' settings and the chats

    static AiSettingsView Settings(AiChat ai, Store store, CodeLab lab)
    {
        bool cloudflare = GatewaySync.Status(store).IsOn;
        return new(ai.On(), store.GetSetting(AiChat.OffSetting) is null, store.GetSetting(AiChat.KeySetting) != null, ai.Status(),
            ai.Model(), AiChat.DefaultModel, ai.SystemPrompt(), AiChat.DefaultSystemPrompt, ai.Image(), AiChat.DefaultImage,
            store.GetSetting(AiChat.RedirectSitesSetting) != null, store.GetSetting(AiChat.RedirectCategorySetting) != null && cloudflare,
            cloudflare, AiSites.Known.Select(s => s.Name).Distinct().ToList(), store.GetSetting(AppCategorizer.Setting) != null, store.CountCategorizedApps(),
            KeyStatus.Refusal(store, AppCategorizer.ErrorSetting), lab.Health);
    }

    static IResult GetSettings(AiChat ai, Store store, CodeLab lab) => Results.Ok(Settings(ai, store, lab));

    static string? Clean(string? value, int max, string what)
    {
        value = value?.Trim();
        if (string.IsNullOrEmpty(value)) return null;
        if (value.Length > max || value.Any(char.IsControl)) throw AdminException.BadRequest($"That {what} isn't valid.");
        return value;
    }

    /// <summary>
    /// A new key is checked with OpenRouter first (a wrong one is refused, and nothing is saved). A missing key keeps the
    /// saved one. A saved key that OpenRouter refused is checked again. The first key turns AI on for every PC.
    /// </summary>
    static async Task<IResult> PutSettings(AiSettingsBody body, Store store, AiChat ai, OpenRouterApi api, PolicyService policy, AppCategorizer categorizer,
        ServerOptions options, CodeLab lab, CancellationToken ct)
    {
        var key = Clean(body.Key, 300, "API key");
        var saved = store.GetSetting(AiChat.KeySetting);
        if (key is null && saved is null) throw AdminException.BadRequest("Paste your OpenRouter API key.");
        if (key != null && key.Any(char.IsWhiteSpace)) throw AdminException.BadRequest("Paste the API key without spaces.");
        var model = Clean(body.Model, 200, "model");
        if (model != null && model.Any(char.IsWhiteSpace)) throw AdminException.BadRequest("A model's ID has no spaces, e.g. " + AiChat.DefaultModel + ".");
        var prompt = body.SystemPrompt?.Trim().ReplaceLineEndings("\n");
        if (prompt?.Length > 20_000) throw AdminException.BadRequest("The instructions are too long (at most 20,000 letters).");
        var image = body.Image is { } i ? new AiImageSettings
        {
            Model = Clean(i.Model, 200, "image model"), Quality = Clean(i.Quality, 50, "quality"), AspectRatio = Clean(i.AspectRatio, 50, "aspect ratio"),
            Size = Clean(i.Size, 50, "size"), Background = Clean(i.Background, 50, "background"), OutputFormat = Clean(i.OutputFormat, 50, "output format"),
        } : null;
        if (body.RedirectCategory == true && GatewaySync.Status(store) is { IsOn: false } cloudflare)
            throw AdminException.BadRequest(GatewaySync.CategoriesOffMessage(cloudflare));
        bool wasOn = ai.On(), hashedBefore = AppCategorizer.HashPrograms(options, store);
        if (key != null)
        {
            try { await api.CheckKeyAsync(key, ct); }
            catch (OpenRouterException ex) { throw AdminException.BadRequest(ex.Message); }
            catch (HttpRequestException ex) { throw AdminException.BadRequest("The server couldn't reach OpenRouter: " + ex.Message); }
        }
        else if (store.GetSetting(AiChat.RefusedSetting) != null)
        {
            // OpenRouter can accept it again (a key turned back on). If not, it stays refused and the rest is saved.
            try { await api.CheckKeyAsync(saved!, ct); store.DeleteSetting(AiChat.RefusedSetting); }
            catch (Exception ex) when (ex is OpenRouterException or HttpRequestException) { }
        }
        if (key != null)
        {
            store.SetSetting(AiChat.KeySetting, key);
            store.DeleteSetting(AiChat.RefusedSetting);
        }
        if (model is null || model == AiChat.DefaultModel) store.DeleteSetting(AiChat.ModelSetting); else store.SetSetting(AiChat.ModelSetting, model);
        if (string.IsNullOrEmpty(prompt) || prompt == AiChat.DefaultSystemPrompt) store.DeleteSetting(AiChat.PromptSetting);
        else store.SetSetting(AiChat.PromptSetting, prompt);
        if (image != null) store.SetSetting(AiChat.ImageSetting, KcJson.Serialize(image));
        var redirectBefore = AiChat.Redirect(store);
        if (body.RedirectSites is { } sites) { if (sites) store.SetSetting(AiChat.RedirectSitesSetting, "1"); else store.DeleteSetting(AiChat.RedirectSitesSetting); }
        if (body.RedirectCategory is { } category) { if (category) store.SetSetting(AiChat.RedirectCategorySetting, "1"); else store.DeleteSetting(AiChat.RedirectCategorySetting); }
        if (body.Categorize is { } categorize) { if (categorize) store.SetSetting(AppCategorizer.Setting, "1"); else store.DeleteSetting(AppCategorizer.Setting); }
        if (body.Categorize == true) categorizer.Retry();
        if (wasOn != ai.On()) await policy.PublishAllAsync("Turned AI chat on");
        else if (KcJson.Serialize(redirectBefore) != KcJson.Serialize(AiChat.Redirect(store)))
            await policy.PublishAllAsync("Changed which AI websites go to AI-Chat");
        // With the server's option on, the PCs hash their program files only while the AI categorizes them.
        else if (hashedBefore != AppCategorizer.HashPrograms(options, store))
            await policy.PublishAllAsync(hashedBefore ? "Turned off Use AI to categorize programs" : "Turned on Use AI to categorize programs");
        return Results.Ok(Settings(ai, store, lab));
    }

    /// <summary>AI is off until a parent saves another key, and the PCs remove the shortcut. The chats stay.</summary>
    static async Task<IResult> TurnOff(Store store, AiChat ai, PolicyService policy, CodeLab lab)
    {
        bool wasOn = ai.On();
        store.DeleteSetting(AiChat.KeySetting);
        store.DeleteSetting(AiChat.RefusedSetting);
        if (wasOn) await policy.PublishAllAsync("Removed the AI chat key");
        return Results.Ok(Settings(ai, store, lab));
    }

    /// <summary>The key and the settings stay.</summary>
    static async Task<IResult> PutEnabled(AiEnabledBody body, Store store, AiChat ai, PolicyService policy, CodeLab lab)
    {
        bool wasOn = ai.On();
        if (body.Enabled) store.DeleteSetting(AiChat.OffSetting); else store.SetSetting(AiChat.OffSetting, "1");
        if (wasOn != ai.On()) await policy.PublishAllAsync(body.Enabled ? "Turned the AI features on" : "Turned the AI features off");
        return Results.Ok(Settings(ai, store, lab));
    }

    static async Task<IResult> Models(string? kind, OpenRouterApi api, CancellationToken ct)
    {
        try { return Results.Ok(await api.ModelsAsync(kind == "image", ct)); }
        catch (OpenRouterException ex) { throw new AdminException(502, ex.Message); }
        catch (HttpRequestException ex) { throw new AdminException(502, "The server couldn't reach OpenRouter: " + ex.Message); }
    }

    /// <summary>Asked of OpenRouter each time, so it is never out of date.</summary>
    static async Task<IResult> Spend(Store store, OpenRouterApi api, AiChat ai, CancellationToken ct)
    {
        if (store.GetSetting(AiChat.KeySetting) is not { } key) return Results.Ok(new AiSpendView(null));
        try { return Results.Ok(new AiSpendView(await api.SpentAsync(key, ct))); }
        catch (OpenRouterException ex)
        {
            await ai.NoteRefusalAsync(ex);
            throw new AdminException(502, ex.Message);
        }
        catch (HttpRequestException ex) { throw new AdminException(502, "The server couldn't reach OpenRouter: " + ex.Message); }
    }

    static ParentChatView Parent(ChatRow c, Dictionary<string, string> pcs, List<ChatMessageView>? messages = null) =>
        new(c.Id, c.DeviceId, pcs.GetValueOrDefault(c.DeviceId, c.DeviceId), c.UserName, c.Title, c.Created, c.Updated, c.Hidden, messages);

    static IResult ParentChats(Store store)
    {
        var pcs = store.ListDevices().ToDictionary(d => d.Id, d => d.Name);
        return Results.Ok(store.ListAllChats(500).Select(c => Parent(c, pcs)).ToList());
    }

    static IResult ParentChat(string id, Store store) => store.GetChat(id) is { } c
        ? Results.Ok(Parent(c, store.ListDevices().ToDictionary(d => d.Id, d => d.Name), Messages(store, c.Id, parent: true)) with { Program = c.Program })
        : throw AdminException.NotFound("Chat");

    static IResult ParentImage(string id, Store store) =>
        store.GetChatImage(id) is { } img ? Results.File(img.Data, img.Mime) : throw AdminException.NotFound("Picture");
}
