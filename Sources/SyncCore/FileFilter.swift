import Foundation

/// Decides which files are synced. Pure functions, no I/O.
public struct FileFilter: Sendable {
    public static let allowedExtensions: Set<String> = [
        "pdf", "docx", "doc", "eml", "msg", "jpg", "jpeg", "png", "tiff", "tif", "heic",
    ]

    /// Suffixes of in-progress downloads and temp files.
    static let tempSuffixes = [
        ".tmp", ".temp", ".crdownload", ".part", ".partial", ".download",
        ".opdownload", ".filepart", ".!ut", ".crswap", ".swp",
    ]
    static let ignoredNames: Set<String> = ["thumbs.db", "desktop.ini", "ehthumbs.db", "icon\r"]
    /// Non-hidden system folders found on NAS and Windows shares.
    static let ignoredDirectories: Set<String> = [
        "@eadir", "#recycle", "$recycle.bin", "system volume information", "#snapshot",
    ]

    public init() {}

    public func shouldDescend(directoryName name: String) -> Bool {
        if name.hasPrefix(".") { return false }
        return !Self.ignoredDirectories.contains(name.lowercased())
    }

    public func shouldInclude(fileName name: String) -> Bool {
        // Covers .DS_Store, ._*, .~lock*, and every other dotfile.
        if name.hasPrefix(".") { return false }
        // Office owner/lock files (~$doc.docx) and temp copies (~WRL0001.tmp).
        if name.hasPrefix("~$") || name.hasPrefix("~") { return false }
        let lower = name.lowercased()
        if Self.ignoredNames.contains(lower) { return false }
        if Self.tempSuffixes.contains(where: { lower.hasSuffix($0) }) { return false }
        guard let dot = lower.lastIndex(of: ".") else { return false }
        return Self.allowedExtensions.contains(String(lower[lower.index(after: dot)...]))
    }

    /// Checks a path relative to a watched root, component by component.
    public func shouldInclude(relativePath: String) -> Bool {
        let parts = relativePath.split(separator: "/").map(String.init)
        guard let last = parts.last else { return false }
        for dir in parts.dropLast() where !shouldDescend(directoryName: dir) { return false }
        return shouldInclude(fileName: last)
    }
}
