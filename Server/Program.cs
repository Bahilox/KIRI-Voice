using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });

app.MapGet("/", () => Results.Json(new
{
    name = "KIRI Voice Relay",
    version = "5.9.13",
    status = "online",
    protocol = "WebSocket",
    authentication = "room phrase hash + private friend code",
    maxParticipantsPerRoom = 5,
    features = new[] { "room-signaling", "p2p-file-transfer", "voice-relay-fallback", "screen-share-relay-fallback", "persistent-local-chat", "direct-and-group-messaging" }
}));

const int MaxParticipantsPerRoom = 5;
var onlineUsers = new ConcurrentDictionary<string, Peer>();
var presenceWatchers = new ConcurrentDictionary<string, ConcurrentDictionary<string, byte>>();

app.Map("/presence/{userId}", async (HttpContext context, string userId) =>
{
    if (!context.WebSockets.IsWebSocketRequest)
        return Results.BadRequest("WebSocket connection required.");
    if (!IsFriendCode(userId))
        return Results.BadRequest("Invalid friend code.");

    using var socket = await context.WebSockets.AcceptWebSocketAsync();
    var peer = new Peer(userId, socket);
    if (!onlineUsers.TryAdd(userId, peer))
    {
        await socket.CloseAsync(WebSocketCloseStatus.PolicyViolation, "This friend code is already online.", CancellationToken.None);
        return Results.Empty;
    }

    await SendTextAsync(peer, $"READY|{userId}", context.RequestAborted);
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
                if (message.Length + result.Count > 24 * 1024)
                {
                    await socket.CloseAsync(WebSocketCloseStatus.MessageTooBig, "Message limit is 24 KB.", CancellationToken.None);
                    return Results.Empty;
                }
                message.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);

            if (result.MessageType == WebSocketMessageType.Close) break;
            if (result.MessageType != WebSocketMessageType.Text) continue;
            var text = Encoding.UTF8.GetString(message.ToArray());
            if (text.StartsWith("PROFILE|", StringComparison.Ordinal))
            {
                var profileName = text[8..].Trim().Normalize(NormalizationForm.FormC);
                if (profileName.Length is 0 or > 32 || profileName.Any(c => char.IsControl(c) || c == '|'))
                    continue;

                peer.ProfileName = profileName;
                if (presenceWatchers.TryGetValue(userId, out var watchers))
                {
                    foreach (var watcherId in watchers.Keys)
                    {
                        if (onlineUsers.TryGetValue(watcherId, out var watcher))
                            await SendTextAsync(watcher, $"PROFILE|{userId}|{profileName}", context.RequestAborted);
                    }
                }
                continue;
            }

            if (text.StartsWith("WATCH|", StringComparison.Ordinal))
            {
                var watchedId = text[6..].Trim();
                if (!IsFriendCode(watchedId) || watchedId == userId)
                    continue;

                var watchers = presenceWatchers.GetOrAdd(watchedId, _ => new ConcurrentDictionary<string, byte>());
                watchers[userId] = 0;
                if (onlineUsers.TryGetValue(watchedId, out var watchedPeer) && !string.IsNullOrWhiteSpace(watchedPeer.ProfileName))
                    await SendTextAsync(peer, $"PROFILE|{watchedId}|{watchedPeer.ProfileName}", context.RequestAborted);
                continue;
            }

            if (text.StartsWith("DM|", StringComparison.Ordinal))
            {
                var dmParts = text.Split('|', 3);
                if (dmParts.Length != 3 || !IsFriendCode(dmParts[1]) || dmParts[1] == userId ||
                    dmParts[2].Length is 0 or > 24000)
                    continue;

                if (onlineUsers.TryGetValue(dmParts[1], out var recipient) && recipient.Socket.State == WebSocketState.Open)
                    await SendTextAsync(recipient, $"DM|{userId}|{dmParts[2]}", context.RequestAborted);
                else
                    await SendTextAsync(peer, $"DM_OFFLINE|{dmParts[1]}", context.RequestAborted);
                continue;
            }

            if (text.StartsWith("GDM|", StringComparison.Ordinal))
            {
                var groupParts = text.Split('|', 4);
                if (groupParts.Length != 4 || !IsRoomHash(groupParts[1]) || groupParts[3].Length is 0 or > 24000)
                    continue;

                var rawTargets = groupParts[2].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var targets = rawTargets.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (targets.Length is < 2 or > MaxParticipantsPerRoom - 1 ||
                    targets.Length != rawTargets.Length ||
                    targets.Any(id => !IsFriendCode(id) || id == userId) ||
                    !string.Equals(GetGroupConversationHash(targets.Append(userId)), groupParts[1], StringComparison.OrdinalIgnoreCase))
                    continue;

                var offline = new List<string>();
                foreach (var recipientId in targets)
                {
                    if (onlineUsers.TryGetValue(recipientId, out var recipient) && recipient.Socket.State == WebSocketState.Open)
                        await SendTextAsync(recipient, $"GDM|{userId}|{groupParts[1]}|{groupParts[3]}", context.RequestAborted);
                    else
                        offline.Add(recipientId);
                }

                if (offline.Count > 0)
                    await SendTextAsync(peer, $"GDM_OFFLINE|{groupParts[1]}|{string.Join(",", offline)}", context.RequestAborted);
                continue;
            }

            if (!text.StartsWith("CALL|", StringComparison.Ordinal)) continue;

            var parts = text.Split('|', 4);
            if (parts.Length != 4 || !IsFriendCode(parts[1]) || !IsRoomHash(parts[2])) continue;
            var targetId = parts[1];
            if (targetId == userId) continue;
            var callerName = parts[3].Length <= 64 ? parts[3] : parts[3][..64];

            if (onlineUsers.TryGetValue(targetId, out var target) && target.Socket.State == WebSocketState.Open)
                await SendTextAsync(target, $"CALL|{userId}|{parts[2]}|{callerName}", context.RequestAborted);
            else
                await SendTextAsync(peer, $"OFFLINE|{targetId}", context.RequestAborted);
        }
    }
    catch (OperationCanceledException) { }
    catch (WebSocketException) { }
    finally
    {
        if (onlineUsers.TryGetValue(userId, out var current) && ReferenceEquals(current, peer))
            onlineUsers.TryRemove(userId, out _);
        foreach (var entry in presenceWatchers)
        {
            entry.Value.TryRemove(userId, out _);
            if (entry.Value.IsEmpty)
                presenceWatchers.TryRemove(entry.Key, out _);
        }
        peer.Dispose();
    }
    return Results.Empty;
});
var rooms = new ConcurrentDictionary<string, ConcurrentDictionary<string, Peer>>();
var roomHosts = new ConcurrentDictionary<string, RoomHostState>();

app.Map("/ws/{roomId}/{userId}", async (HttpContext context, string roomId, string userId) =>
{
    if (!context.WebSockets.IsWebSocketRequest)
        return Results.BadRequest("WebSocket connection required.");
    if (!IsRoomHash(roomId) || !IsSafeToken(userId))
        return Results.BadRequest("Invalid room ID or user ID.");

    using var socket = await context.WebSockets.AcceptWebSocketAsync();
    var room = rooms.GetOrAdd(roomId, _ => new ConcurrentDictionary<string, Peer>());
    var peer = new Peer(userId, socket);
    var hostState = roomHosts.GetOrAdd(roomId, _ => new RoomHostState());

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

    if (string.IsNullOrEmpty(hostState.HostId)) hostState.HostId = userId;
    var existingPeers = room.Values.Where(existing => existing.UserId != userId).ToArray();
    var existingIds = existingPeers.Select(existing => existing.UserId).ToArray();
    await SendTextAsync(peer, $"PEERS|{string.Join(",", existingIds)}", context.RequestAborted);
    await SendTextAsync(peer, $"HOST|{hostState.HostId}|{hostState.Mode}", context.RequestAborted);
    foreach (var existing in existingPeers)
    {
        if (!string.IsNullOrWhiteSpace(existing.ProfileName))
            await SendTextAsync(peer, $"PROFILE|{existing.UserId}|{existing.ProfileName}", context.RequestAborted);
        if (existing.AvatarBytes is { Length: > 0 } avatar)
            await SendTextAsync(peer, $"AVATAR|{existing.UserId}|{Convert.ToBase64String(avatar)}", context.RequestAborted);
    }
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
                if (text.StartsWith("PING|", StringComparison.Ordinal))
                {
                    await SendTextAsync(peer, "PONG|" + text[5..], context.RequestAborted);
                    continue;
                }
                if (text.StartsWith("HOST_METRIC|", StringComparison.Ordinal))
                {
                    if (double.TryParse(text[12..], System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var rtt) && rtt is >= 0 and <= 10000)
                    {
                        peer.RelayRttMs = rtt;
                        if (hostState.Mode == "auto")
                            await TryElectBestHostAsync(room, hostState, context.RequestAborted);
                    }
                    continue;
                }
                if (text.StartsWith("HOST_MODE|", StringComparison.Ordinal))
                {
                    if (hostState.HostId == userId)
                    {
                        var mode = text[10..];
                        if (mode is "auto" or "manual")
                        {
                            hostState.Mode = mode;
                            if (mode == "auto") await TryElectBestHostAsync(room, hostState, context.RequestAborted, true);
                            else await BroadcastHostAsync(room, hostState, context.RequestAborted);
                        }
                    }
                    continue;
                }
                if (text.StartsWith("HOST_SET|", StringComparison.Ordinal))
                {
                    var requested = text[9..];
                    if (hostState.HostId == userId && room.ContainsKey(requested))
                    {
                        hostState.Mode = "manual";
                        hostState.HostId = requested;
                        await BroadcastHostAsync(room, hostState, context.RequestAborted);
                    }
                    continue;
                }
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
                if (text.StartsWith("AVATAR|", StringComparison.Ordinal))
                {
                    var separator = text.IndexOf('|', 7);
                    if (separator > 7 && text[7..separator] == userId && text.Length <= 64 * 1024)
                    {
                        var encoded = text[(separator + 1)..];
                        if (encoded.Length == 0)
                        {
                            peer.AvatarBytes = null;
                            await BroadcastAsync(room, userId, payload, WebSocketMessageType.Text, context.RequestAborted);
                            continue;
                        }

                        var decoded = new byte[45 * 1024];
                        if (Convert.TryFromBase64String(encoded, decoded, out var written) && written is > 0 and <= 45 * 1024)
                        {
                            peer.AvatarBytes = decoded[..written];
                            await BroadcastAsync(room, userId, payload, WebSocketMessageType.Text, context.RequestAborted);
                        }
                    }
                    continue;
                }
                if (text.StartsWith("FILE_OFFER|", StringComparison.Ordinal))
                {
                    // Only file metadata is relayed. File bytes must use the peer-to-peer WebRTC data channel.
                    if (text.Length <= 8 * 1024)
                        await BroadcastAsync(room, userId,
                            Encoding.UTF8.GetBytes($"FILE_OFFER|{userId}|{text[11..]}"),
                            WebSocketMessageType.Text, context.RequestAborted);
                    continue;
                }
                if (text.StartsWith("FILE|", StringComparison.Ordinal))
                {
                    // Legacy file-content relay is intentionally disabled.
                    continue;
                }
                if (text.StartsWith("CHAT|", StringComparison.Ordinal))
                {
                    var chatText = text[5..];
                    if (chatText.Length > 4000) continue;
                    await BroadcastAsync(room, userId,
                        Encoding.UTF8.GetBytes($"CHAT|{userId}|{chatText}"),
                        WebSocketMessageType.Text, context.RequestAborted);
                    continue;
                }
                if (text.StartsWith("PROFILE|", StringComparison.Ordinal))
                {
                    var profileName = text[8..].Trim().Normalize(NormalizationForm.FormC);
                    if (profileName.Length is 0 or > 32 ||
                        profileName.Any(c => char.IsControl(c) || c == '|'))
                        continue;

                    peer.ProfileName = profileName;
                    await BroadcastAsync(room, userId,
                        Encoding.UTF8.GetBytes($"PROFILE|{userId}|{profileName}"),
                        WebSocketMessageType.Text, context.RequestAborted);
                    continue;
                }
            }

            if (result.MessageType == WebSocketMessageType.Binary &&
                payload.Length >= 6 &&
                payload[0] == (byte)'K' && payload[1] == (byte)'I' &&
                payload[2] == (byte)'R' && payload[3] == (byte)'1')
            {
                var mediaType = payload[4];
                var mediaLength = payload.Length - 5;
                var validMedia = mediaType == 1
                    ? mediaLength is > 0 and <= 4096
                    : mediaType == 2 && mediaLength is > 0 and <= 60 * 1024;
                if (!validMedia)
                    continue;

                var senderBytes = Encoding.ASCII.GetBytes(userId);
                if (senderBytes.Length is 0 or > 64)
                    continue;

                // Stamp the authenticated room connection ID instead of trusting a client-supplied sender.
                var relayed = new byte[payload.Length + senderBytes.Length + 1];
                Buffer.BlockCopy(payload, 0, relayed, 0, 4);
                relayed[4] = (byte)senderBytes.Length;
                Buffer.BlockCopy(senderBytes, 0, relayed, 5, senderBytes.Length);
                relayed[5 + senderBytes.Length] = mediaType;
                Buffer.BlockCopy(payload, 5, relayed, 6 + senderBytes.Length, mediaLength);
                await BroadcastAsync(room, userId, relayed, WebSocketMessageType.Binary, context.RequestAborted);
                continue;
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
        if (hostState.HostId == userId)
        {
            hostState.HostId = room.Values.OrderBy(p => p.RelayRttMs ?? double.MaxValue).FirstOrDefault()?.UserId ?? "";
            await BroadcastHostAsync(room, hostState, CancellationToken.None);
        }
        peer.Dispose();
        if (room.IsEmpty)
        {
            rooms.TryRemove(roomId, out _);
            roomHosts.TryRemove(roomId, out _);
        }
    }
    return Results.Empty;
});

app.Run();

static async Task TryElectBestHostAsync(ConcurrentDictionary<string, Peer> room, RoomHostState state, CancellationToken token, bool force = false)
{
    var candidates = room.Values.Where(p => p.RelayRttMs.HasValue).OrderBy(p => p.RelayRttMs!.Value).ToArray();
    if (candidates.Length == 0) return;
    var best = candidates[0];
    var current = room.Values.FirstOrDefault(p => p.UserId == state.HostId);
    if (!force && current?.RelayRttMs is double currentRtt && best.RelayRttMs!.Value >= currentRtt * 0.80) return;
    if (state.HostId == best.UserId) return;
    state.HostId = best.UserId;
    await BroadcastHostAsync(room, state, token);
}

static Task BroadcastHostAsync(ConcurrentDictionary<string, Peer> room, RoomHostState state, CancellationToken token) =>
    BroadcastAsync(room, "", Encoding.UTF8.GetBytes($"HOST|{state.HostId}|{state.Mode}"), WebSocketMessageType.Text, token);

static Task SendTextAsync(Peer peer, string text, CancellationToken token) =>
    peer.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, token);

static string GetGroupConversationHash(IEnumerable<string> participantIds)
{
    var ids = participantIds
        .Select(x => x.Trim().ToLowerInvariant())
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .OrderBy(x => x, StringComparer.Ordinal)
        .ToArray();
    return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("|", ids)))).ToLowerInvariant();
}

static bool IsRoomHash(string value) =>
    value.Length == 64 && value.All(Uri.IsHexDigit);

static bool IsFriendCode(string value) =>
    value.Length == 32 && value.All(Uri.IsHexDigit);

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

sealed class RoomHostState { public string HostId { get; set; } = ""; public string Mode { get; set; } = "auto"; }

sealed class Peer(string userId, WebSocket socket) : IDisposable
{
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    public string UserId { get; } = userId;
    public WebSocket Socket { get; } = socket;
    public byte[]? AvatarBytes { get; set; }
    public string? ProfileName { get; set; }
    public double? RelayRttMs { get; set; }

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