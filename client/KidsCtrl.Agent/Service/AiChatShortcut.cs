using System.Runtime.Versioning;
using Microsoft.Win32;

namespace KidsCtrl.Agent.Service;

/// <summary>
/// The AI-Chat shortcut on the Public desktop and in the common Start menu, while AI chat is on.
/// <see cref="TaskbarLayout"/> pins it to every taskbar. It runs kidsctrl-tray.exe --chat, which gets a sign-in link from
/// the service and opens the chat page in Firefox.
/// </summary>
[SupportedOSPlatform("windows")]
public static class AiChatShortcut
{
    public const string Name = "AI-Chat";
    const string IconFile = "ai-chat.ico";

    static string Folder => ServiceControl.InstallDir;
    static string[] Links =>
    [
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), Name + ".lnk"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), Name + ".lnk"),
    ];

    /// <summary>Puts the shortcuts and icon in place (<paramref name="on"/>), or removes them.</summary>
    public static void Apply(bool on, Action<string> log)
    {
        var icon = Path.Combine(Folder, IconFile);
        if (on)
        {
            using (var res = typeof(AiChatShortcut).Assembly.GetManifestResourceStream(IconFile)!)
            using (var file = File.Create(icon)) res.CopyTo(file);
            var tray = Path.Combine(Folder, ServiceControl.TrayExe);
            foreach (var lnk in Links) ShellLink.Create(lnk, tray, "--chat", icon, "Ask the family's AI helper");
            log("shortcut on the desktop and in the Start menu");
            return;
        }
        bool removed = false;
        foreach (var lnk in Links.Where(File.Exists)) { File.Delete(lnk); removed = true; }
        if (File.Exists(icon)) File.Delete(icon);
        if (removed) log("shortcut removed");
    }
}
