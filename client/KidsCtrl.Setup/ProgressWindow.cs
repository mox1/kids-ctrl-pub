using System.Runtime.InteropServices;

namespace KidsCtrl.Setup;

/// <summary>
/// A task dialog with a heading, a line of text, a progress bar and Cancel, shown while work runs on another thread. Plain
/// Win32, because this program is trimmed and has no window toolkit.
/// </summary>
static class ProgressWindow
{
    static volatile int _percent;
    static volatile bool _done, _closing, _cancelled;
    static Func<bool> _cancellable = () => true;

    /// <summary>
    /// Shows the window until <paramref name="work"/> returns. Cancel is offered while <paramref name="cancellable"/> says so.
    /// False when cancelled. If Windows cannot show the window, the work runs all the same.
    /// </summary>
    public static bool Run(string title, string heading, string text, Action<Action<int>, Func<bool>> work, Func<bool> cancellable)
    {
        _cancellable = cancellable;
        var worker = new Thread(() =>
        {
            try { work(p => _percent = p, () => _cancelled); }
            finally { _done = true; }
        }) { IsBackground = true, Name = "kidsctrl-setup" };
        worker.Start();

        Callback callback = OnMessage; // kept alive until the dialog has closed
        var strings = new[] { Marshal.StringToHGlobalUni(title), Marshal.StringToHGlobalUni(heading), Marshal.StringToHGlobalUni(text) };
        try
        {
            var config = new TASKDIALOGCONFIG
            {
                cbSize = (uint)Marshal.SizeOf<TASKDIALOGCONFIG>(),
                dwFlags = TDF_ALLOW_DIALOG_CANCELLATION | TDF_SHOW_PROGRESS_BAR | TDF_CALLBACK_TIMER,
                dwCommonButtons = TDCBF_CANCEL_BUTTON,
                pszWindowTitle = strings[0],
                pszMainInstruction = strings[1],
                pszContent = strings[2],
                pfCallback = Marshal.GetFunctionPointerForDelegate(callback),
            };
            TaskDialogIndirect(in config, out _, out _, out _);
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException) { /* no window: the work goes on */ }
        finally
        {
            foreach (var s in strings) Marshal.FreeHGlobal(s);
        }
        worker.Join();
        GC.KeepAlive(callback);
        return !_cancelled;
    }

    static int OnMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam, IntPtr data)
    {
        switch (message)
        {
            case TDN_TIMER:
                SendMessageW(window, TDM_SET_PROGRESS_BAR_POS, _percent, 0);
                SendMessageW(window, TDM_ENABLE_BUTTON, IDCANCEL, _cancellable() ? 1 : 0);
                if (_done && !_closing)
                {
                    _closing = true;
                    SendMessageW(window, TDM_CLICK_BUTTON, IDCANCEL, 0);
                }
                break;
            case TDN_BUTTON_CLICKED:
                if (_closing) break;                    // closed by the timer above: the work is done
                if (!_cancellable()) return S_FALSE;    // too late to cancel: stay open
                _cancelled = true;
                break;
        }
        return S_OK;
    }

    const int S_OK = 0, S_FALSE = 1, IDCANCEL = 2;
    const uint TDF_ALLOW_DIALOG_CANCELLATION = 0x0008, TDF_SHOW_PROGRESS_BAR = 0x0200, TDF_CALLBACK_TIMER = 0x0800;
    const uint TDCBF_CANCEL_BUTTON = 0x0008;
    const uint TDN_BUTTON_CLICKED = 2, TDN_TIMER = 4;
    const uint WM_USER = 0x0400, TDM_CLICK_BUTTON = WM_USER + 102, TDM_SET_PROGRESS_BAR_POS = WM_USER + 106, TDM_ENABLE_BUTTON = WM_USER + 111;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    delegate int Callback(IntPtr window, uint message, IntPtr wParam, IntPtr lParam, IntPtr data);

    // commctrl.h packs this structure to one byte.
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    struct TASKDIALOGCONFIG
    {
        public uint cbSize;
        public IntPtr hwndParent, hInstance;
        public uint dwFlags, dwCommonButtons;
        public IntPtr pszWindowTitle, hMainIcon, pszMainInstruction, pszContent;
        public uint cButtons;
        public IntPtr pButtons;
        public int nDefaultButton;
        public uint cRadioButtons;
        public IntPtr pRadioButtons;
        public int nDefaultRadioButton;
        public IntPtr pszVerificationText, pszExpandedInformation, pszExpandedControlText, pszCollapsedControlText, hFooterIcon, pszFooter, pfCallback, lpCallbackData;
        public uint cxWidth;
    }

    // Common controls version 6 (the manifest asks for it): older ones have no task dialog.
    [DllImport("comctl32.dll")]
    static extern int TaskDialogIndirect(in TASKDIALOGCONFIG config, out int button, out int radioButton, out int verificationChecked);

    [DllImport("user32.dll")]
    static extern IntPtr SendMessageW(IntPtr window, uint message, nint wParam, nint lParam);
}
