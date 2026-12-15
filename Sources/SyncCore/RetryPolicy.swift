import Foundation

/// Exponential backoff. The engine uses it for the persisted per-file cooldown.
public struct RetryPolicy: Sendable {
    public var baseDelay: TimeInterval
    public var maxDelay: TimeInterval

    public init(baseDelay: TimeInterval = 1, maxDelay: TimeInterval = 30) {
        self.baseDelay = baseDelay
        self.maxDelay = maxDelay
    }

    /// Delay after the given failed attempt (1-based): base * 2^(n-1), capped.
    public func delay(afterAttempt n: Int) -> TimeInterval {
        max(0, min(baseDelay * pow(2, Double(max(0, n - 1))), maxDelay))
    }
}
