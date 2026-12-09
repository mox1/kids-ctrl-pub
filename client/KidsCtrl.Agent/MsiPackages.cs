using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using KidsCtrl.Shared;

namespace KidsCtrl.Agent;

/// <summary>
/// Windows Installer packages (.msi) as programs. Opening an .msi starts <c>msiexec.exe /i "the package"</c>, which the
/// built-in rules allow, so the guard looks at the package instead (<see cref="PackageOf"/>). A package is then new, asked
/// for, allowed and blocked like any program, and an allowed one is an install (DESIGN.md §5). Its name comes from its own
/// ProductName, Manufacturer and ProductVersion properties.
/// </summary>
[SupportedOSPlatform("windows")]
public static class MsiPackages
{
    /// <summary>msiexec.exe in System32 or SysWOW64.</summary>
    public static bool IsWindowsInstaller(string imagePath) =>
        WinPath.FileName(imagePath).Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase)
        && (WinPath.IsUnder(imagePath, Environment.SystemDirectory)
            || WinPath.IsUnder(imagePath, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SysWOW64")));

    /// <summary>
    /// The existing package that msiexec.exe was started to install (<see cref="Installs.PackageOf"/>). Null for anything
    /// else, including the Windows Installer service and its custom-action processes.
    /// </summary>
    public static string? PackageOf(int pid, string imagePath)
    {
        if (!IsWindowsInstaller(imagePath) || Native.ProcessCommandLine(pid) is not { } commandLine) return null;
        if (Installs.PackageOf(commandLine) is not { } package) return null;
        try { return File.Exists(package) ? Path.GetFullPath(package) : null; }
        catch { return null; }
    }

    /// <summary>Null when it cannot be read.</summary>
    public static (string? Product, string? Manufacturer, string? Version) Info(string path)
    {
        string? product = null, manufacturer = null, version = null;
        IntPtr db = IntPtr.Zero, view = IntPtr.Zero;
        try
        {
            if (MsiOpenDatabaseW(path, MsiDbOpenReadOnly, out db) != 0) return default;
            if (MsiDatabaseOpenViewW(db, "SELECT `Property`, `Value` FROM `Property`", out view) != 0 || MsiViewExecute(view, IntPtr.Zero) != 0) return default;
            while (MsiViewFetch(view, out var record) == 0)
            {
                try
                {
                    switch (Field(record, 1))
                    {
                        case "ProductName": product = Field(record, 2); break;
                        case "Manufacturer": manufacturer = Field(record, 2); break;
                        case "ProductVersion": version = Field(record, 2); break;
                    }
                }
                finally { MsiCloseHandle(record); }
                if (product != null && manufacturer != null && version != null) break;
            }
        }
        catch { }
        finally
        {
            if (view != IntPtr.Zero) MsiCloseHandle(view);
            if (db != IntPtr.Zero) MsiCloseHandle(db);
        }
        return (Clean(product), Clean(manufacturer), Clean(version));
    }

    /// <summary>
    /// Installed for every account or for <paramref name="userSid"/>. Null when Windows Installer does not know it, which
    /// happens late in a removal.
    /// </summary>
    public static string? ProductName(string productCode, string? userSid)
    {
        try
        {
            return Clean(ProductInfo(productCode, null, MsiInstallContextMachine))
                   ?? (userSid is null ? null : Clean(ProductInfo(productCode, userSid, MsiInstallContextUserManaged | MsiInstallContextUserUnmanaged)));
        }
        catch { return null; }
    }

    static string? ProductInfo(string productCode, string? userSid, uint context)
    {
        uint size = 0;
        if (MsiGetProductInfoExW(productCode, userSid, context, "ProductName", null, ref size) is not (0 or MoreData)) return null;
        var sb = new StringBuilder((int)size + 1);
        size++;
        return MsiGetProductInfoExW(productCode, userSid, context, "ProductName", sb, ref size) == 0 ? sb.ToString() : null;
    }

    const uint MsiInstallContextUserManaged = 1, MsiInstallContextUserUnmanaged = 2, MsiInstallContextMachine = 4;   // MSIINSTALLCONTEXT

    static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    static string? Field(IntPtr record, uint field)
    {
        uint size = 0;
        if (MsiRecordGetStringW(record, field, new StringBuilder(1), ref size) is not (0 or MoreData)) return null;
        var sb = new StringBuilder((int)size + 1);
        size++;
        return MsiRecordGetStringW(record, field, sb, ref size) == 0 ? sb.ToString() : null;
    }

    const uint MoreData = 234;   // ERROR_MORE_DATA
    static readonly IntPtr MsiDbOpenReadOnly = IntPtr.Zero;   // MSIDBOPEN_READONLY

    [DllImport("msi.dll", CharSet = CharSet.Unicode)] static extern uint MsiOpenDatabaseW(string databasePath, IntPtr persist, out IntPtr database);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)] static extern uint MsiDatabaseOpenViewW(IntPtr database, string query, out IntPtr view);
    [DllImport("msi.dll")] static extern uint MsiViewExecute(IntPtr view, IntPtr record);
    [DllImport("msi.dll")] static extern uint MsiViewFetch(IntPtr view, out IntPtr record);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)] static extern uint MsiRecordGetStringW(IntPtr record, uint field, StringBuilder value, ref uint size);
    [DllImport("msi.dll")] static extern uint MsiCloseHandle(IntPtr handle);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    static extern uint MsiGetProductInfoExW(string productCode, string? userSid, uint context, string property, StringBuilder? value, ref uint size);
}
