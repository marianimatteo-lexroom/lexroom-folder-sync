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
}
