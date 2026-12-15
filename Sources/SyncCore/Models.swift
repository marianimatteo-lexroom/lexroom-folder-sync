import Foundation

public struct WatchedRoot: Sendable, Hashable, Identifiable {
    public var id: String
    public var name: String
    public var path: String
    public init(id: String, name: String, path: String) {
        self.id = id
        self.name = name
        self.path = path
    }
}

public enum FileStatus: String, Sendable {
    /// Seen, waiting to become stable, be hashed, or be uploaded.
    case pending
    case uploaded
    case error
}

public struct FileRecord: Sendable, Equatable {
    public var rootID: String
    public var relPath: String
    public var hash: String?
    public var size: Int64
    public var mtime: Double
    public var status: FileStatus
    public var lastError: String?
    public var attempts: Int
    public var nextAttemptAt: Double
    public var updatedAt: Double
}

public struct SyncStats: Sendable, Equatable {
    public var indexed = 0
    public var pending = 0
    public var uploaded = 0
    public var errored = 0
    public var lastSync: Date?
    public var paused = false
    /// A problem that blocks all uploads (bad token, no endpoint, server down).
    public var globalError: String?
    public var unreachableRoots: [String] = []
    public init() {}
}

public struct UploadRequest: Sendable {
    public var absolutePath: String
    public var rootName: String
    public var relPath: String
    public var clientOrMatter: String?
    public var sha256: String
    public var size: Int64
    public var mtime: Double
    public var filename: String
}

public enum UploadOutcome: Sendable { case created, duplicate }

public enum UploadError: Error, Sendable, Equatable, CustomStringConvertible {
    /// Network failure, timeout, 408/425/429/5xx: worth retrying.
    case transient(String)
    /// 4xx other than auth: retrying will not help.
    case permanent(String)
    case unauthorized(String)
    case notConfigured(String)

    public var description: String {
        switch self {
        case .transient(let m), .permanent(let m), .unauthorized(let m), .notConfigured(let m): return m
        }
    }
}

public protocol Uploading: Sendable {
    func upload(_ request: UploadRequest) async throws -> UploadOutcome
}

public func clientOrMatter(forRelativePath rel: String) -> String? {
    let parts = rel.split(separator: "/")
    return parts.count > 1 ? String(parts[0]) : nil
}
