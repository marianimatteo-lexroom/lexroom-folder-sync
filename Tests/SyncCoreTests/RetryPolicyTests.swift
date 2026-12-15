import XCTest
@testable import SyncCore

final class RetryPolicyTests: XCTestCase {
    func testExponentialDelayIsCapped() {
        let p = RetryPolicy(maxAttempts: 6, baseDelay: 1, maxDelay: 10, jitter: 0)
        XCTAssertEqual((1...5).map { p.delay(afterAttempt: $0) }, [1, 2, 4, 8, 10])
    }

    func testJitterStaysWithinBounds() {
        let p = RetryPolicy(baseDelay: 10, maxDelay: 100, jitter: 0.2)
        XCTAssertEqual(p.delay(afterAttempt: 1, random: 0), 8, accuracy: 1e-9)
        XCTAssertEqual(p.delay(afterAttempt: 1, random: 1), 12, accuracy: 1e-9)
    }

    func testRetriesTransientThenSucceeds() async throws {
        let p = RetryPolicy(maxAttempts: 4, baseDelay: 1, maxDelay: 10, jitter: 0)
        let counter = Counter(); let slept = Slept()
        let result = try await p.run(sleep: { slept.add($0) }) { () -> String in
            if counter.next() < 3 { throw UploadError.transient("503") }
            return "ok"
        }
        XCTAssertEqual(result, "ok")
        XCTAssertEqual(slept.values, [1, 2])
    }

    func testGivesUpAfterMaxAttemptsAndNeverRetriesPermanent() async {
        let p = RetryPolicy(maxAttempts: 3, baseDelay: 0, maxDelay: 0, jitter: 0)
        let c1 = Counter()
        do { _ = try await p.run(sleep: { _ in }) { () -> Int in _ = c1.next(); throw UploadError.transient("x") }; XCTFail() } catch {}
        XCTAssertEqual(c1.value, 3)
        let c2 = Counter()
        do { _ = try await p.run(sleep: { _ in }) { () -> Int in _ = c2.next(); throw UploadError.permanent("422") }; XCTFail() } catch {}
        XCTAssertEqual(c2.value, 1)
    }
}

final class Counter: @unchecked Sendable {
    private let lock = NSLock(); private(set) var value = 0
    func next() -> Int { lock.lock(); defer { lock.unlock() }; value += 1; return value }
}
final class Slept: @unchecked Sendable {
    private let lock = NSLock(); private(set) var values: [TimeInterval] = []
    func add(_ v: TimeInterval) { lock.lock(); values.append(v); lock.unlock() }
}
