using KidsCtrl.Shared;

namespace KidsCtrl.Agent.Core;

/// <summary>
/// Programs allowed "until downtime" without a rule (DESIGN.md §5): a parent's answer, or the parent password on a block
/// card. They live in memory only, by the parents' wish. An allowance ends at its time, when downtime starts, or when the
/// PC or service restarts. Each is for one account and one program file as it was (size and time, so another program
/// copied over it is not allowed). The programs it starts are allowed with it while it lasts.
/// </summary>
public sealed class TemporaryAllows(TimeProvider time)
{
    /// <summary><see cref="Allowance.By"/> values: the parent password at the PC, a parent's answer, an install's helpers.</summary>
    public const string ByPassword = "the parent password", ByParent = "a parent", ByInstall = "its install";

    /// <param name="By">For the log.</param>
    public sealed record Allowance(string Path, string? UserSid, long? Size, DateTimeOffset? Modified, DateTimeOffset Created,
        DateTimeOffset Until, string? RequestId, string By);

    readonly object _lock = new();
    readonly List<Allowance> _list = new();
    volatile int _count;

    /// <summary>Cheap, because the guard asks on every block.</summary>
    public bool Any => _count > 0;

    /// <summary>One for the same program and account is replaced: the newer answer counts.</summary>
    public void Add(Allowance a)
    {
        lock (_lock)
        {
            _list.RemoveAll(x => Same(x, a.Path, a.UserSid));
            _list.Add(a);
            _count = _list.Count;
        }
    }

    /// <summary>
    /// <paramref name="size"/> and <paramref name="modified"/> describe the file now. An allowance that recorded them
    /// only covers the same file.
    /// </summary>
    public Allowance? Find(string path, string? userSid, long? size, DateTimeOffset? modified)
    {
        if (_count == 0) return null;
        var now = time.GetUtcNow();
        lock (_lock)
        {
            Prune(now);
            return _list.FirstOrDefault(a => Same(a, path, userSid)
                && (a.Size is null || a.Size == size)
                && (a.Modified is null || modified is { } m && Math.Abs((a.Modified.Value - m).TotalSeconds) < 2));
        }
    }

    public IReadOnlyList<Allowance> Current()
    {
        lock (_lock)
        {
            Prune(time.GetUtcNow());
            return _list.ToList();
        }
    }

    /// <summary>Every allowance given before <paramref name="at"/> ends.</summary>
    public int DowntimeStarted(DateTimeOffset at)
    {
        lock (_lock)
        {
            var n = _list.RemoveAll(a => a.Created < at);
            _count = _list.Count;
            return n;
        }
    }

    /// <summary>For example when an allowed install is over, so its helpers are not allowed any more.</summary>
    public bool Remove(Allowance a)
    {
        lock (_lock)
        {
            var removed = _list.Remove(a);
            _count = _list.Count;
            return removed;
        }
    }

    /// <summary>The PC was paired again, or KidsCtrl is being removed.</summary>
    public void Clear()
    {
        lock (_lock) { _list.Clear(); _count = 0; }
    }

    void Prune(DateTimeOffset now)
    {
        _list.RemoveAll(a => a.Until <= now);
        _count = _list.Count;
    }

    static bool Same(Allowance a, string path, string? userSid) =>
        string.Equals(WinPath.Normalize(a.Path), WinPath.Normalize(path), StringComparison.OrdinalIgnoreCase)
        && string.Equals(a.UserSid ?? "", userSid ?? "", StringComparison.OrdinalIgnoreCase);
}
