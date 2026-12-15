import XCTest
@testable import SyncCore

/// Temporary folder standing in for a watched client folder.
final class TestDir {
    let path: String
    init() throws {
        path = NSTemporaryDirectory() + "synctest-\(UUID().uuidString)"
        try FileManager.default.createDirectory(atPath: path, withIntermediateDirectories: true)
    }
    deinit { try? FileManager.default.removeItem(atPath: path) }

    @discardableResult
    func write(_ rel: String, _ content: String, mtime: Date? = nil) throws -> String {
        let full = path + "/" + rel
        try FileManager.default.createDirectory(atPath: (full as NSString).deletingLastPathComponent, withIntermediateDirectories: true)
        try Data(content.utf8).write(to: URL(fileURLWithPath: full))
        if let mtime { try FileManager.default.setAttributes([.modificationDate: mtime], ofItemAtPath: full) }
        return full
    }

    /// path -> "size:mtime:sha256" for every entry (files and folders).
    func snapshot() throws -> [String: String] {
        var out: [String: String] = [:]
        for rel in FileManager.default.subpaths(atPath: path) ?? [] {
            let full = path + "/" + rel
            guard let m = FileMeta.lstat(path: full) else { continue }
            let hash = m.kind == .file ? try SHA256Hasher.hex(ofFileAt: full) : "-"
            out[rel] = "\(m.size):\(m.mtime):\(hash)"
        }
        return out
    }
}

final class MockUploader: Uploading, @unchecked Sendable {
    private let lock = NSLock()
    private(set) var uploaded: [UploadRequest] = []
    private(set) var calls = 0
    var failures: [String: [UploadError]] = [:]   // by filename, consumed in order
    var always: UploadError?

    func upload(_ request: UploadRequest) async throws -> UploadOutcome {
        lock.lock(); defer { lock.unlock() }
        calls += 1
        if let always { throw always }
        if var queue = failures[request.filename], !queue.isEmpty {
            let e = queue.removeFirst(); failures[request.filename] = queue; throw e
        }
        uploaded.append(request)
        return .created
    }
    var names: [String] { lock.lock(); defer { lock.unlock() }; return uploaded.map(\.relPath).sorted() }
}

/// Uploader that runs a hook during its first call, to change engine state while a batch is in flight.
final class HookUploader: Uploading, @unchecked Sendable {
    private let lock = NSLock()
    private var count = 0
    private var fired = false
    let hook: @Sendable () async -> Void
    init(hook: @escaping @Sendable () async -> Void) { self.hook = hook }
    var calls: Int { lock.lock(); defer { lock.unlock() }; return count }
    private func next() -> Bool { lock.lock(); defer { lock.unlock() }; count += 1; let first = !fired; fired = true; return first }
    func upload(_ request: UploadRequest) async throws -> UploadOutcome {
        if next() { await hook() }
        return .created
    }
}
