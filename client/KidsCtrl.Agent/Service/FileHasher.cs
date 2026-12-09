using System.Diagnostics;
using System.Runtime.Versioning;
using KidsCtrl.Agent.Core;
using Microsoft.Extensions.Logging;

namespace KidsCtrl.Agent.Service;

/// <summary>
/// Adds each program file's SHA-1 to its stored description, for the server's AI. One thread does it, one file at a time,
/// at Windows' lowest priority (idle CPU, background mode). <see cref="FileHash"/> reads past the file cache at most
/// 4 MiB a second, so a game's own reads go first. Newest programs first. Nothing is hashed while <paramref name="wanted"/>
/// says no (<see cref="KidsCtrl.Shared.Policy.HashPrograms"/>).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class FileHasher(AgentStore store, Func<bool> wanted, ILogger log)
{
    static readonly TimeSpan Every = TimeSpan.FromMinutes(1);

    public void Start(CancellationToken ct) => new Thread(() => Run(ct)) { IsBackground = true, Name = "kidsctrl-hash" }.Start();

    void Run(CancellationToken ct)
    {
        Lowest();
        var buffer = FileHash.NewBuffer();
        // Files that could not be hashed are not tried again until the service restarts or the file changes.
        var failed = new HashSet<string>(StringComparer.Ordinal);
        for (bool more = false; !ct.WaitHandle.WaitOne(more ? TimeSpan.Zero : Every);)
        {
            more = false;
            if (!wanted()) continue;
            try
            {
                var pass = Stopwatch.StartNew();
                foreach (var (item, json) in Normal(store.UnhashedItems))
                {
                    if (failed.Contains(json)) continue;
                    if (!wanted()) break;
                    // Back to the list after a minute, so a new install's files go ahead of older ones.
                    if (pass.Elapsed > Every) { more = true; break; }
                    if (FileHash.Sha1(item, buffer, ct) is { } sha1) Normal(() => store.SetSha1(item.Path, json, sha1));
                    else if (!ct.IsCancellationRequested) failed.Add(json);
                }
            }
            catch (Exception ex) { Normal(() => { log.LogWarning(ex, "Hashing program files failed"); return 0; }); }
        }
    }

    /// <summary>Background mode (very low disk and memory priority) and idle CPU priority.</summary>
    static void Lowest()
    {
        Native.SetThreadPriority(Native.GetCurrentThread(), Native.THREAD_MODE_BACKGROUND_BEGIN);
        Native.SetThreadPriority(Native.GetCurrentThread(), Native.THREAD_PRIORITY_IDLE);
    }

    /// <summary>
    /// agent.db's lock and the log are shared with the process guard, which must never wait on an idle-priority thread
    /// while a game keeps every CPU busy.
    /// </summary>
    static T Normal<T>(Func<T> f)
    {
        Native.SetThreadPriority(Native.GetCurrentThread(), Native.THREAD_MODE_BACKGROUND_END);
        Native.SetThreadPriority(Native.GetCurrentThread(), Native.THREAD_PRIORITY_NORMAL);
        try { return f(); }
        finally { Lowest(); }
    }
}
