using Microsoft.Win32;

namespace KidsCtrl.Agent;

/// <summary>
/// Makes Firefox the default browser for every account while the other browsers are blocked, so that a link does not
/// start a blocked browser. Windows protects each account's choice from programs, so this uses the "default associations
/// configuration file" policy (HKLM\SOFTWARE\Policies\Microsoft\Windows\System), applied at each sign-in. Microsoft
/// documents it for Pro, Enterprise and Education, not Home. A policy file someone else set is left alone.
/// </summary>
public static class DefaultBrowser
{
    const string PolicyKey = @"SOFTWARE\Policies\Microsoft\Windows\System";
    const string PolicyValue = "DefaultAssociationsConfiguration";
    // Windows reads it as the signing-in account, so it is in the program folder, which every account can read and only
    // administrators can change.
    static string XmlPath => Path.Combine(Service.ServiceControl.InstallDir, "default-apps.xml");

    /// <param name="firefox">False removes KidsCtrl's policy, and each account keeps what it has.</param>
    public static void Apply(bool firefox, Action<string> log)
    {
        using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = firefox ? hklm.CreateSubKey(PolicyKey, true) : hklm.OpenSubKey(PolicyKey, true);
        if (key is null) return;
        var set = key.GetValue(PolicyValue) as string;
        bool ours = set is null || string.Equals(set, XmlPath, StringComparison.OrdinalIgnoreCase);
        if (!firefox)
        {
            if (set is null || !ours) return;
            key.DeleteValue(PolicyValue, false);
            File.Delete(XmlPath);
            log("Default browser: KidsCtrl's default apps policy removed");
            return;
        }
        if (!ours) { log($"Default browser: not set, because another default apps policy is in place ({set})"); return; }
        if (FirefoxProgIds(hklm) is not var (url, html))
        {
            log("Default browser: Firefox isn't registered with Windows for every account, so it can't be made the default");
            return;
        }
        File.WriteAllText(XmlPath, $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <DefaultAssociations>
              <Association Identifier=".htm" ProgId="{html}" ApplicationName="Firefox" />
              <Association Identifier=".html" ProgId="{html}" ApplicationName="Firefox" />
              <Association Identifier="http" ProgId="{url}" ApplicationName="Firefox" />
              <Association Identifier="https" ProgId="{url}" ApplicationName="Firefox" />
            </DefaultAssociations>
            """);
        key.SetValue(PolicyValue, XmlPath, RegistryValueKind.String);
        log($"Default browser: Firefox ({url}) for every account from their next sign-in, by Windows' default apps policy");
    }

    /// <summary>For web links and web pages. They name the install folder's hash. Null if not registered.</summary>
    static (string Url, string Html)? FirefoxProgIds(RegistryKey hklm)
    {
        using var clients = hklm.OpenSubKey(@"SOFTWARE\Clients\StartMenuInternet");
        foreach (var name in clients?.GetSubKeyNames() ?? [])
        {
            if (!name.StartsWith("Firefox-", StringComparison.OrdinalIgnoreCase)) continue;
            using var urls = clients!.OpenSubKey(name + @"\Capabilities\URLAssociations");
            using var files = clients.OpenSubKey(name + @"\Capabilities\FileAssociations");
            if (urls?.GetValue("https") is string url && files?.GetValue(".html") is string html) return (url, html);
        }
        return null;
    }
}
