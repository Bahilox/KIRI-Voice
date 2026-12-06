using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
namespace KiriVoice;
public sealed class AttachmentStore : IDisposable
{
    public const long MaxFileSize = 25 * 1024 * 1024;
    public const int ChunkSize = 24 * 1024;
    public static string DownloadDirectory => Path.Combine(AppContext.BaseDirectory, "Downloads");
    private readonly Dictionary<string, Incoming> _incoming = new();
    public sealed record Packet(string Kind, string Id, string? Name = null, long Size = 0, string? Data = null);
    public sealed record SavedFile(string Name, string Path, long Size);
    private sealed record Incoming(string Id, string Name, long Size, string Path, FileStream Stream)
    { public DateTime Updated { get; set; } = DateTime.UtcNow; }
    public static string SafeName(string name)
    {
        var clean = new string(name.Select(c => c < 32 || "<>:\"/\\|?*".Contains(c) ? '_' : c).ToArray()).Trim(' ', '.');
        if (clean.Length > 120) clean = clean[..120].TrimEnd(' ', '.');
        return string.IsNullOrWhiteSpace(clean) ? "file" : clean;
    }
    public static string NewPath(string name)
    {
        Directory.CreateDirectory(DownloadDirectory);
        return Path.Combine(DownloadDirectory, Guid.NewGuid().ToString("N") + "_" + SafeName(name));
    }
    public SavedFile? Receive(string sender, string json)
    {
        foreach (var key in _incoming.Where(p => DateTime.UtcNow - p.Value.Updated > TimeSpan.FromMinutes(2)).Select(p => p.Key).ToArray()) Cancel(key);
        var packet = JsonSerializer.Deserialize<Packet>(json) ?? throw new InvalidDataException("Пустое вложение.");
        if (!Guid.TryParseExact(packet.Id, "N", out _)) throw new InvalidDataException("Некорректный ID вложения.");
        if (packet.Kind == "begin")
        {
            if (packet.Size < 0 || packet.Size > MaxFileSize || packet.Name is not { Length: > 0 and <= 255 })
                throw new InvalidDataException("Допустимый размер файла — до 25 МБ.");
            Cancel(sender);
            if (_incoming.Count >= 4) throw new InvalidDataException("Слишком много загрузок.");
            Directory.CreateDirectory(DownloadDirectory);
            if (Directory.EnumerateFiles(DownloadDirectory).Sum(p => new FileInfo(p).Length) + _incoming.Values.Sum(p => p.Size - p.Stream.Length) + packet.Size > 1024L * 1024 * 1024)
                throw new IOException("Папка Downloads заполнена (1 ГБ). Освободи место в настройках хранилища.");
            var path = NewPath(packet.Name) + ".partial";
            _incoming[sender] = new Incoming(packet.Id, SafeName(packet.Name), packet.Size, path,
                new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None));
            return null;
        }
        if (!_incoming.TryGetValue(sender, out var item) || item.Id != packet.Id) return null;
        try
        {
            item.Updated = DateTime.UtcNow;
            if (packet.Kind == "cancel") { Cancel(sender); return null; }
            if (packet.Kind == "chunk")
            {
                if (packet.Data is null || packet.Data.Length > ChunkSize * 4 / 3) throw new InvalidDataException("Слишком большой блок.");
                var bytes = Convert.FromBase64String(packet.Data);
                if (item.Stream.Length + bytes.Length > item.Size) throw new InvalidDataException("Размер вложения не совпадает.");
                item.Stream.Write(bytes);
            }
            else if (packet.Kind == "end")
            {
                if (item.Stream.Length != item.Size) throw new InvalidDataException("Файл получен не полностью.");
                item.Stream.Position = 0;
                var hash = Convert.ToHexString(SHA256.HashData(item.Stream));
                if (!string.Equals(hash, packet.Data, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Контрольная сумма файла не совпала.");
                item.Stream.Dispose();
                var finalPath = item.Path[..^8];
                File.Move(item.Path, finalPath);
                _incoming.Remove(sender);
                return new SavedFile(item.Name, finalPath, item.Size);
            }
            else throw new InvalidDataException("Неизвестный блок вложения.");
            return null;
        }
        catch { Cancel(sender); throw; }
    }
    public void Cancel(string sender)
    {
        if (!_incoming.Remove(sender, out var item)) return;
        item.Stream.Dispose();
        try { File.Delete(item.Path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
    public void Dispose() { foreach (var sender in _incoming.Keys.ToArray()) Cancel(sender); }
}
