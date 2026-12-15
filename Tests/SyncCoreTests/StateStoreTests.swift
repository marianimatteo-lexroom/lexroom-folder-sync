import XCTest
@testable import SyncCore

final class StateStoreTests: XCTestCase {
    func testUpsertCountsAndHashDedupe() throws {
        let s = try StateStore(path: ":memory:")
        try s.upsertObserved(root: "r", rel: "A/a.pdf", size: 10, mtime: 1, now: 100)
        try s.upsertObserved(root: "r", rel: "A/copy.pdf", size: 10, mtime: 1, now: 100)
        XCTAssertEqual(try s.counts().pending, 2)
        try s.setHash(root: "r", rel: "A/a.pdf", hash: "h1", now: 101)
        try s.setHash(root: "r", rel: "A/copy.pdf", hash: "h1", now: 101)
        XCTAssertFalse(try s.isUploaded(hash: "h1"))
        try s.markHashUploaded("h1", now: 102)
        XCTAssertTrue(try s.isUploaded(hash: "h1"))
        let c = try s.counts()
        XCTAssertEqual(c.uploaded, 2); XCTAssertEqual(c.pending, 0); XCTAssertEqual(c.indexed, 2)
    }

    func testChangedFileIsResetAndErrorBackoff() throws {
        let s = try StateStore(path: ":memory:")
        try s.upsertObserved(root: "r", rel: "a.pdf", size: 1, mtime: 1, now: 0)
        try s.setHash(root: "r", rel: "a.pdf", hash: "h", now: 0)
        try s.markHashError("h", message: "boom", attempts: 1, nextAttemptAt: 500, now: 10)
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
}
