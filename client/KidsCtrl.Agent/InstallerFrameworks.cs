using System.Buffers.Binary;
using System.Text;
using KidsCtrl.Shared;

namespace KidsCtrl.Agent;

/// <summary>
/// The installer framework that made a program file, from markers in the file (DESIGN.md §5 "An installer"). An allowed
/// program made by one counts as an installer even when its name does not say install, setup or update. A marker means
/// "made with X", not "is an installer" (NSIS and IExpress also wrap ordinary programs), so it counts only for an allowed
/// file. Squirrel (Discord) and Google's installers have no marker here, but their names say Setup.
/// </summary>
public static class InstallerFrameworks
{
    public const string WindowsInstaller = "Windows Installer", Burn = "WiX Burn", Nsis = "NSIS", NsisUninstaller = "NSIS uninstaller",
        Inno = "Inno Setup", InstallShield = "InstallShield", IExpress = "IExpress", SevenZipSfx = "7-Zip SFX", RarSfx = "WinRAR SFX";

    /// <summary>How far into the overlay a self-extractor's marker can sit.</summary>
    const int OverlayLook = 4096;

    /// <summary>Null when none. Never throws: an unreadable file has none.</summary>
    public static string? Detect(string path, InventoryItem item)
    {
        if (Installs.IsPackage(path)) return WindowsInstaller;
        // IExpress packages keep WEXTRACT's OriginalFileName ("WEXTRACT.EXE", or "WEXTRACT.EXE .MUI").
        if (item.OriginalFileName?.StartsWith("WEXTRACT.EXE", StringComparison.OrdinalIgnoreCase) == true) return IExpress;
        if (new[] { item.ProductName, item.CompanyName, item.DisplayName }.Any(v => v?.Contains("InstallShield", StringComparison.OrdinalIgnoreCase) == true))
            return InstallShield;
        try
        {
            using var h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return FromFile(h);
        }
        catch { return null; }
    }

    static string? FromFile(Microsoft.Win32.SafeHandles.SafeFileHandle h)
    {
        var dos = PeVersionInfo.ReadAt(h, 0, 64);
        if (dos.Length < 64 || dos[0] != 'M' || dos[1] != 'Z') return null;
        int peOff = BinaryPrimitives.ReadInt32LittleEndian(dos.AsSpan(0x3C));
        if (peOff <= 0) return null;
        var coff = PeVersionInfo.ReadAt(h, peOff, 24);
        if (coff.Length < 24 || coff[0] != 'P' || coff[1] != 'E' || coff[2] != 0 || coff[3] != 0) return null;
        int count = BinaryPrimitives.ReadUInt16LittleEndian(coff.AsSpan(6));
        int optSize = BinaryPrimitives.ReadUInt16LittleEndian(coff.AsSpan(20));
        if (count > 96) return null;   // Windows loads at most 96 sections
        var opt = PeVersionInfo.ReadAt(h, peOff + 24, optSize);
        var table = PeVersionInfo.ReadAt(h, peOff + 24 + optSize, count * 40);
        if (table.Length < count * 40) return null;

        var sections = new List<(string Name, uint Va, uint Span, uint RawPtr)>();
        long overlay = 0;
        for (int i = 0; i < count; i++)
        {
            var s = table.AsSpan(i * 40, 40);
            uint vsize = BinaryPrimitives.ReadUInt32LittleEndian(s[8..]), va = BinaryPrimitives.ReadUInt32LittleEndian(s[12..]);
            uint rawSize = BinaryPrimitives.ReadUInt32LittleEndian(s[16..]), rawPtr = BinaryPrimitives.ReadUInt32LittleEndian(s[20..]);
            sections.Add((Encoding.ASCII.GetString(s[..8]).TrimEnd('\0'), va, Math.Max(vsize, rawSize), rawPtr));
            overlay = Math.Max(overlay, (long)rawPtr + rawSize);
        }

        // WiX Burn: the engine's own section (vcredist, .NET runtimes, Unreal's prerequisites).
        if (sections.Any(s => s.Name == ".wixburn")) return Burn;

        // NSIS: a 28-byte first header after the program, at a 512-byte boundary: flags (1 = uninstaller), 0xDEADBEEF,
        // "NullsoftInst" (NSIS exehead/fileform.h).
        for (long at = (overlay + 511) / 512 * 512, end = at + 8 * 512; at < end; at += 512)
        {
            var fh = PeVersionInfo.ReadAt(h, at, 28);
            if (fh.Length < 28) break;
            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(fh);
            if ((flags & ~0xFu) == 0 && BinaryPrimitives.ReadUInt32LittleEndian(fh.AsSpan(4)) == 0xDEADBEEF && fh.AsSpan(8, 12).SequenceEqual("NullsoftInst"u8))
                return (flags & 1) != 0 ? NsisUninstaller : Nsis;
        }

        // 7-Zip's installer modules (7zS, 7zSD): the config block that follows the module. WinRAR: the archive itself.
        var after = PeVersionInfo.ReadAt(h, overlay, OverlayLook);
        if (after.AsSpan().IndexOf(";!@Install@!UTF-8!"u8) >= 0) return SevenZipSfx;
        if (after.AsSpan().IndexOf("Rar!\x1A\x07"u8) >= 0) return RarSfx;

        // Inno Setup 5.1.5 and later: the loader's offset table, RCDATA resource 11111, starting "rDlPtS".
        if (opt.Length >= 2 && Resource(h, opt, sections, type: 10, id: 11111) is { } table11111 && table11111.AsSpan().StartsWith("rDlPtS"u8))
            return Inno;
        return null;
    }

    /// <summary>The first bytes of resource type/id (its first language), or null.</summary>
    static byte[]? Resource(Microsoft.Win32.SafeHandles.SafeFileHandle h, byte[] opt, List<(string Name, uint Va, uint Span, uint RawPtr)> sections, uint type, uint id)
    {
        int ddBase = BinaryPrimitives.ReadUInt16LittleEndian(opt) switch { 0x10B => 96, 0x20B => 112, _ => -1 };
        if (ddBase < 0 || ddBase + 3 * 8 > opt.Length) return null;
        uint rsrcRva = BinaryPrimitives.ReadUInt32LittleEndian(opt.AsSpan(ddBase + 2 * 8));
        long Offset(uint rva) => sections.FirstOrDefault(s => rva >= s.Va && rva < s.Va + s.Span) is { Span: > 0 } s ? (long)rva - s.Va + s.RawPtr : -1;
        long root = rsrcRva == 0 ? -1 : Offset(rsrcRva);
        if (root < 0) return null;
        // A directory's entry for an ID (or its first entry): its offset from the resource section's start.
        uint? Entry(uint dir, uint? want)
        {
            var hdr = PeVersionInfo.ReadAt(h, root + dir, 16);
            if (hdr.Length < 16) return null;
            int total = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(12)) + BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(14));
            if (total is 0 or > 4096) return null;
            var entries = PeVersionInfo.ReadAt(h, root + dir + 16, total * 8);
            for (int i = 0; (i + 1) * 8 <= entries.Length; i++)
            {
                uint name = BinaryPrimitives.ReadUInt32LittleEndian(entries.AsSpan(i * 8));
                if (want is null || name == want) return BinaryPrimitives.ReadUInt32LittleEndian(entries.AsSpan(i * 8 + 4));
            }
            return null;
        }
        if (Entry(0, type) is not uint t || (t & 0x80000000) == 0) return null;
        if (Entry(t & 0x7FFFFFFF, id) is not uint n || (n & 0x80000000) == 0) return null;
        if (Entry(n & 0x7FFFFFFF, null) is not uint l || (l & 0x80000000) != 0) return null;
        var data = PeVersionInfo.ReadAt(h, root + l, 16);
        if (data.Length < 16) return null;
        long at = Offset(BinaryPrimitives.ReadUInt32LittleEndian(data));
        return at < 0 ? null : PeVersionInfo.ReadAt(h, at, 16);
    }
}
