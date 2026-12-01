using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using HyperDrive.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace HyperDrive.Server;

/// <summary>A socket.io client, connected to the main namespace.</summary>
public sealed class SocketClient
{
    readonly Channel<string> _out = Channel.CreateUnbounded<string>(new() { SingleReader = true });

    internal SocketClient(string? address) => Address = address;

    public string Sid { get; } = SocketIoServer.NewId();
    public string? Address { get; }

    /// <summary>The top-level state keys it subscribed to (sorted), or null for all of them.</summary>
    public string[]? StateKeys { get; set; }

    /// <summary>Gets the state updates: set once it was sent the whole state.</summary>
    public bool Subscribed { get; set; }

    internal DateTime LastPong = DateTime.UtcNow;

    /// <summary>Sends an event to this client. Events are sent in the order they're emitted.</summary>
    public void Emit(string @event, params JsonNode?[] args) => Send(SocketIoServer.EventPacket(@event, args));

    /// <summary>Sends an Engine.IO packet as is.</summary>
    internal void Send(string packet) => _out.Writer.TryWrite(packet);

    internal async Task SendLoop(WebSocket ws, CancellationToken ct)
    {
        await foreach (var packet in _out.Reader.ReadAllAsync(ct))
            await ws.SendAsync(Encoding.UTF8.GetBytes(packet), WebSocketMessageType.Text, true, ct);
    }

    internal void Close() => _out.Writer.TryComplete();
}

/// <summary>
/// A Socket.IO v4 server (Engine.IO 4), over WebSocket only: the layouts, the web app and the Stream
/// Deck plugin all connect with transports: ["websocket"]. Clients join the main namespace.
/// Event handlers run on the thread pool; what they return is the event's acknowledgement.
/// </summary>
public sealed class SocketIoServer(ILogger logger)
{
    readonly ConcurrentDictionary<string, SocketClient> _clients = new();
    readonly Dictionary<string, Func<SocketClient, JsonNode?, JsonNode?[]?>> _handlers = [];

    public TimeSpan PingInterval { get; init; } = TimeSpan.FromSeconds(25);
    public TimeSpan PingTimeout { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>A client joined, with the auth it sent (null without), before any other event of it.</summary>
    public event Action<SocketClient, JsonNode?>? Connected;
    public event Action<SocketClient>? Disconnected;

    public IEnumerable<SocketClient> Clients => _clients.Values;
    public IEnumerable<string> Events => _handlers.Keys.Concat(["connect", "disconnect"]);

    /// <summary>Handles an event: gets its client and its first argument, and returns the
    /// arguments of its acknowledgement (null for none).</summary>
    public void On(string @event, Func<SocketClient, JsonNode?, JsonNode?[]?> handler) => _handlers[@event] = handler;

    public void Broadcast(string @event, params JsonNode?[] args)
    {
        var packet = EventPacket(@event, args);
        foreach (var client in _clients.Values) client.Send(packet);
    }

    public static string EventPacket(string @event, JsonNode?[] args) =>
        "42[" + string.Join(",", args.Select(Json.Serialize).Prepend(JsonSerializer.Serialize(@event))) + "]";

    internal static string NewId() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(15)).Replace('+', '-').Replace('/', '_');

    /// <summary>The /socket.io/ endpoint.</summary>
    public async Task Handle(HttpContext context, CancellationToken stopping)
    {
        var query = context.Request.Query;
        if (query["EIO"] != "4" || query["transport"] != "websocket" || !context.WebSockets.IsWebSocketRequest)
        {
            var unsupported = query["EIO"] != "4";
            context.Response.StatusCode = 400;
            await context.Response.WriteAsJsonAsync(new
            {
                code = unsupported ? 5 : 3,
                message = unsupported ? "Unsupported protocol version" : "Bad request (only the websocket transport is supported)",
            });
            return;
        }

        using var ws = await context.WebSockets.AcceptWebSocketAsync();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stopping);
        var client = new SocketClient(context.Connection.RemoteIpAddress?.ToString());
        var open = new JsonObject
        {
            ["sid"] = NewId(), ["upgrades"] = new JsonArray(), ["maxPayload"] = 1_000_000,
            ["pingInterval"] = (int)PingInterval.TotalMilliseconds, ["pingTimeout"] = (int)PingTimeout.TotalMilliseconds,
        };
        client.Send("0" + Json.Serialize(open));
        var sending = client.SendLoop(ws, cts.Token);
        var pinging = Ping(client, cts);
        try
        {
            while (await Receive(ws, cts.Token) is { } packet && Handle(client, packet)) { }
        }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException) { }
        finally
        {
            if (_clients.TryRemove(client.Sid, out _)) Raise(() => Disconnected?.Invoke(client));
            client.Close();
            await cts.CancelAsync();
            await Task.WhenAll(sending, pinging).ContinueWith(_ => { });
            if (ws.State == WebSocketState.Open)
                try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None); }
                catch (WebSocketException) { }
        }
    }

    /// <summary>The server pings; a client that didn't answer the last ping is gone.</summary>
    async Task Ping(SocketClient client, CancellationTokenSource cts)
    {
        DateTime? pinged = null;
        try
        {
            while (true)
            {
                await Task.Delay(PingInterval, cts.Token);
                if (pinged is { } at && client.LastPong < at)
                {
                    await cts.CancelAsync();
                    return;
                }
                pinged = DateTime.UtcNow;
                client.Send("2");
            }
        }
        catch (OperationCanceledException) { }
    }

    static async Task<string?> Receive(WebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (true)
        {
            var result = await ws.ReceiveAsync(buffer, ct);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            message.Write(buffer, 0, result.Count);
            if (!result.EndOfMessage) continue;
            if (result.MessageType == WebSocketMessageType.Text) return Encoding.UTF8.GetString(message.ToArray());
            message.SetLength(0); // Binary attachments aren't used by any client
        }
    }

    /// <summary>Handles an Engine.IO packet; false when the client leaves.</summary>
    bool Handle(SocketClient client, string packet)
    {
        switch (packet.FirstOrDefault())
        {
            case '1': return false; // close
            case '2': client.Send("3"); return true; // ping (Engine.IO 3 clients)
            case '3': client.LastPong = DateTime.UtcNow; return true;
            case '4': return HandleSocket(client, packet[1..]);
            default: return true;
        }
    }

    /// <summary>Handles a Socket.IO packet: type, [/namespace,], [ack id], [JSON].</summary>
    bool HandleSocket(SocketClient client, string packet)
    {
        if (packet.Length == 0) return true;
        var type = packet[0];
        var rest = packet[1..];
        var ns = "/";
        if (rest.StartsWith('/'))
        {
            var comma = rest.IndexOf(',');
            ns = comma < 0 ? rest : rest[..comma];
            rest = comma < 0 ? "" : rest[(comma + 1)..];
        }
        var digits = rest.TakeWhile(char.IsAsciiDigit).Count();
        var ackId = digits > 0 ? rest[..digits] : null;
        JsonNode? data;
        try { data = rest.Length > digits ? JsonNode.Parse(rest[digits..]) : null; }
        catch (JsonException) { return true; }

        switch (type)
        {
            case '0' when ns != "/":
                client.Send($"44{ns},{{\"message\":\"Invalid namespace\"}}");
                return true;
            case '0':
                // Accepted before the handler runs, so it can send to the new client
                client.Send($"40{{\"sid\":\"{client.Sid}\"}}");
                _clients[client.Sid] = client;
                Raise(() => Connected?.Invoke(client, data));
                return true;
            case '1':
                return ns != "/";
            case '2' when ns == "/" && data is JsonArray { Count: > 0 } args && args[0] is JsonValue name
                && name.TryGetValue(out string? @event) && _handlers.TryGetValue(@event, out var handler):
                var message = args.Count > 1 ? args[1] : null;
                args.Clear(); // Detached, for the handler to keep
                _ = Task.Run(() => Raise(() =>
                {
                    var ack = handler(client, message);
                    if (ackId is not null) client.Send($"43{ackId}[{string.Join(",", (ack ?? []).Select(Json.Serialize))}]");
                }));
                return true;
            default:
                return true;
        }
    }

    void Raise(Action action)
    {
        try { action(); }
        catch (Exception e) { logger.LogError(e, "socket.io handler failed"); }
    }
}
