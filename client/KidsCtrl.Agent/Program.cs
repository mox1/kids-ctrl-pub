using KidsCtrl.Agent.Core;
using KidsCtrl.Agent;
using KidsCtrl.Agent.Cli;
using KidsCtrl.Agent.Service;
using KidsCtrl.Shared;

const string Usage = """
kidsctrl-agent - KidsCtrl agent for Windows 11

Setup (run from an elevated "Run as administrator" terminal):
  install [--server url --code CODE]   Install and start the service and its watchdog task, then open setup
                                       (or pair right away when --server and --code are given). Re-run to upgrade.
                                       --no-setup-window: don't open setup (KidsCtrl-Setup.exe's wizard goes on itself)
  uninstall                            Stop and remove the service, its watchdog task and its browser policies
  register --server url --code CODE    Pair this PC with a server (the service must be installed)
  status                               Show whether the agent is registered, connected, and its policy revision
  logs [-f]                            Show the service log (-f follows it)
  watchdog                             Turn the service back on if it isn't running: start it, set its start type
                                       back to automatic, install it again if it was deleted. The scheduled task
                                       "KidsCtrl Watchdog" that install creates runs this every 15 minutes
  scan [--dry-run] [--json]            Scan installed programs and print the initial policy they'd produce
       [--everywhere] [--inventory f]  (--everywhere also walks C:\Windows and ProgramData; --inventory saves
                                       what was found as JSON, e.g. to survey a PC for builtin-rules.json)

Offline testing (rules from a file, no server):
  guard [--rules f | -f f] [--audit] [--verbose] [--yes]
                               Watch process starts and terminate ones the rules block
                               (--audit = log only; --verbose = log every process start;
                                --yes = skip the confirmation for defaultAction "block" on all users)
  info                         Windows edition/build, local users (admin or standard), installed browsers
  inspect <file> [<file>...]   Show what rules can match on: name, OriginalFileName, package, verified signer/issuer
  check <file>... [--rules f]  Show which program rule would match each file (nothing is launched or closed)
  procs [--all]                List running processes with signer and package family name
  windows [--watch]            Show what screen time sees in this session: taskbar windows, the one in front,
                               idle time, lock state, and whether time counts right now (--watch repeats every 5 s)
  bench [--cycles n] [--interval ms]   Measure the CPU cost of the periodic check (read-only)
  browsers apply|show|remove [--rules f]   Write, show or remove the website-blocking browser policies
  doh <url> <host>...          Ask a DNS-over-HTTPS address about sites the way the category filter does
                               (e.g. https://family.cloudflare-dns.com/dns-query: 0.0.0.0 = blocked)
  --version                    Show this build's version and date

  --rules <file> (or -f <file>) defaults to rules.json next to the exe, then in the current directory.
  Unknown options are an error, so a typo can't silently fall back to the default rules.
  install, uninstall, register, watchdog, guard and browsers apply/remove must run from an elevated terminal.
""";

// The Service Control Manager starts the service with this argument. Handle it before any console setup.
if (args.Length > 0 && args[0] == "service")
{
    ServiceMain.Run(args.Skip(1).ToArray());
    return 0;
}
// Firefox starts the extension's native-messaging host like this. stdout belongs to Firefox, so nothing else prints.
if (NativeHost.IsInvocation(args)) return NativeHost.Run();

try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch { /* redirected or unsupported console */ }

try
{
    if (args.Length > 0 && args[0] is "--version" or "version")
    {
        // When build.sh built it, else when the file was written.
        var built = ApiVersion.BuildDate?.LocalDateTime ?? File.GetLastWriteTime(Environment.ProcessPath ?? "");
        Console.WriteLine($"kidsctrl-agent {Util.Version} built {built:yyyy-MM-dd HH:mm:ss}");
        return 0;
    }
    if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
    {
        Console.WriteLine(Usage);
        return 0;
    }

    string? Opt(string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
    bool Flag(string name) => args.Contains(name);

    // Reject anything unknown instead of ignoring it.
    void CheckArgs(int firstOption, params string[] allowedFlags)
    {
        for (int i = firstOption; i < args.Length; i++)
        {
            var a = args[i];
            if (a is "--rules" or "-f" || (allowedFlags.Contains(a) && a is "--cycles" or "--interval" or "--server" or "--code" or "--inventory"))
            {
                if (i + 1 >= args.Length) throw new UsageException($"{a} needs a value.");
                i++;
                continue;
            }
            if (allowedFlags.Contains(a)) continue;
            throw new UsageException($"Unknown argument '{a}' for '{args[0]}'. Run with --help.");
        }
    }

    Policy LoadRules()
    {
        var path = Opt("--rules") ?? Opt("-f")
                   ?? new[] { Path.Combine(AppContext.BaseDirectory, "rules.json"), Path.Combine(Environment.CurrentDirectory, "rules.json") }
                       .FirstOrDefault(File.Exists)
                   ?? throw new UsageException("No rules.json found. Pass --rules <file> (see rules.sample.json).");
        Util.Info($"Rules: {Path.GetFullPath(path)}");
        return Policy.LoadFile(path);
    }

    switch (args[0].ToLowerInvariant())
    {
        case "install":
            CheckArgs(1, "--server", "--code", "--no-setup-window");
            return ServiceControl.Install(Opt("--server"), Opt("--code"), openSetup: !Flag("--no-setup-window"));

        case "uninstall":
            CheckArgs(1);
            return ServiceControl.Uninstall();

        case "register":
            CheckArgs(1, "--server", "--code");
            return ServiceControl.Register(
                Opt("--server") ?? throw new UsageException("register needs --server <url>."),
                Opt("--code") ?? throw new UsageException("register needs --code <pairing code>."));

        case "status":
            CheckArgs(1);
            return ServiceControl.Status();

        case "watchdog":
            CheckArgs(1);
            return Watchdog.Run();

        case "logs":
            CheckArgs(1, "-f", "--follow");
            return ServiceControl.Logs(Flag("-f") || Flag("--follow"));

        case "scan":
            CheckArgs(1, "--dry-run", "--json", "--everywhere", "--inventory");
            return ScanCommand.DryRun(full: Flag("--json"), everywhere: Flag("--everywhere"), inventoryFile: Opt("--inventory"));

        case "windows":
            CheckArgs(1, "--watch");
            return WindowsCommand.Run(Flag("--watch"));

        case "info":
            CheckArgs(1);
            SystemInfo.Print();
            break;

        case "inspect":
            if (args.Length < 2) throw new UsageException("inspect needs at least one file path.");
            foreach (var f in args.Skip(1))
            {
                Util.Head(f);
                if (!File.Exists(f)) { Util.Err("  File not found."); continue; }
                FileIdentity.Compute(Path.GetFullPath(f)).Print();
            }
            break;

        case "check":
            {
                var files = new List<string>();
                for (int i = 1; i < args.Length; i++)
                {
                    if (args[i] is "--rules" or "-f") { i++; continue; }
                    if (args[i].StartsWith("--")) throw new UsageException($"Unknown argument '{args[i]}' for 'check'.");
                    files.Add(args[i]);
                }
                if (files.Count == 0) throw new UsageException("check needs at least one file path.");
                var cfg = LoadRules();
                var matcher = new ProgramMatcher(cfg.Programs, new MatcherOptions { ResolveUser = Util.ResolveSid });
                Util.Info($"Scope: {matcher.ScopeDescription}. Default: {matcher.DefaultAction.ToString().ToLowerInvariant()}. Checked as if run by {Environment.UserName}.");
                foreach (var f in files)
                {
                    Util.Head(f);
                    if (!File.Exists(f)) { Util.Err("  File not found."); continue; }
                    var facts = ProcessInspector.ForFile(f);
                    var d = matcher.Evaluate(facts, () => FileIdentity.Compute(facts.ImagePath!).ToFileFacts());
                    if (d.Block) Util.Err($"  BLOCK  rule=[{d.RuleText}]  match={d.Reason}");
                    else Util.Ok($"  allow  ({d.Reason})");
                }
            }
            break;

        case "procs":
            CheckArgs(1, "--all");
            ProcessList.Print(Flag("--all"));
            break;

        case "guard":
            CheckArgs(1, "--audit", "--verbose", "--yes");
            ConsoleGuard.Run(LoadRules(), audit: Flag("--audit"), verbose: Flag("--verbose"), skipConfirm: Flag("--yes"));
            break;

        case "bench":
            CheckArgs(1, "--cycles", "--interval");
            {
                int cycles = int.TryParse(Opt("--cycles"), out var cy) ? cy : 10;
                int interval = int.TryParse(Opt("--interval"), out var iv) ? iv : 1000;
                Bench.Run(Math.Max(2, cycles), Math.Max(0, interval));
            }
            break;

        case "browsers":
            CheckArgs(2);
            switch (args.ElementAtOrDefault(1)?.ToLowerInvariant())
            {
                case "apply": Util.RequireAdmin(); BrowserPolicies.Apply(LoadRules(), BuiltInRules.Current.AlwaysAllowedSites(), Util.Ok); break;
                case "remove": Util.RequireAdmin(); BrowserPolicies.Remove(Util.Ok); break;
                case "show": BrowserPolicies.Show(); break;
                default: throw new UsageException("browsers apply|show|remove");
            }
            break;

        case "doh":
            if (args.Length < 3) throw new UsageException("doh <url> <host> [<host>...]");
            {
                using var http = new HttpClient { Timeout = SiteChecker.Timeout };
                var doh = new HttpDohClient(http);
                foreach (var host in args.Skip(2))
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    try
                    {
                        var a = await doh.QueryAsync(args[1], host, default);
                        Console.WriteLine($"{host,-40} {(a.Blocked ? "BLOCKED" : "allowed"),-8} rcode {a.Rcode}  [{string.Join(", ", a.Addresses)}]  {sw.ElapsedMilliseconds} ms");
                    }
                    catch (Exception ex) { Console.WriteLine($"{host,-40} no answer: {ex.Message}  {sw.ElapsedMilliseconds} ms"); }
                }
            }
            break;

        default:
            throw new UsageException($"Unknown command '{args[0]}'. Run with --help.");
    }
    return 0;
}
catch (UsageException ex)
{
    Util.Err(ex.Message);
    return 2;
}
catch (PolicyFormatException ex)
{
    Util.Err(ex.Message);
    return 2;
}
catch (Exception ex)
{
    Util.Err(ex.ToString());
    return 1;
}
