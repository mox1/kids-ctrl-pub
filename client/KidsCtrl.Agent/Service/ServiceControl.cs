using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Text;
using KidsCtrl.Shared;
using Microsoft.Win32;

namespace KidsCtrl.Agent.Service;

/// <summary>The install, register, status and logs commands that the parent runs from an elevated terminal.</summary>
[SupportedOSPlatform("windows")]
public static class ServiceControl
{
    public const string InstallDir = @"C:\Program Files\KidsCtrl";
    public const string TrayExe = "kidsctrl-tray.exe";
    public const string AgentExe = "kidsctrl-agent.exe";
    // The service starts the tray now (TrayKeeper). Install removes this old Run value, which would start a second copy.
    const string RunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    const string RunValue = "KidsCtrlTray";

    /// <param name="openSetup">False when the setup wizard runs this (--no-setup-window), because it pairs by itself.</param>
    public static int Install(string? serverUrl, string? code, bool openSetup = true)
    {
        Util.RequireAdmin();
        var source = Path.GetDirectoryName(Environment.ProcessPath!)!;
        bool upgrade = ServiceExists();
        var agentPath = Path.Combine(InstallDir, AgentExe);
        // The watchdog task would start the service while its files are replaced, so it goes first and comes back after.
        Watchdog.RemoveTask();
        if (upgrade)
        {
            Util.Info("Stopping the running KidsCtrl service...");
            // Tell the running service that this stop is its own update, not someone switching it off.
            SendToService(new TrayMessage { Type = TrayMessage.PrepareUpdate }, TrayMessage.UpdateReady, TimeSpan.FromSeconds(4), quiet: true);
            Sc("stop", ServiceHost.ServiceName);
            WaitForState("STOPPED", TimeSpan.FromSeconds(20));
        }

        try
        {
            Util.Info($"Copying KidsCtrl to {InstallDir}...");
            var inUse = CopyFiles(source, InstallDir);
            if (!File.Exists(agentPath)) throw new UsageException($"{AgentExe} was not found next to this program, so it could not be installed.");

            if (!upgrade) CreateService(agentPath);
            // An update also restores the start type and the crash-restart settings.
            else { Watchdog.SetAutomatic(); SetRecovery(); }

            // The service starts and keeps the tray (TrayKeeper). An old Run value would start a second copy.
            RemoveRunValue();
            // The extension's live settings come through kidsctrl-agent.exe as Firefox's native-messaging host.
            NativeHost.Register(InstallDir, agentPath);

            if (inUse.Count > 0)
                Util.Info($"{string.Join(", ", inUse)} {(inUse.Count == 1 ? "was" : "were")} running; the service replaces the running copies with the new version.");
        }
        finally
        {
            // Start the service whatever happened above: the PC must never be left without it. If copying failed in an
            // upgrade, the previous version starts again. The watchdog task first, so that the service finds it.
            if (File.Exists(agentPath) && !Watchdog.InstallTask(agentPath, out var taskError))
                Util.Warn($"Could not create the scheduled task \"{Watchdog.TaskName}\" that turns the service back on if it is stopped or disabled: {taskError}");
            if (ServiceExists())
            {
                Util.Info("Starting the KidsCtrl service...");
                Sc("start", ServiceHost.ServiceName);
            }
        }
        Util.Ok(upgrade ? "KidsCtrl was updated." : "KidsCtrl was installed and started.");

        // Setup runs from the tray, because a session 0 service cannot show a window. With a server and code given, pair
        // now. Otherwise open the setup window, with the server filled in when given (KidsCtrl-Setup.exe knows it).
        if (!string.IsNullOrWhiteSpace(serverUrl) && !string.IsNullOrWhiteSpace(code))
            return Register(serverUrl!, code!);
        if (!openSetup) return 0;
        // A paired PC that is upgraded has nothing to set up. Pairing again would make it a new PC.
        if (upgrade && PairingAfterRestart() is { Registered: true, Removed: false } status)
        {
            Util.Info(status.Connected
                ? $"This PC is still paired with {status.ServerUrl}; there is nothing else to set up."
                : $"This PC is paired with {status.ServerUrl}, which isn't answering right now; it reconnects on its own.");
            return 0;
        }
        LaunchTraySetup(serverUrl);
        Util.Info("A setup window should open. If it doesn't, pair from this terminal instead:");
        Util.Info("  kidsctrl-agent register --server <server address> --code <pairing code>");
        Util.Info("The KidsCtrl tray icon appears for every signed-in user within a few seconds.");
        return 0;
    }

    public static int Uninstall()
    {
        Util.RequireAdmin();
        // First, because the watchdog task would turn the service back on while it is removed.
        Watchdog.RemoveTask();
        TrayMessage? ready = null;
        if (ServiceExists())
        {
            // Let the service tell the parent first (it waits up to 10 s for the server) and remove the Windows policies it
            // set in the child accounts.
            ready = SendToService(new TrayMessage { Type = TrayMessage.PrepareUninstall }, TrayMessage.UninstallReady, TimeSpan.FromSeconds(15), quiet: true);
            Sc("stop", ServiceHost.ServiceName);
            WaitForState("STOPPED", TimeSpan.FromSeconds(20));
            Sc("delete", ServiceHost.ServiceName);
        }
        RemoveRunValue();
        try { BrowserPolicies.Remove(m => Util.Info(m)); } catch (Exception ex) { Util.Warn("Could not remove browser policies: " + ex.Message); }
        try { AiChatShortcut.Apply(false, m => Util.Info(m)); } catch (Exception ex) { Util.Warn("Could not remove the AI-Chat shortcut: " + ex.Message); }
        try { TaskbarLayout.Apply(false, false, m => Util.Info(m)); } catch (Exception ex) { Util.Warn("Could not remove KidsCtrl's taskbar pins: " + ex.Message); }
        // The service could not (not running, or a remote session): remove KidsCtrl's values from every account here.
        if (ready?.Ok != true)
            try { UserPolicies.RemoveEverywhere(m => Util.Info(m)); }
            catch (Exception ex) { Util.Warn("Could not remove Windows' policies from the accounts: " + ex.Message); }
        NativeHost.Unregister();
        Util.Ok("KidsCtrl was removed. Its settings folder is left in place; delete C:\\ProgramData\\KidsCtrl by hand if you want it gone.");
        return 0;
    }

    public static int Register(string serverUrl, string code)
    {
        Util.RequireAdmin();
        if (!ServiceExists()) throw new UsageException("KidsCtrl isn't installed yet. Run: kidsctrl-agent install");
        // Pairing can take up to a minute when the server is slow.
        var reply = SendToService(new TrayMessage { Type = TrayMessage.Register, ServerUrl = serverUrl, PairingCode = code }, TrayMessage.RegisterResult, TimeSpan.FromSeconds(90));
        if (reply is null) throw new UsageException("The KidsCtrl service did not answer. Is it running? Check: sc query " + ServiceHost.ServiceName);
        if (reply.Ok == true) { Util.Ok(reply.Message ?? "This PC is paired."); return 0; }
        Util.Err(reply.Message ?? "Pairing failed.");
        return 1;
    }

    public static int Status()
    {
        var reply = SendToService(new TrayMessage { Type = TrayMessage.GetStatus }, TrayMessage.StatusType, TimeSpan.FromSeconds(5));
        if (reply?.Status is not { } s)
        {
            Util.Warn("The KidsCtrl service is not answering.");
            Console.WriteLine($"  Service installed: {ServiceExists()}");
            return 1;
        }
        Util.Head("KidsCtrl status");
        Console.WriteLine($"  Registered : {s.Registered}{(s.Registered ? $" with {s.ServerUrl}" : "")}");
        Console.WriteLine($"  Connected  : {s.Connected}");
        if (s.LastError is { Length: > 0 } error) Console.WriteLine($"  Last error : {error}");
        Console.WriteLine($"  PC name    : {s.DeviceName}");
        Console.WriteLine($"  Policy     : revision {s.Revision}, mode {(s.Mode is { } m ? KcJson.EnumName(m) : "-")}");
        Console.WriteLine($"  Agent      : {s.AgentVersion}");
        return 0;
    }

    public static int Logs(bool follow)
    {
        var path = Util.ServiceLogPath;
        if (!File.Exists(path))
        {
            // File.Exists is also false when the folder cannot be read. Only SYSTEM and elevated administrators can.
            if (!Util.IsAdmin()) { Util.Warn("The log can only be read from an elevated (Run as administrator) terminal."); return 1; }
            Util.Warn($"No log yet at {path}.");
            return 0;
        }
        long offset = 0;
        void Dump()
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            fs.Seek(offset, SeekOrigin.Begin);
            using var reader = new StreamReader(fs);
            var text = reader.ReadToEnd();
            offset = fs.Length;
            if (text.Length > 0) Console.Write(text);
        }
        Dump();
        if (!follow) return 0;
        Util.Info("\n(following; press Ctrl+C to stop)");
        var stop = new ManualResetEventSlim();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Set(); };
        while (!stop.Wait(500)) { try { Dump(); } catch { } }
        return 0;
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>
    /// LocalSystem, automatic start, restarted by Windows if it ends without a stop. The watchdog task also uses it when it
    /// finds the service deleted.
    /// </summary>
    public static void CreateService(string agentPath)
    {
        Run("sc.exe", $"create {ServiceHost.ServiceName} binPath= \"\\\"{agentPath}\\\" service\" start= auto obj= LocalSystem DisplayName= \"KidsCtrl Agent\"");
        Sc("description", ServiceHost.ServiceName, "Enforces KidsCtrl parental-control rules and reports to the family server.");
        SetRecovery();
    }

    static void SetRecovery() => Run("sc.exe", $"failure {ServiceHost.ServiceName} reset= 86400 actions= restart/5000/restart/10000/restart/30000");

    static void RemoveRunValue()
    {
        try
        {
            using var run = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64).OpenSubKey(RunKey, true);
            run?.DeleteValue(RunValue, false);
        }
        catch (Exception ex) { Util.Warn($"Could not remove the old tray start-up entry (HKLM\\{RunKey}\\{RunValue}): {ex.Message}"); }
    }

    public static bool ServiceExists()
    {
        try
        {
            using var svc = new System.ServiceProcess.ServiceController(ServiceHost.ServiceName);
            _ = svc.Status;
            return true;
        }
        catch { return false; }
    }

    static bool IsNetworkLogon()
    {
        using var me = System.Security.Principal.WindowsIdentity.GetCurrent();
        return me.Groups?.Contains(new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.NetworkSid, null)) == true;
    }

    static void WaitForState(string state, TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            try
            {
                using var svc = new System.ServiceProcess.ServiceController(ServiceHost.ServiceName);
                if (svc.Status.ToString().ToUpperInvariant() == state) return;
            }
            catch { return; }
            Thread.Sleep(300);
        }
    }

    /// <summary>
    /// Returns the names of the files that were in use. A running exe cannot be overwritten, but Windows lets it be renamed,
    /// so it is moved aside as *.old-... and the new file copied in. The service deletes the old copies later.
    /// </summary>
    static List<string> CopyFiles(string source, string dest)
    {
        var inUse = new List<string>();
        Directory.CreateDirectory(dest);
        if (Path.TrimEndingDirectorySeparator(source).Equals(Path.TrimEndingDirectorySeparator(dest), StringComparison.OrdinalIgnoreCase))
            return inUse; // already running from the install folder (upgrade in place from there)
        foreach (var file in Directory.EnumerateFiles(source))
        {
            var name = Path.GetFileName(file);
            if (name.EndsWith(".log", StringComparison.OrdinalIgnoreCase) || name.Equals("rules.json", StringComparison.OrdinalIgnoreCase)) continue;
            var target = Path.Combine(dest, name);
            try { File.Copy(file, target, overwrite: true); }
            catch (IOException) when (File.Exists(target))
            {
                File.Move(target, $"{target}.old-{DateTime.UtcNow.Ticks}");
                File.Copy(file, target);
                inUse.Add(name);
            }
        }
        return inUse;
    }

    /// <summary>
    /// Waits up to 15 s for the restarted service to hear from its server (connected, or the PC was removed), then returns
    /// what it has.
    /// </summary>
    static TrayStatus? PairingAfterRestart()
    {
        TrayStatus? last = null;
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < until)
        {
            last = SendToService(new TrayMessage { Type = TrayMessage.GetStatus }, TrayMessage.StatusType, TimeSpan.FromSeconds(5), quiet: true)?.Status ?? last;
            if (last is { Registered: false } or { Removed: true } or { Connected: true }) return last;
            Thread.Sleep(500);
        }
        return last;
    }

    static void LaunchTraySetup(string? serverUrl)
    {
        var tray = Path.Combine(InstallDir, TrayExe);
        if (!File.Exists(tray)) { Util.Warn($"{TrayExe} was not found, so setup can't open automatically."); return; }
        var server = serverUrl?.Trim().Replace("\"", "");
        var psi = new ProcessStartInfo(tray, string.IsNullOrEmpty(server) ? "--setup" : $"--setup --server \"{server}\"") { UseShellExecute = true };
        try { Process.Start(psi); }
        catch (Exception ex) { Util.Warn("Could not open the setup window: " + ex.Message); }
    }

    static void Sc(string verb, string service, string? arg = null) =>
        Run("sc.exe", arg is null ? $"{verb} {service}" : $"{verb} {service} \"{arg}\"");

    static void Run(string exe, string args)
    {
        using var p = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
        p.WaitForExit(30000);
    }

    /// <summary>Over the tray pipe, and waits for a reply of the given type.</summary>
    static TrayMessage? SendToService(TrayMessage message, string expectedReply, TimeSpan timeout, bool quiet = false)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", TrayMessage.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            pipe.Connect((int)timeout.TotalMilliseconds);
            // Written directly, not through a StreamWriter: disposing a writer flushes the pipe, which throws once the reader
            // closed it, and turned every good reply into "could not reach the service".
            pipe.Write(Encoding.UTF8.GetBytes(message.ToJson() + "\n"));
            using var reader = new StreamReader(pipe, Encoding.UTF8, false, 1024, leaveOpen: true);
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                var readTask = reader.ReadLineAsync();
                if (!readTask.Wait(TimeSpan.FromTicks(Math.Max(0, (deadline - DateTime.UtcNow).Ticks)))) break;
                var line = readTask.Result;
                if (line is null) break;
                var reply = TrayMessage.Parse(line);
                if (reply?.Type == expectedReply) return reply;
                if (reply?.Type == TrayMessage.Error) { Util.Err(reply.Message ?? "error"); return null; }
            }
            return null;
        }
        catch (TimeoutException) { return null; }
        // The pipe refuses network logons (TrayBroker), and SSH or remote PowerShell sessions are network logons.
        catch (UnauthorizedAccessException) when (!quiet && IsNetworkLogon())
        {
            throw new UsageException("The KidsCtrl service only takes commands from someone signed in at this PC, not over SSH or remote PowerShell. Run this in a terminal on the PC itself.");
        }
        catch (Exception ex) { if (!quiet) Util.Warn("Could not reach the KidsCtrl service: " + ex.Message); return null; }
    }
}
