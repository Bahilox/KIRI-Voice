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
