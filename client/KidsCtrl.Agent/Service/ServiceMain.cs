using System.Runtime.Versioning;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using KidsCtrl.Agent.Core;
using Microsoft.Extensions.Logging;

namespace KidsCtrl.Agent.Service;

/// <summary>Runs the agent as a Windows service (the Service Control Manager starts kidsctrl-agent.exe service).</summary>
[SupportedOSPlatform("windows")]
public static class ServiceMain
{
    public static void Run(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        builder.Services.AddWindowsService(o => o.ServiceName = ServiceHost.ServiceName);
        // A lifetime that also reports the start arguments and the kind of stop.
        if (WindowsServiceHelpers.IsWindowsService()) builder.Services.AddSingleton<IHostLifetime, KidsCtrlServiceLifetime>();
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Information);
        // In logs\, which the data-folder guard ignores, so that rotating the log does not look like tampering.
        builder.Logging.AddProvider(new FileLoggerProvider(Util.ServiceLogPath, LogLevel.Information));
        // The server's debugging log, as the policy's log settings allow.
        var serverLog = new ServerLog();
        builder.Logging.AddProvider(serverLog);
        builder.Services.AddSingleton(serverLog);
        if (WindowsServiceHelpers.IsWindowsService())
            builder.Logging.AddEventLog(o => o.SourceName = "KidsCtrl");
        else
            builder.Logging.AddSimpleConsole(c => { c.SingleLine = true; c.TimestampFormat = "HH:mm:ss "; });
        builder.Services.AddHostedService<ServiceHost>();
        builder.Build().Run();
    }
}
