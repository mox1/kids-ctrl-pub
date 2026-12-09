using KidsCtrl.Shared;
using KidsCtrl.Tray;

// The downtime screen, started by the service in a child's session. First, before anything creates a window, because its
// windows must go to a desktop of its own (see DowntimeScreen).
if (args.Contains("--downtime")) return DowntimeScreen.Run();

// A crash is reported to the PC's debugging log before the process ends. The service then starts the tray again.
// --install: the whole setup wizard from KidsCtrl-Setup.exe, which installs KidsCtrl from the unpacked folder first.
// --setup: the same window on an installed PC, starting at pairing.
bool install = args.Contains("--install");
bool setup = install || args.Contains("--setup");
AppDomain.CurrentDomain.UnhandledException += (_, e) =>
    TrayPipeClient.LogOnce(setup ? TrayMessage.RoleSetup : TrayMessage.RoleTray, LogLevels.Error,
        "The KidsCtrl " + (setup ? "setup window" : "tray") + " crashed: " + e.ExceptionObject);

string? server = OptValue(args, "--server");
string? code = OptValue(args, "--code");

// The AI-Chat shortcut: open the chat page in Firefox, then end (no tray icon).
if (args.Contains("--chat")) return ChatLauncher.Run();
// Up front, so that the pipe client can post to the UI thread from the start.
Ui.Init();

if (setup)
{
    // Installing needs an administrator from the first step.
    if (install && !Elevation.IsElevated()) return Elevation.StartSetupElevated(server, code, install: true) ? 0 : 1;
    // Setup runs alone: no tray icon and no block cards, because it usually runs elevated and the session's normal tray
    // shows those. It ends when the window closes.
    var form = new SetupForm(server, code, install);
    form.Closed += Ui.Exit;
    form.Show();
    Ui.Run();
    // For KidsCtrl-Setup.exe: 1 when KidsCtrl was not installed (cancelled or failed).
    return form.ExitCode;
}

// One tray per session, or there would be a second icon and duplicate cards. Exit code 3 tells the service (TrayKeeper)
// that another copy runs, so this one closing is no news.
using var single = new Mutex(true, $@"Local\KidsCtrl.Tray.{Environment.UserName}", out bool firstInstance);
if (!firstInstance) return 3;
using (new TrayContext()) Ui.Run();
return 0;

static string? OptValue(string[] args, string name)
{
    int i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}
