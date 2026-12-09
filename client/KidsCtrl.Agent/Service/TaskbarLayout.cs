using System.Runtime.Versioning;
using Microsoft.Win32;

namespace KidsCtrl.Agent.Service;

/// <summary>
/// KidsCtrl's taskbar pins for every account, through Windows' "Start Layout" policy (HKLM, a layout XML that names
/// Start-menu shortcuts). Windows applies it when Explorer starts and pins its apps again after a user unpins them.
/// - AI-Chat while the family's AI chat is on (<see cref="AiChatShortcut"/>).
/// - Firefox in Edge's place while "Block non-Firefox browsers" is in force: the layout replaces Windows' default pins
///   (PinListPlacement="Replace") with File Explorer, Firefox and the Microsoft Store.
/// The policy is set only when the PC has no Start layout policy of its own, and removed only when it is KidsCtrl's.
/// </summary>
[SupportedOSPlatform("windows")]
public static class TaskbarLayout
{
    const string PolicyKey = @"SOFTWARE\Policies\Microsoft\Windows\Explorer";
    const string StartMenu = @"%ALLUSERSPROFILE%\Microsoft\Windows\Start Menu\Programs\";
    static string LayoutPath => Path.Combine(ServiceControl.InstallDir, "taskbar-layout.xml");
    // The layout file's old name, when it held AI-Chat only.
    static string OldLayoutPath => Path.Combine(ServiceControl.InstallDir, "ai-chat-taskbar.xml");

    public static void Apply(bool aiChat, bool firefox, Action<string> log)
    {
        // Windows pins only a shortcut in the Start menu. Without Firefox's, Edge keeps its place.
        firefox &= File.Exists(Environment.ExpandEnvironmentVariables(StartMenu + "Firefox.lnk"));
        using var key = Registry.LocalMachine.CreateSubKey(PolicyKey, true);
        var current = key.GetValue("StartLayoutFile", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        if (current != null && !current.Equals(LayoutPath, StringComparison.OrdinalIgnoreCase) && !current.Equals(OldLayoutPath, StringComparison.OrdinalIgnoreCase))
        {
            if (aiChat || firefox) log($"Taskbar: not pinned, because this PC already has a Start layout policy ({current})");
            return;
        }
        File.Delete(OldLayoutPath);
        if (!aiChat && !firefox)
        {
            if (current is null) return;
            key.DeleteValue("StartLayoutFile", false);
            key.DeleteValue("LockedStartLayout", false);
            File.Delete(LayoutPath);
            log("Taskbar: KidsCtrl's pins removed");
            return;
        }
        var pins = new List<string>();
        if (firefox)
        {
            pins.Add("""<taskbar:DesktopApp DesktopApplicationID="Microsoft.Windows.Explorer" />""");
            pins.Add($"""<taskbar:DesktopApp DesktopApplicationLinkPath="{StartMenu}Firefox.lnk" />""");
            pins.Add("""<taskbar:UWA AppUserModelID="Microsoft.WindowsStore_8wekyb3d8bbwe!App" />""");
        }
        if (aiChat) pins.Add($"""<taskbar:DesktopApp DesktopApplicationLinkPath="{StartMenu}{AiChatShortcut.Name}.lnk" />""");
        File.WriteAllText(LayoutPath, $"""
            <?xml version="1.0" encoding="utf-8"?>
            <LayoutModificationTemplate
                xmlns="http://schemas.microsoft.com/Start/2014/LayoutModification"
                xmlns:defaultlayout="http://schemas.microsoft.com/Start/2014/FullDefaultLayout"
                xmlns:start="http://schemas.microsoft.com/Start/2014/StartLayout"
                xmlns:taskbar="http://schemas.microsoft.com/Start/2014/TaskbarLayout"
                Version="1">
              <CustomTaskbarLayoutCollection{(firefox ? " PinListPlacement=\"Replace\"" : "")}>
                <defaultlayout:TaskbarLayout>
                  <taskbar:TaskbarPinList>
                    {string.Join("\n        ", pins)}
                  </taskbar:TaskbarPinList>
                </defaultlayout:TaskbarLayout>
              </CustomTaskbarLayoutCollection>
            </LayoutModificationTemplate>
            """);
        key.SetValue("StartLayoutFile", LayoutPath, RegistryValueKind.ExpandString);
        key.SetValue("LockedStartLayout", 1, RegistryValueKind.DWord);
        log("Taskbar: pinned for every account from their next sign-in: " +
            string.Join(", ", new[] { firefox ? "Firefox in place of Microsoft Edge" : null, aiChat ? "AI-Chat" : null }.Where(x => x != null)));
    }
}
