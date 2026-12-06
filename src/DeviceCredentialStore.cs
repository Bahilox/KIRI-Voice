using System.IO;
using System.Security.Cryptography;
using System.Text;

// Stores the relay credential encrypted for the current Windows user.
namespace KiriVoice;

internal static class DeviceCredentialStore
{
    private static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "KIRI", "Voice");
    private static readonly string FilePath = Path.Combine(Folder, "relay.credential");

    public static void Save(string secret)
    {
        if (string.IsNullOrWhiteSpace(secret))
            throw new ArgumentException("Credential cannot be empty.", nameof(secret));

        Directory.CreateDirectory(Folder);
        var plain = Encoding.UTF8.GetBytes(secret);
        var encrypted = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(FilePath, encrypted);
        CryptographicOperations.ZeroMemory(plain);
    }

    public static string? Load()
    {
        if (!File.Exists(FilePath))
            return null;

        try
        {
            var encrypted = File.ReadAllBytes(FilePath);
            var plain = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
            try { return Encoding.UTF8.GetString(plain); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        catch (CryptographicException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    public static void Clear()
    {
        if (File.Exists(FilePath))
            File.Delete(FilePath);
    }
}
