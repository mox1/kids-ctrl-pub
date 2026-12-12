using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using KidsCtrl.Client;
using KidsCtrl.Shared;
using static KidsCtrl.Tray.Win32;

namespace KidsCtrl.Tray;

/// <summary>
/// The running tray: a visible icon (KidsCtrl never hides from the child), block cards, and a menu with the connection
/// state, today's screen time, recent blocks and, until the PC is set up, "Set up this PC…". There is no Exit on purpose:
/// the service starts the tray in every session and restarts it (and tells the parents) if it is closed.
/// Every few seconds it sends the service a sample of the session (<see cref="TaskbarWindows"/>), which only the child's
/// session can see, for screen time.
/// Before downtime the tray warns 10, 5 and 1 minutes ahead, counts down to a parent's lock, and afterwards makes sure
/// that the desktop and sound are back.
/// </summary>
sealed class TrayContext : IDisposable
{
    /// <summary>The tray icon's messages to the hidden window.</summary>
    const uint WM_TRAYICON = WM_APP + 10;
    /// <summary>Explorer restarted: the icon must be added again.</summary>
    static readonly uint TaskbarCreated = RegisterWindowMessageW("TaskbarCreated");
    readonly TrayPipeClient _client;
    readonly CardManager _cards;
    readonly HiddenWindow _window = Ui.Hidden;
    readonly IntPtr _icon;
    string _tip = "KidsCtrl";
    IntPtr _menu;             // while the menu is open
    int _screenTimeItem;      // its ID in the open menu
    readonly UiTimer _sampler;
    readonly UiTimer _warnTimer;
    readonly HashSet<string> _warned = new();
    TrayStatus? _status;
    DowntimeNotice? _downtime;
    DowntimeCard? _warning;
    DowntimeCard? _lockCard;
    DowntimeCard? _limitWarning;
    readonly Dictionary<string, long> _limitLeft = new();   // category ID -> seconds left at the service's last message

    public TrayContext()
    {
        _client = new TrayPipeClient(SynchronizationContext.Current!);
        _cards = new CardManager(_client);
        _client.Blocked += _cards.OnBlocked;
        _client.RequestUpdated += _cards.OnRequestUpdated;
        _client.Error += _cards.OnError;
        _client.StatusChanged += OnStatus;
        // The menu's "Recently closed" list comes with the status, so fetch it again when a block or an answer arrives.
        // The service pushes status only on connection or policy changes.
        _client.Blocked += notice => { _ = _client.RequestStatus(); };
        _client.RequestUpdated += update => { _ = _client.RequestStatus(); };
        _client.DowntimeChanged += OnDowntime;
        _client.AllowResult += _cards.OnAllowResult;
        _client.LimitsChanged += OnLimits;
        _client.CloseWindowsRequested += pids =>
        {
            try { _ = _client.Log(LogLevels.Info, $"Time limit: asked {TaskbarWindows.Close(pids)} window(s) of {pids.Count} process(es) to close"); }
            catch (Exception ex) { _ = _client.Log(LogLevels.Warn, "Asking programs to close for a time limit failed: " + ex.Message); }
        };
        // The service replaces a tray of another version after an upgrade, and closes them all when KidsCtrl is removed.
        _client.ExitRequested += Ui.Exit;
        _warnTimer = new UiTimer(1000, WarnIfDue);
        _warnTimer.Start();

        _icon = TrayIcon.Create(GetSystemMetricsForDpi(SM_CXSMICON, GetDpiForSystem()));
        _window.Message = OnMessage;
        AddIcon();
        _client.Start();
        _sampler = new UiTimer((int)UsageRules.SampleInterval.TotalMilliseconds, SampleUsage);
        _sampler.Start();
    }

    IntPtr? OnMessage(uint msg, IntPtr w, IntPtr l)
    {
        if (msg == TaskbarCreated) AddIcon();
        else if (msg != WM_TRAYICON) return null;
        else if (LoWord(l) == WM_CONTEXTMENU) ShowMenu(PointOf(w));
        else if (LoWord(l) == WM_LBUTTONDBLCLK) ShowSetupOrStatus();
        return IntPtr.Zero;
    }

    NOTIFYICONDATA IconData(uint flags) => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATA>(), hWnd = _window.Handle, uID = 1, uFlags = flags, uCallbackMessage = WM_TRAYICON,
        hIcon = _icon, szTip = _tip, szInfo = "", szInfoTitle = "", uVersion = NOTIFYICON_VERSION_4,
    };

    void AddIcon()
    {
        var data = IconData(NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP);
        Shell_NotifyIconW(NIM_ADD, ref data);
        Shell_NotifyIconW(NIM_SETVERSION, ref data);
    }

    void SetTip(string text)
    {
        _tip = text.Length > 127 ? text[..127] : text;
        var data = IconData(NIF_TIP | NIF_SHOWTIP);
        Shell_NotifyIconW(NIM_MODIFY, ref data);
    }

    void ShowBalloon(string title, string text)
    {
        var data = IconData(NIF_INFO);
        data.szInfoTitle = title.Length > 63 ? title[..63] : title;
        data.szInfo = text.Length > 255 ? text[..255] : text;
        data.dwInfoFlags = NIIF_INFO;
        Shell_NotifyIconW(NIM_MODIFY, ref data);
    }

    void SampleUsage()
    {
        if (!_client.Connected) return;
        try { _ = _client.SendUsage(TaskbarWindows.Sample()); }
        catch { /* a window closed mid-look: the next sample will do */ }
    }

    /// <summary>"until 5:30 PM", "until Tue 9:00 AM", or "until they turn it back on".</summary>
    static string OffUntilText(DateTimeOffset? until) => until?.ToLocalTime() is not { } u ? "until they turn it back on"
        : "until " + (u.Date == DateTime.Today ? u.ToString("t") : u.ToString("ddd t"));

    static string ScreenTimeText(long seconds)
    {
        var t = TimeSpan.FromSeconds(seconds);
        var text = t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} min" : $"{t.Minutes} min";
        return "Screen time today: " + text;
    }

    /// <summary>Firefox's private-window and DNS switches apply only from its next start. Websites follow at once.</summary>
    const string RestartFirefox = "You may need to restart Firefox for the disable to take full effect.";

    void OnStatus(TrayStatus status)
    {
        var before = _status;
        _status = status;
        // KidsCtrl was turned off or back on: the child hears it once, also on signing in while it is off.
        if (status.RulesApplyToYou && status.Off != (before?.Off ?? false))
            ShowBalloon(status.Off ? "KidsCtrl is turned off" : "KidsCtrl is back on",
                status.Off ? "Nothing is blocked " + OffUntilText(status.OffUntil) + ". " + RestartFirefox : "Your parents' settings apply again.");
        SetTip(!status.Registered ? "KidsCtrl — not set up"
            : status.Removed ? "KidsCtrl — needs setting up again"
            : $"KidsCtrl — {(status.Connected ? "connected" : "offline")}");
        // The menu is built when it opens. While it is open, only the numbers change.
        if (_menu != IntPtr.Zero && _screenTimeItem > 0 && status.ScreenTimeToday is long seconds)
            ModifyMenuW(_menu, (uint)_screenTimeItem, MF_BYCOMMAND | MF_STRING | MF_GRAYED, _screenTimeItem, ScreenTimeText(seconds));
        // After an update, an open Firefox is restarted so that it installs the new extension.
        FirefoxRestart.Check(status, (level, message) => _ = _client.Log(level, message));
    }

    // ------------------------------------------------------------------ downtime

    void OnDowntime(DowntimeNotice notice)
    {
        _downtime = notice;
        if (!notice.State.Active)
        {
            // The downtime screen closes itself. These are the safety nets if it could not (it was ended).
            BackToDesktopIfStuck();
            if (notice.MutedAudio is { Count: > 0 } muted)
                _ = Task.Run(() =>
                {
                    try { AudioMuter.Unmute(muted); }
                    catch (Exception ex) { _ = _client.Log(LogLevels.Warn, "Turning the sound back on after downtime failed: " + ex.Message); }
                    _ = _client.AudioMuted([]);
                });
        }
        else
        {
            _warning?.Close();
            _lockCard?.Close();
        }
        WarnIfDue();
    }

    /// <summary>
    /// The downtime screen shows its closing message for a moment and then switches back to this desktop itself. Only if
    /// the session still shows the downtime desktop a while later does the tray switch back, so that the message stays visible.
    /// </summary>
    async void BackToDesktopIfStuck()
    {
        await Task.Delay(5000);
        if (_downtime?.State.Active == false && DesktopSwitch.IsDowntime(DesktopSwitch.InputDesktopName())) DesktopSwitch.ShowDefault();
    }

    /// <summary>
    /// A card 10, 5 and 1 minutes before downtime starts or extra time ends, once each. While a parent's lock is coming, a
    /// card that counts down to it instead.
    /// </summary>
    void WarnIfDue()
    {
        if (_downtime?.State is { Enabled: true, Active: false, LockComing: true, LockFrom: { } from } coming && from > DateTimeOffset.UtcNow)
        {
            ShowLockCard(coming, from);
            return;
        }
        _lockCard?.Close();
        if (_downtime?.State is not { Enabled: true, Active: false, Next: { } next } state) return;
        var left = next - DateTimeOffset.UtcNow;
        // The closest warning time reached: 7 minutes before is the 10-minute warning, 4 is the 5-minute one.
        var due = DowntimeRules.Warnings.Where(w => w >= left).OrderBy(w => w).FirstOrDefault();
        if (left <= TimeSpan.Zero || due == TimeSpan.Zero || !_warned.Add($"{next:O}|{due.TotalMinutes}")) return;
        var when = Clock(next);
        var extra = state.UnlockedUntil == next;
        var title = extra ? $"Your extra time ends {DowntimeRules.In(left)}" : $"Downtime starts {DowntimeRules.In(left)}";
        var text = extra ? $"Downtime starts again at {when}. Save your work." : $"Downtime starts at {when}. Save your work.";
        var card = new DowntimeCard(title, text);
        card.Closed += () => { if (_warning == card) _warning = null; };
        _warning = card;
        _cards.ShowDowntime(card);
    }

    /// <summary>
    /// A card 10, 5 and 1 minutes before a category's time runs out, once each per day and limit. Extra time warns again.
    /// </summary>
    void OnLimits(List<LimitState> limits)
    {
        // Time is up: the limit card says so, and the warning has had its turn.
        if (limits.Any(s => s.Reached) && _limitWarning is { IsDisposed: false } old) old.Close();
        foreach (var s in limits.Where(s => !s.Reached && s.LeftSeconds != long.MaxValue))
        {
            // Only while the time goes down: a tray that just started, or extra time, warns nothing.
            bool falling = _limitLeft.TryGetValue(s.CategoryId, out var before) && s.LeftSeconds < before;
            _limitLeft[s.CategoryId] = s.LeftSeconds;
            if (!falling) continue;
            var left = TimeSpan.FromSeconds(s.LeftSeconds);
            var due = LimitRules.Warnings.Where(w => w >= left).OrderBy(w => w).FirstOrDefault();
            if (due == TimeSpan.Zero || !_warned.Add($"limit|{DateTime.Today:yyyy-MM-dd}|{s.CategoryId}|{s.LimitMinutes + s.ExtraMinutes}|{due.TotalMinutes}")) continue;
            _cards.ShowDowntime(_limitWarning = new DowntimeCard($"{s.Name} time ends {DowntimeRules.In(left)}",
                $"Your time for {s.Name} today is almost up. Save your work. Then you can ask your parents for more time."));
        }
    }

    /// <summary>"This PC will lock in 4 min", counting down every second.</summary>
    void ShowLockCard(DowntimeState state, DateTimeOffset from)
    {
        var now = DateTimeOffset.UtcNow;
        var left = from - now;
        var title = "This PC will lock " + (left < TimeSpan.FromMinutes(1) ? $"in {Math.Max(1, (int)Math.Ceiling(left.TotalSeconds))} s" : DowntimeRules.In(left));
        var offset = _downtime?.ClockOffsetMinutes ?? 0;
        var text = "Save your work. " + (state.AvailableAgain is { } again
            ? $"It unlocks {DowntimeRules.AtClock(again, offset, now)}."
            : "It stays locked until a parent unlocks it.");
        if (_lockCard is { IsDisposed: false } card)
        {
            card.SetText(title, text);
            return;
        }
        _lockCard = new DowntimeCard(title, text, persistent: true);
        var shown = _lockCard;
        shown.Closed += () => { if (_lockCard == shown) _lockCard = null; };
        _cards.ShowDowntime(shown);
    }

    /// <summary>On the schedule's clock, the way the downtime screen shows it.</summary>
    string Clock(DateTimeOffset utc) =>
        utc.UtcDateTime.AddMinutes(_downtime?.ClockOffsetMinutes ?? 0).ToString("t", System.Globalization.CultureInfo.CurrentCulture);

    string? DowntimeLine() => _downtime?.State switch
    {
        { Enabled: true, Active: true, Locked: true, Scheduled: false } => "Locked by a parent",
        { Enabled: true, Active: true } => "Downtime now",
        { Enabled: true, LockComing: true, LockFrom: { } from } => $"Locks at {Clock(from)}",
        { Enabled: true, Scheduled: false, Locked: false, UnlockedUntil: { } until, Next: { } next } when next == until => $"Downtime delayed until {Clock(until)}",
        { Enabled: true, UnlockedUntil: { } until } => $"Unlocked until {Clock(until)}",
        { Enabled: true, Next: { } next } when next - DateTimeOffset.UtcNow < TimeSpan.FromHours(24) => $"Downtime at {Clock(next)}",
        _ => null,
    };

    /// <summary>
    /// The coming downtime's start, while a parent at the PC can delay it: no parent's lock is coming, and the password's
    /// longest unlock reaches past the start.
    /// </summary>
    DateTimeOffset? NextDowntime() =>
        _downtime?.State is { Enabled: true, Active: false, LockComing: false, Next: { } next } && next > DateTimeOffset.UtcNow
        && next - DateTimeOffset.UtcNow < DowntimeRules.MaxPasswordUnlock - TimeSpan.FromMinutes(1) ? next : null;

    const string NotAnswering = "Error, KidsCtrl isn't running right now. Try again in a moment.";
    bool _asking;

    /// <summary>
    /// The unlock password, then how long. It is a password unlock from now until the downtime's start plus the delay.
    /// </summary>
    async void DelayNextDowntime()
    {
        if (_asking) return;
        _asking = true;
        try
        {
            const string title = "Delay next downtime";
            if (await AskPassword(title) is not { } password || NextDowntime() is not { } next) return;
            var max = (int)(DowntimeRules.MaxPasswordUnlock - (next - DateTimeOffset.UtcNow)).TotalMinutes; // the password's longest unlock
            var minutes = TrayDialogs.Minutes(title, $"Downtime starts at {Clock(next)}. Delay it by:",
                [.. new[] { (30, "30 minutes"), (60, "1 hour") }.Where(c => c.Item1 <= max)], max);
            if (minutes is not { } m) return;
            // The popup can stay open past the start, or a parent's lock can come meanwhile.
            if (NextDowntime() is not { } start) { Tell("There's no downtime to delay right now.", false); return; }
            var until = start.AddMinutes(m);
            var answer = await _client.PasswordAnswer(() => _client.UnlockWithPassword(password, null, until));
            if (answer is { Ok: true }) Tell($"Downtime now starts at {Clock(until)}.", true);
            else Tell(answer?.Message ?? NotAnswering, false);
        }
        finally { _asking = false; }
    }

    /// <summary>The password, then how long KidsCtrl is off. The menu's Enable turns it back on.</summary>
    async void Disable()
    {
        if (_asking) return;
        _asking = true;
        try
        {
            const string title = "Disable KidsCtrl";
            if (await AskPassword(title) is not { } password) return;
            var minutes = TrayDialogs.Minutes(title, "Turn KidsCtrl off for:",
                [(30, "30 minutes"), (60, "1 hour"), (0, "Until I turn it back on")], (int)TurnedOff.Longest.TotalMinutes);
            if (minutes is not { } m) return;
            var answer = await _client.PasswordAnswer(() => _client.TurnOff(password, m == 0 ? null : m));
            if (answer is { Ok: true })
                Tell($"KidsCtrl is off{(m == 0 ? "" : " " + OffUntilText(DateTimeOffset.UtcNow.AddMinutes(m)))}. It can be re-enabled using the tray icon. {RestartFirefox}", true);
            else Tell(answer?.Message ?? NotAnswering, false);
        }
        finally { _asking = false; }
    }

    /// <summary>Asks until it is right. Null when cancelled, or when it cannot be checked now.</summary>
    async Task<string?> AskPassword(string title)
    {
        string? error = null;
        while (TrayDialogs.Password(title, error) is { } password)
        {
            var answer = await _client.PasswordAnswer(() => _client.CheckPassword(password));
            if (answer is { Ok: true }) return password;
            error = answer?.Message ?? NotAnswering;
            // Asking again only helps after a wrong password.
            if (!error.StartsWith("Wrong password.", StringComparison.Ordinal) || error.Contains("Too many")) { Tell(error, false); return null; }
        }
        return null;
    }

    static void Tell(string text, bool ok) => Ui.Message(text, "KidsCtrl", MB_OK | (ok ? MB_ICONINFORMATION : MB_ICONWARNING));

    /// <summary>Built fresh each time from the last status, which it asks for again (the answer updates the screen time).</summary>
    void ShowMenu((int X, int Y) at)
    {
        _ = _client.RequestStatus();
        var actions = new List<Action?>();
        _menu = CreatePopupMenu();
        // '&' marks a shortcut key in menu text, so double it to show "Tom & Jerry" as written.
        int Item(string text, Action? action = null)
        {
            actions.Add(action);
            AppendMenuW(_menu, MF_STRING | (action is null ? MF_GRAYED : 0), actions.Count, text.Replace("&", "&&"));
            return actions.Count;
        }
        void Separator() => AppendMenuW(_menu, MF_SEPARATOR, IntPtr.Zero, null);
        var header = _status switch
        {
            null => "Starting…",
            { Registered: false } => "Not set up yet",
            { Removed: true } => "Removed from the server",
            { Connected: true } s => $"Connected to {s.ServerUrl}",
            _ => "Offline",
        };
        Item(header);
        if (_status is { Registered: true, Removed: false } st)
        {
            if (!st.RulesApplyToYou) Item("Rules don't apply to this account");
            else if (st.Mode == PolicyMode.Audit && !st.Off) Item("Audit mode: nothing is blocked");
            if (st.ScreenTimeToday is long seconds) _screenTimeItem = Item(ScreenTimeText(seconds));
            if (st.Off) Item("Turned off " + OffUntilText(st.OffUntil));
            // Enable needs no password, because it only gives the rules back.
            if (st.Off) Item("Enable", () => _ = _client.TurnOn());
            else Item("Disable…", Disable);
            if (st.RulesApplyToYou && DowntimeLine() is { } line) Item(line);
            if (st.RulesApplyToYou && NextDowntime() != null) Item("Delay next downtime…", DelayNextDowntime);
            if (st.Recent.Count > 0)
            {
                Separator();
                Item("Recently closed:");
                foreach (var b in st.Recent.Take(5))
                {
                    var name = string.IsNullOrWhiteSpace(b.DisplayName) ? WinPath.FileName(b.Path) : b.DisplayName;
                    var suffix = b.Request?.State switch
                    {
                        LocalRequestState.Waiting or LocalRequestState.Sending => " — waiting for parents",
                        LocalRequestState.Approved when b.Request.Until is { } until => $" — allowed until {until.ToLocalTime():t}",
                        LocalRequestState.Approved => " — allowed",
                        LocalRequestState.Denied => " — parents said no",
                        _ => "",
                    };
                    Item("   " + name + suffix);
                }
            }
        }
        else
        {
            Separator();
            Item("Set up this PC…", OpenSetup);
        }
        Separator();
        Item("Help", () => OpenHelp());
        Item("About KidsCtrl", ShowAbout);

        // The hidden window comes to the front first, or the menu would not close when the child clicks elsewhere.
        SetForegroundWindow(_window.Handle);
        int chosen = TrackPopupMenuEx(_menu, TPM_RETURNCMD | TPM_RIGHTBUTTON | TPM_NONOTIFY, at.X, at.Y, _window.Handle, IntPtr.Zero);
        PostMessageW(_window.Handle, WM_NULL, IntPtr.Zero, IntPtr.Zero);
        DestroyMenu(_menu);
        (_menu, _screenTimeItem) = (IntPtr.Zero, 0);
        if (chosen > 0) actions[chosen - 1]?.Invoke();
    }

    void ShowSetupOrStatus()
    {
        if (_status is { Registered: false } or { Removed: true }) OpenSetup();
        else ShowAbout();
    }

    /// <summary>An elevated window of its own (kidsctrl-tray --setup), because pairing needs an administrator.</summary>
    void OpenSetup()
    {
        if (Elevation.IsElevated()) new SetupForm(null, null).Show();
        else if (!Elevation.StartSetupElevated())
            Ui.Message("Setting up this PC needs an administrator's approval.", "KidsCtrl", MB_OK | MB_ICONINFORMATION);
    }

    /// <summary>A page of the help site in the default browser. explorer.exe hands it to the signed-in user's shell, so
    /// the browser does not run elevated when the setup window asks.</summary>
    internal static void OpenHelp(string path = "")
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", "\"https://support.kidsctrl.com" + path + "\""))?.Dispose(); }
        catch (Win32Exception) { }
    }

    void ShowAbout()
    {
        var text = _status is { } s
            ? $"KidsCtrl {s.AgentVersion}{(s.AgentBuildDate is { } built ? $", built {built.LocalDateTime:yyyy-MM-dd HH:mm}" : "")}\nPC: {s.DeviceName}\n{(s.Registered ? $"Server: {s.ServerUrl}\nPolicy revision {s.Revision}, mode {(s.Mode is {} m ? KcJson.EnumName(m) : "?")}" : "Not set up")}\n\nA parental-control app designed and developed by Mox Systems. For more information visit https://kidsctrl.com/"
            : "KidsCtrl is starting…";
        Ui.Message(text, "About KidsCtrl", MB_OK | MB_ICONINFORMATION);
    }

    public void Dispose()
    {
        _sampler.Dispose();
        _warnTimer.Dispose();
        var data = IconData(0);
        Shell_NotifyIconW(NIM_DELETE, ref data);
        DestroyIcon(_icon);
        _client.Dispose();
    }
}
