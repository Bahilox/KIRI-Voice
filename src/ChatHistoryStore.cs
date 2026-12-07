using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace KiriVoice;

public sealed record ChatHistoryMessage(
    string Id,
    string ConversationId,
    string SenderId,
    string SenderName,
    string Text,
    DateTime SentUtc);

public sealed record GroupChatMetadata(
    string ConversationId,
    string[] ParticipantIds,
    string[] ParticipantNames,
    DateTime LastMessageUtc);

public sealed class ChatHistoryStore
{
    private readonly string _directory;
    private readonly object _sync = new();
    private readonly Dictionary<string, HashSet<string>> _knownMessageIds = new(StringComparer.OrdinalIgnoreCase);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public ChatHistoryStore(string? directory = null)
    {
        _directory = directory ?? Path.Combine(AttachmentStore.DownloadDirectory, "Chats");
        Directory.CreateDirectory(_directory);
    }

    public string DirectoryPath => _directory;

    public static string GetDirectConversationId(string firstUserId, string secondUserId)
    {
        var ids = new[] { firstUserId.Trim().ToLowerInvariant(), secondUserId.Trim().ToLowerInvariant() }
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();
        return "dm_" + Hash(string.Join("|", ids));
    }

    public static string GetGroupConversationId(IEnumerable<string> participantIds)
    {
        var ids = participantIds
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim().ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();
        return Hash(string.Join("|", ids));
    }

    public static bool IsGroupConversationId(string conversationId) =>
        conversationId.Length == 64 && conversationId.All(Uri.IsHexDigit);

    public void Append(ChatHistoryMessage message)
    {
        if (string.IsNullOrWhiteSpace(message.Id) ||
            string.IsNullOrWhiteSpace(message.ConversationId) ||
            string.IsNullOrWhiteSpace(message.SenderId) ||
            message.Text.Length > 4000 ||
            !IsValidConversationId(message.ConversationId))
            throw new InvalidDataException("Некорректное сообщение чата.");

        lock (_sync)
        {
            Directory.CreateDirectory(_directory);
            if (!_knownMessageIds.TryGetValue(message.ConversationId, out var ids))
            {
                ids = LoadCore(message.ConversationId).Select(x => x.Id)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                _knownMessageIds[message.ConversationId] = ids;
            }

            if (!ids.Add(message.Id))
                return;

            File.AppendAllText(GetHistoryPath(message.ConversationId),
                JsonSerializer.Serialize(message) + Environment.NewLine,
                new UTF8Encoding(false));

            if (IsGroupConversationId(message.ConversationId))
                UpdateGroupLastMessage(message.ConversationId, message.SentUtc);
        }
    }

    public IReadOnlyList<ChatHistoryMessage> Load(string conversationId)
    {
        if (!IsValidConversationId(conversationId))
            return Array.Empty<ChatHistoryMessage>();

        lock (_sync)
            return LoadCore(conversationId);
    }

    public void SaveGroupMetadata(string conversationId, IEnumerable<string> participantIds, IEnumerable<string> participantNames)
    {
        if (!IsGroupConversationId(conversationId))
            throw new InvalidDataException("Некорректный идентификатор группового чата.");

        var ids = participantIds.Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var names = participantNames.ToArray();
        if (ids.Length < 3 || ids.Length > 5)
            throw new InvalidDataException("В групповом чате должно быть от 3 до 5 участников.");

        lock (_sync)
        {
            Directory.CreateDirectory(_directory);
            var old = LoadGroupMetadataCore(conversationId);
            var metadata = new GroupChatMetadata(
                conversationId,
                ids,
                names.Length == ids.Length ? names : ids,
                old?.LastMessageUtc ?? DateTime.UtcNow);
            File.WriteAllText(GetGroupMetadataPath(conversationId),
                JsonSerializer.Serialize(metadata, JsonOptions), new UTF8Encoding(false));
        }
    }

    public GroupChatMetadata? GetGroupMetadata(string conversationId)
    {
        if (!IsGroupConversationId(conversationId)) return null;
        lock (_sync) return LoadGroupMetadataCore(conversationId);
    }

    public IReadOnlyList<GroupChatMetadata> LoadGroups()
    {
        lock (_sync)
        {
            if (!Directory.Exists(_directory))
                return Array.Empty<GroupChatMetadata>();

            var groups = new List<GroupChatMetadata>();
            foreach (var path in Directory.EnumerateFiles(_directory, "group_*.meta.json"))
            {
                try
                {
                    var item = JsonSerializer.Deserialize<GroupChatMetadata>(File.ReadAllText(path, Encoding.UTF8));
                    if (item != null && IsGroupConversationId(item.ConversationId))
                        groups.Add(item);
                }
                catch { }
            }

            return groups.OrderByDescending(x => x.LastMessageUtc).ToArray();
        }
    }

    private IReadOnlyList<ChatHistoryMessage> LoadCore(string conversationId)
    {
        var path = GetHistoryPath(conversationId);
        if (!File.Exists(path)) return Array.Empty<ChatHistoryMessage>();

        var messages = new List<ChatHistoryMessage>();
        foreach (var line in File.ReadLines(path, Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                var message = JsonSerializer.Deserialize<ChatHistoryMessage>(line);
                if (message != null && message.ConversationId == conversationId)
                    messages.Add(message);
            }
            catch { }
        }
        return messages;
    }

    private GroupChatMetadata? LoadGroupMetadataCore(string conversationId)
    {
        var path = GetGroupMetadataPath(conversationId);
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<GroupChatMetadata>(File.ReadAllText(path, Encoding.UTF8)); }
        catch { return null; }
    }

    private void UpdateGroupLastMessage(string conversationId, DateTime sentUtc)
    {
        var old = LoadGroupMetadataCore(conversationId);
        if (old == null) return;
        var updated = old with { LastMessageUtc = sentUtc };
        File.WriteAllText(GetGroupMetadataPath(conversationId),
            JsonSerializer.Serialize(updated, JsonOptions), new UTF8Encoding(false));
    }

    private string GetHistoryPath(string conversationId)
    {
        if (!IsValidConversationId(conversationId))
            throw new InvalidDataException("Некорректный идентификатор чата.");
        var prefix = IsGroupConversationId(conversationId) ? "group_" : "";
        return Path.Combine(_directory, prefix + conversationId + ".jsonl");
    }

    private string GetGroupMetadataPath(string conversationId) =>
        Path.Combine(_directory, "group_" + conversationId + ".meta.json");

    private static bool IsValidConversationId(string conversationId) =>
        conversationId.StartsWith("dm_", StringComparison.Ordinal) &&
        conversationId.Length == 67 && conversationId[3..].All(Uri.IsHexDigit) ||
        IsGroupConversationId(conversationId);

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
