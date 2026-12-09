using System.Runtime.Versioning;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KidsCtrl.Agent.Service;

/// <summary>
/// .NET's Windows-service lifetime, plus two things it otherwise keeps to itself: the start arguments (the watchdog
/// task's notes), and whether a stop is a Windows shutdown or a stop of this one service. Both go to
/// <see cref="ServiceSignals"/>.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class KidsCtrlServiceLifetime(IHostEnvironment environment, IHostApplicationLifetime applicationLifetime, ILoggerFactory loggerFactory,
    IOptions<HostOptions> optionsAccessor, IOptions<WindowsServiceLifetimeOptions> windowsServiceOptionsAccessor)
    : WindowsServiceLifetime(environment, applicationLifetime, loggerFactory, optionsAccessor, windowsServiceOptionsAccessor)
{
    protected override void OnStart(string[] args)
    {
        ServiceSignals.StartArgs = args;
        base.OnStart(args);
    }

    protected override void OnShutdown()
    {
        ServiceSignals.WindowsShuttingDown = true;   // before the host hears of the stop
        base.OnShutdown();
    }
}

/// <summary>See <see cref="KidsCtrlServiceLifetime"/>.</summary>
public static class ServiceSignals
{
    /// <summary>From StartService. None when Windows starts it by itself.</summary>
    public static volatile string[] StartArgs = [];
    /// <summary>The stop under way is a Windows shutdown or restart.</summary>
    public static volatile bool WindowsShuttingDown;
}
