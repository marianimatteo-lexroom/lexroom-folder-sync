namespace FolderSync.Core;

public enum FileKind { File, Directory, Symlink, Other }

/// <summary>Result of a stat that never follows links. Mtime is UTC ticks so equality is exact.</summary>
public readonly record struct FileMeta(FileKind Kind, long Size, long MtimeTicks);

/// <summary>
/// Everything the sync logic needs from the disk. Watched folders are only ever listed, stat-ed and
/// opened for reading; the only file it creates is the temporary upload body (outside the watched folders).
/// </summary>
public interface IFileSystem
{
    /// <summary>lstat: null when the path is missing or cannot be reached.</summary>
    FileMeta? GetMeta(string path);

    /// <summary>Entry names of a directory, or null when it cannot be listed (permissions, share offline).</summary>
    IReadOnlyList<string>? ListNames(string directory);

    /// <summary>Opens a file read-only, without blocking other writers.</summary>
    Stream OpenRead(string path);

    /// <summary>A scratch file for the multipart upload body, deleted when disposed.</summary>
    Stream CreateStagingFile();
}

public interface IClock
{
    DateTimeOffset UtcNow { get; }
    Task Delay(TimeSpan delay, CancellationToken cancellationToken);
}

public interface IUploader
{
    /// <summary>Throws <see cref="UploadException"/> for every expected failure.</summary>
    Task<UploadOutcome> UploadAsync(UploadRequest request, CancellationToken cancellationToken);
}

public sealed class SystemClock : IClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    public Task Delay(TimeSpan delay, CancellationToken cancellationToken) => Task.Delay(delay, cancellationToken);
}
