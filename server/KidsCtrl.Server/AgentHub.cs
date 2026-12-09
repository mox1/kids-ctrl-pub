using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using KidsCtrl.Server.Storage;
using KidsCtrl.Shared;

namespace KidsCtrl.Server;

/// <summary>
/// The agents' WebSockets, used only to nudge an agent. The data always travels over REST. One connection per PC: a new
/// one replaces the old.
/// </summary>
public sealed class AgentHub(Store store, ServerOptions options, IHostApplicationLifetime lifetime, ILogger<AgentHub> log)
{
    sealed class Connection(WebSocket ws)
    {
        public WebSocket Socket { get; } = ws;
        public SemaphoreSlim SendLock { get; } = new(1, 1);
        public DateTimeOffset LastHeard { get; set; } = DateTimeOffset.UtcNow;
    }

    readonly ConcurrentDictionary<string, Connection> _connections = new();

    public bool IsOnline(string deviceId) => _connections.ContainsKey(deviceId);

    public async Task SendAsync(string deviceId, WsMessage message)
    {
        if (!_connections.TryGetValue(deviceId, out var c)) return;
        await SendAsync(c, message, CancellationToken.None);
    }

    static async Task SendAsync(Connection c, WsMessage message, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(message.ToJson());
        await c.SendLock.WaitAsync(ct);
        try
        {
            if (c.Socket.State == WebSocketState.Open)
                await c.Socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
        }
        catch (Exception) { /* the receive loop notices the broken socket */ }
        finally { c.SendLock.Release(); }
    }

    public async Task RunAsync(string deviceId, WebSocket ws, CancellationToken ct)
    {
        var conn = new Connection(ws);
        if (_connections.TryGetValue(deviceId, out var old))
            _ = CloseQuietly(old.Socket, "replaced by a newer connection");
        _connections[deviceId] = conn;
        log.LogInformation("Agent {Device} connected", deviceId);

        // Close sockets as soon as the server stops, instead of holding up the shutdown. Agents reconnect by themselves.
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.ApplicationStopping);
        var pinger = PingLoop(conn, cts.Token);
        try
        {
            var buffer = new byte[64 * 1024];
            while (ws.State == WebSocketState.Open && !cts.IsCancellationRequested)
            {
                var text = await WsText.ReceiveAsync(ws, buffer, 1024 * 1024, cts.Token); // no message is ever this big
                if (text is null) break;
                conn.LastHeard = DateTimeOffset.UtcNow;
                var msg = WsMessage.Parse(text);
                if (msg is null) continue;
                await Handle(deviceId, conn, msg, cts.Token);
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        finally
        {
            cts.Cancel();
            try { await pinger; } catch { }
            _connections.TryRemove(new KeyValuePair<string, Connection>(deviceId, conn));
            log.LogInformation("Agent {Device} disconnected", deviceId);
            await CloseQuietly(ws, "bye");
        }
    }

    async Task Handle(string deviceId, Connection conn, WsMessage msg, CancellationToken ct)
    {
        var now = options.Time.GetUtcNow();
        switch (msg.Type)
        {
            case WsMessage.Hello:
                if (msg.AgentStatus != null) store.SetDeviceStatus(deviceId, msg.AgentStatus);
                store.TouchDevice(deviceId, now, msg.AgentStatus?.AgentVersion);
                await SendAsync(conn, new WsMessage
                {
                    Type = WsMessage.Welcome,
                    Revision = store.LatestRevision(deviceId),
                    ServerVersion = ApiVersion.ProductVersion.ToString(),
                    ApiVersion = ApiVersion.Current,
                }, ct);
                break;
            case WsMessage.Status:
                if (msg.AgentStatus != null) store.SetDeviceStatus(deviceId, msg.AgentStatus);
                store.TouchDevice(deviceId, now, msg.AgentStatus?.AgentVersion);
                break;
            case WsMessage.Ping:
                await SendAsync(conn, new WsMessage { Type = WsMessage.Pong }, ct);
                break;
            case WsMessage.Pong:
                store.TouchDevice(deviceId, now, null);
                break;
            // Unknown types come from newer agents: ignore them.
        }
    }

    async Task PingLoop(Connection c, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(options.PingInterval, ct);
            if (DateTimeOffset.UtcNow - c.LastHeard > options.PingInterval * 3)
            {
                await CloseQuietly(c.Socket, "no answer to pings");
                return;
            }
            await SendAsync(c, new WsMessage { Type = WsMessage.Ping }, ct);
        }
    }

    static async Task CloseQuietly(WebSocket ws, string why)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, why, cts.Token);
        }
        catch { }
    }

    /// <summary>For example after the parent removed the PC.</summary>
    public async Task DisconnectAsync(string deviceId)
    {
        if (_connections.TryRemove(deviceId, out var c)) await CloseQuietly(c.Socket, "device removed");
    }
}
