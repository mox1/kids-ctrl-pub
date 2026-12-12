using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using KidsCtrl.Shared;
using Microsoft.Win32;
using static KidsCtrl.Tray.Win32;

namespace KidsCtrl.Tray;

/// <summary>
/// Setup as a small wizard. From KidsCtrl-Setup.exe (kidsctrl-tray --install) it has four steps: Welcome; Installing
/// ("kidsctrl-agent install" from the unpacked folder); Pair (server, code, which accounts are children, Firefox and the
/// YouTube extension); and Finish (offers the family's time zone, and shows the first scan running). An update of a paired
/// PC goes from Installing to Finish. Opened on an installed PC (kidsctrl-tray --setup) it starts at Pair. The service
/// pairs only for an administrator, so Pair restarts the wizard through UAC first if it is not elevated.
/// </summary>
sealed class SetupForm : Window
{
    enum Step { Welcome, Installing, Pair, Finish }

    static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(20);
    static readonly TimeSpan PairTimeout = TimeSpan.FromSeconds(90);
    static readonly TimeSpan InstallTimeout = TimeSpan.FromMinutes(5);
    // How long a just-started service gets to hear from its server, so that an update can say "still paired with …".
    static readonly TimeSpan PairingKnownTimeout = TimeSpan.FromSeconds(15);
    const string Caption = "KidsCtrl setup";
    const int ContentWidth = 460;
    static readonly Color Muted = Color.DimGray;

    readonly bool _install;
    readonly TrayPipeClient _client;
    readonly SynchronizationContext _ui = SynchronizationContext.Current!;
    readonly Label _title = new() { Font = new FontSpec("Segoe UI", 13f, 700) }, _subtitle = new() { Fore = Muted };
    readonly Column _welcomePage = Page(), _installPage = Page(), _pairPage = Page(), _finishPage = Page();
    readonly Label _welcomeText = new();
    readonly Progress _installBar = new(ContentWidth, 18) { Margin = new Pad(0, 22, 0, 8) };
    readonly Label _installStatus = new();
    // What the installer said, when it failed.
    readonly Edit _installLog = new() { Multiline = true, ReadOnly = true, Width = ContentWidth, Height = 190, Margin = new Pad(0, 8, 0, 4), Visible = false };
    readonly Edit _server = new() { Margin = new Pad(0, 3, 0, 3) };
    readonly Edit _code = new() { Upper = true, Margin = new Pad(0, 3, 0, 3) };
    readonly Column _accounts = new() { Margin = new Pad(8, 0, 0, 4) };
    readonly Label _accountsNote = new();
    readonly Check _extension = new("Install and enable the KidsCtrl YouTube extension in Firefox (recommended)", true) { Margin = new Pad(0, 4, 0, 2) };
    readonly Check _installFirefox = new("Install Firefox and make it the default browser (recommended)", true) { Margin = new Pad(0, 4, 0, 2) };
    readonly Label _installFirefoxNote = new();
    readonly Label _firefoxNote = new();
    readonly Label _status = new();
    readonly Label _finishHead = new(), _finishText = new();
    readonly Progress _finishBar = new(ContentWidth, 18) { Margin = new Pad(0, 10, 0, 8), Visible = false };
    readonly Button _pairAgain = new("Pair this PC with a different server…") { Align = Align.Left, Margin = new Pad(0, 14, 0, 4), Visible = false };
    readonly Label _timeZoneNote = new();
    readonly Button _next = new(), _close = new(), _help = new("Help", () => TrayContext.OpenHelp("/get-started/install-on-a-pc"));
    readonly UiTimer _pairTimeout, _progress;
    readonly IntPtr _bigIcon, _smallIcon;
    readonly string? _me = WindowsIdentity.GetCurrent().User?.Value;
    readonly string? _installedVersion = InstalledVersion();
    Step _step;
    bool _clientStarted, _installed, _installFailed;
    bool _accountsLoaded, _firefoxInstalled = true, _timeZoneAsked;
    TrayStatus? _lastStatus;
    DateTimeOffset? _pairedAt;

    /// <summary>For KidsCtrl-Setup.exe: 1 when the wizard was to install KidsCtrl and did not (cancelled or failed).</summary>
    public int ExitCode => _install && !_installed ? 1 : 0;

    /// <param name="install">The whole wizard: install KidsCtrl from this program's folder first.</param>
    public SetupForm(string? server, string? code, bool install = false)
    {
        _install = install;
        Font = new FontSpec("Segoe UI", 9.5f);
        BuildWelcome();
        BuildInstalling();
        BuildPair(server, code);
        BuildFinish();

        // The steps share one area, as tall as the tallest one. Only the current one is shown.
        var pages = new Column(_welcomePage, _installPage, _pairPage, _finishPage)
            { Padding = new Pad(16, 14, 16, 12), MinWidth = ContentWidth + 32, MinHeight = 400 };
        Root.Add(BuildHeader(), pages, BuildFooter());

        _client = new TrayPipeClient(_ui, TrayMessage.RoleSetup);
        _client.RegisterResult += OnResult;
        _client.StatusChanged += OnStatus;
        _client.SetupReceived += OnSetup;
        _client.Result += OnTimeZoneResult;
        _client.Error += (blockId, message) => { if (blockId is null) Say(message, error: true); };
        _pairTimeout = new UiTimer((int)PairTimeout.TotalMilliseconds, () =>
        {
            _pairTimeout!.Stop();
            Say("Error, KidsCtrl didn't respond. Try again.", error: true);
            _next.Enabled = true;
        });
        _progress = new UiTimer(2000, () => _ = _client.RequestStatus());
        Go(_install ? Step.Welcome : Step.Pair);

        // In the middle of the screen with the pointer.
        var area = Ui.AtCursor().WorkArea;
        Create(Caption, WS_POPUP | WS_CAPTION | WS_SYSMENU, WS_EX_DLGMODALFRAME, IntPtr.Zero, area.Location);
        var size = Bounds.Size;
        MoveTo(area.X + Math.Max(0, (area.Width - size.Width) / 2), area.Y + Math.Max(0, (area.Height - size.Height) / 2));
        _bigIcon = TrayIcon.Create(GetSystemMetricsForDpi(SM_CXICON, (uint)Dpi));
        _smallIcon = TrayIcon.Create(GetSystemMetricsForDpi(SM_CXSMICON, (uint)Dpi));
        SetIcon(_bigIcon, _smallIcon);
        if (_step == Step.Pair) (_server.Text.Length == 0 ? _server : _code).Focus();
        Closed += () =>
        {
            _progress.Stop();
            _pairTimeout.Stop();
            _client.Dispose();
            DestroyIcon(_bigIcon);
            DestroyIcon(_smallIcon);
        };
        if (!_install) _ = LoadPairAsync();
    }

    // ------------------------------------------------------------------ layout

    static Column Page() => new() { Width = ContentWidth, Visible = false };

    static Label Line(string text, int top = 0, bool bold = false) => Line(new Label(), text, top, bold);

    static Label Line(Label label, string text, int top = 0, bool bold = false, bool muted = false)
    {
        label.Text = text;
        label.MaxWidth = ContentWidth;
        label.Margin = new Pad(0, top, 0, 4);
        if (bold) label.Font = new FontSpec("Segoe UI", 9.5f, 700);
        if (muted) label.Fore = Muted;
        return label;
    }

    Node BuildHeader()
    {
        // The logo, drawn from the .ico file at the size it gets, so that it stays sharp on a scaled screen.
        var logo = new Picture(44, 44, (dc, r) =>
        {
            var icon = TrayIcon.Create(r.Width);
            DrawIcon(dc, icon, r);
            DestroyIcon(icon);
        }) { Margin = new Pad(16, 16, 12, 16) };
        _subtitle.Margin = new Pad(2, 4, 0, 0);
        return new Column(new Row(logo, new Column(_title, _subtitle) { Margin = new Pad(0, 0, 16, 0) }) { Align = Align.Left })
            { Back = Color.White, MinHeight = 76 };
    }

    Node BuildFooter()
    {
        foreach (var button in new[] { _help, _next, _close })
        {
            button.MinSize = new Size(96, 30);
            button.Margin = new Pad(8, 0, 0, 0);
        }
        _next.Click = OnNext;
        _close.Click = Close;
        // An etched line, then the buttons at the right.
        var line = new Picture(0, 2, (dc, r) =>
        {
            var top = RECT.From(r with { Height = r.Height / 2 });
            var bottom = RECT.From(Rectangle.FromLTRB(r.Left, r.Top + r.Height / 2, r.Right, r.Bottom));
            FillRect(dc, ref top, Brush(Color.FromArgb(160, 160, 160)));
            FillRect(dc, ref bottom, Brush(Color.White));
        });
        return new Column(line, new Row(_help, _next, _close) { Align = Align.Right, Margin = new Pad(12, 8, 12, 8) });
    }

    void BuildWelcome()
    {
        var now = TrayPipeClient.ThisVersion;
        _welcomePage.Add(Line(_welcomeText, _installedVersion is null
            ? "This installs KidsCtrl and connects this PC to your KidsCtrl server."
            : _installedVersion == now
                ? $"KidsCtrl {now} already installed. Click Update below to continue."
                : $"This will update KidsCtrl from {_installedVersion} to {now}. Existing settings are kept."));
        if (_installedVersion != null) return;
        _welcomePage.Add(Line("Have these ready:", 12, bold: true));
        foreach (var need in new[]
                 {
                     "A pairing code from the parent page (Add a PC). It works once, for an hour.",
                     "A Windows account for each child (a standard account is best).",
                 })
        {
            var item = Line("•  " + need, 2);
            item.Margin = new Pad(10, 2, 0, 2);
            item.MaxWidth = ContentWidth - 10;
            _welcomePage.Add(item);
        }
        _welcomePage.Add(Line(new Label(), "The PC starts in audit mode: nothing is blocked until you switch it to Enforce on the parent page.", 12, muted: true));
    }

    void BuildInstalling()
    {
        _installPage.Add(_installBar, Line(_installStatus, "Getting ready…", muted: true), _installLog);
    }

    void BuildPair(string? server, string? code)
    {
        _server.Text = server ?? "";
        _code.Text = code ?? "";
        Line(_accountsNote, "Loading accounts…", muted: true);
        Line(_firefoxNote, "", muted: true);
        _installFirefox.Click = DescribeFirefoxInstall;
        Line(_installFirefoxNote, "", muted: true);
        _installFirefox.Visible = _installFirefoxNote.Visible = false;
        Line(_status, "", 8, muted: true);

        _pairPage.Add(Line("Enter your KidsCtrl server's address and a pairing code from the parent page (Add a PC)."));
        _pairPage.Add(Line("Server address (e.g. kidsctrl.home:9000)", 8));
        _pairPage.Add(_server);
        _pairPage.Add(Line("Pairing code (e.g. ABCD-EFGH-JKMN)", 8));
        _pairPage.Add(_code);
        _pairPage.Add(Line("Who are the children on this PC?", 12, bold: true));
        _pairPage.Add(Line("Rules apply to the accounts you tick. Don't tick your own account unless a child uses it too."));
        _pairPage.Add(_accounts);
        _pairPage.Add(_accountsNote);
        _pairPage.Add(Line("Firefox", 12, bold: true));
        _pairPage.Add(_installFirefox, _installFirefoxNote);
        _pairPage.Add(_extension);
        _pairPage.Add(_firefoxNote);
        _pairPage.Add(_status);
    }

    void BuildFinish()
    {
        _pairAgain.Click = async () => await ShowPairAsync();
        _finishPage.Add(Line(_finishHead, "", 4, bold: true), _finishBar, Line(_finishText, "", 4), _pairAgain, Line(_timeZoneNote, "", 10, muted: true));
    }

    void Go(Step step)
    {
        _step = step;
        _welcomePage.Visible = step == Step.Welcome;
        _installPage.Visible = step == Step.Installing;
        _pairPage.Visible = step == Step.Pair;
        _finishPage.Visible = step == Step.Finish;
        // Installed already: another version (an update), or this one (installed again).
        bool again = _installedVersion == TrayPipeClient.ThisVersion, update = _installedVersion != null && !again;
        (_title.Text, _subtitle.Text) = step switch
        {
            Step.Welcome => (update ? "Update KidsCtrl" : again ? "KidsCtrl is already installed" : "Welcome to KidsCtrl", $"Setup for a child's PC, version {TrayPipeClient.ThisVersion}"),
            Step.Installing => (update || again ? "Updating KidsCtrl" : "Installing KidsCtrl", "This takes a minute or two."),
            Step.Pair => ("Pair this PC", "Connect it to your family's KidsCtrl server."),
            _ => (_title.Text, _subtitle.Text), // Finish says its own
        };
        bool hasNext = step is Step.Welcome or Step.Pair;
        _next.Visible = hasNext;
        _next.Enabled = true;
        _next.Text = step == Step.Pair ? "Pair this PC" : update || again ? "Update" : "Install";
        _close.Text = step switch { Step.Welcome or Step.Installing => "Cancel", Step.Finish => "Finish", _ => "Close" };
        _close.Enabled = step != Step.Installing;
        // Enter presses Next while there is one, else Close.
        var accept = hasNext ? _next : _close;
        (_next.Default, _close.Default) = (hasNext, !hasNext);
        Accept = () => { if (accept.Enabled && accept.Visible) accept.Click?.Invoke(); };
        if (step == Step.Pair) (_server.Text.Length == 0 ? _server : _code).Focus();
    }

    async void OnNext()
    {
        if (_step == Step.Welcome) await InstallAsync();
        else if (_step == Step.Pair) await PairAsync();
    }

    /// <summary>A window that grew past the bottom of the screen moves up.</summary>
    protected override void Sized()
    {
        var area = Ui.Of(this).WorkArea;
        var bounds = Bounds;
        if (bounds.Bottom > area.Bottom) MoveTo(bounds.X, Math.Max(area.Top, area.Bottom - bounds.Height));
    }

    protected override bool CanClose()
    {
        // Program files are being replaced: it ends by itself.
        if (_step == Step.Installing && !_installFailed) return false;
        if (_install && _installed && _step == Step.Pair && _pairedAt is null && _lastStatus is not { Registered: true, Removed: false })
            return Ui.Message("This PC isn't paired yet, so no rules apply.\n\n" +
                              "Close setup anyway? To pair later, right-click the KidsCtrl tray icon and choose \"Set up this PC…\".",
                       Caption, MB_YESNO | MB_ICONWARNING | MB_DEFBUTTON2, this) == IDYES;
        return true;
    }

    // ------------------------------------------------------------------ installing

    async Task InstallAsync()
    {
        Go(Step.Installing);
        var (exitCode, output) = await Task.Run(RunInstaller);
        if (IsDisposed) return;
        if (exitCode != 0) { InstallFailed(output); return; }
        _installed = true;

        // The service just started: wait for it, then for what it knows about the pairing.
        _installStatus.Text = "Starting KidsCtrl…";
        StartClient();
        if (!await _client.WaitConnectedAsync(ConnectTimeout))
        {
            InstallFailed(output + Environment.NewLine + "KidsCtrl was installed but isn't responding. Restart the PC, and run setup again if the KidsCtrl tray icon doesn't appear.");
            return;
        }
        var until = DateTime.UtcNow + PairingKnownTimeout;
        while (DateTime.UtcNow < until && !IsDisposed)
        {
            await _client.RequestStatus();
            await Task.Delay(500);
            // Not paired, removed, or the server answered: nothing more to wait for.
            if (_lastStatus is { Registered: false } or { Removed: true } or { Connected: true }) break;
        }
        if (IsDisposed) return;
        if (_lastStatus is { Registered: true, Removed: false } paired) ShowUpdated(paired);
        else await ShowPairAsync();
    }

    /// <summary>Shows each line it prints. Returns its exit code and everything it said.</summary>
    (int ExitCode, string Output) RunInstaller()
    {
        var agent = Path.Combine(AppContext.BaseDirectory, "kidsctrl-agent.exe");
        if (!File.Exists(agent)) return (1, "This setup is incomplete. Download it again from your KidsCtrl server.");
        var output = new StringBuilder();
        void Heard(string? data)
        {
            if (data is null || Clean(data) is not { Length: > 0 } line) return;
            lock (output) output.AppendLine(line);
            _ui.Post(_ => { if (!IsDisposed) _installStatus.Text = line; }, null);
        }
        try
        {
            var psi = new ProcessStartInfo(agent)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = AppContext.BaseDirectory,
            };
            psi.ArgumentList.Add("install");
            psi.ArgumentList.Add("--no-setup-window");
            using var p = Process.Start(psi)!;
            p.OutputDataReceived += (_, e) => Heard(e.Data);
            p.ErrorDataReceived += (_, e) => Heard(e.Data);
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            if (!p.WaitForExit(InstallTimeout))
            {
                try { p.Kill(); } catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
                lock (output) return (1, output + "Installing KidsCtrl took too long. Restart this PC and run setup again.");
            }
            p.WaitForExit();
            lock (output) return (p.ExitCode, output.ToString());
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            return (1, "KidsCtrl's installer could not be started: " + ex.Message);
        }
    }

    /// <summary>Without colour codes.</summary>
    static string Clean(string s) => Regex.Replace(s, @"\x1B\[[0-9;]*m", "").Trim();

    void InstallFailed(string output)
    {
        _installFailed = true;
        Go(Step.Installing);
        _title.Text = _installed ? "KidsCtrl isn't running yet" : "KidsCtrl could not be installed";
        _subtitle.Text = _installed ? "It was installed but isn't responding." : "This is what the installer said.";
        _installBar.Visible = _installStatus.Visible = false;
        _installLog.Text = output.Trim().ReplaceLineEndings(Environment.NewLine);
        _installLog.Visible = true;
        _installLog.SelectNone();
        _close.Text = "Close";
        _close.Enabled = true;
    }

    /// <summary>An update of a paired PC has nothing else to set up.</summary>
    void ShowUpdated(TrayStatus status)
    {
        Go(Step.Finish);
        _title.Text = "KidsCtrl is up to date";
        _subtitle.Text = $"Version {TrayPipeClient.ThisVersion} is running on this PC.";
        _finishHead.Text = status.Connected
            ? $"This PC is still paired with {status.ServerUrl}."
            : $"This PC is paired with {status.ServerUrl}, which can't be reached right now.";
        _finishText.Text = "Its settings are unchanged. Nothing else to set up.";
        _pairAgain.Visible = true;
    }

    /// <summary>For example "0.13.1". Null when its service is not there.</summary>
    static string? InstalledVersion()
    {
        try
        {
            using var service = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64).OpenSubKey(@"SYSTEM\CurrentControlSet\Services\KidsCtrlAgent");
            if (service is null) return null;
            var agent = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "KidsCtrl", "kidsctrl-agent.exe");
            var v = FileVersionInfo.GetVersionInfo(agent);
            return $"{v.FileMajorPart}.{v.FileMinorPart}.{v.FileBuildPart}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ pairing

    void StartClient()
    {
        if (_clientStarted) return;
        _clientStarted = true;
        _client.Start();
    }

    Task ShowPairAsync()
    {
        _pairAgain.Visible = false;
        Go(Step.Pair);
        return LoadPairAsync();
    }

    /// <summary>This PC's accounts and whether Firefox is there.</summary>
    async Task LoadPairAsync()
    {
        StartClient();
        if (await _client.WaitConnectedAsync(ConnectTimeout)) { await _client.RequestSetup(); await _client.RequestStatus(); }
        else _accountsNote.Text = "Error, KidsCtrl isn't running. Restart the PC and try again.";
    }

    /// <summary>Standard accounts are ticked. Administrators and the person setting up are not.</summary>
    void OnSetup(SetupInfo info)
    {
        _accounts.Clear();
        var accounts = info.Accounts.Where(a => !a.Disabled).OrderBy(a => a.IsAdmin).ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var a in accounts)
        {
            bool you = string.Equals(a.Sid, _me, StringComparison.OrdinalIgnoreCase);
            // '&' would mark a shortcut key in a check box's text, so it is doubled to show as written.
            _accounts.Add(new Check((a.Name + (a.IsAdmin ? " (administrator)" : "") + (you ? " — you" : "")).Replace("&", "&&"), !a.IsAdmin && !you)
                { Tag = a.Sid, Margin = new Pad(0, 1, 0, 1), Align = Align.Left });
        }
        _accountsLoaded = accounts.Count > 0;
        _accountsNote.Text = _accountsLoaded
            ? "You can change this later on the parent page (the PC's Overview)."
            : "Couldn't read this PC's accounts, so its standard accounts will be the children. You can change that on the parent page.";
        _firefoxInstalled = info.FirefoxInstalled;
        _firefoxNote.Text = "Installed for every account, and can't be removed. Blocks YouTube Shorts, channels you haven't allowed, and websites you block.";
        _installFirefox.Visible = _installFirefoxNote.Visible = !_firefoxInstalled;
        DescribeFirefoxInstall();
    }

    void DescribeFirefoxInstall() => _installFirefoxNote.Text = _installFirefox.Checked
        ? "Firefox isn't installed. KidsCtrl downloads it from Mozilla and installs it for every account. Other browsers, " +
          "such as Chrome and Edge, are then blocked for the children. Many KidsCtrl features work only in Firefox: " +
          "website filtering, YouTube controls and website activity."
        : "Firefox won't be installed, and other browsers stay allowed. Website filtering, YouTube controls and website " +
          "activity won't work. You can install Firefox later from the parent page.";

    async Task PairAsync()
    {
        var server = _server.Text.Trim();
        var code = _code.Text.Trim();
        if (server.Length == 0 || code.Length == 0) { Say("Enter both the server address and the pairing code.", error: true); return; }
        if (!Elevation.IsElevated())
        {
            // The elevated copy opens with the address and code filled in. The choices are asked again there.
            if (Elevation.StartSetupElevated(server, code)) Close();
            else Say("Setting up this PC needs administrator approval.", error: true);
            return;
        }
        _next.Enabled = false;
        Say("Connecting…", error: false);
        if (!await _client.WaitConnectedAsync(ConnectTimeout))
        {
            Say("Error, KidsCtrl isn't running. Restart the PC and try again.", error: true);
            _next.Enabled = true;
            return;
        }
        Say("Pairing…", error: false);
        var children = _accountsLoaded
            ? _accounts.Items.OfType<Check>().Where(c => c.Checked).Select(c => (string)c.Tag!).ToList()
            : null;
        bool? installFirefox = _firefoxInstalled ? null : _installFirefox.Checked;
        if (!await _client.Register(server, code, children, _extension.Checked, installFirefox))
        {
            Say("Error, lost the connection to KidsCtrl. Try again.", error: true);
            _next.Enabled = true;
            return;
        }
        _pairTimeout.Start();
    }

    void OnResult(bool ok, string? message)
    {
        _pairTimeout.Stop();
        if (!ok)
        {
            Say(message ?? "Pairing failed.", error: true);
            _next.Enabled = true;
            return;
        }
        _pairedAt = DateTimeOffset.UtcNow;
        Go(Step.Finish);
        _title.Text = "Almost done";
        _subtitle.Text = "Scanning this PC's programs…";
        _finishHead.Text = (message ?? "This PC is paired.") +
                           (!_firefoxInstalled && _installFirefox.Checked ? " KidsCtrl installs Firefox in the background." : "");
        _finishText.Text = ScanningText;
        _finishBar.Visible = true;
        _close.Text = "Close";
        _progress.Start();
    }

    void OnStatus(TrayStatus s)
    {
        _lastStatus = s;
        if (_pairedAt is not DateTimeOffset paired)
        {
            // A PC set up already: say so, because pairing again makes it a new PC on the parent page.
            if (_step == Step.Pair && s.Registered && !s.Removed && _next.Enabled && _status.Text.Length == 0)
                Say($"This PC is already paired with {s.ServerUrl}. Pairing it again adds it to the parent page as a new PC.", error: false);
            else if (_step == Step.Pair && s.Registered && s.Removed && _next.Enabled && _status.Text.Length == 0)
                Say($"This PC was removed on the parent page of {s.ServerUrl}. Pair it again to use KidsCtrl here.", error: false);
            return;
        }
        if (s.TimeZoneMatches == false && s.FamilyTimeZone != null && !_timeZoneAsked) AskTimeZone(s);
        if (s.Scanning) return;
        if (s.LastScan is DateTimeOffset done && done >= paired.AddMinutes(-1))
        {
            _title.Text = "KidsCtrl is set up";
            _subtitle.Text = "This PC is paired and its programs are on the parent page.";
            _finishBar.Visible = false;
            _finishText.Text = "Done. Nothing is blocked until you switch this PC to Enforce on the parent page. " +
                               "Check its programs and accounts there first.\n\n" +
                               "The KidsCtrl tray icon shows it's running.";
            _close.Text = "Finish";
            // Ask only until the time zone question is settled. The first policy can come after the scan.
            if (_timeZoneAsked || s.TimeZoneMatches != null) _progress.Stop();
        }
    }

    /// <summary>Offers to change it, once.</summary>
    async void AskTimeZone(TrayStatus s)
    {
        _timeZoneAsked = true;
        var family = s.FamilyTimeZoneName ?? s.FamilyTimeZone;
        var answer = Ui.Message($"This PC's time zone is {s.TimeZoneName ?? "a different one"}, but your family's is {family}.\n\n" +
                                "Change this PC to the family's time zone?",
            "KidsCtrl: time zone", MB_YESNO | MB_ICONQUESTION, this);
        if (answer == IDYES)
        {
            _timeZoneNote.Text = "Changing the time zone…";
            await _client.SetTimeZone();
        }
        else _timeZoneNote.Text = "Time zone not changed. You can fix it later on the parent page.";
    }

    void OnTimeZoneResult(bool ok, string? message)
    {
        _timeZoneNote.Fore = ok ? Color.SeaGreen : Color.Firebrick;
        _timeZoneNote.Text = ok ? "This PC now uses the family's time zone." : "The time zone couldn't be changed: " + message;
    }

    // No counts while scanning: the number of files means nothing to a parent and only invites worry.
    const string ScanningText = "Scanning this PC's programs. This can take a few minutes: " +
                                "don't restart or sign out until it says Done.";

    void Say(string text, bool error)
    {
        _status.Text = text;
        _status.Fore = error ? Color.Firebrick : Color.SeaGreen;
    }
}
