import Foundation

public struct ScannedFile: Sendable, Equatable {
    public var relPath: String
    public var size: Int64
    public var mtime: Double
}

public struct ScanResult: Sendable {
    public var files: [ScannedFile] = []
    /// False when the root (or sub folder) could not be listed, e.g. an unmounted share.
    public var reachable = true
    /// Sub folders that could not be listed; files beneath them must not be treated as deleted.
    public var unreadableFolders: [String] = []
}

/// Walks a folder tree using lstat and directory listings only. Symlinks are skipped.
public enum Scanner {
    public static func scan(rootPath: String, subpath: String = "", filter: FileFilter = FileFilter()) -> ScanResult {
        var result = ScanResult()
        let start = subpath.isEmpty ? rootPath : rootPath + "/" + subpath
        guard let meta = FileMeta.lstat(path: start) else {
            result.reachable = false
            return result
        }
        if meta.kind == .directory {
            walk(dir: start, rel: subpath, filter: filter, into: &result, isTop: true)
        }
        return result
    }

    private static func walk(dir: String, rel: String, filter: FileFilter, into result: inout ScanResult, isTop: Bool) {
        guard let names = try? FileManager.default.contentsOfDirectory(atPath: dir) else {
            if isTop { result.reachable = false } else { result.unreadableFolders.append(rel) }
            return
        }
        for name in names.sorted() {
            let path = dir + "/" + name
            let relPath = rel.isEmpty ? name : rel + "/" + name
            guard let meta = FileMeta.lstat(path: path) else { continue }
            switch meta.kind {
            case .directory:
                if filter.shouldDescend(directoryName: name) {
                    walk(dir: path, rel: relPath, filter: filter, into: &result, isTop: false)
                }
            case .file:
                if filter.shouldInclude(fileName: name) {
                    result.files.append(ScannedFile(relPath: relPath, size: meta.size, mtime: meta.mtime))
                }
            case .symlink, .other:
                continue
            }
        }
    }
}
