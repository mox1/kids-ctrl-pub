using System.Runtime.Versioning;
using KidsCtrl.Shared;
using Microsoft.Extensions.Logging.Abstractions;

namespace KidsCtrl.Agent.Service;

/// <summary>
/// "scan --dry-run": runs the scanner with a throwaway agent.db and prints the programs found and the rules they would
/// become. --everywhere also walks C:\Windows and C:\ProgramData, and --inventory saves the result as JSON: together they
/// survey a PC for builtin-rules.json.
/// </summary>
[SupportedOSPlatform("windows")]
public static class ScanCommand
{
    public static int DryRun(bool full, bool everywhere, string? inventoryFile)
    {
        Util.RequireAdmin();
        using var scratch = new ScratchStore("scan");
        var scanner = new InventoryScanner(scratch.Store, new InventoryItems(scratch.Store), NullLogger.Instance);
        Util.Head("Scanning installed programs (this can take a minute on first run)");
        string[] extra = everywhere
            ? [Environment.GetFolderPath(Environment.SpecialFolder.Windows), Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)]
            : [];
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(everywhere ? 60 : 10));
        var report = InventoryScanner.RunInBackground(() => scanner.FullScan(cts.Token, extra)).GetAwaiter().GetResult();
        Util.Ok($"Found {report.Programs.Count} programs, {report.Users?.Count.ToString() ?? "unknown"} accounts.");
        if (inventoryFile != null)
        {
            File.WriteAllText(inventoryFile, KcJson.Serialize(report, indented: true));
            Util.Ok($"Inventory saved to {Path.GetFullPath(inventoryFile)}");
        }
        // TRUST_E_SUBJECT_FORM_UNKNOWN: not a program Windows can read, for example WinSxS update deltas. They cannot run.
        int notPrograms = report.Programs.RemoveAll(p => p.SignatureStatus.Contains("0x800B0003", StringComparison.OrdinalIgnoreCase));
        if (notPrograms > 0) Util.Info($"{notPrograms} files named .exe aren't programs Windows can run (e.g. update deltas in WinSxS); left out below.");

        Util.Head("Programs");
        foreach (var p in report.Programs.OrderBy(p => p.Title, StringComparer.OrdinalIgnoreCase))
        {
            var signer = p.SignatureStatus == "Valid" ? p.Signer?.DisplayName : p.SignatureStatus;
            var owner = p.ProfileSid is null ? "" : "  (per-user)";
            Console.WriteLine($"  {p.Title,-40} {signer,-28} {p.PackageFamilyName ?? p.Path}{owner}");
        }

        Util.Head("Accounts");
        if (report.Users is null) Util.Warn("  Could not read the accounts, or which of them are administrators.");
        foreach (var u in report.Users ?? [])
            Console.WriteLine($"  {u.Name,-24} {(u.IsAdmin ? "ADMIN" : "standard")}{(u.Disabled ? " (disabled)" : "")}");

        // What the built-in rules allow, per built-in rule, and what the utility switches match.
        var builtIn = new ProgramMatcher(new ProgramSettings
        {
            DefaultAction = RuleAction.Block, Utilities = BuiltInRules.Current.Utilities.ToDictionary(u => u.Id, _ => true),
        });
        var decisions = report.Programs.Select(p => builtIn.Evaluate(p.ToProgramFacts(PolicyDefaults.ChildPlaceholderSid), p.ToFileFacts)).ToList();
        Util.Head("Covered by KidsCtrl's built-in rules");
        foreach (var g in decisions.Where(d => d.Level is DecisionLevel.BuiltIn or DecisionLevel.Utility).GroupBy(d => d.RuleText).OrderBy(g => g.Key))
            Console.WriteLine($"  {g.Count(),5}  {g.Key}");
        Util.Info($"  {decisions.Count(d => d.Block && d.Level == DecisionLevel.Default)} programs need rules of their own (below).");

        var initial = InitialPolicyBuilder.Build(report.Programs, report.Users ?? []);
        Util.Head($"Initial policy it would create ({initial.Rules.Count} rules, audit mode, block newly installed)");
        foreach (var r in initial.Rules)
        {
            Console.WriteLine($"  {r.Action,-5} {(r.Type == RuleType.Conditions ? r.Conditions?.ToText() : KcJson.EnumName(r.Type) + "=" + r.Value)}");
            if (r.Description is { Length: > 0 }) Util.Info($"        {r.Description}");
        }
        if (full)
        {
            Util.Head("Full policy JSON");
            var policy = InitialPolicyBuilder.Compose("dry-run", 1, PolicyDefaults.Mode, PolicyDefaults.DefaultAction, initial.ChildSids,
                initial.Rules, InitialPolicyBuilder.DefaultWeb(), new YouTubeSettings());
            Console.WriteLine(policy.ToJson(indented: true));
        }
        return 0;
    }
}
