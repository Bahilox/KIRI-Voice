using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Security.Cryptography;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();
var relayToken = builder.Configuration["KIRI_RELAY_TOKEN"];
if (string.IsNullOrWhiteSpace(relayToken) || relayToken.Length < 32)
    throw new InvalidOperationException("KIRI_RELAY_TOKEN must be configured with at least 32 characters.");
var relayTokenBytes = Encoding.UTF8.GetBytes(relayToken);

app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });

app.MapGet("/", () => Results.Json(new
{
    name = "KIRI Voice Relay",
    status = "online",
    protocol = "WebSocket",
    authentication = "required",
    maxParticipantsPerRoom = 5
}));

const int MaxParticipantsPerRoom = 5;
var rooms = new ConcurrentDictionary<string, ConcurrentDictionary<string, Peer>>();

app.Map("/ws/{roomId}/{userId}", async (HttpContext context, string roomId, string userId) =>
{
    if (!context.WebSockets.IsWebSocketRequest)
        return Results.BadRequest("WebSocket connection required.");
    if (!IsSafeToken(roomId) || !IsSafeToken(userId))
        return Results.BadRequest("Room and user IDs may contain only letters, digits, '-' and '_'.");
    var suppliedTokenBytes = Encoding.UTF8.GetBytes(context.Request.Headers["X-Kiri-Token"].ToString());
    if (suppliedTokenBytes.Length != relayTokenBytes.Length ||
        !CryptographicOperations.FixedTimeEquals(suppliedTokenBytes, relayTokenBytes))
        return Results.Unauthorized();

    using var socket = await context.WebSockets.AcceptWebSocketAsync();
    var room = rooms.GetOrAdd(roomId, _ => new ConcurrentDictionary<string, Peer>());
    var peer = new Peer(userId, socket);

    if (room.Count >= MaxParticipantsPerRoom)
    {
        await socket.CloseAsync(WebSocketCloseStatus.PolicyViolation, "Room is full (maximum 5 participants).", CancellationToken.None);
        return Results.Empty;
    }
    if (!room.TryAdd(userId, peer))
    {
        await socket.CloseAsync(WebSocketCloseStatus.PolicyViolation, "User ID already connected.", CancellationToken.None);
        return Results.Empty;
    }

    var existingIds = room.Keys.Where(id => id != userId).ToArray();
    await SendTextAsync(peer, $"PEERS|{string.Join(",", existingIds)}", context.RequestAborted);
    await BroadcastAsync(room, userId, Encoding.UTF8.GetBytes($"JOIN|{userId}"), WebSocketMessageType.Text, context.RequestAborted);
    var buffer = new byte[16 * 1024];

    try
    {
        while (socket.State == WebSocketState.Open && !context.RequestAborted.IsCancellationRequested)
        {
            using var message = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer, context.RequestAborted);
                if (result.MessageType == WebSocketMessageType.Close) break;
                if (message.Length + result.Count > 64 * 1024)
                {
                    await socket.CloseAsync(WebSocketCloseStatus.MessageTooBig, "Message limit is 64 KB.", CancellationToken.None);
                    return Results.Empty;
                }
                message.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);

            if (result.MessageType == WebSocketMessageType.Close) break;
            var payload = message.ToArray();
            if (result.MessageType == WebSocketMessageType.Text)
            {
                var text = Encoding.UTF8.GetString(payload);
                if (text.StartsWith("SIGNAL|", StringComparison.Ordinal))
                {
                    var separator = text.IndexOf('|', 7);
                    if (separator > 7)
                    {
                        var targetId = text[7..separator];
                        var signalPayload = text[(separator + 1)..];
                        if (room.TryGetValue(targetId, out var target))
                            await SendTextAsync(target, $"SIGNAL|{userId}|{signalPayload}", context.RequestAborted);
                    }
                    continue;
                }
            }
            await BroadcastAsync(room, userId, payload, result.MessageType, context.RequestAborted);
        }
    }
    catch (OperationCanceledException) { }
    catch (WebSocketException) { }
    finally
    {
        room.TryRemove(userId, out _);
        await BroadcastAsync(room, userId, Encoding.UTF8.GetBytes($"LEAVE|{userId}"), WebSocketMessageType.Text, CancellationToken.None);
        peer.Dispose();
        if (room.IsEmpty) rooms.TryRemove(roomId, out _);
    }
    return Results.Empty;
});

app.Run();

static Task SendTextAsync(Peer peer, string text, CancellationToken token) =>
    peer.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, token);

static bool IsSafeToken(string value) =>
    !string.IsNullOrWhiteSpace(value) && value.Length <= 64 &&
    value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

static async Task BroadcastAsync(
    ConcurrentDictionary<string, Peer> room,
    string senderId,
    byte[] payload,
    WebSocketMessageType messageType,
    CancellationToken cancellationToken)
{
    var sends = room.Where(pair => pair.Key != senderId && pair.Value.Socket.State == WebSocketState.Open)
        .Select(pair => pair.Value.SendAsync(payload, messageType, cancellationToken));
    await Task.WhenAll(sends);
}

sealed class Peer(string userId, WebSocket socket) : IDisposable
{
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    public string UserId { get; } = userId;
    public WebSocket Socket { get; } = socket;

    public async Task SendAsync(byte[] payload, WebSocketMessageType type, CancellationToken token)
    {
        await _sendLock.WaitAsync(token);
        try
        {
            if (Socket.State == WebSocketState.Open)
                await Socket.SendAsync(payload, type, true, token);
        }
        catch (WebSocketException) { }
        catch (OperationCanceledException) { }
        finally { _sendLock.Release(); }
    }

    public void Dispose() => _sendLock.Dispose();
}
