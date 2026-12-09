using System.ComponentModel;
using System.Diagnostics;
using KidsCtrl.Shared;

namespace KidsCtrl.Tray;

/// <summary>
/// kidsctrl-tray --chat: asks the service for the chat page with a one-time sign-in for this account, and opens it in
/// Firefox. A message box says what is in the way.
/// </summary>
static class ChatLauncher
{
    public static int Run()
    {
        var answer = TrayPipeClient.AskOnce(new TrayMessage { Type = TrayMessage.ChatLink }, TrayMessage.Result, TimeSpan.FromSeconds(30));
        var error = answer is null ? "KidsCtrl isn't running on this PC, so AI-Chat can't open. Try again in a minute."
            : answer.Url is null ? answer.Message ?? "AI-Chat can't open right now."
            : Firefox(answer.Url) ? null
            : "AI-Chat opens in Firefox, and Firefox isn't installed on this PC. Ask a parent to install it.";
        if (error is null) return 0;
        Ui.Message(error, "AI-Chat", Win32.MB_OK | Win32.MB_ICONINFORMATION);
        return 1;
    }

    /// <summary>The one Windows knows as firefox.exe, else one in its usual folder.</summary>
    static bool Firefox(string url)
    {
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string[] candidates = ["firefox.exe", .. new[] { "Mozilla Firefox", "Firefox Developer Edition", "Firefox Nightly" }
            .Select(d => Path.Combine(programs, d, "firefox.exe")).Where(File.Exists)];
        foreach (var exe in candidates)
        {
            try
            {
                Process.Start(new ProcessStartInfo(exe, "\"" + url + "\"") { UseShellExecute = true })?.Dispose();
                return true;
            }
            catch (Win32Exception) { }
        }
        return false;
    }
}
