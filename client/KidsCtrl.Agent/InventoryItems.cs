using System.Runtime.Versioning;
using KidsCtrl.Agent.Core;
using KidsCtrl.Agent.Service;
using KidsCtrl.Shared;

namespace KidsCtrl.Agent;

/// <summary>
/// Describes program files for the inventory and the guard, with agent.db as the cache: a file whose size, modification
/// time (and USN, in a user-writable folder) match its stored row is not read or signature-checked again. A new or changed
/// file is stored as not yet reported.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class InventoryItems(AgentStore store)
{
    /// <summary>
    /// Null if the file does not exist or cannot be read. <paramref name="keep"/> false: a new or changed file is not
    /// stored, so that a rescan for review does not reach the server as new programs.
    /// </summary>
    public InventoryItem? Describe(string path, string source, bool keep = true)
    {
        string fullPath;
        long size;
        DateTimeOffset modified;
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) return null;
            fullPath = fi.FullName;
            size = fi.Length;
            modified = new DateTimeOffset(fi.LastWriteTimeUtc);
        }
        catch { return null; }

        // In a user-writable folder, a user can rewrite a file and set its time back, so its USN (read first) must match
        // too. Without a USN (FAT, a network share) such a file is read every time.
        var userWritable = !WinPath.IsAdminOnlyFolder(fullPath);
        var usn = userWritable ? Usn(fullPath) : null;
        if ((!userWritable || usn != null) && store.TryGetCached(fullPath, size, modified, usn) is { } cached) return cached;

        var id = FileIdentity.Compute(fullPath);
        // An .msi has no version resource: its own properties say what it installs.
        var msi = Installs.IsPackage(fullPath) ? MsiPackages.Info(fullPath) : default;
        var item = new InventoryItem
        {
            Path = fullPath,
            DisplayName = msi.Product ?? id.DisplayName,
            ProductName = msi.Product ?? id.ProductName,
            CompanyName = msi.Manufacturer ?? id.CompanyName,
            FileVersion = msi.Version ?? id.FileVersion,
            OriginalFileName = id.OriginalFileName,
            Size = size,
            Modified = modified,
            SignatureStatus = id.SignatureStatus,
            SignatureKind = id.SignatureKind,
            Signer = id.Signer,
            Issuer = id.Issuer,
            PackageFamilyName = ProcessInspector.PackageFamilyFromPath(fullPath),
            Source = source,
            UserWritable = userWritable,
            ProfileSid = UserProfiles.OwnerOf(fullPath, UserProfiles.All()),
        };
        if (keep) store.UpsertInventory([item], reported: false, usn);
        return item;
    }

    /// <summary>
    /// NTFS and ReFS move the USN with every change to the file, and nobody can set it. Null when the volume journals no
    /// changes or the file cannot be opened.
    /// </summary>
    static long? Usn(string path)
    {
        try
        {
            using var h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var record = new byte[1024];   // a USN_RECORD_V2 or V3, with a file name of up to 255 characters
            if (!Native.DeviceIoControl(h, Native.FSCTL_READ_FILE_USN_DATA, IntPtr.Zero, 0, record, (uint)record.Length, out _, IntPtr.Zero)) return null;
            // At byte 24 of a USN_RECORD_V2 (NTFS), at byte 40 of a V3 (ReFS: 128-bit file IDs). 0: no change journaled.
            var usn = BitConverter.ToUInt16(record, 4) switch { 2 => BitConverter.ToInt64(record, 24), 3 => BitConverter.ToInt64(record, 40), _ => 0 };
            return usn > 0 ? usn : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Unknown when the file cannot be read.</summary>
    public FileFacts FileFacts(string path) => Describe(path, "launch")?.ToFileFacts() ?? KidsCtrl.Shared.FileFacts.Unknown;
}
