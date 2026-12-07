import Foundation
import XCTest
@testable import CocoarSignalARRR

/// Durable server-to-client calls against `/signalr/reconnecthub`: the server addresses the client
/// by its instance identifier, and `/__test/drop-instance` cuts its socket from the server side.
final class DurableCallTests: XCTestCase {
    private static let runMethod = "TestShared.IDurableTestClient|Run"

    private var serverURL: String!
    private var connection: HARRRConnection?

    override func setUp() async throws {
        guard let url = ProcessInfo.processInfo.environment["SIGNALARRR_TEST_SERVER_URL"] else {
            throw XCTSkip("SIGNALARRR_TEST_SERVER_URL not set — skipping integration tests")
        }
        serverURL = url
    }

    override func tearDown() async throws {
        stopping.set()
        await connection?.close()
    }

    private final class Flag: @unchecked Sendable {
        private let lock = NSLock()
        private var value = false
        func set() { lock.withLock { value = true } }
        var isSet: Bool { lock.withLock { value } }
    }

    private let stopping = Flag()

    // MARK: - Helpers

    private actor Counter {
        private(set) var value = 0
        func increment() { value += 1 }
    }

    private actor Latch {
        private var open = false
        private var waiters: [CheckedContinuation<Void, Never>] = []
        func wait() async {
            if open { return }
            await withCheckedContinuation { waiters.append($0) }
        }
        func release() {
            open = true
            waiters.forEach { $0.resume() }
            waiters.removeAll()
        }
    }

    /// Connects with a fresh instance identifier. After an unexpected close the same connection
    /// is started again, as an application would: a server abort can end the connection for good.
    private func connect(query: String = "", hubProtocol: HubProtocolKind = .json) async throws
        -> (HARRRConnection, String, AsyncStream<Void>) {
        let instanceId = "swift-\(UUID().uuidString)"
        let connection = await HARRRConnection.create(
            url: "\(serverURL!)/signalr/reconnecthub\(query)",
            hubProtocol: hubProtocol,
            options: HARRRConnectionOptions(clientInstanceId: instanceId),
            reconnectPolicy: ReconnectPolicy(retryDelays: [0, 0.2, 0.5, 1, 2]))
        self.connection = connection

        let (back, continuation) = AsyncStream<Void>.makeStream()
        await connection.onReconnected { _ = continuation.yield() }
        await connection.onClosed { [weak connection, stopping] _ in
            guard let connection, !stopping.isSet else { return }
            for _ in 0..<20 {
                if (try? await connection.start()) != nil {
                    _ = continuation.yield()
                    return
                }
                try? await Task.sleep(nanoseconds: 250_000_000)
            }
        }
        try await connection.start()
        try await waitForRegistration(instanceId)
        return (connection, instanceId, back)
    }

    /// The handshake completes before the server has registered the instance.
    private func waitForRegistration(_ instanceId: String) async throws {
        var components = URLComponents(string: "\(serverURL!)/__test/client-instance")!
        components.queryItems = [URLQueryItem(name: "instanceId", value: instanceId)]
        try await waitUntil {
            guard let (data, _) = try? await URLSession.shared.data(from: components.url!),
                  let found = try? JSONSerialization.jsonObject(with: data) as? [Any] else { return false }
            return found.count == 1
        }
    }

    private func post(_ path: String, _ query: [String: String] = [:]) async throws -> (Int, String) {
        var components = URLComponents(string: "\(serverURL!)\(path)")!
        if !query.isEmpty { components.queryItems = query.map { URLQueryItem(name: $0.key, value: $0.value) } }
        var request = URLRequest(url: components.url!)
        request.httpMethod = "POST"
        request.timeoutInterval = 30
        let (data, response) = try await URLSession.shared.data(for: request)
        return ((response as? HTTPURLResponse)?.statusCode ?? 0, String(decoding: data, as: UTF8.self))
    }

    private func durableCall(_ instanceId: String, value: String, extra: [String: String] = [:]) -> Task<(Int, String), Error> {
        Task {
            try await post("/__test/durable-call", ["instanceId": instanceId, "value": value].merging(extra) { $1 })
        }
    }

    private func drop(_ instanceId: String, andAwait back: AsyncStream<Void>) async throws {
        let (status, body) = try await post("/__test/drop-instance/\(instanceId)")
        XCTAssertEqual(status, 204, body)
        var iterator = back.makeAsyncIterator()
        let returned = await withTaskGroup(of: Bool.self) { group in
            group.addTask { await iterator.next() != nil }
            group.addTask {
                try? await Task.sleep(nanoseconds: 15_000_000_000)
                return false
            }
            let first = await group.next() ?? false
            group.cancelAll()
            return first
        }
        XCTAssertTrue(returned, "the connection did not come back after the drop")
    }

    private func waitUntil(_ condition: @Sendable () async -> Bool) async throws {
        for _ in 0..<200 {
            if await condition() { return }
            try await Task.sleep(nanoseconds: 25_000_000)
        }
        XCTFail("condition not reached")
    }

    // MARK: - Tests

    func testDurableCallReturnsResultWithCallIdInContext() async throws {
        let (connection, instanceId, _) = try await connect()
        let context = Counter()
        await connection.onServerMethod(Self.runMethod) { args in
            if DurableCallContext.current?.isEmpty == false { await context.increment() }
            return AnyCodable("done:\(args.first as? String ?? "")")
        }

        let (status, body) = try await durableCall(instanceId, value: "a").value
        XCTAssertEqual(status, 200, body)
        XCTAssertEqual(body, "\"done:a\"")
        let sawContext = await context.value
        XCTAssertEqual(sawContext, 1)
    }

    func testDropWhileRunningDeliversOneResultFromOneExecution() async throws {
        try await assertDropWhileRunning(hubProtocol: .json)
    }

    func testDropWhileRunningWithMessagePackDeliversOneResultFromOneExecution() async throws {
        try await assertDropWhileRunning(hubProtocol: .messagepack)
    }

    private func assertDropWhileRunning(hubProtocol: HubProtocolKind) async throws {
        let (connection, instanceId, back) = try await connect(hubProtocol: hubProtocol)
        let executions = Counter()
        let release = Latch()
        await connection.onServerMethod(Self.runMethod) { args in
            await executions.increment()
            await release.wait()
            return AnyCodable("survived:\(args.first as? String ?? "")")
        }

        let call = durableCall(instanceId, value: "b")
        try await waitUntil { await executions.value == 1 }
        try await drop(instanceId, andAwait: back)
        // Let the server deliver the open call again on the new connection.
        try await Task.sleep(nanoseconds: 500_000_000)
        await release.release()

        let (status, body) = try await call.value
        XCTAssertEqual(status, 200, body)
        XCTAssertEqual(body, "\"survived:b\"")
        let count = await executions.value
        XCTAssertEqual(count, 1)
    }

    func testDropBeforeAcknowledgementReplaysTheResult() async throws {
        // The server holds the first CompleteDurableCall of this instance unanswered.
        let (connection, instanceId, back) = try await connect(query: "?holdDurableAck=1")
        let executions = Counter()
        await connection.onServerMethod(Self.runMethod) { args in
            await executions.increment()
            return AnyCodable("acked:\(args.first as? String ?? "")")
        }

        let call = durableCall(instanceId, value: "c")
        try await waitUntil { await executions.value == 1 }
        try await Task.sleep(nanoseconds: 500_000_000)
        try await drop(instanceId, andAwait: back)

        let (status, body) = try await call.value
        XCTAssertEqual(status, 200, body)
        XCTAssertEqual(body, "\"acked:c\"")
        let count = await executions.value
        XCTAssertEqual(count, 1)
    }

    func testThrowingHandlerIsReportedAsHARRRError() async throws {
        let (connection, instanceId, _) = try await connect()
        await connection.onServerMethod(Self.runMethod) { _ in
            throw HARRRError(type: "WorkflowException", message: "rejected", code: "workflow_invalid", version: 1)
        }

        let (status, body) = try await durableCall(instanceId, value: "d").value
        XCTAssertEqual(status, 422, body)
        let error = try JSONDecoder().decode(HARRRError.self, from: Data(body.utf8))
        XCTAssertEqual(error.code, "workflow_invalid")
        XCTAssertEqual(error.message, "rejected")
    }

    func testServerCancellationStopsTheHandlerAndItsToken() async throws {
        let (connection, instanceId, _) = try await connect()
        let nativeCancelled = XCTestExpectation(description: "the handler task is cancelled")
        let tokenCancelled = XCTestExpectation(description: "the token handed to the handler is cancelled")
        await connection.onServerMethod(Self.runMethod) { [weak connection] args in
            if let token = args.last as? String, let manager = connection?.cancellationManager {
                Task {
                    do { try await manager.register(id: token) } catch { tokenCancelled.fulfill() }
                }
            }
            do {
                try await Task.sleep(nanoseconds: 30_000_000_000)
            } catch {
                nativeCancelled.fulfill()
                throw error
            }
            return AnyCodable("late")
        }

        let start = Date()
        let (status, body) = try await durableCall(instanceId, value: "e", extra: ["cancelAfterMs": "300"]).value
        XCTAssertNotEqual(status, 200, body)
        await fulfillment(of: [nativeCancelled, tokenCancelled], timeout: 5)
        XCTAssertLessThan(Date().timeIntervalSince(start), 10)
    }
}
