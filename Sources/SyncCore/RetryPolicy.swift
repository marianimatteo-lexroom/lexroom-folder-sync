import Foundation

/// Exponential backoff with jitter.
public struct RetryPolicy: Sendable {
    public var maxAttempts: Int
    public var baseDelay: TimeInterval
    public var maxDelay: TimeInterval
    public var jitter: Double

    public init(maxAttempts: Int = 4, baseDelay: TimeInterval = 1, maxDelay: TimeInterval = 30, jitter: Double = 0.2) {
        self.maxAttempts = maxAttempts
        self.baseDelay = baseDelay
        self.maxDelay = maxDelay
        self.jitter = jitter
    }

    /// Delay after the given failed attempt (1-based): base * 2^(n-1), capped, +/- jitter.
    public func delay(afterAttempt n: Int, random: Double = Double.random(in: 0...1)) -> TimeInterval {
        let exp = min(baseDelay * pow(2, Double(max(0, n - 1))), maxDelay)
        return max(0, exp * (1 + jitter * (random * 2 - 1)))
    }

    /// Runs `operation`, retrying only `UploadError.transient` failures.
    public func run<T>(
        sleep: (TimeInterval) async throws -> Void = { try await Task.sleep(nanoseconds: UInt64($0 * 1e9)) },
        operation: () async throws -> T
    ) async throws -> T {
        var attempt = 1
        while true {
            do {
                return try await operation()
            } catch let error as UploadError {
                guard case .transient = error, attempt < maxAttempts else { throw error }
                try await sleep(delay(afterAttempt: attempt))
                attempt += 1
            }
        }
    }
}
