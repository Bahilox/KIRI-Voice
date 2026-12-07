using KiriVoice;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
static void Check(bool ok, string description) { if (!ok) throw new Exception(description); }
using var store = new AttachmentStore();
string Wire(AttachmentStore.Packet p) => JsonSerializer.Serialize(p);
var id = Guid.NewGuid().ToString("N");
var bytes = Encoding.UTF8.GetBytes("Фото и файлы 🐈");
store.Receive("alice", Wire(new("begin", id, "../../фото.txt", bytes.Length)));
store.Receive("alice", Wire(new("chunk", id, Data: Convert.ToBase64String(bytes))));
var saved = store.Receive("alice", Wire(new("end", id, Data: Convert.ToHexString(SHA256.HashData(bytes)))))!;
Check(File.ReadAllBytes(saved.Path).SequenceEqual(bytes), "round-trip bytes");
Check(Path.GetDirectoryName(saved.Path) == AttachmentStore.DownloadDirectory, "path confinement");
File.Delete(saved.Path);
foreach (var empty in new[] { false, true })
{
    id = Guid.NewGuid().ToString("N");
    store.Receive("alice", Wire(new("begin", id, "test.bin", empty ? 0 : 10)));
    if (empty)
    {
        saved = store.Receive("alice", Wire(new("end", id, Data: Convert.ToHexString(SHA256.HashData(Array.Empty<byte>())))))!;
        Check(saved.Size == 0, "empty file"); File.Delete(saved.Path);
    }
    else
    {
        try { store.Receive("alice", Wire(new("end", id, Data: "BAD"))); throw new Exception("accepted truncated file"); }
        catch (InvalidDataException) { }
    }
}
id = Guid.NewGuid().ToString("N");
store.Receive("alice", Wire(new("begin", id, "bad.bin", bytes.Length)));
store.Receive("alice", Wire(new("chunk", id, Data: Convert.ToBase64String(bytes))));
try { store.Receive("alice", Wire(new("end", id, Data: "BAD"))); throw new Exception("accepted wrong hash"); } catch (InvalidDataException) { }
store.Receive("alice", Wire(new("begin", id, "interrupted.bin", 100)));
Check(store.Receive("bob", Wire(new("chunk", id, Data: "AA=="))) == null, "sender isolation");
store.Dispose();
Check(!Directory.EnumerateFiles(AttachmentStore.DownloadDirectory).Any(), "partial cleanup");
Console.WriteLine("PASS: round-trip, traversal, empty file, truncation, checksum, sender isolation, disconnect cleanup");

long freeSpace = 60L * 1024 * 1024 * 1024;
using var diskStore = new AttachmentStore(() => freeSpace);
var large = 50L * 1024 * 1024 * 1024;
diskStore.Receive("alice", Wire(new("begin", id, "large.bin", large)));
try { diskStore.Receive("bob", Wire(new("begin", id, "second.bin", large))); throw new Exception("overcommitted disk"); } catch (IOException) { }
freeSpace = 0;
try { diskStore.Receive("alice", Wire(new("chunk", id, Data: "AA=="))); throw new Exception("wrote to full disk"); } catch (IOException) { }
try { diskStore.Receive("bob", Wire(new("begin", id, "full.bin", 1))); throw new Exception("accepted full disk"); } catch (IOException) { }
Check(!Directory.EnumerateFiles(AttachmentStore.DownloadDirectory).Any(), "disk-full cleanup");
Console.WriteLine("PASS: 50 GB metadata accepted, concurrent reservations, disk full before/during download, cleanup");

var chatDirectory = Path.Combine(Path.GetTempPath(), "KIRI-Chat-Tests-" + Guid.NewGuid().ToString("N"));
var firstUser = new string('a', 32);
var secondUser = new string('b', 32);
var thirdUser = new string('c', 32);
var directId = ChatHistoryStore.GetDirectConversationId(firstUser, secondUser);
Check(directId == ChatHistoryStore.GetDirectConversationId(secondUser, firstUser), "direct chat ID is symmetric");
var directMessage = new ChatHistoryMessage(Guid.NewGuid().ToString("N"), directId, firstUser, "Alice", "Привет, друг 🐈", DateTime.UtcNow);
var chatStore = new ChatHistoryStore(chatDirectory);
chatStore.Append(directMessage);
chatStore.Append(directMessage);
Check(chatStore.Load(directId).Count == 1, "duplicate direct message is ignored");
var reopenedChatStore = new ChatHistoryStore(chatDirectory);
Check(reopenedChatStore.Load(directId).Single().Text == directMessage.Text, "direct chat persists after store restart");

var participants = new[] { firstUser, secondUser, thirdUser };
var groupId = ChatHistoryStore.GetGroupConversationId(participants);
Check(groupId == ChatHistoryStore.GetGroupConversationId(participants.Reverse()), "group chat ID is stable regardless of participant order");
chatStore.SaveGroupMetadata(groupId, participants, new[] { "Alice", "Bob", "Charlie" });
var groupMessage = new ChatHistoryMessage(Guid.NewGuid().ToString("N"), groupId, secondUser, "Bob", "Сообщение группы", DateTime.UtcNow);
chatStore.Append(groupMessage);
var groupStoreAfterRestart = new ChatHistoryStore(chatDirectory);
Check(groupStoreAfterRestart.Load(groupId).Single().Text == groupMessage.Text, "group chat persists after store restart");
Check(groupStoreAfterRestart.LoadGroups().Single().ParticipantIds.Length == 3, "group chat participants persist");
Directory.Delete(chatDirectory, true);
Console.WriteLine("PASS: direct/group chat IDs, local persistence, duplicate suppression, participant metadata");
