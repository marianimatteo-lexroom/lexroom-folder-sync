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
            // LinkTarget is set for symlinks and junctions but not for cloud placeholders (OneDrive).
            if (info.LinkTarget != null) return new FileMeta(FileKind.Symlink, 0, 0);
            if (attributes.HasFlag(FileAttributes.Directory)) return new FileMeta(FileKind.Directory, 0, info.LastWriteTimeUtc.Ticks);
            return new FileMeta(FileKind.File, info.Length, info.LastWriteTimeUtc.Ticks);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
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
