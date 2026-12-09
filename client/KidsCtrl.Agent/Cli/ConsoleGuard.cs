using KidsCtrl.Shared;

namespace KidsCtrl.Agent.Cli;

/// <summary>
/// The offline test mode (<c>kidsctrl-agent guard -f rules.json</c>): the guard in a console, with rules from a file.
/// Prints each close, and in audit mode ready-to-paste allow rules. File identities are cached in a throwaway agent.db.
/// </summary>
public sealed class ConsoleGuard(InventoryItems items) : IGuardSink
{
    readonly HashSet<string> _suggested = new(StringComparer.OrdinalIgnoreCase); // programs whose allow rules were printed
    readonly object _printLock = new();

    public static void Run(Policy policy, bool audit, bool verbose, bool skipConfirm)
    {
        Util.RequireAdmin();
        audit |= policy.Mode == PolicyMode.Audit;
        var matcher = new ProgramMatcher(policy.Programs, new MatcherOptions
        {
            OwnPaths = Environment.ProcessPath is string exe ? [exe] : [],
            ResolveUser = Util.ResolveSid,
        });
        Util.Head("Process guard (offline test mode: rules from a file, no server)");
        Util.Info($"Scope : {matcher.ScopeDescription}");
        Util.Info($"Mode  : {(audit ? "AUDIT (log only, nothing is killed)" : "ENFORCE (matching processes are terminated)")}");
        Util.Info($"Default: {(matcher.DefaultAction == RuleAction.Block ? "BLOCK (anything not allowed by a rule is closed)" : "allow (only block rules close programs)")}");
        Util.Info("Precedence: blocked built-in utilities, then rules on the program (path, name, package), then KidsCtrl's built-in");
        Util.Info("            allow list (Windows), then rules on the publisher (signer, issuer); within one level, block wins.");
        if (matcher.DefaultAction == RuleAction.Block && !audit && matcher.ScopeIncludesEveryone && !skipConfirm)
        {
            Util.Warn("\ndefaultAction is \"block\" and programs.users is empty, so this applies to YOUR account too.");
            Util.Warn("Every program no allow rule covers will be closed right away, e.g. your editor, other browsers, chat apps.");
            Util.Warn("Tip: run with --audit first to see what would be closed, or list a test account in programs.users.");
            Console.Write("Type BLOCK to continue: ");
            if (!string.Equals(Console.ReadLine()?.Trim(), "BLOCK", StringComparison.Ordinal))
                throw new UsageException("Not started.");
        }
        Util.Info("Rules :");
        foreach (var r in policy.Programs.Rules) Util.Info("   " + r);
        Util.Info($"Blocked built-in utilities: {(matcher.BlockedUtilities.Count == 0 ? "none (add \"utilities\" to programs to block some)" : string.Join(", ", matcher.BlockedUtilities.Select(u => u.Label)))}");
        Util.Info($"Log   : {Path.Combine(Util.DataDir, Util.LogFileName)}");
        Util.Info("Press Ctrl+C to stop.\n");

        using var scratch = new ScratchStore("guard");
        var items = new InventoryItems(scratch.Store);
        var state = new GuardPolicy(policy, matcher, audit);
        using var guard = new ProcessGuard(() => state, new ConsoleGuard(items), items.FileFacts, verbose);
        guard.Start();
        var done = new ManualResetEventSlim();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; done.Set(); };
        done.Wait();
        guard.Dispose();
        Util.Info($"Stopped. {guard.Kills} process(es) {(audit ? "would have been" : "were")} terminated.");
    }

    public void Verbose(string message) => Util.Log(message);

    public void Problem(string message) => Util.Warn("[guard] " + message);

    public void OnHit(GuardHit hit)
    {
        var f = hit.Facts;
        var d = hit.Decision;
        if (hit.Audit)
        {
            bool firstForProgram;
            lock (_suggested) firstForProgram = _suggested.Add(f.ImagePath!);
            lock (_printLock)
            {
                Util.Warn($"{DateTime.Now:HH:mm:ss.fff} [guard] AUDIT would kill pid={f.Pid} {f.ImagePath} user={f.UserName} rule=[{d.RuleText}] match={d.Reason} ({hit.Source})");
                if (firstForProgram && d.Level == DecisionLevel.Utility)
                {
                    // No rule beats a blocked utility. Only its switch does.
                    var id = BuiltInRules.Current.Utilities.First(u => u.Label == d.BuiltIn).Id;
                    Util.Info($"    To allow it, set \"{id}\" to false in \"utilities\".");
                }
                else if (firstForProgram)
                {
                    Util.Info("    To allow it, paste one of these into \"rules\":");
                    var ff = items.FileFacts(f.ImagePath!);
                    foreach (var s in RuleSuggestions.For(f, ff).Where(s => s.Type is RuleType.Path or RuleType.Signer or RuleType.Issuer or RuleType.Package))
                        Util.Info("    " + RuleSuggestions.ToJsonLine(s.Type, s.Value, RuleAction.Allow) +
                                  (s.AllowWarning is null ? "" : "  // " + s.AllowWarning));
                    if (RuleSuggestions.WhyNoPublisherRule(ff) is string why)
                        Util.Info($"    // no signer or issuer rule possible: {why}");
                }
                else Util.Info("    (allow rules for this program are listed above)");
            }
            return;
        }

        if (hit.Killed)
        {
            // Measured from the process's real creation time, so it includes Windows' delay in delivering the start event.
            // That end-to-end number decides whether a window flashes.
            var sinceStart = hit.Created is null ? "unknown" : $"{(DateTime.UtcNow - hit.Created.Value).TotalMilliseconds:F0} ms";
            var timing = hit.Source == "start event"
                ? $"killed {sinceStart} after the process started; our handling took {hit.HandlingMs:F0} ms of that"
                : $"{hit.Source}, killed {sinceStart} after the process started";
            Util.Err($"{DateTime.Now:HH:mm:ss.fff} [guard] KILLED pid={f.Pid} {f.ImagePath} user={f.UserName} pkg={f.PackageFamilyName ?? "-"} rule=[{d.RuleText}] match={d.Reason} ({timing})");
        }
        else
        {
            Util.Warn($"{DateTime.Now:HH:mm:ss.fff} [guard] FAILED to kill pid={f.Pid} {f.ImagePath}: {hit.Error}");
        }
        try { File.AppendAllText(Path.Combine(Util.EnsureDataDir(), Util.LogFileName), $"{DateTime.Now:O} guard kill={hit.Killed} pid={f.Pid} path={f.ImagePath} rule={d.RuleText} match={d.Reason}\n"); } catch { }
    }
}
