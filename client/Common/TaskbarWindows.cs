using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;
using System.Text;
using KidsCtrl.Shared;

namespace KidsCtrl.Client;

/// <summary>
/// A child's session as a parent sees it: the taskbar windows, the one in front, and the idle time. The tray sends it to
/// the service (<see cref="UsageSample"/>), and "kidsctrl-agent windows" prints it. Compiled into both programs.
///
/// A window is on the taskbar when it is visible, not cloaked (another virtual desktop, a suspended Store app), titled,
/// and either unowned and not a tool window, or WS_EX_APPWINDOW, as the taskbar itself decides. A Store app's window
/// belongs to ApplicationFrameHost: the app's process comes from the frame's CoreWindow child, or for a minimized app,
/// from the frame's AppUserModelID.
/// </summary>
[SupportedOSPlatform("windows")]
public static partial class TaskbarWindows
{
    public sealed record Window(IntPtr Handle, int Pid, string ClassName, string Title, string? Aumid, bool Foreground);

    public static UsageSample Sample() => new()
    {
        IdleMs = IdleMs(),
        Fullscreen = Fullscreen(),
        Windows = List().Take(UsageRules.MaxWindows).Select(w => new UsageWindow { Pid = w.Pid, Aumid = w.Aumid, Foreground = w.Foreground }).ToList(),
    };

    /// <summary>
    /// Like their close button, so that a program can save or ask first. Returns how many windows were asked.
    /// </summary>
    public static int Close(IReadOnlyCollection<int> pids) => List().Count(w => pids.Contains(w.Pid) && PostMessage(w.Handle, WM_CLOSE, IntPtr.Zero, IntPtr.Zero));

    const uint WM_CLOSE = 0x0010;

    /// <summary>In z-order, front first.</summary>
    public static List<Window> List()
    {
        // The window in front, or the owner of the dialog in front (a Save As dialog belongs to its editor).
        var front = GetForegroundWindow();
        var frontRoot = front == IntPtr.Zero ? IntPtr.Zero : GetAncestor(front, GA_ROOTOWNER);
        var list = new List<Window>();
        EnumWindows((h, _) =>
        {
            try { if (OnTaskbar(h, out var cls, out var title)) list.Add(Describe(h, cls, title, h == frontRoot || h == front)); }
            catch { /* the window closed while it was being looked at */ }
            return true;
        }, IntPtr.Zero);
        return list;
    }

    static bool OnTaskbar(IntPtr h, out string cls, out string title)
    {
        cls = title = "";
        if (!IsWindowVisible(h)) return false;
        if (DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return false;
        long ex = (long)GetWindowLongPtr(h, GWL_EXSTYLE);
        bool appWindow = (ex & WS_EX_APPWINDOW) != 0;
        if (!appWindow && ((ex & WS_EX_TOOLWINDOW) != 0 || (ex & WS_EX_NOACTIVATE) != 0 || GetWindow(h, GW_OWNER) != IntPtr.Zero)) return false;
        title = Text(h);
        if (title.Length == 0 && !appWindow) return false;
        cls = ClassName(h);
        // The desktop and the taskbar themselves.
        return cls is not ("Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd");
    }

    static Window Describe(IntPtr h, string cls, string title, bool foreground)
    {
        GetWindowThreadProcessId(h, out int pid);
        string? aumid = null;
        if (cls == "ApplicationFrameWindow")
        {
            int app = 0;
            EnumChildWindows(h, (c, _) =>
            {
                if (ClassName(c) != "Windows.UI.Core.CoreWindow") return true;
                GetWindowThreadProcessId(c, out app);
                return false;
            }, IntPtr.Zero);
            if (app != 0 && app != pid) pid = app;
            else aumid = WindowAumid(h);
        }
        return new Window(h, pid, cls, title, aumid, foreground);
    }

    /// <summary>Since the last keyboard or mouse input in this session.</summary>
    public static long IdleMs()
    {
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref info)) return 0;
        return unchecked((uint)Environment.TickCount - info.dwTime); // both wrap after 49.7 days, the difference does not
    }

    /// <summary>A full-screen program (game, video, presentation) is in front, as the shell reports it.</summary>
    public static bool Fullscreen() =>
        SHQueryUserNotificationState(out int state) == 0 && state is QUNS_BUSY or QUNS_RUNNING_D3D_FULL_SCREEN or QUNS_PRESENTATION_MODE;

    static string Text(IntPtr h)
    {
        var len = GetWindowTextLengthW(h);
        if (len <= 0) return "";
        var sb = new StringBuilder(len + 1);
        GetWindowTextW(h, sb, sb.Capacity);
        return sb.ToString();
    }

    static string ClassName(IntPtr h)
    {
        var sb = new StringBuilder(256);
        return GetClassNameW(h, sb, sb.Capacity) > 0 ? sb.ToString() : "";
    }

    /// <summary>System.AppUserModel.ID, which the shell groups the taskbar button by, if set.</summary>
    static string? WindowAumid(IntPtr h)
    {
        if (SHGetPropertyStoreForWindow(h, IID_IPropertyStore, out var raw) != 0 || raw == IntPtr.Zero) return null;
        IPropertyStore store;
        try { store = (IPropertyStore)Com.GetOrCreateObjectForComInstance(raw, CreateObjectFlags.None); }
        finally { Marshal.Release(raw); }
        try
        {
            var key = PKEY_AppUserModel_ID;
            if (store.GetValue(ref key, out var value) != 0) return null;
            try { return value.vt == VT_LPWSTR ? Marshal.PtrToStringUni(value.p) : null; }
            finally { PropVariantClear(ref value); }
        }
        finally { ((ComObject)(object)store).FinalRelease(); }
    }

    // ------------------------------------------------------------------ Win32

    const int GWL_EXSTYLE = -20;
    const long WS_EX_TOOLWINDOW = 0x80, WS_EX_APPWINDOW = 0x40000, WS_EX_NOACTIVATE = 0x08000000;
    const uint GW_OWNER = 4, GA_ROOTOWNER = 3;
    const int DWMWA_CLOAKED = 14;
    const int QUNS_BUSY = 2, QUNS_RUNNING_D3D_FULL_SCREEN = 3, QUNS_PRESENTATION_MODE = 4;
    const ushort VT_LPWSTR = 31;
    static readonly PROPERTYKEY PKEY_AppUserModel_ID = new() { fmtid = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), pid = 5 };

    delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal struct PROPERTYKEY { public Guid fmtid; public uint pid; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PROPVARIANT { public ushort vt; ushort r1, r2, r3; public IntPtr p; IntPtr p2; }

    // Source-generated COM ([GeneratedComInterface]), because Native AOT (the tray) has no built-in COM.
    static readonly StrategyBasedComWrappers Com = new();
    static readonly Guid IID_IPropertyStore = new("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");

    [GeneratedComInterface, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    internal partial interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PROPERTYKEY key);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT value);
        [PreserveSig] int SetValue(ref PROPERTYKEY key, ref PROPVARIANT value);
        [PreserveSig] int Commit();
    }

    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent, EnumProc cb, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextLengthW(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextW(IntPtr hwnd, StringBuilder text, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(IntPtr hwnd, StringBuilder name, int max);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int pid);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO info);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
    [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);
    [DllImport("shell32.dll")] static extern int SHGetPropertyStoreForWindow(IntPtr hwnd, in Guid iid, out IntPtr store);
    [DllImport("ole32.dll")] static extern int PropVariantClear(ref PROPVARIANT value);
}
