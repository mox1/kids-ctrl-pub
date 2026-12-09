using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using KidsCtrl.Agent.Core;
using KidsCtrl.Shared;
using Microsoft.Extensions.Logging;

namespace KidsCtrl.Agent.Service;

/// <summary>
/// Installs Firefox when a parent asks (<see cref="Policy.InstallFirefoxAt"/>): downloads Mozilla's latest release into
/// the data folder (only SYSTEM can write there) and runs it silently for every account (/S), only when Windows trusts
/// its signature and Mozilla signed it. Once per ask. A failure shows on the parent page
/// (<see cref="AgentStatus.FirefoxError"/>), where the parent can ask again.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class FirefoxInstaller(AgentStore store, ILogger log)
{
    /// <summary>The ask this PC last acted on.</summary>
    const string AskKey = "firefox_install";
    static readonly string[] Mozilla = ["O=Mozilla Corporation"];
    static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(30), InstallTimeout = TimeSpan.FromMinutes(10);
    static string Dir => Path.Combine(Util.DataDir, "firefox-setup");
    int _running;

    public bool Installing => Volatile.Read(ref _running) == 1;
    public string? Error { get; private set; }

    /// <summary>Release, Developer Edition or Nightly, for every account or in one.</summary>
    public static bool Installed() => SystemFacts.Browsers().Any(b => b.Name.StartsWith("Firefox", StringComparison.Ordinal));

    /// <summary>Starts the asked-for install unless this PC acted on that ask. <paramref name="changed"/> runs when it starts and ends.</summary>
    public void Apply(Policy policy, Action changed)
    {
        if (policy.InstallFirefoxAt is not { } asked) return;
        var ask = Timestamps.ToText(asked);
        if (store.GetMeta(AskKey) == ask || Interlocked.Exchange(ref _running, 1) == 1) return;
        store.SetMeta(AskKey, ask);
        Error = null;
        changed();
        _ = Task.Run(async () =>
        {
            try { Error = await InstallAsync(); }
            catch (Exception ex) { Error = "Firefox couldn't be downloaded or installed: " + ex.Message; }
            finally { Volatile.Write(ref _running, 0); }
            if (Error != null) log.LogWarning("Installing Firefox failed: {Error}", Error);
            changed();
        });
    }

    async Task<string?> InstallAsync()
    {
        if (Installed())
        {
            log.LogInformation("A parent asked to install Firefox: it is installed already");
            return null;
        }
        // shortcut: the US English release whatever Windows' language; pick the PC's language when a family needs another.
        var os = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "win64-aarch64" : "win64";
        var url = $"https://download.mozilla.org/?product=firefox-latest-ssl&os={os}&lang=en-US";
        try { Directory.Delete(Dir, recursive: true); } catch (DirectoryNotFoundException) { }
        Directory.CreateDirectory(Dir);
        var setup = Path.Combine(Dir, "Firefox Setup.exe");
        try
        {
            log.LogInformation("Installing Firefox, as a parent asked: downloading {Url}", url);
            using (var http = new HttpClient { Timeout = DownloadTimeout })
            using (var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead))
            {
                if (!response.IsSuccessStatusCode) return $"Mozilla's download site answered {(int)response.StatusCode} {response.ReasonPhrase}.";
                await using var file = File.Create(setup);
                await response.Content.CopyToAsync(file);
            }
            var sig = Authenticode.Verify(setup);
            var signer = sig.Chain.Count > 0 ? sig.Chain[0] : null;
            if (UpdateSignature.Refusal(sig.Status, sig.Kind, signer, Mozilla, "Mozilla") is { } refused)
                return $"KidsCtrl didn't run the downloaded Firefox installer, because {refused}.";
            log.LogInformation("Downloaded Firefox's installer ({Size:0.0} MB), signed by {Subject}: running it silently",
                new FileInfo(setup).Length / 1048576.0, signer!.Subject);
            using var p = Process.Start(new ProcessStartInfo(setup, "/S") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Dir })!;
            using var timeout = new CancellationTokenSource(InstallTimeout);
            try { await p.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                try { p.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                return $"Firefox's installer didn't finish in {InstallTimeout.TotalMinutes:0} minutes and was stopped.";
            }
            if (!Installed()) return $"Firefox's installer ended (exit code {p.ExitCode}), but Firefox isn't there.";
            log.LogInformation("Firefox installed (installer exit code {Code})", p.ExitCode);
            return null;
        }
        finally
        {
            try { Directory.Delete(Dir, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
