using KidsCtrl.Agent.Core;

namespace KidsCtrl.Agent;

/// <summary>
/// A throwaway agent.db in %TEMP% for the offline commands, so that they use the service's identity cache code without
/// touching its database. Deleted on dispose.
/// </summary>
public sealed class ScratchStore : IDisposable
{
    public AgentStore Store { get; }
    readonly string _path;

    public ScratchStore(string purpose)
    {
        _path = Path.Combine(Path.GetTempPath(), $"kidsctrl-{purpose}-{Guid.NewGuid():N}.db");
        Store = new AgentStore(_path, new PlainProtector());
    }

    public void Dispose()
    {
        Store.Dispose();
        foreach (var f in new[] { _path, _path + "-wal", _path + "-shm" })
            try { File.Delete(f); } catch { /* %TEMP% is cleaned up eventually */ }
    }
}
