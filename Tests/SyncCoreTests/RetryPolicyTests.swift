import XCTest
@testable import SyncCore

final class RetryPolicyTests: XCTestCase {
    func testExponentialDelayIsCapped() {
        let p = RetryPolicy(baseDelay: 1, maxDelay: 10)
        XCTAssertEqual((1...5).map { p.delay(afterAttempt: $0) }, [1, 2, 4, 8, 10])
    }

    func testZeroDelayPolicy() {
        XCTAssertEqual(RetryPolicy(baseDelay: 0, maxDelay: 0).delay(afterAttempt: 3), 0)
    }
}
