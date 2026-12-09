using System.Collections.Concurrent;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using static KidsCtrl.Tray.Win32;

namespace KidsCtrl.Tray;

/// <summary>
/// The tray's small window toolkit on plain Win32, because Windows Forms cannot be trimmed. One UI thread per process
/// runs the message loop (<see cref="Run"/>), and a SynchronizationContext brings awaits and the pipe client's events back
/// to it. Windows are laid out at 96 DPI and scaled to their monitor's DPI.
/// </summary>
static class Ui
{
    public const uint WM_RUN = WM_APP + 1, WM_LAYOUT = WM_APP + 2;
    static HiddenWindow? _hidden;
    static ExceptionDispatchInfo? _failure;

    /// <summary>The UI thread's invisible window: posted work, timers, the tray icon's messages, and the owner of popups.</summary>
    public static HiddenWindow Hidden => _hidden ?? throw new InvalidOperationException("Ui.Init was not called.");

    /// <summary>On the UI thread, before any window. A window belongs to the desktop of the thread that creates it.</summary>
    public static void Init()
    {
        var icc = new INITCOMMONCONTROLSEX { dwSize = Marshal.SizeOf<INITCOMMONCONTROLSEX>(), dwICC = ICC_WIN95_CLASSES | ICC_STANDARD_CLASSES };
        InitCommonControlsEx(ref icc);
        _hidden = new HiddenWindow();
        SynchronizationContext.SetSynchronizationContext(_hidden.Context);
    }

    /// <summary>Until <see cref="Exit"/>. An exception in a window's code ends the loop and is thrown here, as a crash.</summary>
    public static void Run()
    {
        while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0) Dispatch(ref msg);
        _failure?.Throw();
    }

    /// <summary>Until <paramref name="window"/> closes, like a dialog.</summary>
    public static void RunModal(Window window)
    {
        while (!window.IsDisposed)
        {
            if (GetMessageW(out var msg, IntPtr.Zero, 0, 0) <= 0)
            {
                PostQuitMessage(0); // for the outer loop
                return;
            }
            Dispatch(ref msg);
        }
    }

    static void Dispatch(ref MSG msg)
    {
        // Tab, Enter and Esc work as in a dialog.
        var top = GetAncestor(msg.hwnd, GA_ROOT);
        if (top != IntPtr.Zero && Window.IsOurs(top) && IsDialogMessageW(top, ref msg)) return;
        TranslateMessage(ref msg);
        DispatchMessageW(ref msg);
    }

    public static void Exit() => PostQuitMessage(0);

    internal static void Fail(Exception ex)
    {
        _failure ??= ExceptionDispatchInfo.Capture(ex);
        PostQuitMessage(0);
    }

    /// <summary>A message box. Without an owner it comes to the front, because the tray has no window of its own.</summary>
    public static int Message(string text, string caption, uint type, Window? owner = null) =>
        MessageBoxW(owner?.Handle ?? IntPtr.Zero, text, caption, type | (owner is null ? MB_SETFOREGROUND : 0));

    public readonly record struct Monitor(Rectangle Bounds, Rectangle WorkArea, bool Primary);

    public static List<Monitor> Monitors()
    {
        var list = new List<Monitor>();
        MonitorEnumProc proc = (IntPtr monitor, IntPtr dc, ref RECT rect, IntPtr data) => { list.Add(Info(monitor)); return true; };
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, proc, IntPtr.Zero);
        GC.KeepAlive(proc);
        return list;
    }

    public static Monitor Primary => Info(MonitorFromPoint(default, MONITOR_DEFAULTTOPRIMARY));
    public static Monitor Of(Window window) => Info(MonitorFromWindow(window.Handle, MONITOR_DEFAULTTONEAREST));

    public static Monitor AtCursor()
    {
        GetCursorPos(out var p);
        return Info(MonitorFromPoint(p, MONITOR_DEFAULTTONEAREST));
    }

    public static Point Cursor
    {
        get
        {
            GetCursorPos(out var p);
            return new Point(p.X, p.Y);
        }
    }

    static Monitor Info(IntPtr monitor)
    {
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        GetMonitorInfoW(monitor, ref mi);
        return new Monitor(mi.rcMonitor.ToRectangle(), mi.rcWork.ToRectangle(), (mi.dwFlags & MONITORINFOF_PRIMARY) != 0);
    }
}

/// <summary>Brings posted work (awaits, the pipe client's events) to the UI thread through its hidden window.</summary>
sealed class UiContext(Window window) : SynchronizationContext
{
    readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _queue = new();

    public override void Post(SendOrPostCallback d, object? state)
    {
        _queue.Enqueue((d, state));
        PostMessageW(window.Handle, Ui.WM_RUN, IntPtr.Zero, IntPtr.Zero);
    }

    public override SynchronizationContext CreateCopy() => this;

    internal void Drain()
    {
        while (_queue.TryDequeue(out var work)) work.Callback(work.State);
    }
}

/// <summary>A timer on the UI thread, like Windows Forms' Timer.</summary>
sealed class UiTimer(int interval, Action tick) : IDisposable
{
    static int _ids;
    readonly IntPtr _id = ++_ids;
    public int Interval = interval;
    public bool Enabled { get; private set; }

    public void Start()
    {
        Ui.Hidden.StartTimer(_id, Interval, tick);
        Enabled = true;
    }

    public void Stop()
    {
        if (!Enabled) return;
        Ui.Hidden.StopTimer(_id);
        Enabled = false;
    }

    public void Dispose() => Stop();
}

/// <summary>Space around a node, at 96 DPI.</summary>
readonly record struct Pad(int Left, int Top, int Right, int Bottom)
{
    public Pad(int all) : this(all, all, all, all) { }
    public int H => Left + Right;
    public int V => Top + Bottom;
}

/// <summary>A font by face, size in points, and weight (400 regular, 600 semibold, 700 bold).</summary>
readonly record struct FontSpec(string Face, float Size, int Weight = 400);

/// <summary>Where a node sits across a column.</summary>
enum Align { Stretch, Left, Center, Right }

/// <summary>A piece of a window's layout: a control, a picture, or a column or row of them.</summary>
abstract class Node
{
    bool _visible = true;
    internal Window? Owner;
    public Pad Margin;
    public Align Align;
    /// <summary>In a row: takes the width the others leave.</summary>
    public bool Grow;

    public bool Visible
    {
        get => _visible;
        set
        {
            if (_visible == value) return;
            _visible = value;
            Owner?.RequestLayout();
        }
    }

    /// <summary>Its size in pixels, given the width there is.</summary>
    internal abstract Size Measure(Window w, int width);
    internal abstract void Arrange(Window w, Rectangle r, Color? back);
    /// <summary>Creates its child windows, in tab order after <paramref name="after"/>.</summary>
    internal virtual void Attach(Window w, ref IntPtr after) => Owner = w;
    internal virtual void Detach() { }
    /// <summary>It or its container is not shown.</summary>
    internal virtual void Hide() { }
}

abstract class Container : Node
{
    protected readonly List<Node> _items;
    protected Container(Node[] items) => _items = [.. items];
    public IReadOnlyList<Node> Items => _items;

    public void Add(params Node[] items)
    {
        _items.AddRange(items);
        Owner?.RequestLayout();
    }

    public void Clear()
    {
        foreach (var item in _items) item.Detach();
        _items.Clear();
        Owner?.RequestLayout();
    }

    internal override void Attach(Window w, ref IntPtr after)
    {
        Owner = w;
        foreach (var item in _items) item.Attach(w, ref after);
    }

    internal override void Detach()
    {
        foreach (var item in _items) item.Detach();
    }

    internal override void Hide()
    {
        foreach (var item in _items) item.Hide();
    }
}

/// <summary>Nodes one below the other.</summary>
sealed class Column(params Node[] items) : Container(items)
{
    public Pad Padding;
    /// <summary>The content's width at 96 DPI. 0: as wide as its widest item.</summary>
    public int Width;
    public int MinWidth, MinHeight;
    /// <summary>Painted behind it. Null: its container's.</summary>
    public Color? Back;

    internal override Size Measure(Window w, int width)
    {
        int inner = Width > 0 ? w.Scale(Width) : width - w.Scale(Padding.H), widest = 0, height = 0;
        foreach (var item in _items.Where(i => i.Visible))
        {
            var s = item.Measure(w, inner - w.Scale(item.Margin.H));
            widest = Math.Max(widest, s.Width + w.Scale(item.Margin.H));
            height += s.Height + w.Scale(item.Margin.V);
        }
        return new Size(Math.Max(w.Scale(MinWidth), (Width > 0 ? inner : widest) + w.Scale(Padding.H)),
            Math.Max(w.Scale(MinHeight), height + w.Scale(Padding.V)));
    }

    internal override void Arrange(Window w, Rectangle r, Color? back)
    {
        if (Back is { } b)
        {
            w.FillAt(r, b);
            back = b;
        }
        int left = r.X + w.Scale(Padding.Left), inner = r.Width - w.Scale(Padding.H), y = r.Y + w.Scale(Padding.Top);
        foreach (var item in _items)
        {
            if (!item.Visible)
            {
                item.Hide();
                continue;
            }
            int across = inner - w.Scale(item.Margin.H);
            var s = item.Measure(w, across);
            int width = item.Align == Align.Stretch ? across : Math.Min(s.Width, across);
            int x = left + w.Scale(item.Margin.Left) + item.Align switch
            {
                Align.Center => (across - width) / 2,
                Align.Right => across - width,
                _ => 0,
            };
            y += w.Scale(item.Margin.Top);
            item.Arrange(w, new Rectangle(x, y, width, s.Height), back);
            y += s.Height + w.Scale(item.Margin.Bottom);
        }
    }
}

/// <summary>Nodes side by side, centred on their line. With <see cref="Wrap"/>, onto more lines.</summary>
sealed class Row(params Node[] items) : Container(items)
{
    public bool Wrap;
    /// <summary>At 96 DPI. 0: the width it gets.</summary>
    public int MaxWidth;

    internal override Size Measure(Window w, int width) => Place(w, width, null);
    internal override void Arrange(Window w, Rectangle r, Color? back) => Place(w, r.Width, (r, back));

    Size Place(Window w, int width, (Rectangle Rect, Color? Back)? arrange)
    {
        if (MaxWidth > 0) width = Math.Min(width, w.Scale(MaxWidth));
        var shown = _items.Where(i => i.Visible).ToList();
        var sizes = new Size[shown.Count];
        int used = 0;
        for (int k = 0; k < shown.Count; k++)
        {
            if (shown[k].Grow) continue;
            sizes[k] = shown[k].Measure(w, width);
            used += sizes[k].Width + w.Scale(shown[k].Margin.H);
        }
        for (int k = 0; k < shown.Count; k++)
        {
            if (!shown[k].Grow) continue;
            int rest = Math.Max(0, width - used - w.Scale(shown[k].Margin.H));
            sizes[k] = new Size(rest, shown[k].Measure(w, rest).Height);
        }

        var x = new int[shown.Count];
        var line = new int[shown.Count];
        var heights = new List<int> { 0 };
        int cx = 0, widest = 0;
        for (int k = 0; k < shown.Count; k++)
        {
            int outer = sizes[k].Width + w.Scale(shown[k].Margin.H);
            if (Wrap && cx > 0 && cx + outer > width)
            {
                heights.Add(0);
                cx = 0;
            }
            (x[k], line[k]) = (cx, heights.Count - 1);
            cx += outer;
            widest = Math.Max(widest, cx);
            heights[^1] = Math.Max(heights[^1], sizes[k].Height + w.Scale(shown[k].Margin.V));
        }

        if (arrange is { } a)
        {
            var tops = new int[heights.Count];
            for (int i = 1; i < heights.Count; i++) tops[i] = tops[i - 1] + heights[i - 1];
            for (int k = 0; k < shown.Count; k++)
            {
                var m = shown[k].Margin;
                int free = heights[line[k]] - sizes[k].Height - w.Scale(m.V);
                shown[k].Arrange(w, new Rectangle(a.Rect.X + x[k] + w.Scale(m.Left), a.Rect.Y + tops[line[k]] + free / 2 + w.Scale(m.Top),
                    sizes[k].Width, sizes[k].Height), a.Back);
            }
            foreach (var hidden in _items.Where(i => !i.Visible)) hidden.Hide();
        }
        return new Size(widest, heights.Sum());
    }
}

/// <summary>Drawn by the window, under its controls: an icon, the moon, a line.</summary>
sealed class Picture(int width, int height, Action<IntPtr, Rectangle> paint) : Node
{
    internal override Size Measure(Window w, int available) => new(w.Scale(width), w.Scale(height));
    internal override void Arrange(Window w, Rectangle r, Color? back) => w.PaintAt(r, paint);
}

/// <summary>A child window: a label, a button, a box or a bar.</summary>
abstract class Ctl : Node
{
    string _text;
    bool _enabled = true;
    Color? _fore;
    string? _tip;
    public IntPtr Hwnd { get; private set; }
    public object? Tag;
    /// <summary>Null: the window's.</summary>
    public FontSpec? Font;
    /// <summary>Its own background, for text boxes on a dark card. Null: its container's.</summary>
    public Color? BackColor;
    internal Color? InheritedBack;
    internal Rectangle Bounds;
    public Action? Click;

    protected Ctl(string text = "") => _text = text;
    protected abstract string ClassName { get; }
    protected abstract uint Style { get; }

    public virtual string Text
    {
        get => _text;
        set
        {
            if (_text != value) SetText(value);
        }
    }

    /// <summary>Its window is closing: what it holds is kept for reading afterwards, and its handle forgotten.</summary>
    internal virtual void Release() => Hwnd = IntPtr.Zero;

    /// <summary>For <see cref="Release"/>: the text, without touching the closing control.</summary>
    protected void KeepText(string value) => _text = value;

    protected void SetText(string value)
    {
        _text = value;
        if (Hwnd != IntPtr.Zero) SetWindowTextW(Hwnd, value);
        Owner?.RequestLayout();
    }

    /// <summary>Null: the window's.</summary>
    public Color? Fore
    {
        get => _fore;
        set
        {
            _fore = value;
            Repaint();
        }
    }

    public bool Enabled
    {
        get => _enabled;
        set
        {
            _enabled = value;
            if (Hwnd != IntPtr.Zero) EnableWindow(Hwnd, value);
        }
    }

    /// <summary>Shown when the pointer rests on it.</summary>
    public string? Tip
    {
        get => _tip;
        set
        {
            _tip = value;
            if (Hwnd != IntPtr.Zero && value != null) Owner!.SetTip(this, value);
        }
    }

    public void Focus()
    {
        if (Hwnd == IntPtr.Zero) return;
        // A hidden window gives it the keyboard when it is shown (see WM_ACTIVATE).
        if (Owner is { } w && !IsWindowVisible(w.Handle)) w.FocusOnShow(Hwnd);
        else SetFocus(Hwnd);
    }

    protected void Repaint()
    {
        if (Hwnd != IntPtr.Zero) InvalidateRect(Hwnd, IntPtr.Zero, true);
    }

    internal virtual void OnCommand(int code)
    {
        if (code == BN_CLICKED) Click?.Invoke();
    }

    protected virtual void Created() { }

    internal override void Attach(Window w, ref IntPtr after)
    {
        Owner = w;
        if (Hwnd == IntPtr.Zero)
        {
            Hwnd = w.AddControl(this, ClassName, _text, Style);
            if (!_enabled) EnableWindow(Hwnd, false);
            if (_tip != null) w.SetTip(this, _tip);
            Created();
            SetWindowPos(Hwnd, after == IntPtr.Zero ? HWND_TOP : after, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
        after = Hwnd;
    }

    internal override void Detach()
    {
        if (Hwnd != IntPtr.Zero) Owner?.RemoveControl(Hwnd);
        Hwnd = IntPtr.Zero;
    }

    internal override void Hide()
    {
        if (Hwnd == IntPtr.Zero || !IsWindowVisible(Hwnd)) return;
        ShowWindow(Hwnd, SW_HIDE);
        Owner?.HideTip(); // else a hidden button's tooltip stays over what replaced it
    }

    internal override void Arrange(Window w, Rectangle r, Color? back)
    {
        (Bounds, InheritedBack) = (r, back);
        SetWindowPos(Hwnd, IntPtr.Zero, r.X, r.Y, r.Width, r.Height, SWP_NOZORDER | SWP_NOACTIVATE);
        if (!IsWindowVisible(Hwnd)) ShowWindow(Hwnd, SW_SHOWNA);
    }

    protected Size TextSize(Window w, int width, bool wrap) => w.TextSize(_text, w.FontFor(this), width, wrap);
}

/// <summary>Text, wrapped to the width it gets. '&amp;' shows as written.</summary>
sealed class Label(string text = "") : Ctl(text)
{
    /// <summary>At 96 DPI. 0: the width it gets.</summary>
    public int MaxWidth;
    public bool Center;
    /// <summary>SS_ENDELLIPSIS or SS_PATHELLIPSIS: one line, shortened to fit.</summary>
    public uint Ellipsis;

    protected override string ClassName => "STATIC";
    protected override uint Style => SS_NOPREFIX | SS_NOTIFY | (Center ? SS_CENTER : SS_LEFT) | Ellipsis;

    internal override Size Measure(Window w, int width)
    {
        if (MaxWidth > 0) width = Math.Min(width, w.Scale(MaxWidth));
        var s = TextSize(w, width, wrap: Ellipsis == 0);
        return new Size(Math.Min(s.Width, width), s.Height);
    }
}

/// <summary>A Windows push button.</summary>
class Button : Ctl
{
    bool _default;
    public Pad Padding = new(10, 2, 10, 2);
    /// <summary>At 96 DPI.</summary>
    public Size MinSize;

    public Button(string text = "", Action? click = null) : base(text) => Click = click;
    protected override string ClassName => "BUTTON";
    protected override uint Style => WS_TABSTOP | (_default ? BS_DEFPUSHBUTTON : BS_PUSHBUTTON);

    /// <summary>Drawn as the one Enter presses. The window's <see cref="Window.Accept"/> does the pressing.</summary>
    public bool Default
    {
        get => _default;
        set
        {
            _default = value;
            if (Hwnd != IntPtr.Zero) SendMessageW(Hwnd, BM_SETSTYLE, (IntPtr)(value ? BS_DEFPUSHBUTTON : BS_PUSHBUTTON), 1);
        }
    }

    internal override Size Measure(Window w, int width)
    {
        var s = TextSize(w, 100_000, wrap: false);
        return new Size(Math.Max(w.Scale(MinSize.Width), s.Width + w.Scale(Padding.H + 12)),
            Math.Max(w.Scale(MinSize.Height), s.Height + w.Scale(Padding.V + 8)));
    }
}

/// <summary>A flat button in KidsCtrl's colors, for the dark cards and the downtime screen.</summary>
sealed class FlatButton(string text = "", Action? click = null) : Button(text, click)
{
    Color _fill;
    public Color? Border;
    protected override uint Style => WS_TABSTOP | BS_OWNERDRAW;

    public Color Fill
    {
        get => _fill;
        set
        {
            _fill = value;
            Repaint();
        }
    }

    internal void Draw(Window w, DRAWITEMSTRUCT d)
    {
        bool down = (d.itemState & ODS_SELECTED) != 0, off = (d.itemState & ODS_DISABLED) != 0;
        var fill = down ? Blend(_fill, Color.Black, 0.2f) : _fill;
        var fore = Fore ?? w.Fore;
        var r = d.rcItem;
        FillRect(d.hDC, ref r, w.Brush(fill));
        if (Border is { } b) FrameRect(d.hDC, ref r, w.Brush(b));
        SetBkMode(d.hDC, TRANSPARENT);
        SetTextColor(d.hDC, ColorRef(off ? Blend(fore, fill, 0.55f) : fore));
        var old = SelectObject(d.hDC, w.FontFor(this));
        DrawTextW(d.hDC, Text, -1, ref r, DT_CENTER | DT_VCENTER | DT_SINGLELINE | DT_NOPREFIX);
        SelectObject(d.hDC, old);
        if ((d.itemState & (ODS_FOCUS | ODS_NOFOCUSRECT)) == ODS_FOCUS)
        {
            var f = new RECT { Left = r.Left + 3, Top = r.Top + 3, Right = r.Right - 3, Bottom = r.Bottom - 3 };
            DrawFocusRect(d.hDC, ref f);
        }
    }

    static Color Blend(Color a, Color b, float t) =>
        Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
}

/// <summary>A check box, or with <see cref="Radio"/> a radio button. <see cref="Group"/> starts a new radio group.</summary>
sealed class Check(string text, bool isChecked = false) : Ctl(text)
{
    bool _checked = isChecked;
    public bool Radio, Group;

    protected override string ClassName => "BUTTON";
    protected override uint Style => WS_TABSTOP | BS_MULTILINE | (Radio ? BS_AUTORADIOBUTTON : BS_AUTOCHECKBOX) | (Group ? WS_GROUP : 0);

    public bool Checked
    {
        get => Hwnd != IntPtr.Zero ? SendMessageW(Hwnd, BM_GETCHECK, IntPtr.Zero, IntPtr.Zero) == 1 : _checked;
        set
        {
            _checked = value;
            if (Hwnd != IntPtr.Zero) SendMessageW(Hwnd, BM_SETCHECK, value ? 1 : 0, IntPtr.Zero);
        }
    }

    protected override void Created() => SendMessageW(Hwnd, BM_SETCHECK, _checked ? 1 : 0, IntPtr.Zero);

    internal override void Release()
    {
        _checked = Checked;
        base.Release();
    }

    internal override Size Measure(Window w, int width)
    {
        int box = GetSystemMetricsForDpi(SM_CXMENUCHECK, (uint)w.Dpi) + w.Scale(6);
        var s = TextSize(w, Math.Max(1, width - box), wrap: true);
        return new Size(s.Width + box + w.Scale(2), Math.Max(s.Height, box) + w.Scale(2));
    }
}

/// <summary>A text box.</summary>
class Edit : Ctl
{
    public bool Password, Upper, Multiline, ReadOnly, Number;
    /// <summary>At 96 DPI. Width 0: the width it gets. Height only for <see cref="Multiline"/>.</summary>
    public int Width, Height;
    /// <summary>Grey text while it is empty.</summary>
    public string? Cue;
    public int MaxLength;
    /// <summary>It got the keyboard.</summary>
    public Action? Focused;

    protected override string ClassName => "EDIT";
    protected override uint Style => WS_TABSTOP | WS_BORDER | (Multiline ? ES_MULTILINE | ES_AUTOVSCROLL | WS_VSCROLL : ES_AUTOHSCROLL)
        | (Password ? ES_PASSWORD : 0) | (Upper ? ES_UPPERCASE : 0) | (ReadOnly ? ES_READONLY : 0) | (Number ? ES_NUMBER : 0);

    /// <summary>What is typed in it.</summary>
    public override string Text
    {
        get
        {
            if (Hwnd == IntPtr.Zero) return base.Text;
            var buffer = new char[GetWindowTextLengthW(Hwnd) + 1];
            return new string(buffer, 0, GetWindowTextW(Hwnd, buffer, buffer.Length));
        }
        set => SetText(value);
    }

    public void SelectNone() => SendMessageW(Hwnd, EM_SETSEL, IntPtr.Zero, IntPtr.Zero);

    internal override void Release()
    {
        KeepText(Text);
        base.Release();
    }

    protected override void Created()
    {
        if (Cue != null) SendMessageW(Hwnd, EM_SETCUEBANNER, IntPtr.Zero, Cue);
        if (MaxLength > 0) SendMessageW(Hwnd, EM_LIMITTEXT, MaxLength, IntPtr.Zero);
    }

    internal override void OnCommand(int code)
    {
        if (code == EN_SETFOCUS) Focused?.Invoke();
    }

    internal override Size Measure(Window w, int width) =>
        new(Width > 0 ? w.Scale(Width) : width, Multiline ? w.Scale(Height) : w.TextSize("Ag", w.FontFor(this), 1000, false).Height + w.Scale(8));
}

/// <summary>A number box with up and down arrows.</summary>
sealed class NumberBox : Edit
{
    readonly int _min, _max;
    IntPtr _spin;

    public NumberBox(int min, int max, int value)
    {
        (_min, _max) = (min, max);
        Text = value.ToString(CultureInfo.InvariantCulture);
        Number = true;
        Width = 80;
    }

    /// <summary>What is typed, kept within its range.</summary>
    public int Value => int.TryParse(Text, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? Math.Clamp(v, _min, _max) : _min;

    protected override void Created()
    {
        base.Created();
        _spin = CreateWindowExW(0, "msctls_updown32", null, WS_CHILD | UDS_SETBUDDYINT | UDS_ALIGNRIGHT | UDS_ARROWKEYS | UDS_NOTHOUSANDS | UDS_HOTTRACK,
            0, 0, 0, 0, Owner!.Handle, IntPtr.Zero, GetModuleHandleW(null), IntPtr.Zero);
        SendMessageW(_spin, UDM_SETRANGE32, _min, _max);
        SendMessageW(_spin, UDM_SETBUDDY, Hwnd, IntPtr.Zero);
        SendMessageW(_spin, UDM_SETPOS32, IntPtr.Zero, Value);
    }

    internal override void Arrange(Window w, Rectangle r, Color? back)
    {
        base.Arrange(w, r, back);
        SendMessageW(_spin, UDM_SETBUDDY, Hwnd, IntPtr.Zero); // moves the arrows into the box again
        ShowWindow(_spin, SW_SHOWNA);
    }

    internal override void Hide()
    {
        base.Hide();
        if (_spin != IntPtr.Zero) ShowWindow(_spin, SW_HIDE);
    }

    internal override void Release()
    {
        _spin = IntPtr.Zero;
        base.Release();
    }

    internal override void Detach()
    {
        if (_spin != IntPtr.Zero) DestroyWindow(_spin);
        _spin = IntPtr.Zero;
        base.Detach();
    }
}

/// <summary>A progress bar that runs without an end ("marquee"), at 96 DPI.</summary>
sealed class Progress(int width, int height) : Ctl
{
    protected override string ClassName => "msctls_progress32";
    protected override uint Style => PBS_MARQUEE;
    protected override void Created() => SendMessageW(Hwnd, PBM_SETMARQUEE, 1, 30);
    internal override Size Measure(Window w, int available) => new(Math.Min(w.Scale(width), available), w.Scale(height));
}

/// <summary>
/// A top-level window whose controls are laid out by <see cref="Root"/>. A subclass builds its nodes, then calls
/// <see cref="Create"/>. Changes to text and visibility lay it out again, once, after the current message.
/// </summary>
class Window
{
    static readonly Dictionary<IntPtr, Window> Live = new();
    static readonly WndProc Proc = Route; // kept alive: Windows calls it for the life of the process
    static bool _registered;
    static Window? _creating;
    const string ClassName = "KidsCtrl.Window";

    readonly Dictionary<IntPtr, Ctl> _controls = new();
    readonly Dictionary<FontSpec, IntPtr> _fonts = new();
    readonly Dictionary<uint, IntPtr> _brushes = new();
    readonly Dictionary<IntPtr, Action> _timers = new();
    readonly HashSet<IntPtr> _tipped = new();
    readonly List<(Rectangle Rect, Color Color)> _fills = new();
    readonly List<(Rectangle Rect, Action<IntPtr, Rectangle> Paint)> _pictures = new();
    uint _style, _exStyle;
    IntPtr _tips, _lastFocus;
    int _nextId = 100;
    bool _layoutPosted, _forceClose;
    Size _size;

    public IntPtr Handle { get; private set; }
    public bool IsDisposed { get; private set; }
    public int Dpi { get; private set; } = 96;
    public Column Root { get; } = new();
    public Color Back = SysColor(COLOR_BTNFACE);
    public Color Fore = SysColor(COLOR_WINDOWTEXT);
    public FontSpec Font = new("Segoe UI", 9f);
    /// <summary>The window takes its content's size. Otherwise <see cref="Place"/> puts the content in it.</summary>
    public bool AutoSize = true;
    /// <summary>Enter in a text box, and Esc.</summary>
    public Action? Accept, Cancel;
    /// <summary>After it closed.</summary>
    public event Action? Closed;
    public event Action? SizeChanged;

    public static bool IsOurs(IntPtr hwnd) => Live.ContainsKey(hwnd);

    public static Color SysColor(int index)
    {
        var c = GetSysColor(index);
        return Color.FromArgb((int)(c & 0xFF), (int)(c >> 8 & 0xFF), (int)(c >> 16 & 0xFF));
    }

    /// <summary>96-DPI pixels to this window's.</summary>
    public int Scale(int value) => (int)Math.Round(value * Dpi / 96.0);

    /// <summary>Creates it hidden, with its controls, and lays them out.</summary>
    protected void Create(string title, uint style, uint exStyle, IntPtr owner, Point at, Size size = default)
    {
        if (!_registered)
        {
            var wc = new WNDCLASSEX
            {
                cbSize = Marshal.SizeOf<WNDCLASSEX>(), lpfnWndProc = Marshal.GetFunctionPointerForDelegate(Proc),
                hInstance = GetModuleHandleW(null), hCursor = LoadCursorW(IntPtr.Zero, IDC_ARROW), lpszClassName = ClassName,
            };
            if (RegisterClassExW(ref wc) == 0) throw new Win32Exception();
            _registered = true;
        }
        (_style, _exStyle) = (style | WS_CLIPCHILDREN, exStyle);
        _creating = this;
        try
        {
            if (CreateWindowExW(_exStyle, ClassName, title, _style, at.X, at.Y, Math.Max(1, size.Width), Math.Max(1, size.Height), owner,
                    IntPtr.Zero, GetModuleHandleW(null), IntPtr.Zero) == IntPtr.Zero)
                throw new Win32Exception();
        }
        finally { _creating = null; }
        Dpi = (int)GetDpiForWindow(Handle);
        Layout();
    }

    static IntPtr Route(IntPtr hwnd, uint msg, IntPtr w, IntPtr l)
    {
        try
        {
            if (!Live.TryGetValue(hwnd, out var window))
            {
                if (_creating is null) return DefWindowProcW(hwnd, msg, w, l);
                window = _creating;
                window.Handle = hwnd;
                Live[hwnd] = window;
            }
            return window.WndProc(msg, w, l);
        }
        catch (Exception ex)
        {
            Ui.Fail(ex);
            return IntPtr.Zero;
        }
    }

    protected virtual IntPtr WndProc(uint msg, IntPtr w, IntPtr l)
    {
        switch (msg)
        {
            case WM_ERASEBKGND:
                GetClientRect(Handle, out var client);
                PaintBackground(w, client);
                foreach (var (rect, color) in _fills)
                {
                    var r = RECT.From(rect);
                    FillRect(w, ref r, Brush(color));
                }
                return 1;
            case WM_PAINT:
                var dc = BeginPaint(Handle, out var ps);
                foreach (var (rect, paint) in _pictures) paint(dc, rect);
                EndPaint(Handle, ref ps);
                return 0;
            case WM_CTLCOLORSTATIC or WM_CTLCOLOREDIT or WM_CTLCOLORBTN when _controls.TryGetValue(l, out var c):
                if (msg == WM_CTLCOLOREDIT && c.BackColor is null) break; // a text box on a light window: Windows' colors
                var back = c.BackColor ?? c.InheritedBack ?? BackAt(c.Bounds.Y + c.Bounds.Height / 2);
                SetTextColor(w, ColorRef(c.Fore ?? Fore));
                SetBkColor(w, ColorRef(back));
                return Brush(back);
            case WM_COMMAND:
                if (l != IntPtr.Zero && _controls.TryGetValue(l, out var source))
                {
                    source.OnCommand(HiWord(w));
                    return 0;
                }
                if (LoWord(w) == IDOK) Accept?.Invoke();
                else if (LoWord(w) == IDCANCEL) Cancel?.Invoke();
                return 0;
            case WM_DRAWITEM:
                var item = Marshal.PtrToStructure<DRAWITEMSTRUCT>(l);
                if (!_controls.TryGetValue(item.hwndItem, out var drawn) || drawn is not FlatButton flat) break;
                flat.Draw(this, item);
                return 1;
            case WM_SETCURSOR when _controls.TryGetValue(w, out var under) && under is FlatButton { Enabled: true }:
                SetCursor(LoadCursorW(IntPtr.Zero, IDC_HAND));
                return 1;
            case WM_TIMER when _timers.TryGetValue(w, out var tick):
                tick();
                return 0;
            case WM_ACTIVATE:
                // Windows gives the keyboard back to the control that had it only in dialogs.
                if (LoWord(w) == WA_INACTIVE) _lastFocus = GetFocus();
                else if (_lastFocus != IntPtr.Zero && IsChild(Handle, _lastFocus))
                {
                    SetFocus(_lastFocus);
                    return 0;
                }
                break;
            case WM_CLOSE:
                if (_forceClose || CanClose()) DestroyWindow(Handle);
                return 0;
            case WM_DESTROY:
                // Before the controls go, so that a closed dialog's text boxes and check boxes can still be read.
                foreach (var ctl in _controls.Values) ctl.Release();
                break;
            case WM_NCDESTROY:
                var handle = Handle;
                Live.Remove(handle);
                foreach (var font in _fonts.Values) DeleteObject(font);
                foreach (var brush in _brushes.Values) DeleteObject(brush);
                _fonts.Clear();
                _brushes.Clear();
                _controls.Clear();
                _timers.Clear();
                Handle = IntPtr.Zero;
                IsDisposed = true;
                Closed?.Invoke();
                return DefWindowProcW(handle, msg, w, l);
            case WM_DPICHANGED:
                Dpi = LoWord(w);
                var old = _fonts.Values.ToList();
                _fonts.Clear();
                foreach (var ctl in _controls.Values) SendMessageW(ctl.Hwnd, WM_SETFONT, FontFor(ctl), 1);
                foreach (var font in old) DeleteObject(font);
                if (AutoSize)
                {
                    var suggested = Marshal.PtrToStructure<RECT>(l);
                    SetWindowPos(Handle, IntPtr.Zero, suggested.Left, suggested.Top, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                }
                Layout();
                return 0;
            case Ui.WM_LAYOUT:
                _layoutPosted = false;
                Layout();
                return 0;
        }
        return DefWindowProcW(Handle, msg, w, l);
    }

    /// <summary>Sizes the window to its content (with <see cref="AutoSize"/>) and places every control.</summary>
    public void Layout()
    {
        if (Handle == IntPtr.Zero) return;
        var after = IntPtr.Zero;
        Root.Attach(this, ref after);
        _fills.Clear();
        _pictures.Clear();
        GetClientRect(Handle, out var client);
        var size = Root.Measure(this, AutoSize ? Scale(10_000) : client.Width);
        if (AutoSize && (size.Width != client.Width || size.Height != client.Height))
        {
            var r = new RECT { Right = size.Width, Bottom = size.Height };
            AdjustWindowRectExForDpi(ref r, _style, false, _exStyle, (uint)Dpi);
            SetWindowPos(Handle, IntPtr.Zero, 0, 0, r.Width, r.Height, SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
        }
        Root.Arrange(this, new Rectangle(AutoSize ? Point.Empty : Place(size, new Size(client.Width, client.Height)), size), null);
        RedrawWindow(Handle, IntPtr.Zero, IntPtr.Zero, RDW_INVALIDATE | RDW_ERASE | RDW_ALLCHILDREN);
        GetWindowRect(Handle, out var now);
        if (now.Width == _size.Width && now.Height == _size.Height) return;
        _size = new Size(now.Width, now.Height);
        Sized();
        SizeChanged?.Invoke();
    }

    public void RequestLayout()
    {
        if (_layoutPosted || Handle == IntPtr.Zero) return;
        _layoutPosted = true;
        PostMessageW(Handle, Ui.WM_LAYOUT, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>Where the content goes in a window that does not take its size.</summary>
    protected virtual Point Place(Size content, Size client) => Point.Empty;
    protected virtual bool CanClose() => true;
    /// <summary>After its size changed.</summary>
    protected virtual void Sized() { }
    protected virtual void PaintBackground(IntPtr dc, RECT client) => FillRect(dc, ref client, Brush(Back));
    /// <summary>The background behind a control at <paramref name="y"/> that is not on a coloured column.</summary>
    protected virtual Color BackAt(int y) => Back;

    public void Show(bool activate = true)
    {
        if (Handle == IntPtr.Zero) return;
        ShowWindow(Handle, activate ? SW_SHOW : SW_SHOWNOACTIVATE);
        if (activate) SetForegroundWindow(Handle);
    }

    /// <summary>Asks it to close: <see cref="CanClose"/> can say no.</summary>
    public void Close()
    {
        if (Handle != IntPtr.Zero) SendMessageW(Handle, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
    }

    public void ForceClose()
    {
        _forceClose = true;
        Close();
    }

    public void Activate() => SetForegroundWindow(Handle);

    /// <summary>To the top of the always-on-top windows, without taking the keyboard.</summary>
    public void Raise() => SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);

    public void MoveTo(int x, int y) => SetWindowPos(Handle, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);

    public Rectangle Bounds
    {
        get
        {
            GetWindowRect(Handle, out var r);
            return r.ToRectangle();
        }
    }

    public bool ContainsFocus
    {
        get
        {
            var focus = GetFocus();
            return focus != IntPtr.Zero && (focus == Handle || IsChild(Handle, focus));
        }
    }

    public void Invalidate()
    {
        if (Handle != IntPtr.Zero) InvalidateRect(Handle, IntPtr.Zero, true);
    }

    public void SetIcon(IntPtr big, IntPtr small)
    {
        SendMessageW(Handle, WM_SETICON, ICON_BIG, big);
        SendMessageW(Handle, WM_SETICON, ICON_SMALL, small);
    }

    internal void FocusOnShow(IntPtr control) => _lastFocus = control;

    internal void StartTimer(IntPtr id, int ms, Action tick)
    {
        _timers[id] = tick;
        SetTimer(Handle, id, (uint)ms, IntPtr.Zero);
    }

    internal void StopTimer(IntPtr id)
    {
        if (_timers.Remove(id) && Handle != IntPtr.Zero) KillTimer(Handle, id);
    }

    internal IntPtr AddControl(Ctl c, string className, string text, uint style)
    {
        var hwnd = CreateWindowExW(0, className, text, WS_CHILD | style, 0, 0, 0, 0, Handle, _nextId++, GetModuleHandleW(null), IntPtr.Zero);
        if (hwnd == IntPtr.Zero) throw new Win32Exception();
        _controls[hwnd] = c;
        SendMessageW(hwnd, WM_SETFONT, FontFor(c), IntPtr.Zero);
        return hwnd;
    }

    internal void RemoveControl(IntPtr hwnd)
    {
        _controls.Remove(hwnd);
        _tipped.Remove(hwnd);
        DestroyWindow(hwnd);
    }

    internal void SetTip(Ctl c, string text)
    {
        if (_tips == IntPtr.Zero)
        {
            _tips = CreateWindowExW(WS_EX_TOPMOST, "tooltips_class32", null, WS_POPUP | TTS_ALWAYSTIP | TTS_NOPREFIX, 0, 0, 0, 0, Handle,
                IntPtr.Zero, GetModuleHandleW(null), IntPtr.Zero);
            SendMessageW(_tips, TTM_SETMAXTIPWIDTH, IntPtr.Zero, Scale(500));
        }
        var tool = new TOOLINFO { cbSize = Marshal.SizeOf<TOOLINFO>(), uFlags = TTF_IDISHWND | TTF_SUBCLASS, hwnd = Handle, uId = c.Hwnd, lpszText = text };
        SendMessageW(_tips, _tipped.Add(c.Hwnd) ? TTM_ADDTOOLW : TTM_UPDATETIPTEXTW, IntPtr.Zero, ref tool);
    }

    internal void HideTip()
    {
        if (_tips != IntPtr.Zero) SendMessageW(_tips, TTM_POP, IntPtr.Zero, IntPtr.Zero);
    }

    internal void FillAt(Rectangle r, Color color) => _fills.Add((r, color));
    internal void PaintAt(Rectangle r, Action<IntPtr, Rectangle> paint) => _pictures.Add((r, paint));

    internal IntPtr FontFor(Ctl c) => GetFont(c.Font ?? Font);

    internal IntPtr GetFont(FontSpec f)
    {
        if (!_fonts.TryGetValue(f, out var font))
            _fonts[f] = font = CreateFontW(-(int)Math.Round(f.Size * Dpi / 72f), 0, 0, 0, f.Weight, 0, 0, 0, 1, 0, 0, 5, 0, f.Face);
        return font;
    }

    internal IntPtr Brush(Color color)
    {
        var key = ColorRef(color);
        if (!_brushes.TryGetValue(key, out var brush)) _brushes[key] = brush = CreateSolidBrush(key);
        return brush;
    }

    internal Size TextSize(string text, IntPtr font, int width, bool wrap)
    {
        var dc = GetDC(Handle);
        var old = SelectObject(dc, font);
        var r = new RECT { Right = Math.Max(1, width) };
        DrawTextW(dc, text.Length == 0 ? " " : text, -1, ref r, DT_CALCRECT | DT_NOPREFIX | DT_EXPANDTABS | (wrap ? DT_WORDBREAK : DT_SINGLELINE));
        SelectObject(dc, old);
        ReleaseDC(Handle, dc);
        return new Size(r.Width, r.Height);
    }

    /// <summary>An icon handle drawn at <paramref name="r"/>.</summary>
    public static void DrawIcon(IntPtr dc, IntPtr icon, Rectangle r) => DrawIconEx(dc, r.X, r.Y, icon, r.Width, r.Height, 0, IntPtr.Zero, DI_NORMAL);
}

/// <summary>The UI thread's invisible top-level window (see <see cref="Ui.Hidden"/>).</summary>
sealed class HiddenWindow : Window
{
    public readonly UiContext Context;
    /// <summary>Other messages, for whoever uses this window (the tray icon). Null: not handled.</summary>
    public Func<uint, IntPtr, IntPtr, IntPtr?>? Message;

    public HiddenWindow()
    {
        Context = new UiContext(this);
        // Top-level, not message-only, so that it hears Explorer's TaskbarCreated broadcast.
        Create("KidsCtrl", WS_POPUP, WS_EX_TOOLWINDOW, IntPtr.Zero, Point.Empty);
    }

    protected override IntPtr WndProc(uint msg, IntPtr w, IntPtr l)
    {
        if (msg == Ui.WM_RUN)
        {
            Context.Drain();
            return IntPtr.Zero;
        }
        return Message?.Invoke(msg, w, l) ?? base.WndProc(msg, w, l);
    }
}
