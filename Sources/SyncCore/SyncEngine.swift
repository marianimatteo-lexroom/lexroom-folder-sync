import Foundation

public struct SyncConfig: Sendable {
    /// A file must keep the same size and mtime for this long before it is hashed.
    public var stabilityWindow: TimeInterval = 5
    /// Periodic full rescan (fixed 5 minutes); the fallback for network shares where FSEvents is unreliable.
    public var rescanInterval: TimeInterval = 300
    /// Parallel hash/upload workers (clamped to 1...3).
    public var concurrency = 3
    public var maxFileSize: Int64 = 500 * 1024 * 1024
    public var tick: TimeInterval = 2
    /// After this many failed attempts a file stays in "error" until Rescan now or until it changes.
    public var maxAttempts = 10
    /// Delay between retries of failed files, the only retry layer (30s, 60s, 120s ... up to 1h).
    public var cooldown = RetryPolicy(baseDelay: 30, maxDelay: 3600)
    public init() {}
}

/// Scans, tracks stability, hashes, dedupes and uploads. All state lives in the
/// StateStore; the in-memory `seen` map only tracks how long a file has been unchanged.
public actor SyncEngine {
    private struct Observation { var size: Int64; var mtime: Double; var firstSeen: Date }

    private var config: SyncConfig
    private let store: StateStore
    private let uploader: Uploading
    private let filter = FileFilter()
    private let now: @Sendable () -> Date
    private let log: @Sendable (String) -> Void
    private let sleepFn: @Sendable (TimeInterval) async throws -> Void

    private var roots: [String: WatchedRoot] = [:]
    private var seen: [String: Observation] = [:]
    private var unreachable: Set<String> = []
    private var paused = false
    private var busy = false
    private var scanning = false
    private var globalError: String?
    private var nextScan = Date.distantPast
    private var generation = 0
    private var batchAbort = AbortFlag()
    private var loopTask: Task<Void, Never>?
    private var onUpdate: (@Sendable () -> Void)?

    public init(
        config: SyncConfig = SyncConfig(), store: StateStore, uploader: Uploading,
        now: @escaping @Sendable () -> Date = { Date() },
        log: @escaping @Sendable (String) -> Void = { _ in },
        sleep: @escaping @Sendable (TimeInterval) async throws -> Void = { try await Task.sleep(nanoseconds: UInt64($0 * 1e9)) }
    ) {
        self.config = config
        self.store = store
        self.uploader = uploader
        self.now = now
        self.log = log
        self.sleepFn = sleep
    }

    // MARK: - Control

    public func setRoots(_ newRoots: [WatchedRoot]) {
        let updated = Dictionary(uniqueKeysWithValues: newRoots.map { ($0.id, $0) })
        let changed = updated.mapValues(\.path) != roots.mapValues(\.path)
        roots = updated
        if changed { nextScan = .distantPast }
    }

    public func removeRoot(_ id: String) {
        roots[id] = nil
        stopBatch()
        unreachable.remove(id)
        seen = seen.filter { !$0.key.hasPrefix(id + "\u{0}") }
        try? store.deleteRoot(id)
        notify()
    }

    /// Tells the running hash/upload batch not to start further files; later batches get a fresh flag.
    private func stopBatch() {
        batchAbort.set()
        batchAbort = AbortFlag()
    }

    func isScanDue() -> Bool { now() >= nextScan }
    public func setOnUpdate(_ handler: (@Sendable () -> Void)?) { onUpdate = handler }
    public func pause() { paused = true; stopBatch(); notify() }
    public func resume() { paused = false; notify() }

    public func start() {
        guard loopTask == nil else { return }
        loopTask = Task { await self.loop() }
    }

    public func stop() {
        loopTask?.cancel()
        loopTask = nil
    }

    private func loop() async {
        while !Task.isCancelled {
            if !paused {
                if now() >= nextScan { await scanAll() }
                await process()
            }
            try? await sleepFn(config.tick)
        }
    }

    /// Endpoint or token changed: forget what was uploaded (everything is sent again) and lift a token block.
    public func credentialsChanged() {
        generation += 1
        stopBatch()
        try? store.resetUploaded()
        globalError = nil
        notify()
    }

    /// "Rescan now": retry failed files and walk every root again.
    public func rescanNow() async {
        try? store.resetErrors()
        globalError = nil
        await scanAll()
        await process()
    }

    public func stats() -> SyncStats {
        var s = SyncStats()
        if let c = try? store.counts() { (s.indexed, s.pending, s.uploaded, s.errored) = c }
        if let t = (try? store.meta("last_sync")) ?? nil, let epoch = Double(t) { s.lastSync = Date(timeIntervalSince1970: epoch) }
        s.paused = paused
        s.globalError = globalError
        s.unreachableRoots = unreachable.compactMap { roots[$0]?.name }.sorted()
        return s
    }


    /// Scans, then processes until nothing is runnable. Used by the CLI and tests.
    /// With `waitForRetries`, files in their retry cooldown count as unsettled (the CLI uses this).
    public func runUntilSettled(timeout: TimeInterval = 120, waitForRetries: Bool = false) async -> SyncStats {
        let deadline = now().addingTimeInterval(timeout)
        await scanAll()
        while now() < deadline {
            await process()
            let t = now().timeIntervalSince1970
            let hashing = (try? store.filesNeedingHash(now: t, maxAttempts: config.maxAttempts))?.count ?? 0
            let uploading = (try? store.filesReadyToUpload(now: t, maxAttempts: config.maxAttempts))?.count ?? 0
            let waiting = waitForRetries ? ((try? store.awaitingRetryCount(maxAttempts: config.maxAttempts)) ?? 0) : 0
            if (hashing == 0 && uploading == 0 && waiting == 0) || globalError != nil { break }
            try? await sleepFn(min(0.5, config.tick))
        }
        return stats()
    }

    // MARK: - Scanning

    public func scanAll() async {
        guard !scanning else { return }
        scanning = true
        defer { scanning = false }
        var anyReachable = false
        for root in roots.values {
            let path = root.path
            let result = await offload { Scanner.scan(rootPath: path) }
            anyReachable = apply(result, root: root, subpath: "") || anyReachable
        }
        nextScan = now().addingTimeInterval(config.rescanInterval)
        if anyReachable { touchLastSync() }
        notify()
    }

    /// Handles FSEvents (or any other watcher) paths: absolute paths that changed.
    public func handleChanges(rootID: String, paths: [String]) async {
        guard let root = roots[rootID] else { return }
        let prefixes = [root.path, (root.path as NSString).resolvingSymlinksInPath]
        for abs in paths {
            guard let prefix = prefixes.first(where: { abs == $0 || abs.hasPrefix($0 + "/") }) else { continue }
            let rel = String(abs.dropFirst(prefix.count)).trimmingCharacters(in: CharacterSet(charactersIn: "/"))
            if rel.isEmpty { continue }
            let parts = rel.split(separator: "/").map(String.init)
            if parts.dropLast().contains(where: { !filter.shouldDescend(directoryName: $0) }) { continue }
            let full = root.path + "/" + rel
            switch FileMeta.lstat(path: full)?.kind {
            case .directory:
                if filter.shouldDescend(directoryName: parts.last ?? "") {
                    let result = await offload { Scanner.scan(rootPath: root.path, subpath: rel) }
                    _ = apply(result, root: root, subpath: rel)
                }
            case .file:
                if filter.shouldInclude(relativePath: rel), let meta = FileMeta.lstat(path: full) {
                    observe(root: root, rel: rel, size: meta.size, mtime: meta.mtime)
                }
            case nil:
                for known in (try? store.relPaths(root: root.id, under: rel)) ?? [] { forget(root: root.id, rel: known) }
            default:
                break
            }
        }
        notify()
    }

    /// Returns false when the folder could not be listed (nothing is pruned in that case).
    private func apply(_ result: ScanResult, root: WatchedRoot, subpath: String) -> Bool {
        guard roots[root.id] != nil else { return false }
        guard result.reachable else {
            if unreachable.insert(root.id).inserted { log("folder unavailable: \(root.name)") }
            return false
        }
        unreachable.remove(root.id)
        let found = Set(result.files.map(\.relPath))
        try? store.transaction {
            for f in result.files { observe(root: root, rel: f.relPath, size: f.size, mtime: f.mtime) }
            for rel in try store.relPaths(root: root.id, under: subpath) where !found.contains(rel) {
                if result.unreadableFolders.contains(where: { rel.hasPrefix($0 + "/") }) { continue }
                forget(root: root.id, rel: rel)
            }
        }
        return true
    }

    private func observe(root: WatchedRoot, rel: String, size: Int64, mtime: Double) {
        guard roots[root.id] != nil else { return }
        if let rec = try? store.file(root: root.id, rel: rel), rec.size == size, rec.mtime == mtime { return }
        try? store.upsertObserved(root: root.id, rel: rel, size: size, mtime: mtime, now: now().timeIntervalSince1970)
        seen[key(root.id, rel)] = Observation(size: size, mtime: mtime, firstSeen: now())
    }

    private func forget(root: String, rel: String) {
        try? store.delete(root: root, rel: rel)
        seen[key(root, rel)] = nil
    }

    // MARK: - Processing (stability, hashing, upload)

    public func process() async {
        guard !paused, !busy else { return }
        busy = true
        defer { busy = false }
        let abort = batchAbort
        await hashStableFiles(abort: abort)
        await uploadPending(abort: abort)
        if batchAbort === abort, abort.isSet { batchAbort = AbortFlag() }
        notify()
    }

    private func limit() -> Int { min(3, max(1, config.concurrency)) }

    private func hashStableFiles(abort: AbortFlag) async {
        let t = now()
        guard let candidates = try? store.filesNeedingHash(now: t.timeIntervalSince1970, maxAttempts: config.maxAttempts) else { return }
        var ready: [(FileRecord, String)] = []
        for rec in candidates {
            guard let root = roots[rec.rootID] else { continue }
            let abs = root.path + "/" + rec.relPath
            guard let meta = FileMeta.lstat(path: abs), meta.kind == .file else { forget(root: rec.rootID, rel: rec.relPath); continue }
            if meta.size != rec.size || meta.mtime != rec.mtime {
                observe(root: root, rel: rec.relPath, size: meta.size, mtime: meta.mtime)
                continue
            }
            let k = key(rec.rootID, rec.relPath)
            guard let obs = seen[k], obs.size == meta.size, obs.mtime == meta.mtime else {
                seen[k] = Observation(size: meta.size, mtime: meta.mtime, firstSeen: t)
                continue
            }
            guard t.timeIntervalSince(obs.firstSeen) >= config.stabilityWindow else { continue }
            if meta.size > config.maxFileSize {
                try? store.markFileError(root: rec.rootID, rel: rec.relPath, message: "File larger than \(config.maxFileSize / 1_048_576) MB limit",
                                         attempts: config.maxAttempts, nextAttemptAt: 0, now: t.timeIntervalSince1970)
                continue
            }
            ready.append((rec, abs))
        }

        enum Hashed: Sendable { case ok(FileRecord, String), changed(FileRecord), failed(FileRecord, String), skipped }
        await boundedRun(ready, limit: limit(), work: { (rec, abs) -> Hashed in
            guard !abort.isSet else { return .skipped }
            return await offload {
                do {
                    let hash = try SHA256Hasher.hex(ofFileAt: abs)
                    // The file must be unchanged after hashing, otherwise the hash is stale.
                    guard let after = FileMeta.lstat(path: abs), after.size == rec.size, after.mtime == rec.mtime else { return .changed(rec) }
                    return .ok(rec, hash)
                } catch {
                    return .failed(rec, "Cannot read file: \(error.localizedDescription)")
                }
            }
        }, handle: { outcome in
            let t = self.now().timeIntervalSince1970
            switch outcome {
            case .ok(let rec, let hash):
                try? self.store.setHash(root: rec.rootID, rel: rec.relPath, hash: hash, now: t)
            case .changed(let rec):
                self.seen[self.key(rec.rootID, rec.relPath)] = nil
            case .skipped:
                break
            case .failed(let rec, let message):
                let attempts = rec.attempts + 1
                try? self.store.markFileError(root: rec.rootID, rel: rec.relPath, message: message, attempts: attempts,
                                              nextAttemptAt: t + self.config.cooldown.delay(afterAttempt: attempts), now: t)
            }
        })
    }

    /// Every path is uploaded with its own metadata; only an unchanged path (same hash, size, mtime) is skipped.
    private func uploadPending(abort: AbortFlag) async {
        guard globalError == nil else { return }
        let batchGeneration = generation
        let t = now().timeIntervalSince1970
        guard let ready = try? store.filesReadyToUpload(now: t, maxAttempts: config.maxAttempts) else { return }

        enum Result: Sendable {
            case done(FileRecord, UploadOutcome), failed(FileRecord, UploadError), changed(FileRecord), missing(FileRecord), skipped
        }
        let uploader = self.uploader
        let rootsSnapshot = roots
        await boundedRun(ready, limit: limit(), work: { rec -> Result in
            guard !abort.isSet, let root = rootsSnapshot[rec.rootID], let hash = rec.hash else { return .skipped }
            let abs = root.path + "/" + rec.relPath
            guard let meta = FileMeta.lstat(path: abs), meta.kind == .file else { return .missing(rec) }
            if meta.size != rec.size || meta.mtime != rec.mtime { return .changed(rec) }
            let request = UploadRequest(
                absolutePath: abs, rootName: root.name, relPath: rec.relPath, clientOrMatter: clientOrMatter(forRelativePath: rec.relPath),
                sha256: hash, size: rec.size, mtime: rec.mtime, filename: (rec.relPath as NSString).lastPathComponent)
            do {
                return .done(rec, try await uploader.upload(request))
            } catch let e as UploadError {
                // A rejected token or missing configuration stops the rest of this batch too.
                switch e {
                case .unauthorized, .notConfigured: abort.set()
                default: break
                }
                return .failed(rec, e)
            } catch {
                return .failed(rec, .transient(error.localizedDescription))
            }
        }, handle: { result in
            // Results from before a credentials change belong to the old server or token.
            guard batchGeneration == self.generation else { return }
            let t = self.now().timeIntervalSince1970
            switch result {
            case .done(let rec, let outcome):
                guard let hash = rec.hash else { return }
                try? self.store.markFileUploaded(root: rec.rootID, rel: rec.relPath, hash: hash, now: t)
                try? self.store.setMeta("last_sync", String(t))
                self.log("uploaded \(hash.prefix(12)) \(rec.relPath) (\(outcome))")
            case .failed(let rec, let error):
                guard let hash = rec.hash else { return }
                switch error {
                case .unauthorized(let m), .notConfigured(let m):
                    self.globalError = m
                case .permanent(let m):
                    try? self.store.markUploadError(root: rec.rootID, rel: rec.relPath, hash: hash, message: m,
                                                    attempts: self.config.maxAttempts, nextAttemptAt: 0, now: t)
                case .transient(let m):
                    let attempts = rec.attempts + 1
                    try? self.store.markUploadError(root: rec.rootID, rel: rec.relPath, hash: hash, message: m, attempts: attempts,
                                                    nextAttemptAt: t + self.config.cooldown.delay(afterAttempt: attempts), now: t)
                }
            case .changed(let rec):
                if let root = self.roots[rec.rootID], let meta = FileMeta.lstat(path: root.path + "/" + rec.relPath) {
                    self.seen[self.key(rec.rootID, rec.relPath)] = nil
                    self.observe(root: root, rel: rec.relPath, size: meta.size, mtime: meta.mtime)
                }
            case .missing(let rec):
                self.forget(root: rec.rootID, rel: rec.relPath)
            case .skipped:
                break
            }
        })
    }

    private func key(_ root: String, _ rel: String) -> String { root + "\u{0}" + rel }
    private func touchLastSync() { try? store.setMeta("last_sync", String(now().timeIntervalSince1970)) }
    private func notify() { onUpdate?() }
}

final class AbortFlag: @unchecked Sendable {
    private let lock = NSLock()
    private var value = false
    var isSet: Bool { lock.lock(); defer { lock.unlock() }; return value }
    func set() { lock.lock(); value = true; lock.unlock() }
}

/// Runs blocking work (directory walks, hashing) off the cooperative thread pool.
func offload<T: Sendable>(_ work: @escaping @Sendable () -> T) async -> T {
    await withCheckedContinuation { cont in
        DispatchQueue.global(qos: .utility).async { cont.resume(returning: work()) }
    }
}

/// Runs `work` over `items` with at most `limit` in flight; `handle` runs serially as results arrive.
func boundedRun<I: Sendable, O: Sendable>(
    _ items: [I], limit: Int,
    work: @escaping @Sendable (I) async -> O,
    handle: (O) async -> Void
) async {
    await withTaskGroup(of: O.self) { group in
        var iterator = items.makeIterator()
        var running = 0
        while running < limit, let next = iterator.next() {
            group.addTask { await work(next) }
            running += 1
        }
        while let result = await group.next() {
            await handle(result)
            if let next = iterator.next() { group.addTask { await work(next) } }
        }
    }
}
