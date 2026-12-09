using System.Collections.Concurrent;
using KidsCtrl.Shared;

namespace KidsCtrl.Agent;

/// <summary>
/// The parent processes, for <see cref="ProgramRule.AllowChildren"/> rules. Read once while the parents still run, and
/// kept for the process's life, because a process ID means nothing after it ends. So a sweep after a launcher quit still
/// knows what started the game.
/// </summary>
public sealed class ProcessTree(Func<string, FileFacts> fileFacts)
{
    sealed record Entry(long Created, ProgramAncestor Self, IReadOnlyList<ProgramAncestor> Above);

    readonly ConcurrentDictionary<int, Entry> _known = new();

    /// <summary>
    /// Nearest first, up to <see cref="ProgramMatcher.MaxLevelsUp"/>. Each must be older than the one it started, so a
    /// reused process ID does not count.
    /// </summary>
    public IReadOnlyList<ProgramAncestor> Above(ProgramFacts facts, int? parentPid)
    {
        int pid = facts.Pid;
        if (Native.ProcessCreated(pid) is not long created) return _known.TryGetValue(pid, out var ended) ? ended.Above : [];
        if (_known.TryGetValue(pid, out var known) && known.Created == created) return known.Above;

        var above = new List<ProgramAncestor>();
        long child = created;
        int? next = parentPid ?? Native.ParentProcessId(pid);
        while (above.Count < ProgramMatcher.MaxLevelsUp && next is int pp && pp > 4)
        {
            var parentCreated = Native.ProcessCreated(pp);
            if (_known.TryGetValue(pp, out var k) && k.Created <= child && (parentCreated is null || parentCreated == k.Created))
            {
                // Read already, and possibly ended since: use its own line up.
                above.Add(k.Self);
                above.AddRange(k.Above);
                break;
            }
            if (parentCreated is not long pc || pc > child) break;
            ProgramFacts parent;
            try { parent = ProcessInspector.Get(pp); } catch { break; }
            if (parent.ImagePath is not string path) break;
            above.Add(new ProgramAncestor(parent, new Lazy<FileFacts>(() => fileFacts(path))));
            child = pc;
            next = Native.ParentProcessId(pp);
        }
        if (above.Count > ProgramMatcher.MaxLevelsUp) above.RemoveRange(ProgramMatcher.MaxLevelsUp, above.Count - ProgramMatcher.MaxLevelsUp);
        if (facts.ImagePath is string self)
            _known[pid] = new Entry(created, new ProgramAncestor(facts, new Lazy<FileFacts>(() => fileFacts(self))), above);
        return above;
    }

    /// <summary>Each sweep, with the IDs running now.</summary>
    public void Keep(HashSet<int> running)
    {
        foreach (var pid in _known.Keys)
            if (!running.Contains(pid)) _known.TryRemove(pid, out _);
    }

    public void Clear() => _known.Clear();
}
