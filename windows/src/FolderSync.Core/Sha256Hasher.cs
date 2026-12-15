using System.Security.Cryptography;

namespace FolderSync.Core;

public static class Sha256Hasher
{
    /// <summary>Lowercase hex SHA-256 of a stream, read in chunks.</summary>
    public static string Hex(Stream stream) => Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();

    public static string Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public static string HexOfFile(IFileSystem fs, string path)
    {
        using var stream = fs.OpenRead(path);
        return Hex(stream);
    }
}
