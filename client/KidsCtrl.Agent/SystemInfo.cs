using System.Runtime.Versioning;
using KidsCtrl.Agent.Service;

namespace KidsCtrl.Agent;

public static class SystemInfo
{
    [SupportedOSPlatform("windows")]
    public static void Print()
    {
        var os = SystemFacts.Os();
        Util.Head("System");
        Console.WriteLine($"  Product      : {os.Product} (EditionID={os.Edition})");
        Console.WriteLine($"  Version      : {os.DisplayVersion} build {os.Build}");
        Console.WriteLine($"  Elevated     : {Util.IsAdmin()}");
        Console.WriteLine($"  Current user : {Environment.UserDomainName}\\{Environment.UserName}");

        Util.Head("Local user accounts");
        var users = SystemFacts.LocalUsers();
        if (users is null) Util.Warn("  Could not list the accounts, or which of them are administrators.");
        foreach (var u in (users ?? []).Where(u => !u.Disabled))
            Console.WriteLine($"  {u.Name,-24} {u.Sid,-48} {(u.IsAdmin ? "ADMIN" : "standard")}");
        Util.Info("  (A child account should be 'standard'. The server marks standard accounts as children by default.)");

        Util.Head("Browsers");
        var browsers = SystemFacts.Browsers();
        foreach (var name in new[] { "Firefox", "Chrome", "Edge", "Brave" })
        {
            var b = browsers.FirstOrDefault(x => x.Name == name);
            Console.WriteLine($"  {name,-8} {(b is null ? "not found" : b.Path + "  v" + b.Version)}");
        }
    }
}
