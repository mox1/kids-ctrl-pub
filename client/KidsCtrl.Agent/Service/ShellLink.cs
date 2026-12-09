using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace KidsCtrl.Agent.Service;

/// <summary>Reads and writes shortcuts (.lnk) through the IShellLink COM interface.</summary>
[SupportedOSPlatform("windows")]
public static class ShellLink
{
    /// <summary>
    /// <paramref name="profileDir"/>: the shortcut's profile. The service is SYSTEM, so variables like %LOCALAPPDATA% must
    /// be expanded for that user.
    /// </summary>
    public static string? ResolveTarget(string lnkPath, string? profileDir = null)
    {
        try
        {
            var link = (IShellLinkW)new ShellLinkCoClass();
            try
            {
                ((IPersistFile)link).Load(lnkPath, 0);
                var sb = new StringBuilder(1024);
                link.GetPath(sb, sb.Capacity, IntPtr.Zero, SLGP_RAWPATH);
                var path = sb.ToString();
                if (string.IsNullOrWhiteSpace(path)) return null;
                if (profileDir != null) path = ExpandUserVariables(path, profileDir);
                return Environment.ExpandEnvironmentVariables(path);
            }
            finally { Marshal.FinalReleaseComObject(link); }
        }
        catch { return null; }
    }

    /// <summary>Writes or replaces it.</summary>
    public static void Create(string lnkPath, string target, string arguments, string iconPath, string description)
    {
        var link = (IShellLinkW)new ShellLinkCoClass();
        try
        {
            link.SetPath(target);
            link.SetArguments(arguments);
            link.SetIconLocation(iconPath, 0);
            link.SetDescription(description);
            link.SetWorkingDirectory(Path.GetDirectoryName(target) ?? "");
            ((IPersistFile)link).Save(lnkPath, true);
        }
        finally { Marshal.FinalReleaseComObject(link); }
    }

    static string ExpandUserVariables(string path, string profile) => path
        .Replace("%LOCALAPPDATA%", Path.Combine(profile, @"AppData\Local"), StringComparison.OrdinalIgnoreCase)
        .Replace("%APPDATA%", Path.Combine(profile, @"AppData\Roaming"), StringComparison.OrdinalIgnoreCase)
        .Replace("%USERPROFILE%", profile, StringComparison.OrdinalIgnoreCase);

    const uint SLGP_RAWPATH = 4;

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    class ShellLinkCoClass { }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellLinkW
    {
        // pfd is an optional WIN32_FIND_DATAW*, passed as null.
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cch, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport, Guid("0000010b-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string? pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }
}
