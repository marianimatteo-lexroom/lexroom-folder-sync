namespace FolderSync.Core;

public sealed record ScannedFile(string RelPath, long Size, long MtimeTicks);

public sealed class ScanResult
{
    public List<ScannedFile> Files { get; } = new();
    /// <summary>False when the root itself could not be listed, e.g. a disconnected share.</summary>
    public bool Reachable { get; set; } = true;
    /// <summary>Sub folders that could not be listed; files beneath them must not be treated as deleted.</summary>
    public List<string> UnreadableFolders { get; } = new();
    /// <summary>Entries that were listed but could not be stat-ed (a share dropping mid-scan); their state must be kept.</summary>
    public List<string> Unstatable { get; } = new();
}

/// <summary>Walks a folder tree using stat and directory listings only. Symlinks and junctions are skipped.</summary>
public static class Scanner
{
    public static ScanResult Scan(IFileSystem fs, string rootPath, string subpath, FileFilter filter)
    {
        var result = new ScanResult();
        var start = subpath.Length == 0 ? rootPath : PathUtil.Join(rootPath, subpath);
        var meta = fs.GetMeta(start);
        if (meta is not { Kind: FileKind.Directory })
        {
            // A missing root means the share is away; a missing sub folder only concerns that sub folder.
            if (subpath.Length == 0) result.Reachable = false; else result.UnreadableFolders.Add(subpath);
            return result;
        }
        Walk(fs, start, subpath, filter, result);
        // If the share dropped while walking, the listing above is not a statement about what exists.
        if (fs.GetMeta(rootPath) is not { Kind: FileKind.Directory }) result.Reachable = false;
        return result;
    }

    private static void Walk(IFileSystem fs, string dir, string rel, FileFilter filter, ScanResult result)
    {
        var names = fs.ListNames(dir);
        if (names == null)
        {
            if (rel.Length == 0) result.Reachable = false; else result.UnreadableFolders.Add(rel);
            return;
        }
        foreach (var name in names.OrderBy(n => n, StringComparer.Ordinal))
        {
            var path = dir.TrimEnd('/', '\\') + Path.DirectorySeparatorChar + name;
            var relPath = rel.Length == 0 ? name : rel + "/" + name;
            if (fs.GetMeta(path) is not { } meta) { result.Unstatable.Add(relPath); continue; }
            switch (meta.Kind)
            {
                case FileKind.Directory:
                    if (filter.ShouldDescend(name)) Walk(fs, path, relPath, filter, result);
                    break;
                case FileKind.File:
                    if (filter.ShouldInclude(name)) result.Files.Add(new ScannedFile(relPath, meta.Size, meta.MtimeTicks));
                    break;
            }
        }
    }
}
