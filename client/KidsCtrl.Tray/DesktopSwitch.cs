using System.Runtime.InteropServices;
using System.Text;

namespace KidsCtrl.Tray;

/// <summary>
/// The downtime screen's own desktop. A session shows one desktop at a time, and the child's programs live on "Default".
/// The screen creates "KidsCtrlDowntime" and switches to it, like the UAC prompt and exam browsers, so nothing else can
/// draw over it without any hooks. Windows' own screens (lock, Ctrl+Alt+Del, screen saver) still go on top, and Windows
/// returns to this desktop after them.
/// </summary>
public static class DesktopSwitch
{
    public const string DowntimeDesktop = "KidsCtrlDowntime";
    const string DefaultDesktop = "Default";

    const uint GENERIC_ALL = 0x10000000;
    const uint DESKTOP_READOBJECTS = 0x0001;
    const uint DESKTOP_SWITCHDESKTOP = 0x0100;
    const int UOI_NAME = 2;

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern IntPtr CreateDesktopW(string desktop, IntPtr device, IntPtr devmode, uint flags, uint desiredAccess, IntPtr securityAttributes);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern IntPtr OpenDesktopW(string desktop, uint flags, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint desiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    static extern IntPtr OpenInputDesktop(uint flags, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint desiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetThreadDesktop(IntPtr desktop);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SwitchDesktop(IntPtr desktop);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CloseDesktop(IntPtr desktop);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetUserObjectInformationW(IntPtr obj, int index, StringBuilder? info, int length, out int needed);

    /// <summary>Or opens it if it is still there. Zero on failure.</summary>
    public static IntPtr Create() => CreateDesktopW(DowntimeDesktop, IntPtr.Zero, IntPtr.Zero, 0, GENERIC_ALL, IntPtr.Zero);

    /// <summary>Works only before the thread has any window.</summary>
    public static bool UseOnThisThread(IntPtr desktop) => SetThreadDesktop(desktop);

    /// <summary>It gets the screen, keyboard and mouse.</summary>
    public static bool Show(IntPtr desktop) => SwitchDesktop(desktop);

    public static void Close(IntPtr desktop) { if (desktop != IntPtr.Zero) CloseDesktop(desktop); }

    /// <summary>
    /// Null when it cannot be opened, which means that Windows' secure desktop shows (lock screen, Ctrl+Alt+Del, UAC).
    /// </summary>
    public static string? InputDesktopName()
    {
        var h = OpenInputDesktop(0, false, DESKTOP_READOBJECTS);
        if (h == IntPtr.Zero) return null;
        try
        {
            var name = new StringBuilder(256);
            return GetUserObjectInformationW(h, UOI_NAME, name, name.Capacity * 2, out _) ? name.ToString() : null;
        }
        finally { CloseDesktop(h); }
    }

    public static bool IsDefault(string? name) => string.Equals(name, DefaultDesktop, StringComparison.OrdinalIgnoreCase);
    public static bool IsDowntime(string? name) => string.Equals(name, DowntimeDesktop, StringComparison.OrdinalIgnoreCase);

    public static bool ShowDefault()
    {
        var h = OpenDesktopW(DefaultDesktop, 0, false, DESKTOP_SWITCHDESKTOP);
        if (h == IntPtr.Zero) return false;
        try { return SwitchDesktop(h); }
        finally { CloseDesktop(h); }
    }
}
