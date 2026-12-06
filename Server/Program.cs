using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(30)
});

app.MapGet("/", () => Results.Json(new
{
    name = "KIRI Voice Relay",
    status = "online",
    protocol = "WebSocket",
    note = "Development relay only. Do not expose publicly until authentication and TLS deployment are configured."
}));

var rooms = new ConcurrentDictionary<string, ConcurrentDictionary<string, WebSocket>>();

app.Map("/ws/{roomId}/{userId}", async (HttpContext context, string roomId, string userId) =>
{
    if (!context.WebSockets.IsWebSocketRequest)
        return Results.BadRequest("WebSocket connection required.");

    if (!IsSafeToken(roomId) || !IsSafeToken(userId))
        return Results.BadRequest("Room and user IDs may contain only letters, digits, '-' and '_'.");

    using var socket = await context.WebSockets.AcceptWebSocketAsync();
    var room = rooms.GetOrAdd(roomId, _ => new ConcurrentDictionary<string, WebSocket>());
    if (!room.TryAdd(userId, socket))
    {
        await socket.CloseAsync(WebSocketCloseStatus.PolicyViolation, "User ID already connected", CancellationToken.None);
        return Results.Empty;
    }

    await BroadcastAsync(room, userId, Encoding.UTF8.GetBytes($"JOIN|{userId}"), context.RequestAborted);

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
                if (result.MessageType == WebSocketMessageType.Close)
                    break;

                if (message.Length + result.Count > 64 * 1024)
                {
                    await socket.CloseAsync(WebSocketCloseStatus.MessageTooBig, "Message limit is 64 KB", CancellationToken.None);
                    return Results.Empty;
                }

                message.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);

            if (result.MessageType == WebSocketMessageType.Close)
                break;

            await BroadcastAsync(room, userId, message.ToArray(), context.RequestAborted, result.MessageType);
        }
    }
    catch (OperationCanceledException) { }
    catch (WebSocketException) { }
    finally
    {
        room.TryRemove(userId, out _);
        await BroadcastAsync(room, userId, Encoding.UTF8.GetBytes($"LEAVE|{userId}"), CancellationToken.None);
        if (room.IsEmpty)
            rooms.TryRemove(roomId, out _);
    }

    return Results.Empty;
});

app.Run();

static bool IsSafeToken(string value) =>
    !string.IsNullOrWhiteSpace(value) &&
    value.Length <= 64 &&
    value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

static async Task BroadcastAsync(
    ConcurrentDictionary<string, WebSocket> room,
    string senderId,
    byte[] payload,
    CancellationToken cancellationToken,
    WebSocketMessageType messageType = WebSocketMessageType.Text)
{
    var sends = room
        .Where(pair => pair.Key != senderId && pair.Value.State == WebSocketState.Open)
        .Select(async pair =>
        {
            try
            {
                await pair.Value.SendAsync(payload, messageType, true, cancellationToken);
            }
            catch (WebSocketException) { }
            catch (OperationCanceledException) { }
        });

    await Task.WhenAll(sends);
}
