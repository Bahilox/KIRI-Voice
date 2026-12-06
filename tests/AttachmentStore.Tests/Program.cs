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
try { store.Receive("alice", Wire(new("begin", id, "big.bin", AttachmentStore.MaxFileSize + 1))); throw new Exception("accepted oversized file"); } catch (InvalidDataException) { }
store.Receive("alice", Wire(new("begin", id, "interrupted.bin", 100)));
Check(store.Receive("bob", Wire(new("chunk", id, Data: "AA=="))) == null, "sender isolation");
store.Dispose();
Check(!Directory.EnumerateFiles(AttachmentStore.DownloadDirectory).Any(), "partial cleanup");
Console.WriteLine("PASS: round-trip, traversal, empty file, truncation, checksum, size cap, sender isolation, disconnect cleanup");
