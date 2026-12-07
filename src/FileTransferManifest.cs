using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace KiriVoice;

public sealed record FileTransferManifest(string Name, long Length, string Sha256, int ChunkSize)
{
    public const int DefaultChunkSize = 24 * 1024;
    public long ChunkCount => Length / ChunkSize + (Length % ChunkSize == 0 ? 0 : 1);
    public bool IsValid => Length >= 0 && ChunkSize == DefaultChunkSize &&
        !string.IsNullOrWhiteSpace(Name) && Name == Path.GetFileName(Name) &&
        Name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && Name != "." && Name != ".." &&
        Sha256 is { Length: 64 } && System.Linq.Enumerable.All(Sha256, Uri.IsHexDigit);

    public static async Task<FileTransferManifest> CreateAsync(string path, CancellationToken token)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
        var hash = await SHA256.HashDataAsync(stream, token);
        return new FileTransferManifest(Path.GetFileName(path), stream.Length, Convert.ToHexString(hash), DefaultChunkSize);
    }

    public int GetChunkLength(long index)
    {
        if (!IsValid || index < 0 || index >= ChunkCount) throw new ArgumentOutOfRangeException(nameof(index));
        return (int)Math.Min(ChunkSize, Length - index * ChunkSize);
    }
}

public static class FileTransferStorage
{
    public static string Root => Path.Combine(AppContext.BaseDirectory, "Storage");
    public static string Temp => Path.Combine(Root, "Temp");

    public static void EnsureDirectories()
    {
        Directory.CreateDirectory(Temp);
        Directory.CreateDirectory(Path.Combine(Root, "Images"));
        Directory.CreateDirectory(Path.Combine(Root, "Files"));
    }

    public static bool HasSpace(long bytes)
    {
        EnsureDirectories();
        return bytes >= 0 && new DriveInfo(Path.GetPathRoot(Temp)!).AvailableFreeSpace >= bytes;
    }

    public static async Task<bool> VerifyAsync(string path, FileTransferManifest manifest, CancellationToken token)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
        if (stream.Length != manifest.Length) return false;
        return string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(stream, token)), manifest.Sha256, StringComparison.OrdinalIgnoreCase);
    }
}
