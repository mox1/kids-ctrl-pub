using System.Diagnostics;
using KidsCtrl.Shared;
using static KidsCtrl.Tray.Win32;

namespace KidsCtrl.Tray;

/// <summary>
/// A block card: a small always-on-top panel at the bottom right, styled like a Windows 11 notification but drawn by
/// KidsCtrl, so notification settings and Do Not Disturb cannot hide it. It shows what was closed and why, in the child's
/// words, and offers:
///   - OK: close the card.
///   - Ask for approval: a request to the parents, with an optional "why". The card then shows where it stands.
///   - Temporarily allow (with an unlock password set): a parent at the PC types it to allow the program until downtime.
/// A limit card offers "Ask for more time" and "Add time…" instead.
/// It updates in place, and closes by itself <see cref="ShowFor"/> after it appeared or last had news, but not while the
/// pointer is on it or the child types in it. The layout is sized by its content and scaled to the DPI.
/// </summary>
sealed class BlockCard : Card
{
    const int ContentWidth = 360; // at 96 DPI
    const int IconSize = 32;
    internal static readonly TimeSpan ShowFor = TimeSpan.FromSeconds(30);
    static readonly TimeSpan AfterUse = TimeSpan.FromSeconds(10); // left on screen after the child last used it

    readonly TrayPipeClient _client;
    readonly Label _title = new() { Font = Heading, Margin = default };
    readonly Label _publisher = new() { Fore = Subtle, Margin = LineMargin };
    readonly Label _why = new() { Margin = LineMargin };
    readonly Label _file = new() { Fore = Subtle, Font = Small, Margin = LineMargin, Ellipsis = SS_PATHELLIPSIS };
    readonly Label _startedBy = new() { Fore = Subtle, Font = Small, Margin = LineMargin, Ellipsis = SS_ENDELLIPSIS, Visible = false };
    readonly Label _statusLine = new() { Fore = Accent, Margin = LineMargin, Visible = false };
    readonly Edit _note = Field(new Edit { Cue = "Why do you need it? (optional)" });
    readonly Edit _password = Field(new Edit { Password = true, Cue = "Parent password", Grow = true });
    readonly FlatButton _passwordGo = StyleButton(new FlatButton(), "Allow", accent: true);
    readonly Row _passwordRow;
    readonly FlatButton _ok = StyleButton(new FlatButton(), "OK", accent: false);
    readonly FlatButton _ask = StyleButton(new FlatButton(), "Ask for approval", accent: true);
    readonly FlatButton _parent = StyleButton(new FlatButton(), "Temporarily allow", accent: false);
    readonly FlatButton _open = StyleButton(new FlatButton(), "Open", accent: true);
    readonly UiTimer _closeTimer;
    IntPtr _icon;
    bool _ownIcon;
    DateTime _newsAt = DateTime.UtcNow; // when it appeared or last had news
    DateTime _usedAt;                   // when the pointer was last on it, or it had the keyboard

    public string BlockId { get; private set; }
    public string Path { get; private set; }
    string? _appUserModelId;
    string _whyText = "";
    int _count; // blocks of this program shown on this card
    bool _answered;
    bool _waiting; // a request is on its way to the parents or waiting for them
    bool _passwordSet;
    bool _checking; // the service is checking a typed password
    LimitAsk? _limit; // a limit card: the category whose time is used up

    // Shared with the downtime card and the downtime screen.
    internal static readonly Color CardBack = Color.FromArgb(32, 32, 32);
    internal static readonly Color CardText = Color.FromArgb(240, 240, 240);
    internal static readonly Color Subtle = Color.FromArgb(170, 170, 170);
    internal static readonly Color Accent = Color.FromArgb(96, 165, 250);
    internal static readonly Color Good = Color.FromArgb(134, 239, 172);
    internal static readonly Color Bad = Color.FromArgb(252, 165, 165);
    static readonly Color FieldBack = Color.FromArgb(45, 45, 45);
    internal static readonly FontSpec Heading = new("Segoe UI", 11f, 700);
    static readonly FontSpec Small = new("Segoe UI", 8.25f);
    internal static readonly Pad LineMargin = new(0, 0, 0, 4);

    public BlockCard(TrayPipeClient client, BlockNotice notice) : base(Accent, new Pad(12, 10, 12, 8))
    {
        _client = client;
        BlockId = notice.BlockId;
        Path = notice.Path;

        // Header: the program's icon, name and publisher.
        var header = new Row(
            new Picture(IconSize, IconSize, (dc, r) => DrawIcon(dc, _icon, r)) { Margin = new Pad(0, 2, 10, 0) },
            new Column(_title, _publisher) { Width = ContentWidth - IconSize - 10 }) { Margin = new Pad(0, 0, 0, 6), Align = Align.Left };

        // Hidden until "Temporarily allow" is clicked.
        _passwordGo.Click = OnPassword;
        _passwordRow = new Row(_password, _passwordGo) { Margin = new Pad(0, 6, 0, 0), Visible = false };

        _ok.Click = Close;
        _ask.Click = OnAsk;
        _parent.Click = () => { if (_limit != null) AddTime(); else ShowPassword(); };
        _open.Click = OnOpen;
        _open.Visible = false;
        _ask.Tip = "Send a request for approval. Watch for the reply here.";
        _parent.Tip = "A parent's password allows it until downtime.";
        // OK at the right edge, like a Windows dialog.
        var buttons = new Row(_parent, _ask, _open, _ok) { Align = Align.Right, Margin = new Pad(0, 8, 0, 0) };

        Root.Width = ContentWidth;
        Root.Add(header, _why, _file, _startedBy, _statusLine, _note, _passwordRow, buttons);
        // Enter in the password box allows.
        Accept = () => { if (GetFocus() == _password.Hwnd) OnPassword(); };

        Update(notice);
        CreateCard();
        SetIcon(notice.Path, notice.AppUserModelId);
        _closeTimer = new UiTimer(1000, CloseWhenDone);
        _closeTimer.Start();
        Closed += () =>
        {
            _closeTimer.Dispose();
            if (_ownIcon) DestroyIcon(_icon);
        };
    }

    /// <summary>It stays for another <see cref="ShowFor"/>.</summary>
    void News() => _newsAt = DateTime.UtcNow;

    void CloseWhenDone()
    {
        var now = DateTime.UtcNow;
        if (Bounds.Contains(Ui.Cursor) || ContainsFocus || _checking) _usedAt = now;
        if (now - _newsAt >= ShowFor && now - _usedAt >= AfterUse) Close();
    }

    /// <summary>Only the parents' answer, for a request whose card the child closed.</summary>
    public static BlockCard ForAnswer(TrayPipeClient client, RequestUpdate update)
    {
        var name = string.IsNullOrWhiteSpace(update.DisplayName) ? WinPath.FileName(update.Path) : update.DisplayName;
        var card = new BlockCard(client, new BlockNotice { BlockId = update.BlockId, Path = update.Path, DisplayName = name, AppUserModelId = update.AppUserModelId });
        card._title.Text = name;
        card._why.Text = "You asked your parents to allow it.";
        card.ShowRequest(update);
        return card;
    }

    static Edit Field(Edit e)
    {
        e.BackColor = FieldBack;
        e.Fore = CardText;
        e.Margin = new Pad(0, 6, 0, 0);
        return e;
    }

    internal static FlatButton StyleButton(FlatButton b, string text, bool accent)
    {
        b.Text = text;
        b.Border = accent ? null : Subtle;
        b.Fill = accent ? Accent : Color.FromArgb(50, 50, 50);
        b.Fore = accent ? Color.Black : CardText;
        b.Margin = new Pad(6, 0, 0, 0);
        b.Padding = new Pad(8, 3, 8, 3);
        return b;
    }

    /// <summary>As Explorer shows it, else Windows' generic program icon.</summary>
    void SetIcon(string path, string? aumid)
    {
        int size = Scale(IconSize);
        IntPtr icon = IntPtr.Zero;
        if (aumid is null && File.Exists(path))
        {
            if (SHDefExtractIconW(path, 0, 0, out var large, IntPtr.Zero, (uint)size) == 0) icon = large;
            else if (path.Length < 260)
            {
                var buffer = new char[260];
                path.CopyTo(0, buffer, 0, path.Length);
                ushort index = 0;
                icon = ExtractAssociatedIconW(GetModuleHandleW(null), buffer, ref index);
            }
        }
        _ownIcon = icon != IntPtr.Zero;
        _icon = _ownIcon ? icon : LoadIconW(IntPtr.Zero, IDI_APPLICATION);
        Invalidate();
    }

    /// <summary>Or refreshes the card when the same program is closed again.</summary>
    public void Update(BlockNotice notice)
    {
        BlockId = notice.BlockId;
        _appUserModelId = notice.AppUserModelId;
        _passwordSet = notice.PasswordSet;
        _limit = notice.Limit;
        _ask.Text = _limit != null ? "Ask for more time" : "Ask for approval";
        _parent.Text = _limit != null ? "Add time…" : "Temporarily allow";
        _ask.Tip = _limit != null ? "Your parents choose how much more time. Watch for the reply here." : "Send a request for approval. Watch for the reply here.";
        _parent.Tip = _limit != null ? "A parent's password adds time for today." : "A parent's password allows it until downtime.";
        _count++;
        var name = string.IsNullOrWhiteSpace(notice.DisplayName) ? WinPath.FileName(notice.Path) : notice.DisplayName;
        _title.Text = $"{name} was closed";
        var by = new List<string>();
        if (notice.Publisher is { Length: > 0 } pub) by.Add(pub);
        if (notice.Version is { Length: > 0 } ver) by.Add("version " + ver);
        _publisher.Text = by.Count > 0 ? string.Join(" · ", by) : "Unknown publisher";
        _whyText = notice.Why is { Length: > 0 } why ? why : "That isn't allowed on this PC right now.";
        _why.Text = _count > 1 ? $"{_whyText} (closed {_count} times)" : _whyText;
        _file.Text = notice.AppUserModelId is { Length: > 0 } ? "App: " + notice.AppUserModelId : notice.Path;
        _file.Tip = notice.Path;
        _startedBy.Text = notice.StartedBy is { Length: > 0 } parent ? "Started by " + parent : "";
        _startedBy.Visible = _startedBy.Text.Length > 0;
        if (notice.Request != null) ShowRequest(notice.Request);
        else if (_statusLine.Visible && !_waiting && !_checking) ResetToAsk();
        else UpdateButtons();
    }

    /// <summary>
    /// A new block after an earlier request was answered or failed: the old answer no longer applies, so the card offers its
    /// choices again.
    /// </summary>
    void ResetToAsk()
    {
        _answered = false;
        _statusLine.Visible = false;
        _open.Visible = false;
        _note.Text = "";
        _note.Visible = true;
        _note.Enabled = true;
        _passwordRow.Visible = false;
        UpdateButtons();
    }

    /// <summary>Ask unless a request is under way or answered. The password while it can help.</summary>
    void UpdateButtons()
    {
        _ask.Visible = !_answered && !_waiting;
        _ask.Enabled = !_checking;
        _note.Visible = _limit is null && !_answered && !_waiting && !_passwordRow.Visible;
        _parent.Visible = _passwordSet && !_answered && !_passwordRow.Visible;
        _ok.Text = _answered ? "Close" : "OK";
    }

    async void OnAsk()
    {
        _waiting = true;
        _ask.Enabled = false;
        _note.Enabled = false;
        SetStatus("Sending to your parents…", Accent);
        if (!await _client.AskParents(BlockId, _note.Text.Trim()))
        {
            SetStatus("Error, KidsCtrl isn't running right now. Try again in a moment.", Bad);
            _waiting = false;
            _ask.Enabled = _note.Enabled = true;
        }
        UpdateButtons();
    }

    /// <summary>
    /// The unlock password (checked first, so a wrong one is asked again), then how much more time today. The service
    /// checks the password again and adds the time.
    /// </summary>
    async void AddTime()
    {
        if (_checking || _limit is not { } limit) return;
        var title = "Add time for " + limit.Name;
        string? error = null;
        _checking = true;
        try
        {
            while (TrayDialogs.Password(title, error) is { } password)
            {
                var check = await _client.PasswordAnswer(() => _client.CheckPassword(password));
                if (check is not { Ok: true })
                {
                    error = check?.Message ?? "Error, KidsCtrl isn't running right now. Try again in a moment.";
                    if (error.StartsWith("Wrong password.", StringComparison.Ordinal) && !error.Contains("Too many")) continue;
                    SetStatus(error, Bad);
                    return;
                }
                if (TrayDialogs.Minutes(title, $"How much more time for {limit.Name} today?",
                        [(15, "15 minutes"), (30, "30 minutes"), (60, "1 hour"), (LimitRules.RestOfDay, "The rest of the day")], LimitRules.RestOfDay) is not { } minutes)
                    return;
                SetStatus("Adding time…", Accent);
                var answer = await _client.PasswordAnswer(() => _client.AddTime(password, limit, minutes, BlockId));
                News();
                if (answer is { Ok: true } ok)
                {
                    _answered = true;
                    _waiting = false;
                    SetStatus(ok.Message, Good);
                    _open.Visible = true;
                }
                else SetStatus(answer?.Message ?? "Error, KidsCtrl isn't running right now. Try again in a moment.", Bad);
                return;
            }
        }
        finally
        {
            _checking = false;
            if (!IsDisposed) UpdateButtons();
        }
    }

    void ShowPassword()
    {
        _passwordRow.Visible = true;
        _password.Text = "";
        UpdateButtons();
        SetStatus("Temporarily allow until downtime.", Subtle);
        // The card does not take focus when it appears (it must not steal typing), so take it now for the password.
        Activate();
        _password.Focus();
    }

    async void OnPassword()
    {
        if (_checking) return;
        var password = _password.Text;
        if (password.Length == 0) { _password.Focus(); return; }
        _checking = true;
        _passwordGo.Enabled = _password.Enabled = false;
        UpdateButtons();
        SetStatus("Checking…", Accent);
        if (!await _client.AllowWithPassword(BlockId, password))
        {
            _checking = false;
            _passwordGo.Enabled = _password.Enabled = true;
            SetStatus("Error, KidsCtrl isn't running right now. Try again in a moment.", Bad);
            UpdateButtons();
        }
        // The answer comes as ShowAllowResult.
    }

    public void ShowAllowResult(bool ok, string message, DateTimeOffset? until)
    {
        News();
        _checking = false;
        _passwordGo.Enabled = _password.Enabled = true;
        _password.Text = "";
        if (ok)
        {
            _answered = true;
            _waiting = false;
            _passwordRow.Visible = false;
            SetStatus(until is { } u ? $"Allowed until {Clock(u)}." : "Allowed.", Good);
            _open.Visible = true;
        }
        else
        {
            SetStatus(message, Bad);
            _password.Focus();
        }
        UpdateButtons();
    }

    void OnOpen()
    {
        try
        {
            if (_appUserModelId is { Length: > 0 } aumid)
                Process.Start(new ProcessStartInfo("explorer.exe", $"shell:AppsFolder\\{aumid}") { UseShellExecute = true });
            else
                // From its own folder, as Explorer would, because installers look for their files next to them.
                Process.Start(new ProcessStartInfo(Path) { UseShellExecute = true, WorkingDirectory = System.IO.Path.GetDirectoryName(Path) ?? "" });
            Close();
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223) // ERROR_CANCELLED: "No" on the administrator prompt
        {
            SetStatus("Error, unauthorized. Try again.", Bad);
            _ = _client.Log(LogLevels.Info, $"Opening {Path} from its block card: the administrator prompt was cancelled");
        }
        catch (Exception ex)
        {
            SetStatus("Error, couldn't open it. Try again.", Bad);
            _ = _client.Log(LogLevels.Warn, $"Opening {Path} from its block card failed: {ex.Message}");
        }
    }

    /// <summary>Like Windows writes it here ("9:00 PM"), with the day when it is not today.</summary>
    static string Clock(DateTimeOffset t)
    {
        var local = t.ToLocalTime();
        var time = local.ToString("t");
        return local.Date == DateTime.Today ? time : local.Date == DateTime.Today.AddDays(1) ? "tomorrow " + time : local.ToString("ddd") + " " + time;
    }

    public void ShowRequest(RequestUpdate update)
    {
        _appUserModelId = update.AppUserModelId ?? _appUserModelId;
        _waiting = update.State is LocalRequestState.Sending or LocalRequestState.Waiting or LocalRequestState.Approving;
        switch (update.State)
        {
            case LocalRequestState.Sending:
                SetStatus("Sending to your parents…", Accent);
                break;
            case LocalRequestState.Waiting:
            case LocalRequestState.Approving:
                SetStatus("Waiting for your parents…", Accent);
                break;
            case LocalRequestState.Approved:
                News();
                _answered = true;
                _passwordRow.Visible = false;
                var note = update.Message is { Length: > 0 } m ? ": " + m : ".";
                SetStatus(update.Until is { } until
                    ? update.OnPc ? $"Allowed until {Clock(until)}." : $"Parent approved! Allowed until {Clock(until)}{note}"
                    : "Parent approved" + (note == "." ? "!" : note), Good);
                _open.Visible = true;
                break;
            case LocalRequestState.Denied:
                News();
                _answered = true;
                _passwordRow.Visible = false;
                SetStatus(update.Message is { Length: > 0 } d ? "Your parents said no: " + d : "Your parents said no.", Bad);
                break;
            case LocalRequestState.Failed:
                News();
                SetStatus(update.Message is { Length: > 0 } f ? "Error, couldn't send the request: " + f : "Error, couldn't send the request. Try again later.", Bad);
                _note.Enabled = true;
                break;
        }
        UpdateButtons();
    }

    /// <summary>For example when the service no longer knows the block.</summary>
    public void ShowError(string message)
    {
        if (_answered) return;
        _waiting = false;
        _checking = false;
        _passwordGo.Enabled = _password.Enabled = true;
        SetStatus(message, Bad);
        _note.Enabled = true;
        UpdateButtons();
    }

    void SetStatus(string text, Color color)
    {
        _statusLine.Visible = true;
        _statusLine.Text = text;
        _statusLine.Fore = color;
    }
}

/// <summary>
/// The frame of a card (block, downtime and limit warnings): dark, borderless, always on top and shown without taking
/// the keyboard, with an accent line down the left edge, like a Windows 11 notification, and rounded corners.
/// </summary>
abstract class Card : Window
{
    const int AccentWidth = 4;
    readonly Color _accent;

    protected Card(Color accent, Pad padding)
    {
        _accent = accent;
        Back = BlockCard.CardBack;
        Fore = BlockCard.CardText;
        Font = new FontSpec("Segoe UI", 9.5f);
        Root.Padding = padding with { Left = padding.Left + AccentWidth };
    }

    /// <summary>Hidden, on the primary monitor: <see cref="CardManager"/> places and shows it.</summary>
    protected void CreateCard() =>
        Create("KidsCtrl", WS_POPUP, WS_EX_TOPMOST | WS_EX_TOOLWINDOW, Ui.Hidden.Handle, Ui.Primary.WorkArea.Location);

    protected override void PaintBackground(IntPtr dc, RECT client)
    {
        base.PaintBackground(dc, client);
        var line = client with { Right = Scale(AccentWidth) };
        FillRect(dc, ref line, Brush(_accent));
    }

    /// <summary>Rounded corners that follow the card's size.</summary>
    protected override void Sized()
    {
        var size = Bounds.Size;
        int r = Scale(12);
        SetWindowRgn(Handle, CreateRoundRectRgn(0, 0, size.Width + 1, size.Height + 1, r, r), true); // Windows owns the region now
    }
}
