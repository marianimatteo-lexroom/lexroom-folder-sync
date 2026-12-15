namespace FolderSync.Core;

/// <summary>Decides which files are synced. Same rules as the macOS version. Pure functions, no I/O.</summary>
public sealed class FileFilter
{
    public static readonly IReadOnlySet<string> AllowedExtensions = new HashSet<string>
    {
        "pdf", "docx", "doc", "eml", "msg", "jpg", "jpeg", "png", "tiff", "tif", "heic",
    };

    private static readonly string[] TempSuffixes =
    {
        ".tmp", ".temp", ".crdownload", ".part", ".partial", ".download",
        ".opdownload", ".filepart", ".!ut", ".crswap", ".swp",
    };

    private static readonly HashSet<string> IgnoredNames = new() { "thumbs.db", "desktop.ini", "ehthumbs.db", "icon\r" };

    private static readonly HashSet<string> IgnoredDirectories = new()
    {
        "@eadir", "#recycle", "$recycle.bin", "system volume information", "#snapshot",
    };

    public bool ShouldDescend(string directoryName)
    {
        if (directoryName.StartsWith('.')) return false;
        return !IgnoredDirectories.Contains(directoryName.ToLowerInvariant());
    }

    public bool ShouldInclude(string fileName)
    {
        // Covers .DS_Store, ._*, .~lock*, and every other dotfile.
        if (fileName.StartsWith('.')) return false;
        // Office owner/lock files (~$doc.docx) and temp copies (~WRL0001.tmp).
        if (fileName.StartsWith('~')) return false;
        var lower = fileName.ToLowerInvariant();
        if (IgnoredNames.Contains(lower)) return false;
        if (TempSuffixes.Any(lower.EndsWith)) return false;
        var dot = lower.LastIndexOf('.');
        if (dot < 0) return false;
        return AllowedExtensions.Contains(lower[(dot + 1)..]);
    }

    /// <summary>Checks a "/"-separated path relative to a watched root, component by component.</summary>
    public bool ShouldIncludeRelativePath(string relativePath)
    {
        var parts = relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;
        foreach (var dir in parts[..^1])
            if (!ShouldDescend(dir)) return false;
        return ShouldInclude(parts[^1]);
    }
}
