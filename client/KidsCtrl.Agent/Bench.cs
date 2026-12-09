using System.Diagnostics;

namespace KidsCtrl.Agent;

/// <summary>
/// Measures the cost of the guard's sweep. Nothing is terminated. Worst case on purpose: every user process's file is
/// looked up as if every rule type were in use. The first pass identifies each file, and later passes hit a throwaway
/// agent.db cache, as in the service.
/// </summary>
public static class Bench
{
    public static void Run(int cycles, int intervalMs)
    {
        Util.Head("Periodic check benchmark (read-only, nothing is closed)");
        Util.Info($"Elevated: {Util.IsAdmin()} (unelevated runs can't open some processes, which slightly understates the cost)");
        Util.Info($"Logical processors: {Environment.ProcessorCount}");
        var me = Process.GetCurrentProcess();

        using var scratch = new ScratchStore("bench");
        var items = new InventoryItems(scratch.Store);
        var rows = new List<(int cycle, double wallMs, double cpuMs, int procs, int opened, int newFiles, long newBytes)>();
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int c = 1; c <= cycles; c++)
        {
            me.Refresh();
            var cpu0 = me.TotalProcessorTime;
            var sw = Stopwatch.StartNew();
            int procs = 0, opened = 0, newFiles = 0;
            long newBytes = 0;
            foreach (var p in Process.GetProcesses())
            {
                using (p)
                {
                    procs++;
                    KidsCtrl.Shared.ProgramFacts f;
                    try { f = ProcessInspector.Get(p.Id); } catch { continue; }
                    if (f.ImagePath is null) continue;
                    opened++;
                    if (f.UserSid is null or "S-1-5-18" or "S-1-5-19" or "S-1-5-20") continue; // the guard never identifies these
                    items.Describe(f.ImagePath, "bench");
                    if (seenFiles.Add(f.ImagePath))
                    {
                        newFiles++;
                        try { newBytes += new FileInfo(f.ImagePath).Length; } catch { }
                    }
                }
            }
            sw.Stop();
            me.Refresh();
            var cpuMs = (me.TotalProcessorTime - cpu0).TotalMilliseconds;
            rows.Add((c, sw.Elapsed.TotalMilliseconds, cpuMs, procs, opened, newFiles, newBytes));
            Console.WriteLine($"  cycle {c,2}: wall {sw.Elapsed.TotalMilliseconds,7:F1} ms  cpu {cpuMs,7:F1} ms  processes {procs}  opened {opened}  newly identified files {newFiles} ({newBytes / 1048576.0:F1} MB)");
            if (c < cycles && intervalMs > 0) Thread.Sleep(intervalMs);
        }

        var warm = rows.Skip(1).ToList();
        if (warm.Count > 0)
        {
            double avgCpu = warm.Average(r => r.cpuMs), maxCpu = warm.Max(r => r.cpuMs), avgWall = warm.Average(r => r.wallMs);
            Util.Head("Summary");
            Console.WriteLine($"  First pass (identifies every program once): wall {rows[0].wallMs:F0} ms, cpu {rows[0].cpuMs:F0} ms, {rows[0].newBytes / 1048576.0:F0} MB of executables read");
            Console.WriteLine($"  Later passes (agent.db cache):              wall {avgWall:F1} ms avg, cpu {avgCpu:F1} ms avg / {maxCpu:F1} ms max");
            foreach (var interval in new[] { 5, 2, 1 })
            {
                double pctCore = avgCpu / (interval * 1000.0) * 100;
                Console.WriteLine($"  Every {interval} s: {pctCore:F2}% of one core = {pctCore / Environment.ProcessorCount:F3}% of this CPU");
            }
            me.Refresh();
            Console.WriteLine($"  Memory (working set): {me.WorkingSet64 / 1048576.0:F0} MB");
        }
    }
}
