using System.Diagnostics;
using KidsCtrl.Shared;

namespace KidsCtrl.Agent.Cli;

/// <summary>The "procs" command: running processes with the facts rules can match on.</summary>
public static class ProcessList
{
    public static void Print(bool all)
    {
        Util.Head("Running processes" + (all ? "" : " (your session, non-system; use --all for everything)"));
        var mySession = (uint)Process.GetCurrentProcess().SessionId;
        var rows = new List<ProgramFacts>();
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                try
                {
                    var f = ProcessInspector.Get(p.Id);
                    if (f.ImagePath is null) continue;
                    if (!all && (f.SessionId != mySession || f.UserSid is "S-1-5-18" or "S-1-5-19" or "S-1-5-20")) continue;
                    rows.Add(f);
                }
                catch { }
            }
        }
        // One identity per file, however many processes run it.
        foreach (var file in rows.GroupBy(r => r.ImagePath!, StringComparer.OrdinalIgnoreCase).OrderBy(g => Path.GetFileName(g.Key), StringComparer.OrdinalIgnoreCase))
        {
            var id = FileIdentity.Compute(file.Key);
            var signer = id.IsSigned ? (id.Signer?.Get("O") ?? id.Signer?.Get("CN")) : id.SignatureStatus;
            foreach (var f in file)
            {
                Console.WriteLine($"{f.Pid,7}  {Path.GetFileName(f.ImagePath),-32} signer={signer,-30} pkg={f.PackageFamilyName ?? "-"}");
                Console.WriteLine($"         {f.ImagePath}  user={f.UserName}");
            }
        }
    }
}
