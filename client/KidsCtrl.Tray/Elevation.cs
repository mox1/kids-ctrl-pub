using System.Diagnostics;
using System.Security.Principal;

namespace KidsCtrl.Tray;

/// <summary>The service pairs a PC only for an elevated administrator.</summary>
public static class Elevation
{
    public static bool IsElevated()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    /// <summary>
    /// Through UAC, with any values typed so far. False if UAC was declined. <paramref name="install"/>: the whole wizard,
    /// which installs first.
    /// </summary>
    public static bool StartSetupElevated(string? server = null, string? code = null, bool install = false)
    {
        try
        {
            var args = install ? "--install" : "--setup";
            if (!string.IsNullOrWhiteSpace(server)) args += $" --server \"{server}\"";
            if (!string.IsNullOrWhiteSpace(code)) args += $" --code \"{code}\"";
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas", Arguments = args });
            return true;
        }
        catch { return false; }
    }
}
