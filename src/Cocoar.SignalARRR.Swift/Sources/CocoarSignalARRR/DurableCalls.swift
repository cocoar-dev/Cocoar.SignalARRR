import Foundation

// MARK: - Public model

/// A serialized handler result, or the handler error that takes its place.
///
/// Exactly one of the two is set. `resultJson` is JSON text and is `"null"` for a handler that
/// returns nothing.
public struct DurableOutcome: Codable, Sendable, Equatable {
    public var resultJson: String?
    public var error: HARRRError?

    public init(resultJson: String? = nil, error: HARRRError? = nil) {
        self.resultJson = resultJson
        self.error = error
    }

    enum CodingKeys: String, CodingKey {
        case resultJson = "ResultJson"
        case error = "Error"
    }

    /// The `DurableOutcome` argument of the `CompleteDurableCall` hub invocation.
    var wireValue: [String: Any] {
        if let error { return ["Error": error.wireValue] }
        return ["ResultJson": resultJson ?? "null"]
    }
}

/// A known durable invocation. It is running while no completed outcome is present.
public struct DurableCallState: Sendable, Equatable {
    public let outcome: DurableOutcome?

    public init(outcome: DurableOutcome? = nil) {
        self.outcome = outcome
    }
}

/// Client-side state for durable invocations. Completed outcomes stay here until the server
/// acknowledges them.
///
/// The default, ``InMemoryDurableCallStore``, is created for each connection wrapper. An application
/// whose durable calls must not run again after a process restart implements this persistently and sets a fixed
/// `HARRRConnectionOptions.clientInstanceId`. Connections that share one store instance also share
/// the guard against running a call twice.
public protocol DurableCallStore: AnyObject, Sendable {
    func get(_ callId: String) async throws -> DurableCallState?
    func markRunning(_ callId: String) async throws
    func markCompleted(_ callId: String, outcome: DurableOutcome) async throws
    func remove(_ callId: String) async throws
    func completed() async throws -> [(callId: String, outcome: DurableOutcome)]
}

/// The default in-memory ``DurableCallStore``.
public actor InMemoryDurableCallStore: DurableCallStore {
    private var calls: [String: DurableCallState] = [:]

    public init() {}

    public func get(_ callId: String) -> DurableCallState? { calls[callId] }

    public func markRunning(_ callId: String) {
        if calls[callId] == nil { calls[callId] = DurableCallState() }
    }

    public func markCompleted(_ callId: String, outcome: DurableOutcome) {
        calls[callId] = DurableCallState(outcome: outcome)
    }

    public func remove(_ callId: String) {
        calls.removeValue(forKey: callId)
    }

    public func completed() -> [(callId: String, outcome: DurableOutcome)] {
        calls.compactMap { entry in entry.value.outcome.map { (callId: entry.key, outcome: $0) } }
    }
}

/// Context of the durable handler running in the current task.
public enum DurableCallContext {
    /// The durable call identifier while a durable handler runs, `nil` otherwise. A handler that
    /// must not repeat its effect after a client restart can key it on this.
    @TaskLocal public static var current: String?
}

// MARK: - Handshake

/// The handshake query parameters that identify a client across reconnects.
public enum ClientInstanceHandshake {
    public static let instanceParameter = "signalarrr-instance"
    public static let featuresParameter = "signalarrr-features"
    public static let durableCallsFeature = "durable-1"

    /// The maximum UTF-8 length of an instance identifier accepted by the server.
    public static let maxInstanceIdBytes = 256

    public static func isValidInstanceId(_ instanceId: String?) -> Bool {
        guard let instanceId,
              !instanceId.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty,
              !instanceId.contains("\0") else { return false }
        return instanceId.utf8.count <= maxInstanceIdBytes
    }

    /// Returns `url` with the instance identifier and the durable-call capability in its query,
    /// replacing any earlier values of the two parameters. Use it for a `SignalRWebSocketClient`
    /// that is built before the `HARRRConnection` wrapping it.
    public static func addToURL(_ url: String, instanceId: String) throws -> String {
        guard isValidInstanceId(instanceId) else {
            throw HARRRConfigurationError(message: invalidInstanceIdMessage)
        }
        guard var components = URLComponents(string: url) else {
            throw HARRRConfigurationError(message: "Invalid hub URL: \(url)")
        }
        var items = (components.percentEncodedQueryItems ?? []).filter { item in
            let name = item.name.removingPercentEncoding ?? item.name
            return name.caseInsensitiveCompare(instanceParameter) != .orderedSame
                && name.caseInsensitiveCompare(featuresParameter) != .orderedSame
        }
        items.append(.percentEncoded(name: instanceParameter, value: instanceId))
        items.append(.percentEncoded(name: featuresParameter, value: durableCallsFeature))
        components.percentEncodedQueryItems = items
        guard let result = components.string else {
            throw HARRRConfigurationError(message: "Invalid hub URL: \(url)")
        }
        return result
    }

    static let invalidInstanceIdMessage =
        "A client instance identifier must be nonblank, contain no NUL character, and fit in \(maxInstanceIdBytes) UTF-8 bytes."
}

extension URLQueryItem {
    /// A query item whose value is percent-encoded strictly, so that `+`, `&` and `=` in it reach
    /// the server as themselves.
    static func percentEncoded(name: String, value: String) -> URLQueryItem {
        URLQueryItem(name: name, value: value.addingPercentEncoding(withAllowedCharacters: strictQueryValue) ?? value)
    }

    private static let strictQueryValue = CharacterSet(
        charactersIn: "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~")
}

// MARK: - Wire messages

/// The single argument of `InvokeDurableRequest`.
struct DurableRequestMessage: Decodable, Sendable {
    let callId: String
    let method: String
    let arguments: [AnyCodable]
    /// The absolute deadline in Unix milliseconds.
    let deadline: Int64

    enum CodingKeys: String, CodingKey {
        case callId = "CallId"
        case method = "Method"
        case arguments = "Arguments"
        case deadline = "Deadline"
    }

    init(callId: String, method: String, arguments: [AnyCodable] = [], deadline: Int64) {
        self.callId = callId
        self.method = method
        self.arguments = arguments
        self.deadline = deadline
    }

    init(from decoder: Decoder) throws {
        let container = try decoder.container(keyedBy: CodingKeys.self)
        callId = try container.decode(String.self, forKey: .callId)
        method = try container.decode(String.self, forKey: .method)
        arguments = try container.decodeIfPresent([AnyCodable].self, forKey: .arguments) ?? []
        if let integer = try? container.decode(Int64.self, forKey: .deadline) {
            deadline = integer
        } else {
            deadline = Int64(try container.decode(Double.self, forKey: .deadline))
        }
    }

    /// Decodes the argument the way the other server messages are decoded: through JSON, so a
    /// MessagePack payload arrives in the same shape.
    static func decode(from args: [Any]) throws -> DurableRequestMessage {
        guard let first = args.first else {
            throw SignalRError.invocationFailed("No arguments in durable request")
        }
        let data = try JSONSerialization.data(withJSONObject: first)
        return try JSONDecoder().decode(DurableRequestMessage.self, from: data)
    }
}

extension HARRRError: Codable {
    enum CodingKeys: String, CodingKey {
        case version = "Version"
        case code = "Code"
        case type = "Type"
        case message = "Message"
        case stackTrace = "StackTrace"
    }

    public init(from decoder: Decoder) throws {
        let container = try decoder.container(keyedBy: CodingKeys.self)
        self.init(
            type: try container.decodeIfPresent(String.self, forKey: .type) ?? "Error",
            message: try container.decodeIfPresent(String.self, forKey: .message) ?? "",
            stackTrace: try container.decodeIfPresent(String.self, forKey: .stackTrace),
            code: try container.decodeIfPresent(String.self, forKey: .code),
            version: try container.decodeIfPresent(Int.self, forKey: .version) ?? 0)
    }

    public func encode(to encoder: Encoder) throws {
        var container = encoder.container(keyedBy: CodingKeys.self)
        try container.encode(version, forKey: .version)
        try container.encodeIfPresent(code, forKey: .code)
        try container.encode(type, forKey: .type)
        try container.encode(message, forKey: .message)
        try container.encodeIfPresent(stackTrace, forKey: .stackTrace)
    }

    var wireValue: [String: Any] {
        var value: [String: Any] = ["Version": version, "Type": type, "Message": message]
        if let code { value["Code"] = code }
        if let stackTrace { value["StackTrace"] = stackTrace }
        return value
    }

    /// The error a durable handler's failure is reported as. A thrown ``HARRRError`` travels as
    /// it is, given a code when it has none.
    static func durableHandlerError(_ error: Error) -> HARRRError {
        let parsed: HARRRError
        switch error {
        case let harrr as HARRRError: parsed = harrr
        case let hub as HubInvocationError: parsed = parseHARRRError(fromMessage: hub.message)
        case is CancellationError:
            parsed = HARRRError(type: "CancellationError", message: "The handler was cancelled.",
                                code: HARRRErrorCodes.cancelled, version: 1)
        default:
            parsed = HARRRError(type: String(describing: Swift.type(of: error)),
                                message: error.localizedDescription,
                                code: HARRRErrorCodes.internal, version: 1)
        }
        return HARRRError(type: parsed.type, message: parsed.message, stackTrace: parsed.stackTrace,
                          code: parsed.code ?? HARRRErrorCodes.internal, version: max(parsed.version, 1))
    }
}

// MARK: - Receiver

/// The durable receive path of one `HARRRConnection`.
///
/// Every receiver sharing a ``DurableCallStore`` coordinates through the same
/// ``DurableStoreCoordination``, so a call delivered twice — again on the same connection after a
/// reconnect, on another connection using the same store, or late after its result was
/// acknowledged — runs once.
final class DurableCallReceiver: @unchecked Sendable {
    /// Runs the handler for a request; returns the result as JSON text. Its second argument is the
    /// cancellation-token identifier to hand to the handler in place of the request's marker.
    typealias Invoke = @Sendable (DurableRequestMessage, String) async throws -> String
    /// Sends the outcome; returning means the server acknowledged it.
    typealias Report = @Sendable (String, DurableOutcome) async throws -> Void
    typealias TokenHook = @Sendable (String) async -> Void

    private let store: DurableCallStore
    private let coordination: DurableStoreCoordination
    private let lifecycleLock = NSLock()
    private var closed = false

    var isClosed: Bool { lifecycleLock.withLock { closed } }

    private let invoke: Invoke
    private let report: Report
    private let beginToken: TokenHook
    private let cancelToken: TokenHook
    private let endToken: TokenHook
    private let logFailure: @Sendable (String) -> Void
    private let now: @Sendable () -> Int64

    init(
        store: DurableCallStore,
        invoke: @escaping Invoke,
        report: @escaping Report,
        beginToken: @escaping TokenHook = { _ in },
        cancelToken: @escaping TokenHook = { _ in },
        endToken: @escaping TokenHook = { _ in },
        logFailure: @escaping @Sendable (String) -> Void = { _ in },
        now: @escaping @Sendable () -> Int64 = { Int64(Date().timeIntervalSince1970 * 1000) }
    ) {
        self.store = store
        self.coordination = DurableStoreCoordination.shared(for: store)
        self.invoke = invoke
        self.report = report
        self.beginToken = beginToken
        self.cancelToken = cancelToken
        self.endToken = endToken
        self.logFailure = logFailure
        self.now = now
    }

    // A handler may run for hours and reports through a hub invocation of its own, so neither
    // path may hold up the receive loop.
    func receive(_ request: DurableRequestMessage) {
        Task { await observe { try await self.run(request) } }
    }

    func cancel(_ callId: String) {
        Task { await observe { try await self.cancelCall(callId) } }
    }

    /// Reports every completed outcome again — after start and after every reconnect. The deadline
    /// does not matter here: the server acknowledges a call it no longer knows.
    func reconcile() async {
        guard !isClosed else { return }
        await observe {
            for (callId, outcome) in try await self.store.completed() {
                await self.reportOutcome(callId, outcome)
            }
        }
    }

    /// The explicit end of the wrapper: stops the handlers this receiver started.
    func close() async {
        lifecycleLock.withLock { closed = true }
        let owned = await coordination.gate.withLock { coordination.running.values.filter { $0.owner == self.id } }
        for call in owned {
            call.cancel()
            await cancelToken(call.tokenId)
        }
    }

    private var id: ObjectIdentifier { ObjectIdentifier(self) }

    // MARK: Paths

    func run(_ request: DurableRequestMessage) async throws {
        let callId = request.callId
        var newCall: RunningDurableCall?
        var otherCall: RunningDurableCall?
        var outcome: DurableOutcome?

        try await coordination.gate.withLock {
            let now = self.now()
            coordination.prune(now)
            guard !isClosed, request.deadline > now, coordination.terminal[callId] == nil else { return }

            coordination.deadlines[callId] = request.deadline
            if let state = try await store.get(callId) {
                if let completed = state.outcome {
                    outcome = completed
                } else if let running = coordination.running[callId], running.owner != id {
                    otherCall = running
                }
                // Otherwise it is running here already, and that run reports it.
            } else {
                try await store.markRunning(callId)
                let call = RunningDurableCall(owner: id, tokenId: UUID().uuidString)
                coordination.running[callId] = call
                newCall = call
            }
        }

        if let newCall {
            outcome = await execute(request, newCall)
        } else if let otherCall {
            outcome = await otherCall.outcome()
        }

        if let outcome {
            await reportOutcome(callId, outcome)
        }
    }

    private func execute(_ request: DurableRequestMessage, _ call: RunningDurableCall) async -> DurableOutcome? {
        await beginToken(call.tokenId)
        let invoke = self.invoke
        let task = Task<DurableOutcome?, Never> {
            await DurableCallContext.$current.withValue(request.callId) {
                do {
                    try Task.checkCancellation()
                    return DurableOutcome(resultJson: try await invoke(request, call.tokenId))
                } catch {
                    // Cancellation can surface as an application error; its outcome is discarded below.
                    return call.isCancelled ? nil : DurableOutcome(error: .durableHandlerError(error))
                }
            }
        }
        call.attach(task)

        let deadlineTimer = Task { [cancelToken, now] in
            let remaining = request.deadline - now()
            if remaining > 0 {
                try? await Task.sleep(nanoseconds: UInt64(remaining) * 1_000_000)
            }
            guard !Task.isCancelled else { return }
            call.cancel()
            await cancelToken(call.tokenId)
        }

        var outcome = await task.value
        deadlineTimer.cancel()
        await endToken(call.tokenId)

        do {
            try await coordination.gate.withLock {
                coordination.running.removeValue(forKey: request.callId)
                if coordination.terminal[request.callId] != nil || request.deadline <= now() {
                    outcome = nil
                    try await store.remove(request.callId)
                } else if call.isCancelled {
                    // Terminating the wrapper does not cancel the server's pending call.
                    // Keep the claim so a replacement using this store cannot repeat its effects.
                    outcome = nil
                } else if let outcome {
                    try await store.markCompleted(request.callId, outcome: outcome)
                }
            }
        } catch {
            logFailure("Could not record the outcome of durable call '\(request.callId)': \(error)")
        }
        call.finish(outcome)
        return outcome
    }

    private func cancelCall(_ callId: String) async throws {
        let call = try await coordination.gate.withLock { () -> RunningDurableCall? in
            let now = self.now()
            coordination.prune(now)
            coordination.terminal[callId] = coordination.retention(of: callId, now: now)
            let running = coordination.running[callId]
            try await store.remove(callId)
            return running
        }
        // Handler cancellation may run arbitrary code: outside the store lock.
        if let call {
            call.cancel()
            await cancelToken(call.tokenId)
        }
    }

    private func reportOutcome(_ callId: String, _ outcome: DurableOutcome) async {
        let reportable = await coordination.gate.withLock { !self.isClosed && coordination.terminal[callId] == nil }
        guard reportable else { return }

        do {
            try await report(callId, outcome)
        } catch {
            // Kept in the store; the next reconnect reports it again.
            logFailure("Could not report durable call '\(callId)': \(error)")
            return
        }

        await observe {
            try await self.coordination.gate.withLock {
                try await self.store.remove(callId)
                let now = self.now()
                self.coordination.prune(now)
                self.coordination.terminal[callId] = self.coordination.retention(of: callId, now: now)
                self.coordination.deadlines.removeValue(forKey: callId)
            }
        }
    }

    private func observe(_ action: () async throws -> Void) async {
        do {
            try await action()
        } catch {
            logFailure("Could not process a durable client call: \(error)")
        }
    }
}

// MARK: - Coordination

/// One durable handler run, shared by every receiver using the same store.
final class RunningDurableCall: @unchecked Sendable {
    let owner: ObjectIdentifier
    let tokenId: String

    private let lock = NSLock()
    private var task: Task<DurableOutcome?, Never>?
    private var cancelled = false
    private var finished = false
    private var result: DurableOutcome?
    private var waiters: [CheckedContinuation<DurableOutcome?, Never>] = []

    init(owner: ObjectIdentifier, tokenId: String) {
        self.owner = owner
        self.tokenId = tokenId
    }

    var isCancelled: Bool { lock.withLock { cancelled } }

    func attach(_ task: Task<DurableOutcome?, Never>) {
        let cancelNow = lock.withLock { () -> Bool in
            self.task = task
            return cancelled
        }
        if cancelNow { task.cancel() }
    }

    func cancel() {
        let task = lock.withLock { () -> Task<DurableOutcome?, Never>? in
            cancelled = true
            return self.task
        }
        task?.cancel()
    }

    func finish(_ outcome: DurableOutcome?) {
        let waiting = lock.withLock { () -> [CheckedContinuation<DurableOutcome?, Never>] in
            finished = true
            result = outcome
            defer { waiters.removeAll() }
            return waiters
        }
        for waiter in waiting { waiter.resume(returning: outcome) }
    }

    func outcome() async -> DurableOutcome? {
        await withCheckedContinuation { continuation in
            let ready = lock.withLock { () -> DurableOutcome?? in
                if finished { return .some(result) }
                waiters.append(continuation)
                return .none
            }
            if let ready { continuation.resume(returning: ready) }
        }
    }
}

/// The state every receiver of one store shares. Its fields are touched only inside `gate`.
final class DurableStoreCoordination: @unchecked Sendable {
    /// How long a finished call whose deadline is unknown keeps duplicate deliveries away.
    static let unknownDeadlineRetentionMs: Int64 = 60 * 60 * 1000

    let gate = AsyncGate()
    var running: [String: RunningDurableCall] = [:]
    var deadlines: [String: Int64] = [:]
    /// Calls that ended (acknowledged or cancelled) and until when a late delivery is ignored.
    var terminal: [String: Int64] = [:]
    private var nextPrune: Int64 = 0

    func retention(of callId: String, now: Int64) -> Int64 {
        if let deadline = deadlines[callId] { return max(deadline, now) }
        return now + Self.unknownDeadlineRetentionMs
    }

    func prune(_ now: Int64) {
        guard now >= nextPrune else { return }
        nextPrune = now + 1000
        terminal = terminal.filter { $0.value > now }
        deadlines = deadlines.filter { $0.value > now }
    }

    private static let registryLock = NSLock()
    private static var registry: [ObjectIdentifier: (store: WeakStore, coordination: DurableStoreCoordination)] = [:]

    private struct WeakStore {
        weak var store: DurableCallStore?
    }

    static func shared(for store: DurableCallStore) -> DurableStoreCoordination {
        registryLock.withLock {
            registry = registry.filter { $0.value.store.store != nil }
            let key = ObjectIdentifier(store)
            if let entry = registry[key], entry.store.store === store {
                return entry.coordination
            }
            let coordination = DurableStoreCoordination()
            registry[key] = (WeakStore(store: store), coordination)
            return coordination
        }
    }
}

/// A FIFO lock that may be held across suspension points.
final class AsyncGate: @unchecked Sendable {
    private let lock = NSLock()
    private var held = false
    private var waiters: [CheckedContinuation<Void, Never>] = []

    func acquire() async {
        await withCheckedContinuation { (continuation: CheckedContinuation<Void, Never>) in
            let acquired = lock.withLock { () -> Bool in
                if held {
                    waiters.append(continuation)
                    return false
                }
                held = true
                return true
            }
            if acquired { continuation.resume() }
        }
    }

    func release() {
        let next = lock.withLock { () -> CheckedContinuation<Void, Never>? in
            if waiters.isEmpty {
                held = false
                return nil
            }
            return waiters.removeFirst()
        }
        next?.resume()
    }

    func withLock<T>(_ body: () async throws -> T) async rethrows -> T {
        await acquire()
        defer { release() }
        return try await body()
    }
}
