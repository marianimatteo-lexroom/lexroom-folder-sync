import XCTest
@testable import SyncCore

final class EngineTests: XCTestCase {
    private func makeEngine(_ dir: TestDir, uploader: MockUploader, configure: (inout SyncConfig) -> Void = { _ in }) async throws -> (SyncEngine, StateStore) {
        var config = SyncConfig()
        config.stabilityWindow = 0
        config.cooldown = RetryPolicy(baseDelay: 0, maxDelay: 0)
        configure(&config)
        let store = try StateStore(path: ":memory:")
        let engine = SyncEngine(config: config, store: store, uploader: uploader, sleep: { _ in })
        await engine.setRoots([WatchedRoot(id: "r1", name: "Clienti", path: dir.path)])
        return (engine, store)
    }

    func testFullScanUploadsOnlySupportedFilesWithMetadata() async throws {
        let dir = try TestDir()
        try dir.write("Rossi vs Bianchi/atto.pdf", "atto")
        try dir.write("Rossi vs Bianchi/Atti/sub/memoria.docx", "memoria")
        try dir.write("Verdi/mail.eml", "mail")
        try dir.write("Verdi/.DS_Store", "x")
        try dir.write("Verdi/~$mail.docx", "x")
        try dir.write("Verdi/draft.tmp", "x")
        try dir.write("Verdi/notes.txt", "x")
        try dir.write(".hidden/secret.pdf", "x")
        let up = MockUploader()
        let (engine, _) = try await makeEngine(dir, uploader: up)
        let stats = await engine.runUntilSettled(timeout: 10)
        XCTAssertEqual(up.names, ["Rossi vs Bianchi/Atti/sub/memoria.docx", "Rossi vs Bianchi/atto.pdf", "Verdi/mail.eml"])
        XCTAssertEqual(stats.indexed, 3); XCTAssertEqual(stats.uploaded, 3); XCTAssertEqual(stats.errored, 0)
        let memoria = try XCTUnwrap(up.uploaded.first { $0.filename == "memoria.docx" })
        XCTAssertEqual(memoria.clientOrMatter, "Rossi vs Bianchi")
        XCTAssertEqual(memoria.rootName, "Clienti")
        XCTAssertEqual(memoria.sha256, SHA256Hasher.hex(of: Array("memoria".utf8)))
        XCTAssertEqual(memoria.size, 7)
    }

    func testUnchangedPathIsNotResentButRenameMoveAndCopyAreSentWithTheirOwnPath() async throws {
        let dir = try TestDir()
        try dir.write("Rossi/a.pdf", "same-content")
        let up = MockUploader()
        let (engine, _) = try await makeEngine(dir, uploader: up)
        _ = await engine.runUntilSettled(timeout: 10)
        XCTAssertEqual(up.uploaded.count, 1)

        _ = await engine.runUntilSettled(timeout: 10)
        XCTAssertEqual(up.uploaded.count, 1, "unchanged path (same hash, size, mtime) must not be re-sent")

        try FileManager.default.moveItem(atPath: dir.path + "/Rossi/a.pdf", toPath: dir.path + "/Rossi/renamed.pdf")
        try FileManager.default.createDirectory(atPath: dir.path + "/Bianchi", withIntermediateDirectories: true)
        try FileManager.default.moveItem(atPath: dir.path + "/Rossi/renamed.pdf", toPath: dir.path + "/Bianchi/moved.pdf")
        try dir.write("Bianchi/copy.pdf", "same-content")
        let stats = await engine.runUntilSettled(timeout: 10)
        XCTAssertEqual(up.names, ["Bianchi/copy.pdf", "Bianchi/moved.pdf", "Rossi/a.pdf"], "each new path is sent")
        XCTAssertEqual(Set(up.uploaded.map(\.sha256)).count, 1, "same bytes, sent under different paths")
        XCTAssertEqual(up.uploaded.filter { $0.relPath.hasPrefix("Bianchi/") }.map(\.clientOrMatter), ["Bianchi", "Bianchi"])
        XCTAssertEqual(stats.indexed, 2); XCTAssertEqual(stats.uploaded, 2); XCTAssertEqual(stats.pending, 0)
    }

    func testModifiedFileIsUploadedAgain() async throws {
        let dir = try TestDir()
        try dir.write("Rossi/a.pdf", "v1", mtime: Date(timeIntervalSince1970: 1_700_000_000))
        let up = MockUploader()
        let (engine, _) = try await makeEngine(dir, uploader: up)
        _ = await engine.runUntilSettled(timeout: 10)
        try dir.write("Rossi/a.pdf", "v2-longer", mtime: Date(timeIntervalSince1970: 1_700_000_100))
        _ = await engine.runUntilSettled(timeout: 10)
        XCTAssertEqual(up.uploaded.map(\.size), [2, 9])
    }

    func testWaitsForStabilityBeforeUploading() async throws {
        let dir = try TestDir()
        let path = try dir.write("Rossi/growing.pdf", "part1")
        let up = MockUploader()
        let clock = Clock(Date())
        let store = try StateStore(path: ":memory:")
        var config = SyncConfig(); config.stabilityWindow = 5
        let engine = SyncEngine(config: config, store: store, uploader: up, now: { clock.now }, sleep: { _ in })
        await engine.setRoots([WatchedRoot(id: "r1", name: "Clienti", path: dir.path)])
        await engine.scanAll()

        clock.advance(3); await engine.process()
        XCTAssertEqual(up.uploaded.count, 0, "only 3s old")
        // The file is still being written: size changes, window restarts.
        let h = try FileHandle(forWritingTo: URL(fileURLWithPath: path)); h.seekToEndOfFile(); h.write(Data("part2".utf8)); try h.close()
        clock.advance(3); await engine.process()
        clock.advance(3); await engine.process()
        XCTAssertEqual(up.uploaded.count, 0, "changed 3s ago, window restarted")
        clock.advance(6); await engine.process()
        clock.advance(0.1); await engine.process()
        XCTAssertEqual(up.uploaded.count, 1)
        XCTAssertEqual(up.uploaded.first?.size, 10)
    }

    func testTransientFailuresAreRetriedAndEventuallyErrorWithAttempts() async throws {
        let dir = try TestDir()
        try dir.write("Rossi/flaky.pdf", "flaky")
        try dir.write("Rossi/broken.pdf", "broken")
        let up = MockUploader()
        up.failures["flaky.pdf"] = [.transient("503"), .transient("503")]
        up.failures["broken.pdf"] = [.permanent("HTTP 422 bad")]
        let (engine, store) = try await makeEngine(dir, uploader: up)
        let stats = await engine.runUntilSettled(timeout: 10)
        XCTAssertEqual(up.names, ["Rossi/flaky.pdf"], "flaky succeeded on the 3rd attempt via the engine cooldown")
        XCTAssertEqual(stats.uploaded, 1); XCTAssertEqual(stats.errored, 1)
        let err = try XCTUnwrap(try store.recentErrors(limit: 1).first)
        XCTAssertEqual(err.relPath, "Rossi/broken.pdf")
        XCTAssertEqual(err.lastError, "HTTP 422 bad")
        // Rescan now retries failed files.
        up.failures["broken.pdf"] = []
        await engine.rescanNow()
        XCTAssertEqual(up.names, ["Rossi/broken.pdf", "Rossi/flaky.pdf"])
        let after = await engine.stats()
        XCTAssertEqual(after.errored, 0)
    }

    func testTransientExhaustionRecordsAttemptsAndBacksOff() async throws {
        let dir = try TestDir()
        try dir.write("Rossi/a.pdf", "a")
        let up = MockUploader(); up.always = .transient("connection refused")
        let (engine, store) = try await makeEngine(dir, uploader: up) { $0.cooldown = RetryPolicy(baseDelay: 1000, maxDelay: 1000) }
        _ = await engine.runUntilSettled(timeout: 5)
        let rec = try XCTUnwrap(try store.file(root: "r1", rel: "Rossi/a.pdf"))
        XCTAssertEqual(rec.status, .error); XCTAssertEqual(rec.attempts, 1)
        XCTAssertGreaterThan(rec.nextAttemptAt, Date().timeIntervalSince1970 + 900)
        XCTAssertEqual(try store.filesReadyToUpload(now: Date().timeIntervalSince1970, maxAttempts: 10).count, 0)
    }

    func testUnauthorizedBlocksUploadsWithoutBurningAttempts() async throws {
        let dir = try TestDir()
        try dir.write("Rossi/a.pdf", "a"); try dir.write("Rossi/b.pdf", "b")
        let up = MockUploader(); up.always = .unauthorized("Server rejected the API token (HTTP 401)")
        let (engine, store) = try await makeEngine(dir, uploader: up)
        let stats = await engine.runUntilSettled(timeout: 5)
        XCTAssertNotNil(stats.globalError)
        XCTAssertEqual(stats.errored, 0)
        XCTAssertEqual(try store.counts().pending, 2)
    }

    func testDeletedFilesLeaveStateButUnreachableRootDoesNot() async throws {
        let dir = try TestDir()
        try dir.write("Rossi/a.pdf", "a"); try dir.write("Rossi/b.pdf", "b")
        let up = MockUploader()
        let (engine, _) = try await makeEngine(dir, uploader: up)
        _ = await engine.runUntilSettled(timeout: 5)
        try FileManager.default.removeItem(atPath: dir.path + "/Rossi/b.pdf")
        await engine.scanAll()
        let afterDelete = await engine.stats()
        XCTAssertEqual(afterDelete.indexed, 1)

        await engine.setRoots([WatchedRoot(id: "r1", name: "Clienti", path: dir.path + "-unmounted")])
        await engine.scanAll()
        let s = await engine.stats()
        XCTAssertEqual(s.indexed, 1, "an unmounted share must not wipe state")
        XCTAssertEqual(s.unreachableRoots, ["Clienti"])
    }

    func testHandleChangesPicksUpNewFilesAndFolders() async throws {
        let dir = try TestDir()
        try dir.write("Rossi/a.pdf", "a")
        let up = MockUploader()
        let (engine, _) = try await makeEngine(dir, uploader: up)
        _ = await engine.runUntilSettled(timeout: 5)
        let newFile = try dir.write("Verdi/new.pdf", "new")
        await engine.handleChanges(rootID: "r1", paths: [dir.path + "/Verdi", newFile, dir.path + "/Verdi/.DS_Store"])
        _ = await engine.process(); await engine.process()
        XCTAssertEqual(up.names, ["Rossi/a.pdf", "Verdi/new.pdf"])
    }

    func testCredentialsChangedResendsEverythingToTheNewServer() async throws {
        let dir = try TestDir()
        try dir.write("Rossi/a.pdf", "a"); try dir.write("Verdi/b.pdf", "b")
        let up = MockUploader()
        let (engine, _) = try await makeEngine(dir, uploader: up)
        _ = await engine.runUntilSettled(timeout: 5)
        XCTAssertEqual(up.uploaded.count, 2)
        _ = await engine.runUntilSettled(timeout: 5)
        XCTAssertEqual(up.uploaded.count, 2, "nothing changes without a settings change")

        await engine.credentialsChanged()
        let reset = await engine.stats()
        XCTAssertEqual(reset.uploaded, 0); XCTAssertEqual(reset.pending, 2); XCTAssertEqual(reset.indexed, 2)
        _ = await engine.runUntilSettled(timeout: 5)
        XCTAssertEqual(up.names, ["Rossi/a.pdf", "Rossi/a.pdf", "Verdi/b.pdf", "Verdi/b.pdf"])
        let after = await engine.stats()
        XCTAssertEqual(after.uploaded, 2)
    }

    func testRejectedTokenStopsAllRequestsUntilRescanOrCredentialsChange() async throws {
        let dir = try TestDir()
        for i in 0..<6 { try dir.write("Rossi/f\(i).pdf", "content \(i)") }
        let up = MockUploader(); up.always = .unauthorized("Server rejected the API token (HTTP 401)")
        let (engine, store) = try await makeEngine(dir, uploader: up)
        let first = await engine.runUntilSettled(timeout: 5)
        XCTAssertNotNil(first.globalError)
        let afterFirst = up.calls
        XCTAssertGreaterThanOrEqual(afterFirst, 1)
        XCTAssertLessThanOrEqual(afterFirst, 3, "at most the requests already in flight when the first 401 arrived")

        for _ in 0..<5 { await engine.process() }
        XCTAssertEqual(up.calls, afterFirst, "no requests while the token is rejected")
        XCTAssertEqual(try store.counts().errored, 0, "files are not penalised for a bad token")

        await engine.rescanNow()
        XCTAssertGreaterThan(up.calls, afterFirst, "Rescan now lifts the block and tries again")
        let blockedAgain = await engine.stats()
        XCTAssertNotNil(blockedAgain.globalError)

        up.always = nil
        await engine.credentialsChanged()
        let cleared = await engine.stats()
        XCTAssertNil(cleared.globalError)
        _ = await engine.runUntilSettled(timeout: 5)
        XCTAssertEqual(up.uploaded.count, 6)

    }

    /// Runs one upload batch (one worker) with `hook` firing during the first upload.
    private func batchWithHook(files: Int, _ hook: @escaping @Sendable (SyncEngine) async -> Void) async throws -> (HookUploader, SyncEngine, TestDir) {
        let dir = try TestDir()
        for i in 0..<files { try dir.write("Rossi/f\(i).pdf", "content \(i)") }
        let box = EngineBox()
        let up = HookUploader { if let e = box.engine { await hook(e) } }
        var config = SyncConfig(); config.stabilityWindow = 0; config.concurrency = 1
        let engine = SyncEngine(config: config, store: try StateStore(path: ":memory:"), uploader: up, sleep: { _ in })
        box.engine = engine
        await engine.setRoots([WatchedRoot(id: "r1", name: "Clienti", path: dir.path)])
        await engine.scanAll()
        await engine.process()
        return (up, engine, dir)
    }

    func testPauseStopsTheRunningBatch() async throws {
        let (up, engine, dir) = try await batchWithHook(files: 5) { await $0.pause() }
        defer { withExtendedLifetime(dir) {} }
        XCTAssertEqual(up.calls, 1, "no further uploads start after Pause")
        let s = await engine.stats()
        XCTAssertEqual(s.uploaded, 1); XCTAssertEqual(s.pending, 4); XCTAssertTrue(s.paused)
        await engine.resume(); await engine.process()
        let after = await engine.stats()
        XCTAssertEqual(after.uploaded, 5, "resume continues with a fresh batch")
    }

    func testRemoveRootStopsTheRunningBatch() async throws {
        let (up, engine, dir) = try await batchWithHook(files: 5) { await $0.removeRoot("r1") }
        defer { withExtendedLifetime(dir) {} }
        XCTAssertEqual(up.calls, 1)
        let s = await engine.stats()
        XCTAssertEqual(s.indexed, 0)
    }

    func testCredentialsChangeDuringBatchIgnoresStaleResults() async throws {
        let (up, engine, dir) = try await batchWithHook(files: 3) { await $0.credentialsChanged() }
        defer { withExtendedLifetime(dir) {} }
        XCTAssertEqual(up.calls, 1)
        let s = await engine.stats()
        XCTAssertEqual(s.uploaded, 0, "the in-flight result belongs to the old server and is dropped")
        XCTAssertEqual(s.pending, 3)
    }

    func testUnreadableSubfolderIsNotPrunedAsDeleted() async throws {
        try XCTSkipIf(geteuid() == 0, "permissions are not enforced for root")
        let dir = try TestDir()
        try dir.write("Rossi/a.pdf", "a"); try dir.write("Verdi/b.pdf", "b")
        let (engine, _) = try await makeEngine(dir, uploader: MockUploader())
        _ = await engine.runUntilSettled(timeout: 5)
        let locked = dir.path + "/Verdi"
        try FileManager.default.setAttributes([.posixPermissions: 0o000], ofItemAtPath: locked)
        defer { try? FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: locked) }
        await engine.scanAll()
        let s = await engine.stats()
        XCTAssertEqual(s.indexed, 2, "a folder that failed to list keeps its files")
        let scan = Scanner.scan(rootPath: dir.path)
        XCTAssertEqual(scan.unreadableFolders, ["Verdi"])
        XCTAssertEqual(scan.files.map(\.relPath), ["Rossi/a.pdf"])
    }

    func testRespectsConcurrencyLimit() async throws {
        let dir = try TestDir()
        for i in 0..<12 { try dir.write("M/f\(i).pdf", "content-\(i)") }
        let up = SlowUploader()
        let store = try StateStore(path: ":memory:")
        var config = SyncConfig(); config.stabilityWindow = 0; config.concurrency = 10
        let engine = SyncEngine(config: config, store: store, uploader: up, sleep: { _ in })
        await engine.setRoots([WatchedRoot(id: "r", name: "C", path: dir.path)])
        let stats = await engine.runUntilSettled(timeout: 20)
        XCTAssertEqual(stats.uploaded, 12)
        XCTAssertLessThanOrEqual(up.maxInFlight, 3)
        XCTAssertGreaterThanOrEqual(up.maxInFlight, 2)
    }

    func testSetRootsWithSameRootsDoesNotForceRescan() async throws {
        let dir = try TestDir()
        try dir.write("Rossi/a.pdf", "a")
        let (engine, _) = try await makeEngine(dir, uploader: MockUploader())
        await engine.scanAll()
        let dueAfterScan = await engine.isScanDue()
        XCTAssertFalse(dueAfterScan)
        await engine.setRoots([WatchedRoot(id: "r1", name: "Renamed", path: dir.path)])
        let dueAfterSame = await engine.isScanDue()
        XCTAssertFalse(dueAfterSame, "same ids and paths must not reset the scan schedule")
        await engine.setRoots([WatchedRoot(id: "r1", name: "Clienti", path: dir.path), WatchedRoot(id: "r2", name: "Other", path: dir.path + "-other")])
        let dueAfterChange = await engine.isScanDue()
        XCTAssertTrue(dueAfterChange)
    }

    func testRemoveRootDuringScanDoesNotReinsertRows() async throws {
        let dir = try TestDir()
        for i in 0..<3000 { try dir.write("Rossi/\(i % 30)/f\(i).pdf", "x\(i)") }
        let (engine, _) = try await makeEngine(dir, uploader: MockUploader())
        let scan = Task { await engine.scanAll() }
        try await Task.sleep(nanoseconds: 2_000_000)
        await engine.removeRoot("r1")
        await scan.value
        let s = await engine.stats()
        XCTAssertEqual(s.indexed, 0)
        XCTAssertEqual(s.pending, 0)
    }
}

final class Clock: @unchecked Sendable {
    private let lock = NSLock(); private var current: Date
    init(_ d: Date) { current = d }
    var now: Date { lock.lock(); defer { lock.unlock() }; return current }
    func advance(_ s: TimeInterval) { lock.lock(); current = current.addingTimeInterval(s); lock.unlock() }
}

final class SlowUploader: Uploading, @unchecked Sendable {
    private let lock = NSLock(); private var inFlight = 0; private var peak = 0
    var maxInFlight: Int { lock.lock(); defer { lock.unlock() }; return peak }
    private func change(_ delta: Int) { lock.lock(); inFlight += delta; peak = max(peak, inFlight); lock.unlock() }
    func upload(_ request: UploadRequest) async throws -> UploadOutcome {
        change(1)
        try await Task.sleep(nanoseconds: 50_000_000)
        change(-1)
        return .created
    }
}

final class EngineBox: @unchecked Sendable {
    private let lock = NSLock(); private var value: SyncEngine?
    var engine: SyncEngine? {
        get { lock.lock(); defer { lock.unlock() }; return value }
        set { lock.lock(); value = newValue; lock.unlock() }
    }
}
