import Foundation

/// Manages cancellation tokens for server-initiated cancellation.
///
/// When the server sends a `CancelTokenFromServer` message, the corresponding
/// continuation stored here is cancelled (resumed with `CancellationError`).
public actor CancellationManager {
    private var continuations: [String: CheckedContinuation<Void, Error>] = [:]
    /// Tokens handed to running durable handlers, and the ones of those already cancelled. A
    /// durable call can be cancelled before its handler registers the token; registering then
    /// throws at once instead of waiting forever.
    private var durableTokens: Set<String> = []
    private var cancelledDurableTokens: Set<String> = []

    /// Create a cancellation handle for the given ID.
    ///
    /// Returns an `async throws` call that suspends until `cancel(id:)` is
    /// called, at which point it throws `CancellationError`.
    /// The caller should race this against actual work using a `TaskGroup`.
    public func register(id: String) async throws {
        if cancelledDurableTokens.contains(id) { throw CancellationError() }
        try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Void, Error>) in
            continuations[id] = continuation
        }
    }

    /// Cancel the operation associated with the given ID.
    public func cancel(id: String) {
        if let continuation = continuations.removeValue(forKey: id) {
            continuation.resume(throwing: CancellationError())
        }
    }

    /// Remove a registration without cancelling.
    public func remove(id: String) {
        continuations.removeValue(forKey: id)
    }

    // MARK: - Durable calls

    func beginDurable(id: String) {
        durableTokens.insert(id)
    }

    func cancelDurable(id: String) {
        guard durableTokens.contains(id) else { return }
        cancelledDurableTokens.insert(id)
        cancel(id: id)
    }

    /// The handler finished: a registration it left behind is released.
    func endDurable(id: String) {
        durableTokens.remove(id)
        cancelledDurableTokens.remove(id)
        cancel(id: id)
    }
}
