using System.Security.Cryptography;
using System.Text;
using FolderSync.Core;

namespace FolderSync.Tray;

/// <summary>Keeps the API token encrypted with Windows DPAPI (current user) in the app's data folder.</summary>
internal sealed class DpapiSecretStore : ISecretStore
{
    private readonly string file;
    private string? cached;
    private bool loaded;

    public DpapiSecretStore(string file) => this.file = file;

    public string? Load()
    {
        if (loaded) return cached;
        loaded = true;
        try
        {
            cached = Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(file), null, DataProtectionScope.CurrentUser));
        }
        catch (Exception e) when (e is IOException or CryptographicException)
        {
            cached = null;
        }
        return cached;
    }

    public void Save(string? secret)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        if (secret == null) File.Delete(file);
        else File.WriteAllBytes(file, ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), null, DataProtectionScope.CurrentUser));
        cached = secret;
        loaded = true;
    }
}
