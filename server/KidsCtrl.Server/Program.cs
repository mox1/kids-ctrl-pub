using System.Globalization;
using System.Text;
using KidsCtrl.Server;
using KidsCtrl.Server.Storage;
using KidsCtrl.Shared;

const string Usage = """
kidsctrl-server - the KidsCtrl family server

  kidsctrl-server [run] [options]   Start the server (HTTPS; the parent's page is at https://<this host>:<port>/)
  kidsctrl-server set-password --email <address> [--password <password>]
                                    Set a parent's password, e.g. a forgotten one, and sign that parent out
                                    everywhere. Creates the parent if no parent has that email (a new server then
                                    skips its first-run page). Without --password: with --zoho-api-key, emails the
                                    parent a link to choose one; otherwise asks twice (or reads it from a pipe)
  kidsctrl-server mfa-off --email <address>
                                    Turn off a parent's two-step sign-in, e.g. after a lost phone, and sign that
                                    parent out everywhere. The parent can turn it on again in Settings › Account
  kidsctrl-server fingerprint       Show the HTTPS key fingerprint
  kidsctrl-server --version

Help: https://support.kidsctrl.com

Options (each one can also be an environment variable, which wins over the command line: KIDSCTRL_DATA,
KIDSCTRL_PORT, KIDSCTRL_CERT, KIDSCTRL_KEY, KIDSCTRL_DOWNLOADS, KIDSCTRL_PROXY (commas or spaces between proxies),
KIDSCTRL_LOG, KIDSCTRL_CODE_LAB, KIDSCTRL_USE_HASH_TO_ENRICH_PGRM_DATA, KIDSCTRL_DIAG_API_KEY, KIDSCTRL_ZOHO_API_KEY,
KIDSCTRL_PUBLIC_URL):
  --data <dir>    Data folder: database, keys, certificate. Default: /var/lib/kidsctrl when run as root, else
                  ~/.local/share/kidsctrl (on Windows %LOCALAPPDATA%\kidsctrl)
  --port <n>      HTTPS port (default 8443)
  --cert <file>   PEM certificate chain to use instead of the server's own (e.g. Let's Encrypt fullchain.pem).
                  Without it, a certificate can be pasted on the page: Settings › HTTPS certificate
  --key <file>    PEM private key for --cert
  --downloads <dir>  Folder with the client downloads offered at /download (KidsCtrl-Setup-<version>.exe, the
                  Firefox extension). Default: the "downloads" folder next to this program
  --proxy <address or network>  A reverse proxy in front of the server (e.g. Cloudflare Tunnel's cloudflared,
                  172.30.0.0/24): requests from it count as coming from the visitor it names (CF-Connecting-IP or
                  X-Forwarded-For), for the sign-in limits and the log. Repeat for more than one
  --log <file>    Write the log to this file as well as the console (a Windows service has no console). Near 4 MB
                  it becomes <file>.1
  --code-lab <url>  The Code Lab server, which runs the children's Python programs in gVisor sandboxes
                  (codelab-server/README.md), with its token: http://kidsctrl:<token>@<host>:8000. Without it, Run
                  tells the child to ask a parent
  --use-hash-to-enrich-pgrm-data <true|false>  With "Use AI to categorize programs" on, the PCs read each program
                  file to send its SHA-1 hash, which the AI gets too. Default false: no PC hashes anything
  --diag-api-key <key>  The key for diag.kidsctrl.com. With it, Help › Report a problem sends the parent's report
                  and the logs of the server and the PCs there. diag.kidsctrl.com emails them to KidsCtrl's makers.
                  Without it, the Help page asks the parent to report the problem on GitHub. Use the variable:
                  other accounts on this machine can see a command line
  --zoho-api-key <token>  A ZeptoMail Send Mail token. With --public-url, KidsCtrl emails parents: password reset
                  links (Reset password on the sign-in page), invitations (Settings › Parents), and a note when a
                  password changes. Use the variable: other accounts on this machine can see a command line
  --public-url <url>  The address parents open, e.g. https://kids.example.com. The links in emails start with it
""";

// The same text and numbers everywhere: the Windows build carries ICU (for IANA time zone names), and would otherwise
// follow the regional settings of its account.
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;

FileLog? logFile = null;
// For build.sh builds: ", built 2026-10-15 14:03 UTC" after the version.
var built = ApiVersion.BuildDate is { } buildDate ? $", built {buildDate:yyyy-MM-dd HH:mm} UTC" : "";
try
{
    string? command = null, email = null, password = null;
    var o = new ServerOptions
    {
        DataDir = Environment.UserName == "root" ? "/var/lib/kidsctrl"
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "kidsctrl"),
    };
    args = EnvironmentOptions.Apply(args, Environment.GetEnvironmentVariable);
    for (int i = 0; i < args.Length; i++)
    {
        string Value() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");
        switch (args[i])
        {
            case "-h" or "--help" or "help": Console.WriteLine(Usage); return 0;
            case "--version" or "version": Console.WriteLine($"kidsctrl-server {ApiVersion.ProductVersion}{built} (API {ApiVersion.Current})"); return 0;
            case "--data": o.DataDir = Path.GetFullPath(Value()); break;
            case "--port": o.Port = int.TryParse(Value(), out var p) && p is > 0 and < 65536 ? p : throw new ArgumentException("--port must be 1-65535."); break;
            case "--cert": o.CertPath = Path.GetFullPath(Value()); break;
            case "--key": o.KeyPath = Path.GetFullPath(Value()); break;
            case "--downloads": o.DownloadsDir = Path.GetFullPath(Value()); break;
            case "--proxy": o.Proxies.Add(Proxies.Parse(Value())); break;
            case "--log": o.LogFile = logFile = new FileLog(Path.GetFullPath(Value())); break;
            case "--code-lab":
                o.CodeLabUrl = Uri.TryCreate(Value(), UriKind.Absolute, out var lab) && lab.Scheme is "http" or "https" && lab.UserInfo.Contains(':')
                    ? lab : throw new ArgumentException("--code-lab must look like http://kidsctrl:<token>@<host>:8000.");
                break;
            case "--use-hash-to-enrich-pgrm-data":
                o.UseHashToEnrichPgrmData = bool.TryParse(Value(), out var hash) ? hash : throw new ArgumentException("--use-hash-to-enrich-pgrm-data must be true or false.");
                break;
            case "--diag-api-key": o.DiagApiKey = Value(); break;
            case "--zoho-api-key": o.ZohoApiKey = Value(); break;
            case "--public-url":
                o.PublicUrl = Uri.TryCreate(Value(), UriKind.Absolute, out var url) && url.Scheme is "https" or "http" && url.AbsolutePath == "/" && url.Query == ""
                    ? url : throw new ArgumentException("--public-url must look like https://kids.example.com (no path).");
                break;
            case "--email": email = Value(); break;
            case "--password": password = Value(); break;
            case "run" or "set-password" or "mfa-off" or "fingerprint" when command is null: command = args[i]; break;
            default: throw new ArgumentException($"Unknown argument '{args[i]}'. Run with --help.");
        }
    }

    switch (command ?? "run")
    {
        case "set-password":
        {
            if (email is null) throw new ArgumentException("Say whose password: set-password --email <address> [--password <password>]");
            try { email = AdminValidation.ParentEmail(email); } catch (AdminException ex) { throw new ArgumentException(ex.Message); }
            var store = new Store(ServerApp.OpenDatabase(o));
            var mail = new Mail(o);
            var now = DateTimeOffset.UtcNow;
            var account = store.GetParentByEmail(email);
            try
            {
                if (password is null && !string.IsNullOrWhiteSpace(o.ZohoApiKey))
                {
                    if (!mail.On) throw new ArgumentException($"Can't email a link: {mail.Problem}. Or give --password.");
                    account ??= store.AddParent(email, "", now, ViewModes.Simple)!;
                    var invite = account.PasswordHash.Length == 0;
                    await mail.SendLinkAsync(store, account, now, null, default);
                    Console.WriteLine($"Emailed {account.Email} a link to choose {(invite ? "a password" : "a new password")} ({o.DataDir}). " +
                        $"It works for {(invite ? $"{Mail.InviteValid.TotalDays:0} days" : $"{Mail.ResetValid.TotalMinutes:0} minutes")}.");
                    return 0;
                }
                var pw = password ?? ReadPassword($"New password for {email}: ");
                if (pw.Length < AdminValidation.MinParentPassword) throw new ArgumentException($"Use at least {AdminValidation.MinParentPassword} characters.");
                if (password is null && !Console.IsInputRedirected && ReadPassword("Again: ") != pw) throw new ArgumentException("The passwords don't match.");
                if (account is null)
                {
                    store.AddParent(email, PasswordHash.Create(pw), now, ViewModes.Simple);
                    Console.WriteLine($"Created the parent {email} ({o.DataDir}).");
                    return 0;
                }
                store.SetParentPassword(account.Id, PasswordHash.Create(pw));
                Console.WriteLine($"Password set for {account.Email} ({o.DataDir}). That parent's sessions were signed out.");
                if (mail.On && account.PasswordHash.Length > 0) await mail.SendChangedAsync(account, now, default);
                return 0;
            }
            catch (HttpRequestException ex) { throw new ArgumentException($"The email could not be sent: {ex.Message}"); }
        }
        case "mfa-off":
        {
            if (email is null) throw new ArgumentException("Say whose: mfa-off --email <address>");
            var store = new Store(ServerApp.OpenDatabase(o));
            var account = store.GetParentByEmail(email.Trim()) ?? throw new ArgumentException($"No parent signs in with {email} ({o.DataDir}).");
            if (account.MfaSecret is null)
            {
                Console.WriteLine($"{account.Email} has no two-step sign-in ({o.DataDir}).");
                return 0;
            }
            store.TurnOffMfa(account.Id);
            Console.WriteLine($"Two-step sign-in is off for {account.Email} ({o.DataDir}). That parent's sessions were signed out.");
            return 0;
        }
        case "fingerprint":
        {
            var keys = ServerKeys.Load(o);
            var cert = keys.TlsCertificate;
            Console.WriteLine($"HTTPS key SHA-256: {Pairing.Fingerprint(keys.TlsKeyHash)}");
            Console.WriteLine($"Certificate: {cert.Subject}, valid until {cert.NotAfter:yyyy-MM-dd}" +
                (keys.SelfSigned ? " (from this server's own certificate authority)" : keys.Uploaded is not null ? " (from Settings › HTTPS certificate)" : ""));
            return 0;
        }
        default:
        {
            var app = ServerApp.Build(o);
            // On the console, in the --log file and in Settings › Server log.
            var recentLog = app.Services.GetRequiredService<RecentLog>();
            void Say(string line) { Console.WriteLine(line); logFile?.Line(line); recentLog.Line(line); }
            var keys = app.Services.GetRequiredService<ServerKeys>();
            var store = app.Services.GetRequiredService<Store>();
            Say($"KidsCtrl server {ApiVersion.ProductVersion}{built}");
            Say($"  Data      : {o.DataDir}");
            Say($"  Parent page: https://{System.Net.Dns.GetHostName()}:{o.Port}/  (or this machine's IP address)");
            Say($"  HTTPS key : {Pairing.Fingerprint(keys.TlsKeyHash)}{(keys.SelfSigned ? " (certificate from this server's own authority)" : "")}");
            var tls = keys.TlsCertificate;
            Say($"  Certificate: {tls.Subject}, issued by {tls.Issuer}, valid until {tls.NotAfter.ToUniversalTime():yyyy-MM-dd} UTC" +
                (o.CertPath is { } certPath ? $" ({certPath})" : keys.Uploaded is not null ? " (from Settings › HTTPS certificate)" : ""));
            if (tls.NotAfter.ToUniversalTime() < DateTime.UtcNow) Say("  WARNING   : that certificate has run out; browsers, PCs and proxies that check it will refuse it.");
            if (keys.CaFingerprint is { } ca) Say($"  Authority : {ca} (trust it on a parent's device: Settings › Notifications)");
            if (o.Proxies.Count > 0) Say($"  Proxies   : {string.Join(", ", o.Proxies)} (visitors' addresses from {Proxies.CfConnectingIp} / {Proxies.ForwardedFor})");
            Say($"  Code Lab  : {app.Services.GetRequiredService<CodeLab>().StatusAsync(default).GetAwaiter().GetResult()}");
            Say($"  Bug reports: {(string.IsNullOrWhiteSpace(o.DiagApiKey) ? "on GitHub (no --diag-api-key)" : "sent to " + Diagnostics.Endpoint.Host)}");
            var mail = app.Services.GetRequiredService<Mail>();
            Say($"  Email     : {(mail.On ? $"ZeptoMail, from {Mail.From}, links to {o.PublicUrl}" : $"off ({mail.Problem}): Reset password and invitations need it")}");
            if (store.CountParents() == 0)
                Say("  First run : open the parent page to create the administrator account.");
            app.Run();
            return 0;
        }
    }
}
catch (ArgumentException ex)
{
    Console.Error.WriteLine(ex.Message);
    logFile?.Line(ex.Message);
    return 2;
}
// A log file can mean that nobody watches the console (a Windows service), so say there why the server ended.
catch (Exception ex) when (logFile != null)
{
    logFile.Line($"The server stopped: {ex}");
    throw;
}
finally
{
    logFile?.Dispose();
}

static string ReadPassword(string prompt)
{
    if (Console.IsInputRedirected) return Console.ReadLine() ?? "";
    Console.Write(prompt);
    var sb = new StringBuilder();
    while (true)
    {
        var k = Console.ReadKey(intercept: true);
        if (k.Key == ConsoleKey.Enter) break;
        if (k.Key == ConsoleKey.Backspace) { if (sb.Length > 0) sb.Length--; continue; }
        if (!char.IsControl(k.KeyChar)) sb.Append(k.KeyChar);
    }
    Console.WriteLine();
    return sb.ToString();
}
