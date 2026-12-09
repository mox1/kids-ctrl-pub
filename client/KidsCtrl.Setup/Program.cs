using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;

namespace KidsCtrl.Setup;

/// <summary>
/// KidsCtrl-Setup.exe: unpacks the client into a new folder in the administrator's own temp folder (nobody else can write
/// there) and starts the setup wizard from it (kidsctrl-tray --install). The server's address comes from --server, the
/// file's Zone.Identifier stream (HostUrl=https://server:port/download/...), or the name the server gave the file
/// ("KidsCtrl-Setup (server NAME, port 9000).exe"). With --quiet there are no windows: it installs or updates (and pairs,
/// given --server and --code), and its exit code says whether that worked.
/// </summary>
static class Program
{
    const string Title = "KidsCtrl setup";
    const string Incomplete = "Download it again from your KidsCtrl server.";

    static int Main(string[] args)
    {
        string? work = null;
        bool quiet = args.Contains("--quiet");
        try
        {
            var server = Option(args, "--server") ?? DownloadedFrom(Environment.ProcessPath) ?? FromFileName(Environment.ProcessPath);
            using var payload = Environment.ProcessPath is { } exe ? Payload.Open(exe) : null;
            if (payload is null) return Fail($"This setup file is damaged. {Incomplete}", quiet);

            work = Path.Combine(Path.GetTempPath(), "KidsCtrl-Setup-" + Guid.NewGuid().ToString("N")[..12]);
            Directory.CreateDirectory(work);
            if (quiet)
            {
                Unpack(payload, work, _ => { }, () => false);
                return InstallQuietly(work, server, Option(args, "--code"));
            }

            // Unpacking and the wizard's start take several seconds, so a progress window covers them.
            Process? wizard = null;
            Exception? failed = null;
            bool unpacked = false;
            var folder = work;
            ProgressWindow.Run(Title, "Getting KidsCtrl setup ready…", "This takes a few seconds.", (progress, cancelled) =>
            {
                try
                {
                    Unpack(payload, folder, progress, cancelled);
                    unpacked = true;
                    var tray = Path.Combine(folder, "kidsctrl-tray.exe");
                    if (!File.Exists(tray) || !File.Exists(Path.Combine(folder, "kidsctrl-agent.exe")))
                        throw new InvalidDataException($"This setup file is damaged. {Incomplete}");
                    var psi = new ProcessStartInfo(tray) { UseShellExecute = false, WorkingDirectory = folder };
                    psi.ArgumentList.Add("--install");
                    if (server != null) { psi.ArgumentList.Add("--server"); psi.ArgumentList.Add(server); }
                    wizard = Process.Start(psi)!;
                    // Until its window is up, so that the screen is never empty in between.
                    try { wizard.WaitForInputIdle(20_000); } catch (InvalidOperationException) { /* it ended already */ }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { failed = ex; }
            }, cancellable: () => !unpacked);
            if (failed != null) return Fail("KidsCtrl setup could not start: " + failed.Message, quiet);
            if (wizard is null) return 1; // cancelled while unpacking
            using (wizard)
            {
                wizard.WaitForExit();
                return wizard.ExitCode;
            }
        }
        catch (Exception ex)
        {
            return Fail("KidsCtrl could not be installed: " + ex.Message, quiet);
        }
        finally
        {
            // The installed copy is in C:\Program Files\KidsCtrl now, so the unpacked one is not needed.
            if (work != null) try { Directory.Delete(work, recursive: true); } catch { /* in use for a moment; Windows cleans temp later */ }
        }
    }

    /// <summary>Files only, no folders. Reports percent done.</summary>
    static void Unpack(Stream payload, string dir, Action<int> progress, Func<bool> cancelled)
    {
        using var zip = new ZipArchive(payload, ZipArchiveMode.Read);
        long total = Math.Max(1, zip.Entries.Sum(e => e.Length)), done = 0;
        var buffer = new byte[1 << 20];
        foreach (var entry in zip.Entries)
        {
            if (entry.Name.Length == 0 || entry.Name != entry.FullName) continue;
            using var from = entry.Open();
            using var to = new FileStream(Path.Combine(dir, entry.Name), FileMode.CreateNew, FileAccess.Write, FileShare.None, buffer.Length);
            int n;
            while ((n = from.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (cancelled()) throw new OperationCanceledException();
                to.Write(buffer, 0, n);
                progress((int)((done += n) * 100 / total));
            }
        }
    }

    /// <summary>
    /// "kidsctrl-agent install" without the wizard. On failure, the installer's output goes to KidsCtrl-Setup.log in the
    /// temp folder.
    /// </summary>
    static int InstallQuietly(string work, string? server, string? code)
    {
        var psi = new ProcessStartInfo(Path.Combine(work, "kidsctrl-agent.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = work };
        psi.ArgumentList.Add("install");
        psi.ArgumentList.Add("--no-setup-window");
        if (server != null && code != null) { psi.ArgumentList.Add("--server"); psi.ArgumentList.Add(server); psi.ArgumentList.Add("--code"); psi.ArgumentList.Add(code); }
        using var p = Process.Start(psi)!;
        var output = new StringBuilder();
        p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        if (!p.WaitForExit(TimeSpan.FromMinutes(5))) { try { p.Kill(); } catch { /* gone */ } return 1; }
        p.WaitForExit();
        if (p.ExitCode != 0)
            try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "KidsCtrl-Setup.log"), Clean(output.ToString())); } catch (IOException) { }
        return p.ExitCode;
    }

    static int Fail(string message, bool quiet = false)
    {
        if (!quiet) MessageBoxW(IntPtr.Zero, message, Title, MB_OK | MB_ICONERROR);
        return 1;
    }

    static string? Option(string[] args, string name)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    /// <summary>
    /// From the HostUrl in this file's Zone.Identifier stream. Null when a browser did not download it from a KidsCtrl
    /// server's /download page.
    /// </summary>
    public static string? DownloadedFrom(string? path)
    {
        if (path is null) return null;
        try
        {
            foreach (var line in File.ReadAllLines(path + ":Zone.Identifier"))
            {
                if (!line.StartsWith("HostUrl=", StringComparison.OrdinalIgnoreCase)) continue;
                if (!Uri.TryCreate(line[8..].Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return null;
                if (!uri.AbsolutePath.StartsWith("/download", StringComparison.OrdinalIgnoreCase)) return null;
                return uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) { }
        return null;
    }

    static readonly System.Text.RegularExpressions.Regex NamedServer =
        new(@"\(server ([A-Za-z0-9][A-Za-z0-9.-]*)(?:, port (\d{1,5}))?\)", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// Windows     /// does not mark files downloaded from the home network with their origin.
    /// </summary>
    public static string? FromFileName(string? path)
    {
        if (path is null) return null;
        var m = NamedServer.Match(Path.GetFileNameWithoutExtension(path));
        if (!m.Success) return null;
        return m.Groups[2].Success ? $"{m.Groups[1].Value}:{m.Groups[2].Value}" : m.Groups[1].Value;
    }

    /// <summary>Without colour codes.</summary>
    static string Clean(string s) => System.Text.RegularExpressions.Regex.Replace(s, @"\x1B\[[0-9;]*m", "");

    const uint MB_OK = 0x0, MB_ICONERROR = 0x10;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
}
