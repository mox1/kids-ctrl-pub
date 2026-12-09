using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using KidsCtrl.Shared;

namespace KidsCtrl.Tray;

/// <summary>
/// "kidsctrl-tray --downtime": the downtime screen. The service starts it as the child while downtime locks the PC, and
/// tells it to close when downtime ends. It shows its own desktop (<see cref="DesktopSwitch"/>) with a full-screen window
/// on every monitor. All decisions are the service's.
///   - Every 250 ms: if the child's desktop is back (Task Manager from Ctrl+Alt+Del), it switches back. Windows' own
///     screens (lock, Ctrl+Alt+Del, screen saver) are left alone, because Windows returns to the downtime desktop after them.
///   - Every 2 s it tells the service whether it is in front. The service replaces a screen that is not.
///   - It mutes the session's programs while it is up, and unmutes them when it closes.
///   - Without the service for 2 minutes (KidsCtrl uninstalled) it closes, so it never strands the child.
/// </summary>
public static class DowntimeScreen
{
    /// <summary>The service restarts within seconds when it can.</summary>
    static readonly TimeSpan ServiceGoneAfter = TimeSpan.FromMinutes(2);

    public static int Run()
    {
        // One screen per session. A second one (from a restarted service) waits here and takes over when the first closes,
        // if downtime is still on, because the first can close when the service goes away.
        using var mutex = new Mutex(false, @"Local\KidsCtrl.Downtime");
        bool waited = false;
        try
        {
            if (!mutex.WaitOne(0))
            {
                waited = true;
                mutex.WaitOne();
            }
        }
        catch (AbandonedMutexException) { /* the first one crashed: carry on */ }
        try
        {
            if (waited && !ServiceSaysDowntime()) return 0;
            var desktop = DesktopSwitch.Create();
            if (desktop == IntPtr.Zero)
            {
                Log($"Could not create the downtime desktop (error {Marshal.GetLastPInvokeError()})");
                return 2;
            }
            int result = 0;
            // The UI runs on a fresh thread so that its windows go to the downtime desktop: a thread can change desktops only
            // while it has no window. It stays in the default multi-threaded COM apartment, because a single-threaded one
            // gets a hidden COM window at thread start and SetThreadDesktop then fails. The windows need no STA.
            var ui = new Thread(() =>
            {
                if (!DesktopSwitch.UseOnThisThread(desktop))
                {
                    Log($"Could not move the screen to the downtime desktop (error {Marshal.GetLastPInvokeError()})");
                    result = 3;
                    return;
                }
                try
                {
                    Ui.Init();
                    var screen = new DowntimeContext(desktop, ServiceGoneAfter);
                    Ui.Run();
                    GC.KeepAlive(screen);
                }
                catch (Exception ex)
                {
                    Log("The downtime screen failed: " + ex);
                    DesktopSwitch.ShowDefault();
                    result = 4;
                }
            });
            ui.Start();
            ui.Join();
            DesktopSwitch.Close(desktop);
            return result;
        }
        finally { mutex.ReleaseMutex(); }
    }

    /// <summary>No answer (no service) is a no.</summary>
    static bool ServiceSaysDowntime()
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", TrayMessage.PipeName, PipeDirection.InOut);
            pipe.Connect(3000);
            using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 1024, leaveOpen: true);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };
            writer.WriteLine(new TrayMessage { Type = TrayMessage.Hello, Role = TrayMessage.RoleDowntime, TrayVersion = TrayPipeClient.ThisVersion }.ToJson());
            var until = Environment.TickCount64 + 5000;
            while (Environment.TickCount64 < until)
            {
                var line = reader.ReadLineAsync();
                if (!line.Wait((int)Math.Max(1, until - Environment.TickCount64)) || line.Result is null) return false;
                if (TrayMessage.Parse(line.Result) is { Type: TrayMessage.DowntimeType, Downtime: { } notice }) return notice.State.Active;
            }
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException or AggregateException) { }
        return false;
    }

    /// <summary>
    /// To the PC's debugging log through the service (which otherwise only sees that the screen closed), and to
    /// %TEMP%\kidsctrl-downtime.log.
    /// </summary>
    static void Log(string message)
    {
        TrayPipeClient.LogOnce(TrayMessage.RoleDowntime, LogLevels.Error, message);
        try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "kidsctrl-downtime.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}"); }
        catch { /* nowhere else to report it */ }
    }
}

sealed class DowntimeContext
{
    readonly IntPtr _desktop;
    readonly TimeSpan _serviceGoneAfter;
    readonly TrayPipeClient _client;
    readonly List<DowntimeForm> _forms = new();
    readonly DowntimeForm _main;
    readonly UiTimer _watch;
    readonly UiTimer _heartbeat;
    readonly HashSet<string> _muted = new(StringComparer.Ordinal);
    readonly CancellationTokenSource _stop = new();
    bool _onTop;
    bool _closing;
    bool _muteFailureLogged;
    DowntimeNotice? _notice;

    public DowntimeContext(IntPtr desktop, TimeSpan serviceGoneAfter)
    {
        _desktop = desktop;
        _serviceGoneAfter = serviceGoneAfter;
        _client = new TrayPipeClient(SynchronizationContext.Current!, TrayMessage.RoleDowntime);

        var monitors = Ui.Monitors();
        var primary = monitors.FirstOrDefault(m => m.Primary, monitors.Count > 0 ? monitors[0] : Ui.Primary);
        _main = new DowntimeForm(primary.Bounds, main: true, _client);
        _forms.Add(_main);
        foreach (var monitor in monitors.Where(m => m != primary)) _forms.Add(new DowntimeForm(monitor.Bounds, main: false, _client));
        foreach (var f in _forms) f.Show(activate: f == _main);
        DesktopSwitch.Show(_desktop);
        _main.Activate();

        _client.DowntimeChanged += OnNotice;
        _client.UnlockResult += _main.ShowUnlockResult;
        _client.ExitRequested += () => Leave(null);
        _client.ConnectionChanged += connected => { _main.SetConnected(connected); if (connected) _ = _client.DowntimeShown(_onTop); };
        _client.Start();

        _watch = new UiTimer(250, Watch);
        _watch.Start();
        _heartbeat = new UiTimer(2000, () =>
        {
            if (_client.Connected) _ = _client.DowntimeShown(_onTop);
            else if (_client.Disconnected > _serviceGoneAfter) Leave(null);
            foreach (var f in _forms) f.Tick();
        });
        _heartbeat.Start();
        _ = Task.Run(MuteLoop);
    }

    /// <summary>Back from the child's desktop at once, never over Windows' own screens.</summary>
    void Watch()
    {
        if (_closing) return;
        var input = DesktopSwitch.InputDesktopName();
        bool onTop;
        if (DesktopSwitch.IsDefault(input))
        {
            onTop = DesktopSwitch.Show(_desktop);
            if (onTop) _main.Activate();
        }
        else onTop = true; // ours, or Windows' secure desktop (lock screen, Ctrl+Alt+Del), which returns to ours
        if (onTop != _onTop)
        {
            _onTop = onTop;
            if (_client.Connected) _ = _client.DowntimeShown(onTop);
        }
    }

    void OnNotice(DowntimeNotice notice)
    {
        _notice = notice;
        if (notice.MutedAudio is { Count: > 0 } before) lock (_muted) _muted.UnionWith(before);
        if (!notice.State.Active)
        {
            Leave(notice.State.UnlockRunning ? notice.State : null);
            return;
        }
        foreach (var f in _forms) f.ShowNotice(notice);
    }

    /// <summary>Every 2 s: mutes what started playing, and tells the service what is muted.</summary>
    async Task MuteLoop()
    {
        var reported = "";
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var newly = AudioMuter.MuteAll(Environment.ProcessId);
                string now;
                lock (_muted) { _muted.UnionWith(newly); now = string.Join("|", _muted.Order()); }
                if (now != reported && _client.Connected)
                {
                    List<string> list;
                    lock (_muted) list = _muted.ToList();
                    if (await _client.AudioMuted(list)) reported = now;
                }
            }
            catch (Exception ex)
            {
                // No audio device, or one went away: try next time. Logged once per screen.
                if (!_muteFailureLogged) { _muteFailureLogged = true; _ = _client.Log(LogLevels.Info, "Muting the sound for downtime failed: " + ex.Message); }
            }
            try { await Task.Delay(2000, _stop.Token); } catch { break; }
        }
    }

    /// <summary>Downtime is over or the service is gone: unmute, go back to the child's desktop, close.</summary>
    async void Leave(DowntimeState? unlocked)
    {
        if (_closing) return;
        _closing = true;
        _stop.Cancel();
        _watch.Stop();
        if (unlocked != null)
        {
            _main.ShowUnlocked(unlocked, _notice?.ClockOffsetMinutes ?? 0);
            await Task.Delay(1500);
        }
        List<string> muted;
        lock (_muted) muted = _muted.ToList();
        try { await Task.Run(() => AudioMuter.Unmute(muted)); } catch { }
        if (_client.Connected) await _client.AudioMuted([]);
        DesktopSwitch.ShowDefault();
        foreach (var f in _forms) f.AllowClose();
        _heartbeat.Stop();
        _client.Dispose();
        Ui.Exit();
    }
}
