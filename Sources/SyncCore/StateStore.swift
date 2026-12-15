import Foundation
#if canImport(SQLite3)
import SQLite3
#else
import CSQLite
#endif

public struct StoreError: Error, CustomStringConvertible {
    public let description: String
}

private let SQLITE_TRANSIENT = unsafeBitCast(-1, to: sqlite3_destructor_type.self)

/// SQLite-backed local state. This is the only place SyncCore writes files
/// (its own database under Application Support, never the watched folders).
public final class StateStore: @unchecked Sendable {
    private var db: OpaquePointer?
    private let lock = NSRecursiveLock()

    public init(path: String) throws {
        if path != ":memory:" {
            let dir = (path as NSString).deletingLastPathComponent
            try FileManager.default.createDirectory(atPath: dir, withIntermediateDirectories: true)
        }
        guard sqlite3_open_v2(path, &db, SQLITE_OPEN_READWRITE | SQLITE_OPEN_CREATE | SQLITE_OPEN_FULLMUTEX, nil) == SQLITE_OK else {
            throw StoreError(description: "cannot open database at \(path)")
        }
        sqlite3_busy_timeout(db, 5000)
        try exec("PRAGMA journal_mode=WAL")
        try exec("""
        CREATE TABLE IF NOT EXISTS files (
            root_id TEXT NOT NULL, rel_path TEXT NOT NULL, hash TEXT,
            size INTEGER NOT NULL, mtime REAL NOT NULL,
            status TEXT NOT NULL, last_error TEXT,
            attempts INTEGER NOT NULL DEFAULT 0, next_attempt_at REAL NOT NULL DEFAULT 0,
            updated_at REAL NOT NULL, PRIMARY KEY (root_id, rel_path));
        CREATE INDEX IF NOT EXISTS files_hash ON files(hash);
        CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
        """)
    }

    deinit { sqlite3_close(db) }

    // MARK: - Writes

    /// Records a new or changed file. Clears the hash so it is re-hashed once stable.
    public func upsertObserved(root: String, rel: String, size: Int64, mtime: Double, now: Double) throws {
        try run("""
        INSERT INTO files (root_id, rel_path, hash, size, mtime, status, last_error, attempts, next_attempt_at, updated_at)
        VALUES (?1, ?2, NULL, ?3, ?4, 'pending', NULL, 0, 0, ?5)
        ON CONFLICT(root_id, rel_path) DO UPDATE SET hash=NULL, size=?3, mtime=?4, status='pending',
            last_error=NULL, attempts=0, next_attempt_at=0, updated_at=?5
        """, [.text(root), .text(rel), .int(size), .double(mtime), .double(now)])
    }

    public func setHash(root: String, rel: String, hash: String, now: Double) throws {
        try run("UPDATE files SET hash=?3, updated_at=?4 WHERE root_id=?1 AND rel_path=?2",
                [.text(root), .text(rel), .text(hash), .double(now)])
    }

    /// Marks one path as uploaded, provided it still has the hash that was sent (a change in between resets it).
    public func markFileUploaded(root: String, rel: String, hash: String, now: Double) throws {
        try run("UPDATE files SET status='uploaded', last_error=NULL, updated_at=?4 WHERE root_id=?1 AND rel_path=?2 AND hash=?3",
                [.text(root), .text(rel), .text(hash), .double(now)])
    }

    /// Records a failure for one file (hashing problems, oversize files).
    public func markFileError(root: String, rel: String, message: String, attempts: Int, nextAttemptAt: Double, now: Double) throws {
        try run("""
        UPDATE files SET status='error', last_error=?3, attempts=?4, next_attempt_at=?5, updated_at=?6
        WHERE root_id=?1 AND rel_path=?2
        """, [.text(root), .text(rel), .text(message), .int(Int64(attempts)), .double(nextAttemptAt), .double(now)])
    }

    /// Records an upload failure for one path, provided it still has the hash that was sent.
    public func markUploadError(root: String, rel: String, hash: String, message: String, attempts: Int, nextAttemptAt: Double, now: Double) throws {
        try run("""
        UPDATE files SET status='error', last_error=?4, attempts=?5, next_attempt_at=?6, updated_at=?7
        WHERE root_id=?1 AND rel_path=?2 AND hash=?3
        """, [.text(root), .text(rel), .text(hash), .text(message), .int(Int64(attempts)), .double(nextAttemptAt), .double(now)])
    }

    /// Endpoint or token changed: every known file is sent again to the new server.
    public func resetUploaded() throws {
        try run("UPDATE files SET status='pending', last_error=NULL, attempts=0, next_attempt_at=0", [])
    }

    /// Forgets every record of a root that is no longer watched (database only).
    public func deleteRoot(_ root: String) throws {
        try run("DELETE FROM files WHERE root_id=?1", [.text(root)])
    }

    public func delete(root: String, rel: String) throws {
        try run("DELETE FROM files WHERE root_id=?1 AND rel_path=?2", [.text(root), .text(rel)])
    }

    /// Lets "Rescan now" retry everything that failed, including permanent errors.
    public func resetErrors() throws {
        try run("UPDATE files SET attempts=0, next_attempt_at=0 WHERE status='error'", [])
    }

    public func setMeta(_ key: String, _ value: String) throws {
        try run("INSERT INTO meta (key, value) VALUES (?1, ?2) ON CONFLICT(key) DO UPDATE SET value=?2", [.text(key), .text(value)])
    }

    // MARK: - Reads

    private static let columns = "root_id, rel_path, hash, size, mtime, status, last_error, attempts, next_attempt_at, updated_at"

    public func file(root: String, rel: String) throws -> FileRecord? {
        try query("SELECT \(Self.columns) FROM files WHERE root_id=?1 AND rel_path=?2", [.text(root), .text(rel)], Self.record).first
    }

    /// Relative paths of known files under `prefix` ("" means the whole root).
    public func relPaths(root: String, under prefix: String) throws -> [String] {
        let rel: (OpaquePointer) -> String = { Self.text($0, 0) ?? "" }
        guard !prefix.isEmpty else { return try query("SELECT rel_path FROM files WHERE root_id=?1", [.text(root)], rel) }
        // "0" is the character right after "/", so the range is exactly the keys starting with "prefix/".
        return try query("SELECT rel_path FROM files WHERE root_id=?1 AND (rel_path=?2 OR (rel_path>=?3 AND rel_path<?4))",
                         [.text(root), .text(prefix), .text(prefix + "/"), .text(prefix + "0")], rel)
    }

    private static let eligible = "(status='pending' OR (status='error' AND attempts < ?1 AND next_attempt_at <= ?2))"

    /// Files that still need a content hash (not yet stable, or hashing failed earlier).
    public func filesNeedingHash(now: Double, maxAttempts: Int) throws -> [FileRecord] {
        try query("SELECT \(Self.columns) FROM files WHERE hash IS NULL AND \(Self.eligible) ORDER BY rel_path",
                  [.int(Int64(maxAttempts)), .double(now)], Self.record)
    }

    public func filesReadyToUpload(now: Double, maxAttempts: Int) throws -> [FileRecord] {
        try query("SELECT \(Self.columns) FROM files WHERE hash IS NOT NULL AND \(Self.eligible) ORDER BY updated_at, rel_path",
                  [.int(Int64(maxAttempts)), .double(now)], Self.record)
    }

    /// Files that failed but will be retried automatically (attempts left).
    public func awaitingRetryCount(maxAttempts: Int) throws -> Int {
        try query("SELECT COUNT(*) FROM files WHERE status='error' AND attempts < ?1", [.int(Int64(maxAttempts))],
                  { Int(sqlite3_column_int64($0, 0)) }).first ?? 0
    }

    public func recentErrors(limit: Int) throws -> [FileRecord] {
        try query("SELECT \(Self.columns) FROM files WHERE status='error' ORDER BY updated_at DESC LIMIT ?1",
                  [.int(Int64(limit))], Self.record)
    }

    public func counts() throws -> (indexed: Int, pending: Int, uploaded: Int, errored: Int) {
        let rows = try query("SELECT status, COUNT(*) FROM files GROUP BY status", [], { ($0, Self.text($0, 0) ?? "", Int(sqlite3_column_int64($0, 1))) })
        var c = (indexed: 0, pending: 0, uploaded: 0, errored: 0)
        for (_, status, n) in rows {
            c.indexed += n
            switch status {
            case "pending": c.pending = n
            case "uploaded": c.uploaded = n
            case "error": c.errored = n
            default: break
            }
        }
        return c
    }

    public func meta(_ key: String) throws -> String? {
        try query("SELECT value FROM meta WHERE key=?1", [.text(key)], { Self.text($0, 0) }).first ?? nil
    }

    // MARK: - SQLite plumbing

    public func transaction(_ body: () throws -> Void) throws {
        lock.lock(); defer { lock.unlock() }
        try exec("BEGIN IMMEDIATE")
        do {
            try body()
            try exec("COMMIT")
        } catch {
            try? exec("ROLLBACK")
            throw error
        }
    }

    private enum Value { case text(String), int(Int64), double(Double) }

    private func exec(_ sql: String) throws {
        var err: UnsafeMutablePointer<CChar>?
        if sqlite3_exec(db, sql, nil, nil, &err) != SQLITE_OK {
            let message = err.map { String(cString: $0) } ?? "unknown"
            sqlite3_free(err)
            throw StoreError(description: "sqlite: \(message)")
        }
    }

    private func prepare(_ sql: String, _ values: [Value]) throws -> OpaquePointer {
        var stmt: OpaquePointer?
        guard sqlite3_prepare_v2(db, sql, -1, &stmt, nil) == SQLITE_OK, let stmt else {
            throw StoreError(description: "sqlite prepare: \(String(cString: sqlite3_errmsg(db)))")
        }
        for (i, v) in values.enumerated() {
            let idx = Int32(i + 1)
            switch v {
            case .text(let s): sqlite3_bind_text(stmt, idx, s, -1, SQLITE_TRANSIENT)
            case .int(let n): sqlite3_bind_int64(stmt, idx, n)
            case .double(let d): sqlite3_bind_double(stmt, idx, d)
            }
        }
        return stmt
    }

    private func run(_ sql: String, _ values: [Value]) throws {
        lock.lock(); defer { lock.unlock() }
        let stmt = try prepare(sql, values)
        defer { sqlite3_finalize(stmt) }
        guard sqlite3_step(stmt) == SQLITE_DONE else {
            throw StoreError(description: "sqlite step: \(String(cString: sqlite3_errmsg(db)))")
        }
    }

    private func query<T>(_ sql: String, _ values: [Value], _ map: (OpaquePointer) -> T) throws -> [T] {
        lock.lock(); defer { lock.unlock() }
        let stmt = try prepare(sql, values)
        defer { sqlite3_finalize(stmt) }
        var out: [T] = []
        while true {
            let rc = sqlite3_step(stmt)
            if rc == SQLITE_ROW { out.append(map(stmt)) } else if rc == SQLITE_DONE { break } else {
                throw StoreError(description: "sqlite step: \(String(cString: sqlite3_errmsg(db)))")
            }
        }
        return out
    }

    private static func text(_ stmt: OpaquePointer, _ col: Int32) -> String? {
        sqlite3_column_text(stmt, col).map { String(cString: $0) }
    }

    private static func record(_ s: OpaquePointer) -> FileRecord {
        FileRecord(
            rootID: text(s, 0) ?? "", relPath: text(s, 1) ?? "", hash: text(s, 2),
            size: sqlite3_column_int64(s, 3), mtime: sqlite3_column_double(s, 4),
            status: FileStatus(rawValue: text(s, 5) ?? "") ?? .error, lastError: text(s, 6),
            attempts: Int(sqlite3_column_int64(s, 7)), nextAttemptAt: sqlite3_column_double(s, 8),
            updatedAt: sqlite3_column_double(s, 9))
    }
}
