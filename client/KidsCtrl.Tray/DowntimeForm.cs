using System.Globalization;
using KidsCtrl.Shared;
using static KidsCtrl.Tray.Win32;

namespace KidsCtrl.Tray;

/// <summary>
/// One monitor of the downtime screen, for scheduled downtime and a parent's lock alike. The primary monitor's says why
/// and until when, and offers "Unlock with password", "Ask to unlock", Sleep and Shut down. The others show the night sky
/// and one line. Times are the schedule's clock, not Windows' time zone. Only the service closes it, not Alt+F4.
/// </summary>
sealed class DowntimeForm : Window
{
    const int ContentWidth = 600; // at 96 DPI
    static readonly Color SkyTop = Color.FromArgb(15, 23, 42);
    static readonly Color SkyBottom = Color.FromArgb(30, 41, 59);
    static readonly Color TextColor = Color.FromArgb(241, 245, 249);
    static readonly Color MutedColor = Color.FromArgb(148, 163, 184);
    static readonly Color FieldBack = Color.FromArgb(30, 41, 59);
    static readonly Color PanelBack = Color.FromArgb(24, 33, 51);
    /// <summary>After a "no", the child may ask again after this long.</summary>
    static readonly TimeSpan AskAgainAfter = TimeSpan.FromMinutes(2);

    readonly bool _isMain;
    readonly TrayPipeClient? _client;
    readonly Label _title = Line(TextColor, 26f, 700), _when = Line(TextColor, 14f), _info = Line(MutedColor, 10.5f),
        _buttonsNote = Line(MutedColor, 10f), _footer = Line(MutedColor, 9.5f);
    readonly FlatButton _pwButton = BigButton("Unlock with password"), _askButton = BigButton("Ask to unlock"),
        _sleepButton = SmallButton("Sleep"), _offButton = SmallButton("Shut down");
    readonly Column _pwPanel, _askPanel, _offPanel;
    readonly Edit _password = Field(password: true), _note = Field(password: false);
    readonly Choices _pwFor, _askFor;
    readonly FlatButton _pwGo = Go("Unlock"), _askGo = Go("Send request"), _offGo = Go("Shut down");
    readonly Label _pwMsg = Message(), _askStatus = Line(TextColor, 11.5f), _powerMsg = Line(BlockCard.Bad, 10.5f);
    bool _allowClose;
    int _height = 1;
    DowntimeNotice? _notice;
    DateTimeOffset? _deniedSeen;
    string? _deniedRequest;

    public DowntimeForm(Rectangle bounds, bool main, TrayPipeClient client)
    {
        _isMain = main;
        _client = main ? client : null;
        AutoSize = false;
        Back = SkyTop;
        Fore = TextColor;
        Font = new FontSpec("Segoe UI", 11f);

        _title.Text = "PC Locked - Currently in KidsCtrl downtime.";
        Root.Width = ContentWidth;
        Root.Add(new Picture(76, 76, PaintMoon) { Align = Align.Center, Margin = new Pad(0, 0, 0, 12) }, _title, _when, _info);

        if (main)
        {
            Root.Add(new Row(_pwButton, _askButton) { Align = Align.Center, Margin = new Pad(0, 22, 0, 4) }, _buttonsNote);

            // Sleep and Shut down, so that the PC need not stay on while it is locked.
            _sleepButton.Visible = Power.CanSleep();
            _sleepButton.Click = DoSleep;
            Root.Add(new Row(_sleepButton, _offButton) { Align = Align.Center, Margin = new Pad(0, 10, 0, 0) });

            // Unlock with password: a parent types it here.
            _pwFor = new Choices([(15, "15 min"), (30, "30 min"), (60, "1 hour"), (120, "2 hours")], 60);
            _pwPanel = Panel("Parent password", _password, Caption("For how long?"), _pwFor.Row, _pwGo, _pwMsg);
            _pwGo.Click = Unlock;
            // Enter in the password box unlocks.
            Accept = () => { if (GetFocus() == _password.Hwnd) Unlock(); };

            // Ask to unlock: goes to the parents' page.
            _askFor = new Choices([(15, "15 min"), (30, "30 min"), (60, "1 hour"), (120, "2 hours"), (0, "Not sure")], 30);
            _note.Cue = "Why do you need it? (optional)";
            _note.MaxLength = 300;
            _askPanel = Panel("Ask your parents", Caption("How long do you need?"), _askFor.Row, Caption("Why do you need it? (optional)"), _note, _askGo);
            _askGo.Click = Ask;
            _askStatus.Visible = false;

            // Shut down asks once, because the programs open on the child's desktop close.
            var offText = new Label("Open programs will be closed, unsaved work will be lost!")
                { Fore = MutedColor, Font = new FontSpec("Segoe UI", 10.5f), MaxWidth = 400, Align = Align.Left, Margin = new Pad(0, 4, 0, 4) };
            _offPanel = Panel("Shut down this PC?", offText, _offGo);
            _offGo.Click = DoShutDown;
            _powerMsg.Visible = false;

            _pwPanel.Visible = _askPanel.Visible = _offPanel.Visible = false;
            _pwButton.Click = () => Open(_pwPanel);
            _askButton.Click = () => Open(_askPanel);
            _offButton.Click = () => Open(_offPanel);
            _footer.Margin = new Pad(0, 30, 0, 4);
            _footer.Text = "Use Ctrl+Alt+Del to switch accounts.";
            Root.Add(_pwPanel, _askPanel, _offPanel, _askStatus, _powerMsg, _footer);
        }
        else
        {
            _pwFor = _askFor = new Choices([], null);
            _pwPanel = _askPanel = _offPanel = new Column();
        }
        Create("KidsCtrl downtime", WS_POPUP, WS_EX_TOPMOST | WS_EX_TOOLWINDOW, Ui.Hidden.Handle, bounds.Location, bounds.Size);
    }

    /// <summary>The content in the middle of the screen.</summary>
    protected override Point Place(Size content, Size client) =>
        new(Math.Max(0, (client.Width - content.Width) / 2), Math.Max(0, (client.Height - content.Height) / 2));

    protected override void Sized() => _height = Math.Max(1, Bounds.Height);

    public void AllowClose()
    {
        _allowClose = true;
        ForceClose();
    }

    /// <summary>Alt+F4 and similar: the screen closes only when downtime is over.</summary>
    protected override bool CanClose() => _allowClose;

    protected override void PaintBackground(IntPtr dc, RECT client)
    {
        TRIVERTEX Corner(int x, int y, Color c) => new() { x = x, y = y, Red = (ushort)(c.R << 8), Green = (ushort)(c.G << 8), Blue = (ushort)(c.B << 8) };
        GradientFill(dc, [Corner(0, 0, SkyTop), Corner(client.Right, client.Bottom, SkyBottom)], 2, [new GRADIENT_RECT { UpperLeft = 0, LowerRight = 1 }], 1,
            GRADIENT_FILL_RECT_V);
    }

    /// <summary>The sky's colour at that height, behind the text.</summary>
    protected override Color BackAt(int y)
    {
        double t = Math.Clamp(y / (double)_height, 0, 1);
        return Color.FromArgb((int)(SkyTop.R + (SkyBottom.R - SkyTop.R) * t), (int)(SkyTop.G + (SkyBottom.G - SkyTop.G) * t),
            (int)(SkyTop.B + (SkyBottom.B - SkyTop.B) * t));
    }

    /// <summary>A crescent, drawn four times bigger and shrunk with smoothing, for soft edges.</summary>
    void PaintMoon(IntPtr dc, Rectangle r)
    {
        const int k = 4;
        int w = r.Width * k, h = r.Height * k, inset = 2 * k;
        var mem = CreateCompatibleDC(dc);
        var bitmap = CreateCompatibleBitmap(dc, w, h);
        var old = SelectObject(mem, bitmap);
        var all = new RECT { Right = w, Bottom = h };
        FillRect(mem, ref all, Brush(BackAt(r.Y + r.Height / 2)));
        int ew = w - 2 * inset, eh = h - 2 * inset, bx = inset + (int)(ew * 0.32), by = inset - (int)(eh * 0.12);
        var moon = CreateEllipticRgn(inset, inset, inset + ew, inset + eh);
        var bite = CreateEllipticRgn(bx, by, bx + ew, by + eh);
        CombineRgn(moon, moon, bite, RGN_DIFF);
        FillRgn(mem, moon, Brush(Color.FromArgb(253, 230, 138)));
        SetStretchBltMode(dc, HALFTONE);
        SetBrushOrgEx(dc, 0, 0, IntPtr.Zero);
        StretchBlt(dc, r.X, r.Y, r.Width, r.Height, mem, 0, 0, w, h, SRCCOPY);
        DeleteObject(moon);
        DeleteObject(bite);
        SelectObject(mem, old);
        DeleteObject(bitmap);
        DeleteDC(mem);
    }

    // ------------------------------------------------------------------ what it shows

    /// <summary>When downtime ends, whether the password and asking work, and the ask's state.</summary>
    public void ShowNotice(DowntimeNotice notice)
    {
        _notice = notice;
        _title.Text = notice.State.Locked ? "PC Locked - Locked by a parent." : "PC Locked - Currently in KidsCtrl downtime.";
        if (!_isMain) return;
        _pwButton.Enabled = notice.PasswordSet;
        _askButton.Enabled = notice.CanAsk;
        var notes = new List<string>();
        if (!notice.PasswordSet) notes.Add("Error, no unlock password set.");
        if (!notice.CanAsk) notes.Add("Error, PC not connected to a KidsCtrl server.");
        _buttonsNote.Text = string.Join(" ", notes);
        _buttonsNote.Visible = notes.Count > 0;
        if (!notice.PasswordSet && _pwPanel.Visible) _pwPanel.Visible = false;
        // "Until downtime ends" is offered for the password when that is within the password's limit.
        var end = notice.State.Next;
        var options = new List<(int, string)> { (15, "15 min"), (30, "30 min"), (60, "1 hour"), (120, "2 hours") };
        if (end is { } e && e - DateTimeOffset.UtcNow <= DowntimeRules.MaxPasswordUnlock)
            options.Add((-1, notice.State.Locked ? "Until the lock ends" : "Until downtime ends"));
        _pwFor.SetOptions(options);
        ShowAsk(notice);
        Tick();
    }

    /// <summary>Every couple of seconds.</summary>
    public void Tick()
    {
        var n = _notice;
        var now = DateTimeOffset.UtcNow;
        var offset = n?.ClockOffsetMinutes ?? (int)TimeZoneInfo.Local.GetUtcOffset(now).TotalMinutes;
        if (n is null) _when.Text = _isMain ? "Checking…" : "";
        else if (n.State.Next is { } next) _when.Text = $"You can use it again {DowntimeRules.AtClock(next, offset, now)} ({DowntimeRules.In(next - now)}).";
        else if (n.State.Locked && n.State.LockUntil is null) _when.Text = "It stays locked until a parent unlocks it.";
        else _when.Text = "There's no time to use it this week. Ask your parents.";
        if (!_isMain) return;
        _info.Text = $"Signed in as {Environment.UserName} · {Clock(now, offset)}";
        if (n?.PasswordLockedUntil is { } locked && locked > now)
        {
            // Nothing can be typed meanwhile, or the text would end up in front of the next try.
            _pwGo.Enabled = _password.Enabled = false;
            _password.Text = "";
            ShowMessage(_pwMsg, $"Too many wrong passwords. Try again {DowntimeRules.In(locked - now)}.", BlockCard.Bad);
        }
        else if (!_password.Enabled)
        {
            _pwGo.Enabled = _password.Enabled = true;
            _pwMsg.Visible = false;
            if (_pwPanel.Visible) _password.Focus();
        }
        if (n?.Ask is { State: LocalRequestState.Denied } && _deniedSeen is { } seen && now - seen >= AskAgainAfter && !_askButton.Visible)
            _askButton.Visible = true;
    }

    void ShowAsk(DowntimeNotice notice)
    {
        var ask = notice.Ask;
        // A used-up "yes" (downtime is back after that extra time) is history, so the child can ask again.
        if (ask is null || ask.State == LocalRequestState.Approved && notice.State.Active)
        {
            _askStatus.Visible = false;
            _askButton.Visible = true; // enabled only when asking can reach a parent (above)
            return;
        }
        var offset = notice.ClockOffsetMinutes;
        string text;
        Color color = TextColor;
        switch (ask.State)
        {
            case LocalRequestState.Sending:
                text = notice.Connected ? "Sending to your parents…" : "Sending request. This PC is offline: request will be sent once internet access is available.";
                break;
            case LocalRequestState.Waiting:
                text = $"Waiting for a parent to answer (you asked {DowntimeRules.AtClock(ask.Time, offset, DateTimeOffset.UtcNow)}).";
                break;
            case LocalRequestState.Approving:
            case LocalRequestState.Approved:
                text = "A parent said yes!" + (ask.Message is { Length: > 0 } yes ? $" “{yes}”" : "");
                color = BlockCard.Good;
                break;
            case LocalRequestState.Denied:
                text = "A parent said no." + (ask.Message is { Length: > 0 } no ? $" “{no}”" : "");
                color = BlockCard.Bad;
                if (_deniedRequest != ask.RequestId) { _deniedRequest = ask.RequestId; _deniedSeen = DateTimeOffset.UtcNow; }
                break;
            default:
                text = "Error, couldn't send the request" + (ask.Message is { Length: > 0 } f ? ": " + f : ".");
                color = BlockCard.Bad;
                break;
        }
        bool open = ask.State is LocalRequestState.Sending or LocalRequestState.Waiting or LocalRequestState.Approving;
        bool justDenied = ask.State == LocalRequestState.Denied && _deniedSeen is { } seen && DateTimeOffset.UtcNow - seen < AskAgainAfter;
        _askButton.Visible = !open && !justDenied;
        if (open || justDenied) _askPanel.Visible = false;
        ShowMessage(_askStatus, text, color);
    }

    public void SetConnected(bool connected)
    {
        if (!_isMain) return;
        _footer.Text = (connected ? "" : "Error, KidsCtrl isn't running right now. ") + "Use Ctrl+Alt+Del to switch accounts.";
    }

    /// <summary>On success the service ends downtime here.</summary>
    public void ShowUnlockResult(bool ok, string message)
    {
        if (ok)
        {
            ShowMessage(_pwMsg, "Unlocked.", BlockCard.Good);
            return;
        }
        ShowMessage(_pwMsg, message, BlockCard.Bad);
        _password.Text = "";
        _pwGo.Enabled = !message.StartsWith("Too many", StringComparison.Ordinal);
        _password.Focus();
    }

    /// <summary>The last moment before it closes: unlocked, and until when.</summary>
    public void ShowUnlocked(DowntimeState state, int offset)
    {
        _title.Text = "Unlocked";
        _when.Text = state.UnlockedUntil is { } until ? $"You can use the PC until {Clock(until, offset)}." : "You can use the PC now.";
        foreach (var node in Root.Items)
            if (node is not Label and not Picture) node.Visible = false;
        _buttonsNote.Visible = _footer.Visible = _info.Visible = false;
        _askStatus.Visible = false;
    }

    // ------------------------------------------------------------------ the two ways out

    void Open(Column panel)
    {
        foreach (var other in new[] { _pwPanel, _askPanel, _offPanel })
            if (other != panel) other.Visible = false;
        _powerMsg.Visible = false;
        panel.Visible = !panel.Visible;
        if (panel.Visible && panel == _pwPanel) { _pwMsg.Visible = false; _password.Focus(); }
        if (panel.Visible && panel == _askPanel) _note.Focus();
    }

    async void Unlock()
    {
        if (_client is null || !_pwGo.Enabled) return;
        if (_password.Text.Length == 0) { ShowMessage(_pwMsg, "Type the password first.", BlockCard.Bad); return; }
        int? minutes = null;
        DateTimeOffset? until = null;
        if (_pwFor.Value == -1) until = _notice?.State.Next;
        else minutes = _pwFor.Value;
        _pwGo.Enabled = false;
        ShowMessage(_pwMsg, "Checking…", MutedColor);
        if (!await _client.UnlockWithPassword(_password.Text, minutes, until))
        {
            ShowMessage(_pwMsg, "Error, KidsCtrl isn't running right now. Try again in a moment.", BlockCard.Bad);
            _pwGo.Enabled = true;
        }
    }

    async void Ask()
    {
        if (_client is null) return;
        _askGo.Enabled = false;
        var minutes = _askFor.Value is > 0 and var m ? m : (int?)null;
        if (await _client.AskUnlock(minutes, _note.Text.Trim()))
        {
            _askPanel.Visible = false;
            _note.Text = "";
            ShowMessage(_askStatus, "Sending to your parents…", TextColor);
        }
        else ShowMessage(_askStatus, "Error, KidsCtrl isn't running right now. Try again in a moment.", BlockCard.Bad);
        _askGo.Enabled = true;
    }

    async void DoSleep()
    {
        _powerMsg.Visible = false;
        _sleepButton.Enabled = false;
        _ = _client?.Log(LogLevels.Info, $"{Environment.UserName} put the PC to sleep from the downtime screen");
        // Returns when the PC wakes up, or at once if it cannot sleep.
        var failed = await Task.Run(Power.Sleep);
        _sleepButton.Enabled = true;
        if (failed != null) ShowMessage(_powerMsg, failed, BlockCard.Bad);
    }

    async void DoShutDown()
    {
        _offGo.Enabled = false;
        var failed = await Task.Run(Power.ShutDown);
        if (failed is null)
        {
            _ = _client?.Log(LogLevels.Info, $"{Environment.UserName} shut the PC down from the downtime screen");
            ShowMessage(_powerMsg, "Shutting down…", TextColor);
            _offPanel.Visible = false;
            return;
        }
        _offGo.Enabled = true;
        _offPanel.Visible = false;
        ShowMessage(_powerMsg, failed, BlockCard.Bad);
    }

    // ------------------------------------------------------------------ building blocks

    static string Clock(DateTimeOffset utc, int offset) =>
        utc.UtcDateTime.AddMinutes(offset).ToString("t", CultureInfo.CurrentCulture);

    /// <summary>A centred line of text.</summary>
    static Label Line(Color color, float size, int weight = 400) => new()
    {
        Fore = color, Font = new FontSpec("Segoe UI", size, weight), Center = true, MaxWidth = ContentWidth, Align = Align.Center,
        Margin = new Pad(0, 4, 0, 4),
    };

    static FlatButton BigButton(string text)
    {
        var b = BlockCard.StyleButton(new FlatButton(), text, accent: true);
        b.Font = new FontSpec("Segoe UI", 12.5f, 600);
        b.Padding = new Pad(18, 8, 18, 8);
        b.Margin = new Pad(8, 0, 8, 0);
        return b;
    }

    static FlatButton SmallButton(string text)
    {
        var b = BlockCard.StyleButton(new FlatButton(), text, accent: false);
        b.Font = new FontSpec("Segoe UI", 10.5f);
        b.Padding = new Pad(12, 4, 12, 4);
        b.Margin = new Pad(6, 0, 6, 0);
        b.Fill = Color.FromArgb(51, 65, 85);
        b.Fore = TextColor;
        return b;
    }

    static Label Caption(string text) => new(text)
    {
        Fore = MutedColor, Font = new FontSpec("Segoe UI", 10.5f), Align = Align.Left, Margin = new Pad(0, 10, 0, 2),
    };

    static Edit Field(bool password) => new()
    {
        Password = password, BackColor = FieldBack, Fore = TextColor, Font = new FontSpec("Segoe UI", 13f), Width = 360, Align = Align.Left,
        Margin = new Pad(0, 4, 0, 4),
    };

    static FlatButton Go(string text)
    {
        var b = BlockCard.StyleButton(new FlatButton(), text, accent: true);
        b.Font = new FontSpec("Segoe UI", 11f, 600);
        b.Align = Align.Left;
        b.Margin = new Pad(0, 12, 0, 0);
        return b;
    }

    static Label Message() => new()
    {
        Fore = BlockCard.Bad, Font = new FontSpec("Segoe UI", 10.5f), Align = Align.Left, Margin = new Pad(0, 4, 0, 4), Visible = false,
    };

    static void ShowMessage(Label l, string text, Color color)
    {
        l.Text = text;
        l.Fore = color;
        l.Visible = true;
    }

    static Column Panel(string heading, params Node[] items)
    {
        var panel = new Column(new Label(heading) { Font = new FontSpec("Segoe UI", 12.5f, 700), Align = Align.Left, Margin = new Pad(0, 4, 0, 4) })
        {
            Back = PanelBack, Padding = new Pad(20, 14, 20, 16), Margin = new Pad(0, 18, 0, 0), MinWidth = 440, Align = Align.Center,
        };
        panel.Add(items);
        return panel;
    }

    /// <summary>A row of buttons, one of them chosen.</summary>
    sealed class Choices
    {
        public readonly Row Row = new() { Wrap = true, MaxWidth = 440, Align = Align.Left, Margin = new Pad(0, 2, 0, 2) };
        public int? Value { get; private set; }

        public Choices(IEnumerable<(int Value, string Text)> options, int? initial)
        {
            Value = initial;
            SetOptions(options.ToList());
        }

        public void SetOptions(List<(int Value, string Text)> options)
        {
            if (Row.Items.Select(b => ((FlatButton)b).Text).SequenceEqual(options.Select(o => o.Text))) return;
            Row.Clear();
            if (!options.Any(o => o.Value == Value) && options.Count > 0) Value = options[Math.Min(2, options.Count - 1)].Value;
            foreach (var (value, text) in options)
            {
                var b = BlockCard.StyleButton(new FlatButton(), text, accent: false);
                b.Margin = new Pad(0, 0, 6, 6);
                b.Tag = value;
                b.Click = () => { Value = value; Highlight(); };
                Row.Add(b);
            }
            Highlight();
        }

        void Highlight()
        {
            foreach (FlatButton b in Row.Items)
            {
                bool on = (int)b.Tag! == Value;
                b.Fill = on ? BlockCard.Accent : Color.FromArgb(50, 50, 50);
                b.Fore = on ? Color.Black : BlockCard.CardText;
            }
        }
    }
}
