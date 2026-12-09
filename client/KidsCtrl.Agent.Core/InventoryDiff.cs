using KidsCtrl.Shared;

namespace KidsCtrl.Agent.Core;

/// <summary>
/// A program counts as removed only when its file (or package folder) is gone, never because a scan did not look where it
/// lives.
/// </summary>
public static class InventoryDiff
{
    /// <summary>
    /// Everything the scan found, plus stored programs it did not find whose files still exist. Stored programs whose files
    /// are gone are removed.
    /// </summary>
    public static (List<InventoryItem> Programs, List<string> Removed) Full(
        IEnumerable<InventoryItem> scanned, IEnumerable<InventoryItem> stored, Func<string, bool> exists)
    {
        var programs = new Dictionary<string, InventoryItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in scanned) programs.TryAdd(item.Path, item);
        var removed = new List<string>();
        foreach (var item in stored)
        {
            if (programs.ContainsKey(item.Path)) continue;
            if (exists(item.Path)) programs[item.Path] = item;
            else removed.Add(item.Path);
        }
        return (programs.Values.ToList(), removed);
    }

    public static List<string> Gone(IEnumerable<InventoryItem> stored, Func<string, bool> exists) =>
        stored.Where(i => !exists(i.Path)).Select(i => i.Path).ToList();
}
