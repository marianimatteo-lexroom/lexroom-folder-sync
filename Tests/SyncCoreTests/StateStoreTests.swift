import XCTest
@testable import SyncCore

final class StateStoreTests: XCTestCase {
    func testPathsAreUploadedIndependentlyEvenWithSameHash() throws {
        let s = try StateStore(path: ":memory:")
        try s.upsertObserved(root: "r", rel: "A/a.pdf", size: 10, mtime: 1, now: 100)
        try s.upsertObserved(root: "r", rel: "A/copy.pdf", size: 10, mtime: 1, now: 100)
        XCTAssertEqual(try s.counts().pending, 2)
        try s.setHash(root: "r", rel: "A/a.pdf", hash: "h1", now: 101)
        try s.setHash(root: "r", rel: "A/copy.pdf", hash: "h1", now: 101)
        XCTAssertEqual(try s.filesReadyToUpload(now: 200, maxAttempts: 10).count, 2, "same hash, two paths, two uploads")
        try s.markFileUploaded(root: "r", rel: "A/a.pdf", hash: "h1", now: 102)
        var c = try s.counts()
        XCTAssertEqual(c.uploaded, 1); XCTAssertEqual(c.pending, 1)
        try s.markFileUploaded(root: "r", rel: "A/copy.pdf", hash: "stale", now: 103)
        c = try s.counts()
        XCTAssertEqual(c.uploaded, 1, "a result for a different hash must not mark the path uploaded")
        try s.resetUploaded()
        c = try s.counts()
        XCTAssertEqual(c.uploaded, 0); XCTAssertEqual(c.pending, 2)
        XCTAssertEqual(try s.file(root: "r", rel: "A/a.pdf")?.hash, "h1", "hashes are kept, only upload state is cleared")
    }

    func testChangedFileIsResetAndErrorBackoff() throws {
        let s = try StateStore(path: ":memory:")
        try s.upsertObserved(root: "r", rel: "a.pdf", size: 1, mtime: 1, now: 0)
        try s.setHash(root: "r", rel: "a.pdf", hash: "h", now: 0)
        try s.markUploadError(root: "r", rel: "a.pdf", hash: "h", message: "boom", attempts: 1, nextAttemptAt: 500, now: 10)
        XCTAssertEqual(try s.filesReadyToUpload(now: 100, maxAttempts: 10).count, 0, "backing off")
        XCTAssertEqual(try s.filesReadyToUpload(now: 600, maxAttempts: 10).count, 1)
        XCTAssertEqual(try s.filesReadyToUpload(now: 600, maxAttempts: 1).count, 0, "attempts exhausted")
        try s.resetErrors()
        XCTAssertEqual(try s.filesReadyToUpload(now: 0, maxAttempts: 1).count, 1)
        try s.upsertObserved(root: "r", rel: "a.pdf", size: 2, mtime: 2, now: 20)
        let rec = try XCTUnwrap(try s.file(root: "r", rel: "a.pdf"))
        XCTAssertNil(rec.hash); XCTAssertEqual(rec.status, .pending); XCTAssertEqual(rec.attempts, 0)
        XCTAssertEqual(try s.recentErrors(limit: 5).count, 0)
    }

    func testPersistsOnDisk() throws {
        let path = NSTemporaryDirectory() + "state-\(UUID().uuidString)/state.sqlite"
        do {
            let s = try StateStore(path: path)
            try s.upsertObserved(root: "r", rel: "a.pdf", size: 1, mtime: 1, now: 0)
            try s.setMeta("last_sync", "42")
        }
        let s2 = try StateStore(path: path)
        XCTAssertEqual(try s2.counts().indexed, 1)
        XCTAssertEqual(try s2.meta("last_sync"), "42")
    }

    func testRelPathsPrefixIsExactFolderMatch() throws {
        let s = try StateStore(path: ":memory:")
        for rel in ["A/x.pdf", "A/sub/y.pdf", "A-b/z.pdf", "A0/w.pdf", "AA/v.pdf", "A.pdf"] {
            try s.upsertObserved(root: "r", rel: rel, size: 1, mtime: 1, now: 0)
        }
        try s.upsertObserved(root: "other", rel: "A/x.pdf", size: 1, mtime: 1, now: 0)
        XCTAssertEqual(try s.relPaths(root: "r", under: "A").sorted(), ["A/sub/y.pdf", "A/x.pdf"])
        XCTAssertEqual(try s.relPaths(root: "r", under: "A/x.pdf"), ["A/x.pdf"])
        XCTAssertEqual(try s.relPaths(root: "r", under: "").count, 6)
    }
}

