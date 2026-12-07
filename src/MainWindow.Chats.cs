using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace KiriVoice;

public partial class MainWindow
{
    private readonly ChatHistoryStore _chatHistory = new();
    private readonly Dictionary<string, int> _unreadDirectMessages = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _activeGroupParticipantIds = new();
    private readonly HashSet<string> _roomConversationParticipantIds = new(StringComparer.OrdinalIgnoreCase);
    private string _activeConversationId = "";
    private string? _activeChatPeerId;
    private string _roomConversationId = "";
    private string? _roomDirectPeerId;

    private sealed record ChatWirePacket(string Id, DateTime SentUtc, string Text);
    private static readonly JsonSerializerOptions ChatWireJsonOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private void InitializeChatUi()
    {
        ChatRoomNameText.Text = "\u0412\u044b\u0431\u0435\u0440\u0438 \u0434\u0440\u0443\u0433\u0430";
        ChatMessagesPanel.Children.Clear();
        ChatMessagesPanel.Children.Add(new TextBlock
        {
            Text = "Открой чат с другом слева. Переписка сохраняется на этом компьютере.",
            Foreground = Brushes.Gray,
            FontSize = 12,
            TextWrapping = System.Windows.TextWrapping.Wrap,
            Margin = new Thickness(8, 8, 8, 8)
        });
        SetChatInputEnabled(false);
        RefreshGroupChats();
    }

    private void SetChatInputEnabled(bool enabled)
    {
        ChatInputBox.IsEnabled = enabled;
        SendMessageButton.IsEnabled = enabled;
        AttachFileButton.IsEnabled = enabled && _relaySocket?.State == System.Net.WebSockets.WebSocketState.Open &&
            !string.IsNullOrWhiteSpace(_roomConversationId) &&
            string.Equals(_activeConversationId, _roomConversationId, StringComparison.OrdinalIgnoreCase);
    }

    private void OpenFriendChatButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.Tag is string peerId)
            OpenDirectChat(peerId);
    }

    private void OpenDirectChat(string peerId)
    {
        if (string.IsNullOrWhiteSpace(peerId) || peerId == _friendCode) return;

        _unreadDirectMessages.Remove(peerId);
        var conversationId = ChatHistoryStore.GetDirectConversationId(_friendCode, peerId);
        _activeConversationId = conversationId;
        _activeChatPeerId = peerId;
        _activeGroupParticipantIds.Clear();
        _ = RequestFriendProfileAsync(peerId);

        var title = FindFriendName(peerId);
        if (string.IsNullOrWhiteSpace(title))
            title = _participantNames.TryGetValue(peerId, out var publicName) ? publicName : peerId[..Math.Min(8, peerId.Length)];

        LoadConversationIntoView(conversationId, title);
        RefreshFriends();
    }

    private void OpenGroupChatButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.Tag is string conversationId)
            OpenGroupConversation(conversationId);
    }

    private void OpenGroupConversation(string conversationId)
    {
        var metadata = _chatHistory.GetGroupMetadata(conversationId);
        if (metadata == null) return;

        _activeConversationId = conversationId;
        _activeChatPeerId = null;
        _activeGroupParticipantIds.Clear();
        _activeGroupParticipantIds.AddRange(metadata.ParticipantIds);

        var names = metadata.ParticipantIds
                .Where(id => !string.Equals(id, _friendCode, StringComparison.OrdinalIgnoreCase))
                .Select(GetParticipantDisplayName);
        var title = "Группа: " + string.Join(", ", names);
        LoadConversationIntoView(conversationId, title);
    }

    private void LoadConversationIntoView(string conversationId, string title)
    {
        ChatRoomNameText.Text = title;
        ChatMessagesPanel.Children.Clear();

        var messages = _chatHistory.Load(conversationId);
        foreach (var message in messages)
            RenderChatHistoryMessage(message);

        if (messages.Count == 0)
        {
            ChatMessagesPanel.Children.Add(new TextBlock
            {
                Text = "Это начало переписки. Напиши первое сообщение.",
                Foreground = Brushes.Gray,
                FontSize = 12,
                Margin = new Thickness(8, 8, 8, 8)
            });
        }

        SetChatInputEnabled(true);
        ChatInputBox.Focus();
        ChatScrollViewer.ScrollToEnd();
    }

    private void UpdateSavedGroupParticipantNames(string participantId)
    {
        foreach (var group in _chatHistory.LoadGroups())
        {
            if (!group.ParticipantIds.Contains(participantId, StringComparer.OrdinalIgnoreCase))
                continue;

            var names = group.ParticipantIds.Select(GetParticipantDisplayName).ToArray();
            _chatHistory.SaveGroupMetadata(group.ConversationId, group.ParticipantIds, names);
        }
        RefreshGroupChats();
        RefreshActiveChatNames();
    }
    private void RefreshActiveChatNames()
    {
        if (string.IsNullOrWhiteSpace(_activeConversationId)) return;

        string title;
        if (!string.IsNullOrWhiteSpace(_activeChatPeerId))
        {
            title = GetParticipantDisplayName(_activeChatPeerId);
        }
        else
        {
            var metadata = _chatHistory.GetGroupMetadata(_activeConversationId);
            if (metadata == null) return;
            var names = metadata.ParticipantIds
                .Where(id => !string.Equals(id, _friendCode, StringComparison.OrdinalIgnoreCase))
                .Select(GetParticipantDisplayName);
            title = "Группа: " + string.Join(", ", names);
        }

        ChatRoomNameText.Text = title;
        ChatMessagesPanel.Children.Clear();
        foreach (var message in _chatHistory.Load(_activeConversationId))
            RenderChatHistoryMessage(message);
        ChatScrollViewer.ScrollToEnd();
    }
    private void RefreshGroupChats()
    {
        if (GroupChatsPanel == null) return;
        GroupChatsPanel.Children.Clear();

        foreach (var group in _chatHistory.LoadGroups())
        {
            var names = group.ParticipantIds
                .Where(id => !string.Equals(id, _friendCode, StringComparison.OrdinalIgnoreCase))
                .Select(GetParticipantDisplayName);
            var title = string.Join(", ", names);
            var button = new Button
            {
                Content = "◉  " + (title.Length > 30 ? title[..27] + "..." : title),
                Tag = group.ConversationId,
                HorizontalContentAlignment = System.Windows.HorizontalAlignment.Left,
                Background = new SolidColorBrush(Color.FromRgb(41, 45, 55)),
                Foreground = Brushes.WhiteSmoke,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(8, 7, 8, 7),
                Margin = new Thickness(0, 0, 0, 5),
                FontSize = 10,
                ToolTip = title
            };
            button.Click += OpenGroupChatButton_Click;
            GroupChatsPanel.Children.Add(button);
        }
    }

    private void UpdateRoomChatConversation()
    {
        if (_roomDirectPeerId is { Length: > 0 } directPeerId)
        {
            _roomConversationId = ChatHistoryStore.GetDirectConversationId(_friendCode, directPeerId);
            OpenDirectChat(directPeerId);
            return;
        }

        var participants = _roomConversationParticipantIds
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (participants.Length < 2) return;

        if (participants.Length == 2)
        {
            var peerId = participants.First(x => !string.Equals(x, _friendCode, StringComparison.OrdinalIgnoreCase));
            _roomConversationId = ChatHistoryStore.GetDirectConversationId(_friendCode, peerId);
            OpenDirectChat(peerId);
            return;
        }

        var groupId = ChatHistoryStore.GetGroupConversationId(participants);
        var names = participants.Select(GetParticipantDisplayName).ToArray();
        _chatHistory.SaveGroupMetadata(groupId, participants, names);
        _roomConversationId = groupId;
        OpenGroupConversation(groupId);
        RefreshGroupChats();
    }

    private void AddRoomChatMessage(string senderId, string message)
    {
        if (string.IsNullOrWhiteSpace(_roomConversationId)) return;
        var item = new ChatHistoryMessage(
            Guid.NewGuid().ToString("N"),
            _roomConversationId,
            senderId,
            GetParticipantDisplayName(senderId),
            message,
            DateTime.UtcNow);
        StoreAndRenderChatMessage(item);
    }

    private void StoreAndRenderChatMessage(ChatHistoryMessage message)
    {
        try
        {
            _chatHistory.Append(message);
        }
        catch (Exception ex)
        {
            StatusText.Text = "Не удалось сохранить сообщение: " + ex.Message;
        }

        if (string.Equals(_activeConversationId, message.ConversationId, StringComparison.OrdinalIgnoreCase))
        {
            if (ChatMessagesPanel.Children.Count == 1 && ChatMessagesPanel.Children[0] is TextBlock)
                ChatMessagesPanel.Children.Clear();
            RenderChatHistoryMessage(message);
        }
        else if (message.ConversationId.StartsWith("dm_", StringComparison.Ordinal) &&
                 !string.Equals(message.SenderId, _friendCode, StringComparison.OrdinalIgnoreCase))
        {
            if (_friends.Any(x => string.Equals(x.Id, message.SenderId, StringComparison.OrdinalIgnoreCase)))
            {
                _unreadDirectMessages[message.SenderId] = _unreadDirectMessages.TryGetValue(message.SenderId, out var count) ? count + 1 : 1;
                RefreshFriends();
            }
            StatusText.Text = "Новое сообщение от " + message.SenderName;
        }

if (ChatMessagesPanel.Children.Count > 0 && string.Equals(_activeConversationId, message.ConversationId, StringComparison.OrdinalIgnoreCase))
            ChatScrollViewer.ScrollToEnd();
        RefreshGroupChats();
    }

    private void RenderChatHistoryMessage(ChatHistoryMessage message)
    {
        var block = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(43, 47, 57)),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(9, 7, 9, 7),
            Margin = new Thickness(0, 0, 0, 6)
        };
        var stack = new StackPanel();
        var header = new Grid();
        header.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new System.Windows.GridLength(1, System.Windows.GridUnitType.Star) });
        header.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = System.Windows.GridLength.Auto });
        var name = new TextBlock
        {
            Text = string.Equals(message.SenderId, _friendCode, StringComparison.OrdinalIgnoreCase)
                ? _profileName
                : GetParticipantDisplayName(message.SenderId),
            Foreground = new SolidColorBrush(Color.FromRgb(170, 179, 255)),
            FontSize = 10,
            FontWeight = FontWeights.SemiBold
        };
        var time = new TextBlock
        {
            Text = message.SentUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm"),
            Foreground = Brushes.Gray,
            FontSize = 9,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right
        };
        System.Windows.Controls.Grid.SetColumn(time, 1);
        header.Children.Add(name);
        header.Children.Add(time);
        stack.Children.Add(header);
        stack.Children.Add(new TextBlock
        {
            Text = message.Text,
            Foreground = Brushes.WhiteSmoke,
            FontSize = 12,
            TextWrapping = System.Windows.TextWrapping.Wrap,
            Margin = new Thickness(0, 3, 0, 0)
        });
        block.Child = stack;
        ChatMessagesPanel.Children.Add(block);
    }

    private async Task EnsurePresenceForChatAsync()
    {
        if (_presenceSocket?.State == System.Net.WebSockets.WebSocketState.Open) return;
        await ConnectPresenceAsync();
        if (_presenceSocket?.State != System.Net.WebSockets.WebSocketState.Open)
            throw new InvalidOperationException("Нет соединения с сетью KIRI Voice.");
    }

    private async Task RequestFriendProfileAsync(string peerId)
    {
        if (!IsFriendCodeValue(peerId) || string.Equals(peerId, _friendCode, StringComparison.OrdinalIgnoreCase))
            return;

        try
        {
            await EnsurePresenceForChatAsync();
            await SendPresenceTextAsync("WATCH|" + peerId);
        }
        catch { }
    }

    private static string EncodeChatPacket(ChatWirePacket packet) =>
        Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(packet, ChatWireJsonOptions));

    private static ChatWirePacket? DecodeChatPacket(string encoded)
    {
        try
        {
            var bytes = Convert.FromBase64String(encoded);
            if (bytes.Length is 0 or > 18 * 1024) return null;
            var packet = JsonSerializer.Deserialize<ChatWirePacket>(bytes, ChatWireJsonOptions);
            if (packet == null || !Guid.TryParseExact(packet.Id, "N", out _) ||
                packet.Text is null || packet.Text.Length is 0 or > 4000)
                return null;
            return packet;
        }
        catch { return null; }
    }

    private async Task SendDirectChatMessageAsync(string peerId, string text)
    {
        await EnsurePresenceForChatAsync();
        var packet = new ChatWirePacket(Guid.NewGuid().ToString("N"), DateTime.UtcNow, text);
        await SendPresenceTextAsync("DM|" + peerId + "|" + EncodeChatPacket(packet));

        var message = new ChatHistoryMessage(packet.Id,
            ChatHistoryStore.GetDirectConversationId(_friendCode, peerId),
            _friendCode, _profileName, text, packet.SentUtc);
        StoreAndRenderChatMessage(message);
    }

    private async Task SendGroupChatMessageAsync(string conversationId, string text)
    {
        await EnsurePresenceForChatAsync();
        var metadata = _chatHistory.GetGroupMetadata(conversationId);
        if (metadata == null)
            throw new InvalidOperationException("Не найдена информация об участниках группового чата.");

        var targets = metadata.ParticipantIds
                .Where(id => !string.Equals(id, _friendCode, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (targets.Length == 0)
            throw new InvalidOperationException("В групповом чате нет других участников.");

        var packet = new ChatWirePacket(Guid.NewGuid().ToString("N"), DateTime.UtcNow, text);
        var encoded = EncodeChatPacket(packet);
        await SendPresenceTextAsync($"GDM|{conversationId}|{string.Join(",", targets)}|{encoded}");

        var message = new ChatHistoryMessage(packet.Id, conversationId, _friendCode, _profileName, text, packet.SentUtc);
        StoreAndRenderChatMessage(message);
    }

    private void HandleIncomingDirectChat(string senderId, string encoded)
    {
        var packet = DecodeChatPacket(encoded);
        if (packet == null || !IsFriendCodeValue(senderId) || senderId == _friendCode) return;

        var conversationId = ChatHistoryStore.GetDirectConversationId(_friendCode, senderId);
        var message = new ChatHistoryMessage(packet.Id, conversationId, senderId,
            GetParticipantDisplayName(senderId), packet.Text, packet.SentUtc);
        StoreAndRenderChatMessage(message);
    }

    private void HandleIncomingGroupChat(string senderId, string conversationId, string encoded)
    {
        var packet = DecodeChatPacket(encoded);
        if (packet == null || !IsFriendCodeValue(senderId) || senderId == _friendCode ||
            !ChatHistoryStore.IsGroupConversationId(conversationId)) return;

        var message = new ChatHistoryMessage(packet.Id, conversationId, senderId,
            GetParticipantDisplayName(senderId), packet.Text, packet.SentUtc);
        StoreAndRenderChatMessage(message);
    }

    private static bool IsFriendCodeValue(string value) =>
        value.Length == 32 && value.All(Uri.IsHexDigit);

    private async Task SendCurrentChatMessageAsync(string text)
    {
        if (string.IsNullOrWhiteSpace(_activeConversationId))
            throw new InvalidOperationException("Сначала выбери друга или групповой чат.");

        if (!string.IsNullOrWhiteSpace(_activeChatPeerId))
        {
            await SendDirectChatMessageAsync(_activeChatPeerId, text);
            return;
        }

        if (_activeGroupParticipantIds.Count >= 3 &&
            ChatHistoryStore.IsGroupConversationId(_activeConversationId))
        {
            await SendGroupChatMessageAsync(_activeConversationId, text);
            return;
        }

        throw new InvalidOperationException("Выбранный чат не имеет доступных получателей.");
    }

    private void HandleChatDeliveryFailure(string text)
    {
        if (text.StartsWith("DM_OFFLINE|", StringComparison.Ordinal))
        {
            var peerId = text[11..].Split('|')[0];
            StatusText.Text = "Друг не в сети. Сообщение сохранено только на этом компьютере.";
            if (_activeChatPeerId == peerId)
                StatusText.Text += " Доставка не выполнена.";
        }
        else if (text.StartsWith("GDM_OFFLINE|", StringComparison.Ordinal))
        {
            var parts = text.Split('|', 3);
            var offline = parts.Length == 3 ? parts[2].Split(',', StringSplitOptions.RemoveEmptyEntries).Length : 0;
            StatusText.Text = offline > 0
                ? $"Сообщение сохранено локально, но сейчас не в сети участников: {offline}."
                : "Не удалось доставить сообщение всем участникам.";
        }
    }
}
