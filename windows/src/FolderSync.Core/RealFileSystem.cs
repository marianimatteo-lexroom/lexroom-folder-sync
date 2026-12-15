namespace FolderSync.Core;

public sealed class RealFileSystem : IFileSystem
{
    private readonly string stagingDirectory;

    /// <param name="stagingDirectory">Where upload bodies are staged: must be outside every watched folder.</param>
    public RealFileSystem(string stagingDirectory) => this.stagingDirectory = stagingDirectory;

    public FileMeta? GetMeta(string path)
    {
        try
        {
            var info = new FileInfo(path);
            var attributes = info.Attributes;
            if ((int)attributes == -1) return null;
            // LinkTarget is set for symlinks and junctions but not for cloud placeholders (OneDrive). Only look it up
            // for reparse points: on a share it costs a round trip per entry.
            if (attributes.HasFlag(FileAttributes.ReparsePoint) && info.LinkTarget != null) return new FileMeta(FileKind.Symlink, 0, 0);
            if (attributes.HasFlag(FileAttributes.Directory)) return new FileMeta(FileKind.Directory, 0, info.LastWriteTimeUtc.Ticks);
            return new FileMeta(FileKind.File, info.Length, info.LastWriteTimeUtc.Ticks);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>True for a symbolic link or junction (not for cloud placeholders, which are regular files to the app).</summary>
    public static bool IsLink(string path)
    {
        try
        {
            var info = new DirectoryInfo(path);
            return info.Attributes.HasFlag(FileAttributes.ReparsePoint) && info.LinkTarget != null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    public IReadOnlyList<string>? ListNames(string directory)
    {
        try
        {
            // Name based filtering only (as on macOS): do not let the runtime skip Hidden/System entries.
            var options = new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = 0, RecurseSubdirectories = false };
            return Directory.EnumerateFileSystemEntries(directory, "*", options).Select(p => Path.GetFileName(p)).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    public Stream OpenRead(string path) =>
        new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);

    public Stream CreateStagingFile()
    {
        Directory.CreateDirectory(stagingDirectory);
        var path = Path.Combine(stagingDirectory, Guid.NewGuid().ToString("N") + ".multipart");
        return new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 16, FileOptions.DeleteOnClose);
    }
}
