using System.Text;
using System.Text.Json.Nodes;
using KidsCtrl.Server.Storage;

namespace KidsCtrl.Server;

/// <summary>
/// Email through ZeptoMail (Zoho's transactional email), with the templates in templates/ of the private repo
/// (scripts/push-email-templates.mjs uploads them): password reset links, invitations, and "your password was changed".
/// Only with --zoho-api-key (a ZeptoMail Send Mail token) and --public-url, which the links start with.
/// </summary>
public sealed class Mail(ServerOptions options)
{
    public static readonly Uri Endpoint = new("https://api.zeptomail.com/v1.1/email/template");
    public const string From = "noreply@kidsctrl.com";
    /// <summary>ZeptoMail template aliases. Each templates/zepto-*.html names its alias and its merge fields.</summary>
    public const string ResetTemplate = "password-reset", InviteTemplate = "parent-invite", ChangedTemplate = "password-changed";
    public static readonly TimeSpan ResetValid = TimeSpan.FromHours(1), InviteValid = TimeSpan.FromDays(7);
    /// <summary>Reset emails per parent in <see cref="ResetWindow"/>, from any address (the server limits each address too).</summary>
    public const int ResetsPerWindow = 2;
    public static readonly TimeSpan ResetWindow = TimeSpan.FromMinutes(10);

    readonly HttpClient _http = new(options.MailHandler ?? new SocketsHttpHandler(), disposeHandler: options.MailHandler is null)
    {
        Timeout = TimeSpan.FromSeconds(30),
    };

    public bool On => !string.IsNullOrWhiteSpace(options.ZohoApiKey) && options.PublicUrl != null;

    /// <summary>Why <see cref="On"/> is false, for the start-up lines and the CLI.</summary>
    public string? Problem => On ? null
        : string.IsNullOrWhiteSpace(options.ZohoApiKey) ? "no --zoho-api-key"
        : "--zoho-api-key needs --public-url, the address that the links in emails start with";

    /// <summary>
    /// The page's form for a new password. kind: "reset" or "invite". The token is after '#', so that browsers never
    /// send it to the server or a proxy log.
    /// </summary>
    public string Link(string kind, string token) => new Uri(options.PublicUrl!, $"/#{kind}={token}").ToString();

    /// <summary>"Wed, 15 Jan 2025 12:00:00 GMT", for the password-changed email.</summary>
    public static string When(DateTimeOffset t) => t.UtcDateTime.ToString("R");

    /// <summary>
    /// Emails the parent a link to choose a password: an invitation while they have no password yet, else a password
    /// reset. invitedBy: who the invitation names.
    /// </summary>
    public Task SendLinkAsync(Store store, ParentRow parent, DateTimeOffset now, string? invitedBy, CancellationToken ct)
    {
        var invite = parent.PasswordHash.Length == 0;
        var token = store.AddPasswordReset(parent.Id, now, invite ? InviteValid : ResetValid);
        return SendAsync(invite ? InviteTemplate : ResetTemplate, parent.Email, invite
            ? [new("invite_url", Link("invite", token)), new("invited_by", invitedBy ?? "KidsCtrl"), new("expires_days", $"{InviteValid.TotalDays:0}"), new("email", parent.Email)]
            : [new("reset_url", Link("reset", token)), new("expires_minutes", $"{ResetValid.TotalMinutes:0}"), new("email", parent.Email)], ct);
    }

    /// <summary>Tells the parent that their password was changed, so that they notice a change they did not make.</summary>
    public Task SendChangedAsync(ParentRow parent, DateTimeOffset now, CancellationToken ct) =>
        SendAsync(ChangedTemplate, parent.Email, [new("email", parent.Email), new("when", When(now))], ct);

    /// <exception cref="HttpRequestException">ZeptoMail could not be reached, or refused the email. The message says why.</exception>
    public async Task SendAsync(string template, string to, IEnumerable<KeyValuePair<string, string>> merge, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["template_alias"] = template,
            ["from"] = new JsonObject { ["address"] = From, ["name"] = "KidsCtrl" },
            ["to"] = new JsonArray(new JsonObject { ["email_address"] = new JsonObject { ["address"] = to } }),
            ["merge_info"] = new JsonObject(merge.Select(m => KeyValuePair.Create(m.Key, (JsonNode?)m.Value))),
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, Endpoint)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        // ZeptoMail shows the token with its scheme in front: take it either way.
        var key = options.ZohoApiKey!.Trim();
        req.Headers.TryAddWithoutValidation("Authorization", key.StartsWith("Zoho-enczapikey ", StringComparison.OrdinalIgnoreCase) ? key : "Zoho-enczapikey " + key);
        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            var text = await resp.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException($"ZeptoMail answered {(int)resp.StatusCode}: {(text.Length > 300 ? text[..300] + "…" : text)}", null, resp.StatusCode);
        }
    }
}
