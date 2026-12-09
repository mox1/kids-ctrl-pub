using System.Net;

namespace KidsCtrl.Server;

/// <summary>
/// The visitor's address behind a reverse proxy such as cloudflared (--proxy). A request from a --proxy address counts as
/// from the address that proxy reports: CF-Connecting-IP, else the last X-Forwarded-For entry. So the rate limits count
/// each visitor, and the log names them. Other requests keep their own address whatever headers they carry. Name only
/// proxies that set these headers themselves, or a visitor could pick their address.
/// </summary>
public static class Proxies
{
    public const string CfConnectingIp = "CF-Connecting-IP";
    public const string ForwardedFor = "X-Forwarded-For";

    /// <summary>"172.30.0.0/24", "10.0.0.5" or "fd00::/8".</summary>
    public static IPNetwork Parse(string value)
    {
        value = value.Trim();
        if (value.Contains('/') && IPNetwork.TryParse(value, out var net)) return net;
        if (IPAddress.TryParse(value, out var ip)) return new IPNetwork(ip, ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128);
        throw new ArgumentException($"--proxy needs an address or a network like 172.30.0.0/24, not '{value}'.");
    }

    /// <summary>Null when the headers name none.</summary>
    public static IPAddress? Reported(IHeaderDictionary headers)
    {
        if (IPAddress.TryParse(headers[CfConnectingIp].ToString().Trim(), out var cf)) return cf;
        var forwarded = headers[ForwardedFor].ToString();
        var last = forwarded.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
        return last != null && IPAddress.TryParse(last, out var ip) ? ip : null;
    }

    static IPAddress Plain(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;

    public static bool IsProxy(ServerOptions o, IPAddress? remote) =>
        remote != null && o.Proxies.Any(n => n.Contains(Plain(remote)));

    /// <summary>
    /// Takes the visitor's address from a --proxy proxy. Logs once when proxy headers are not used: without --proxy every
    /// visitor shares the proxy's address, so ten wrong passwords from anyone lock everyone out of sign-in for a while.
    /// </summary>
    public static void Use(WebApplication app, ServerOptions o)
    {
        var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("KidsCtrl.Server.Proxies");
        int warned = 0;
        app.Use((ctx, next) =>
        {
            var remote = ctx.Connection.RemoteIpAddress;
            var reported = Reported(ctx.Request.Headers);
            if (reported != null)
            {
                if (IsProxy(o, remote)) ctx.Connection.RemoteIpAddress = reported;
                else if (Interlocked.Exchange(ref warned, 1) == 0)
                    log.LogWarning(o.Proxies.Count == 0
                        ? "Requests come through a proxy (they carry {Header}) from {Address}, but --proxy isn't set: every visitor counts as that " +
                          "address for the sign-in, pairing and download limits. Start the server with --proxy naming the proxy's address or network."
                        : "A request carrying {Header} came from {Address}, which --proxy doesn't name: its forwarded address was ignored. " +
                          "Check --proxy against the proxy's address.",
                        ctx.Request.Headers.ContainsKey(CfConnectingIp) ? CfConnectingIp : ForwardedFor, remote is null ? "?" : Plain(remote));
            }
            return next();
        });
    }
}
