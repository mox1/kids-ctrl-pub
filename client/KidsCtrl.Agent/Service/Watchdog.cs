using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Xml.Linq;
using KidsCtrl.Agent.Core;

namespace KidsCtrl.Agent.Service;

/// <summary>
/// Keeps the KidsCtrl service on (DESIGN.md §5, "The service, kept on"). Two halves look after each other:
///   - A scheduled task, "KidsCtrl Watchdog", runs "kidsctrl-agent watchdog" as SYSTEM every 15 minutes and after boot.
///     When the service is not running, it restores the Automatic start type, reinstalls a deleted service, and starts it
///     with what it found (<see cref="WatchdogStart"/>).
///   - The running service checks its start type every minute and the task every 15 minutes, and restores either.
/// Each repair is a warning in the debugging log, with the account that changed the start type when Windows' System log
/// names it. An administrator child can remove both halves (DESIGN.md §9): the point is that the parents can read it.
/// </summary>
[SupportedOSPlatform("windows")]
public static class Watchdog
{
    public const string TaskName = "KidsCtrl Watchdog";
    public const string Command = "watchdog";
    public const int EveryMinutes = 15;
    const string TaskNamespace = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    /// <summary>Only when the task did something.</summary>
    public static readonly string LogPath = Path.Combine(Util.DataDir, "logs", "watchdog.log");

    /// <summary>
    /// Runs whether or not anyone is signed in, also on battery, and catches up after the PC was off or asleep. Not hidden.
    /// </summary>
    static string TaskXml(string agentPath) => $"""
        <?xml version="1.0" encoding="UTF-16"?>
        <Task version="1.2" xmlns="{TaskNamespace}">
          <RegistrationInfo>
            <Author>KidsCtrl</Author>
            <Description>Checks every {EveryMinutes} minutes that the KidsCtrl service is running, and turns it back on if it was stopped, disabled or deleted. Removed by "kidsctrl-agent uninstall".</Description>
          </RegistrationInfo>
          <Triggers>
            <TimeTrigger>
              <Repetition>
                <Interval>PT{EveryMinutes}M</Interval>
                <StopAtDurationEnd>false</StopAtDurationEnd>
              </Repetition>
              <StartBoundary>2026-01-01T00:00:00</StartBoundary>
              <Enabled>true</Enabled>
            </TimeTrigger>
            <BootTrigger>
              <Enabled>true</Enabled>
              <Delay>PT3M</Delay>
            </BootTrigger>
          </Triggers>
          <Principals>
            <Principal id="Author">
              <UserId>S-1-5-18</UserId>
              <RunLevel>HighestAvailable</RunLevel>
            </Principal>
          </Principals>
          <Settings>
            <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
            <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
            <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
            <AllowHardTerminate>true</AllowHardTerminate>
            <StartWhenAvailable>true</StartWhenAvailable>
            <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
            <IdleSettings>
              <StopOnIdleEnd>false</StopOnIdleEnd>
              <RestartOnIdle>false</RestartOnIdle>
            </IdleSettings>
            <AllowStartOnDemand>true</AllowStartOnDemand>
            <Enabled>true</Enabled>
            <Hidden>false</Hidden>
            <RunOnlyIfIdle>false</RunOnlyIfIdle>
            <WakeToRun>false</WakeToRun>
            <ExecutionTimeLimit>PT5M</ExecutionTimeLimit>
            <Priority>7</Priority>
          </Settings>
          <Actions Context="Author">
            <Exec>
              <Command>{System.Security.SecurityElement.Escape(agentPath)}</Command>
              <Arguments>{Command}</Arguments>
            </Exec>
          </Actions>
        </Task>
        """;

    // ------------------------------------------------------------------ the scheduled task

    /// <summary>Whatever is there under its name is replaced.</summary>
    public static bool InstallTask(string agentPath, out string error)
    {
        error = "";
        var file = Path.Combine(Path.GetTempPath(), $"kidsctrl-watchdog-{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(file, TaskXml(agentPath), Encoding.Unicode);   // UTF-16 with its mark, as the header says
            var (code, output) = Exec("schtasks.exe", $"/Create /TN \"{TaskName}\" /XML \"{file}\" /F");
            if (code == 0) return true;
            error = output.Trim();
            return false;
        }
        catch (Exception ex) { error = ex.Message; return false; }
        finally { try { File.Delete(file); } catch { } }
    }

    /// <summary>Install removes it first, so it cannot start the old version mid-update. Uninstall removes it for good.</summary>
    public static void RemoveTask()
    {
        // A running run outlives its task and waits to start a stopping service again: end it first.
        try { Exec("schtasks.exe", $"/End /TN \"{TaskName}\""); } catch { }
        try { Exec("schtasks.exe", $"/Delete /TN \"{TaskName}\" /F"); } catch { }
    }

    public enum TaskState { Ok, Missing, Disabled, Changed, Unknown }

    /// <summary>There, enabled, and still running this program's watchdog.</summary>
    public static TaskState CheckTask(string agentPath)
    {
        try
        {
            var (code, output) = Exec("schtasks.exe", $"/Query /TN \"{TaskName}\" /XML");
            if (code != 0) return TaskState.Missing;
            int start = output.IndexOf("<Task", StringComparison.Ordinal);
            if (start < 0) return TaskState.Unknown;
            XNamespace ns = TaskNamespace;
            var task = XDocument.Parse(output[start..]).Root!;
            if (string.Equals(task.Element(ns + "Settings")?.Element(ns + "Enabled")?.Value.Trim(), "false", StringComparison.OrdinalIgnoreCase)) return TaskState.Disabled;
            var exec = task.Element(ns + "Actions")?.Elements(ns + "Exec").ToList() ?? [];
            bool ours = exec.Count == 1
                        && string.Equals(exec[0].Element(ns + "Command")?.Value.Trim().Trim('"'), agentPath, StringComparison.OrdinalIgnoreCase)
                        && exec[0].Element(ns + "Arguments")?.Value.Trim() == Command;
            bool triggers = task.Element(ns + "Triggers")?.Elements().Any(t => t.Element(ns + "Enabled")?.Value.Trim() != "false") == true;
            return ours && triggers ? TaskState.Ok : TaskState.Changed;
        }
        catch (Exception) { return TaskState.Unknown; }   // cannot tell: leave it alone rather than cry wolf
    }

    // ------------------------------------------------------------------ the service's start type

    /// <summary>Null when it cannot be read, for example while the service is being deleted.</summary>
    public static ServiceStartMode? StartType()
    {
        try
        {
            using var svc = new ServiceController(ServiceHost.ServiceName);
            return svc.StartType;
        }
        catch (Exception) { return null; }
    }

    public static bool SetAutomatic() => Exec("sc.exe", $"config {ServiceHost.ServiceName} start= auto").Code == 0;

    /// <summary>From Windows' System log.</summary>
    /// <param name="Account">"PC\name", when the log says.</param>
    /// <param name="From">Windows' own words, in Windows' language, for example "auto start".</param>
    public sealed record StartTypeChange(DateTimeOffset Time, string? Account, string? From, string? To);

    /// <summary>
    /// Changes since <paramref name="since"/> made by an account other than SYSTEM (KidsCtrl's own fixes are SYSTEM's),
    /// newest first, from Service Control Manager event 7040. Empty when the log cannot be read.
    /// </summary>
    public static List<StartTypeChange> StartTypeChanges(DateTimeOffset since)
    {
        var found = new List<StartTypeChange>();
        try
        {
            var query = new EventLogQuery("System", PathType.LogName,
                "*[System[Provider[@Name='Service Control Manager'] and (EventID=7040) and " +
                $"TimeCreated[@SystemTime>='{since.UtcDateTime:yyyy-MM-ddTHH:mm:ss.fffZ}']]]") { ReverseDirection = true };
            using var reader = new EventLogReader(query);
            for (int read = 0; read < 200 && found.Count < 10; read++)
            {
                using var e = reader.ReadEvent();
                if (e is null) break;
                // The display name, the old and new start type, the service's name.
                var values = e.Properties.Select(p => p.Value?.ToString()).ToList();
                if (!values.Any(v => string.Equals(v, ServiceHost.ServiceName, StringComparison.OrdinalIgnoreCase))) continue;
                if (e.UserId is { } sid && sid.IsWellKnown(WellKnownSidType.LocalSystemSid)) continue;
                string? account = null;
                try { account = e.UserId?.Translate(typeof(NTAccount)).Value; } catch { account = e.UserId?.Value; }
                found.Add(new(e.TimeCreated is { } t ? new DateTimeOffset(t) : DateTimeOffset.UtcNow, account, values.ElementAtOrDefault(1), values.ElementAtOrDefault(2)));
            }
        }
        catch (Exception) { /* the log is unavailable or was cleared: say what is known without it */ }
        return found;
    }

    // ------------------------------------------------------------------ "kidsctrl-agent watchdog" (the task's command)

    /// <summary>
    /// A running service is left alone. Otherwise a deleted service is installed again, the start type is set back to
    /// Automatic, and the service starts with what was found, which it logs for the parents.
    /// </summary>
    public static int Run()
    {
        Util.RequireAdmin();
        var agentPath = Path.Combine(ServiceControl.InstallDir, ServiceControl.AgentExe);
        var found = WatchdogStart.Automatic;
        var did = new List<string>();
        try
        {
            if (!ServiceControl.ServiceExists())
            {
                if (!File.Exists(agentPath)) { Note($"The KidsCtrl service is gone and so is {agentPath}: nothing to start."); return 1; }
                ServiceControl.CreateService(agentPath);
                found = WatchdogStart.Deleted;
                did.Add("the service was missing from Windows and was installed again");
            }
            using var svc = new ServiceController(ServiceHost.ServiceName);
            if (svc.Status is ServiceControllerStatus.Running or ServiceControllerStatus.StartPending) return 0;
            if (found != WatchdogStart.Deleted && svc.StartType != ServiceStartMode.Automatic)
            {
                found = svc.StartType.ToString();
                did.Add(SetAutomatic() ? $"its start type was {found} and was set back to Automatic" : $"its start type is {found} and could not be set back");
            }
            if (svc.Status == ServiceControllerStatus.StopPending) svc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20));
            svc.Refresh();
            svc.Start(new WatchdogStart(found).ToArgs());
            svc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
            did.Add("it was not running and was started");
            Note("The KidsCtrl service: " + string.Join("; ", did) + ".");
            return 0;
        }
        catch (Exception ex)
        {
            Note($"Turning the KidsCtrl service back on failed ({string.Join("; ", did.DefaultIfEmpty("nothing done yet"))}): {ex.Message}");
            return 1;
        }
    }

    static void Note(string message)
    {
        Util.Info(message);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch { /* the service says it again when it starts */ }
    }

    static (int Code, string Output) Exec(string exe, string args)
    {
        using var p = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true })!;
        var error = p.StandardError.ReadToEndAsync();
        var output = p.StandardOutput.ReadToEnd();
        if (!p.WaitForExit(30000)) { try { p.Kill(); } catch { } return (-1, "timed out"); }
        return (p.ExitCode, output + error.Result);
    }
}
