namespace FolderSync.Core;

public sealed record WatchedRoot(string Id, string Name, string Path);

public enum FileStatus { Pending, Uploaded, Error }

public sealed record FileRecord(
    string RootId, string RelPath, string? Hash, long Size, long MtimeTicks,
    FileStatus Status, string? LastError, int Attempts, double NextAttemptAt, double UpdatedAt);

public sealed class SyncStats
{
    public int Indexed { get; set; }
    public int Pending { get; set; }
    public int Uploaded { get; set; }
    public int Errored { get; set; }
    public DateTimeOffset? LastSync { get; set; }
    public bool Paused { get; set; }
    /// <summary>A problem that blocks all uploads (rejected token, no endpoint).</summary>
    public string? GlobalError { get; set; }
    public List<string> UnreachableRoots { get; set; } = new();
}

public sealed record UploadRequest(
    string AbsolutePath, string RootName, string RelPath, string? ClientOrMatter,
    string Sha256, long Size, long MtimeTicks, string Filename);

public enum UploadOutcome { Created, Duplicate }

public enum UploadErrorKind
{
    /// <summary>Network failure, timeout, 408/425/429/5xx, I/O while staging: worth retrying.</summary>
    Transient,
    /// <summary>4xx other than auth: retrying will not help until the file changes or Rescan now.</summary>
    Permanent,
    /// <summary>401/403: blocks every upload until the token is fixed or the user presses Rescan now.</summary>
    Unauthorized,
    NotConfigured,
}

public sealed class UploadException : Exception
{
    public UploadErrorKind Kind { get; }
    public UploadException(UploadErrorKind kind, string message, Exception? inner = null) : base(message, inner) => Kind = kind;
}

public static class RelativePaths
{
    /// <summary>First folder level below the root; null for files that sit directly in the root.</summary>
    public static string? ClientOrMatter(string relPath)
    {
        var parts = relPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 1 ? parts[0] : null;
    }
}
