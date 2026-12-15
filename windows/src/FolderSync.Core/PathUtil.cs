using System.Security.Cryptography;
using System.Text;

namespace FolderSync.Core;

/// <summary>
/// Relative paths are stored with "/" on every OS; absolute paths use the OS separator.
/// Windows paths are case-insensitive, so comparisons there ignore case.
/// </summary>
public static class PathUtil
{
    public static StringComparison Comparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static string Join(string root, string relPath) =>
        root.TrimEnd('/', '\\') + Path.DirectorySeparatorChar + relPath.Replace('/', Path.DirectorySeparatorChar);

    /// <summary>Path of <paramref name="absolute"/> below <paramref name="root"/> ("/" separated), or null when outside it.</summary>
    public static string? RelativeTo(string root, string absolute)
    {
        var r = root.TrimEnd('/', '\\');
        if (absolute.Length <= r.Length || !absolute.StartsWith(r, Comparison)) return null;
        var c = absolute[r.Length];
        if (c != '/' && c != '\\') return null;
        var rel = absolute[(r.Length + 1)..].Trim('/', '\\').Replace('\\', '/');
        return rel.Length == 0 ? null : rel;
    }

    /// <summary>True when <paramref name="path"/> is <paramref name="folder"/> or lies inside it.</summary>
    public static bool IsSameOrInside(string path, string folder)
    {
        var p = Path.GetFullPath(path).TrimEnd('/', '\\');
        var f = Path.GetFullPath(folder).TrimEnd('/', '\\');
        if (p.Equals(f, Comparison)) return true;
        return p.Length > f.Length && p.StartsWith(f, Comparison) && (p[f.Length] == '/' || p[f.Length] == '\\');
    }

    public static string RootName(string path)
    {
        var trimmed = path.TrimEnd('/', '\\');
        var name = trimmed[(trimmed.LastIndexOfAny(new[] { '/', '\\' }) + 1)..];
        return name.Length > 0 ? name : trimmed;
    }

    public static string RootId(string path)
    {
        var normalized = path.TrimEnd('/', '\\');
        if (OperatingSystem.IsWindows()) normalized = normalized.ToLowerInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant()[..12];
    }

    /// <summary>Drive roots ("D:\") keep their trailing separator: "D:" alone means the current folder on that drive.</summary>
    public static WatchedRoot ToRoot(string path) => new(RootId(path), RootName(path), path.Length > 3 ? path.TrimEnd('/', '\\') : path);
}
