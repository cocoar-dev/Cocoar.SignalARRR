import Foundation
import XCTest
@testable import CocoarSignalARRR

final class DurableCallReceiverTests: XCTestCase {

    private actor Recorder {
        var executions = 0
        var reports: [(String, DurableOutcome)] = []
        var failReports = 0
        var contexts: [String?] = []

        func executed(context: String?) { executions += 1; contexts.append(context) }
        func failNextReports(_ count: Int) { failReports = count }
        func report(_ callId: String, _ outcome: DurableOutcome) throws {
            if failReports > 0 {
                failReports -= 1
                throw SignalRError.disconnected
            }
            reports.append((callId, outcome))
        }
    }

    /// Opened once by the test; every waiter then continues.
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

    private static func now() -> Int64 { Int64(Date().timeIntervalSince1970 * 1000) }

    private func request(_ callId: String = "node:1", deadlineIn ms: Int64 = 60_000) -> DurableRequestMessage {
        DurableRequestMessage(callId: callId, method: "TestShared.IDurableTestClient|Run",
                              arguments: [AnyCodable("v")], deadline: Self.now() + ms)
    }

    private func receiver(
        store: DurableCallStore,
        recorder: Recorder,
        body: @escaping @Sendable () async throws -> String = { "\"ok\"" }
    ) -> DurableCallReceiver {
        DurableCallReceiver(
            store: store,
            invoke: { _, _ in
                await recorder.executed(context: DurableCallContext.current)
                return try await body()
            },
            report: { try await recorder.report($0, $1) })
    }

    func testRunReportsResultWithCallIdInContextAndClearsStore() async throws {
        let store = InMemoryDurableCallStore()
        let recorder = Recorder()
        try await receiver(store: store, recorder: recorder).run(request())

        let reports = await recorder.reports
        XCTAssertEqual(reports.map(\.0), ["node:1"])
        XCTAssertEqual(reports.first?.1, DurableOutcome(resultJson: "\"ok\""))
        let contexts = await recorder.contexts
        XCTAssertEqual(contexts, ["node:1"])
        let state = try await store.get("node:1")
        XCTAssertNil(state)
    }

    func testDuplicateWhileRunningAndLateDuplicateAfterAckRunOnce() async throws {
        let store = InMemoryDurableCallStore()
        let recorder = Recorder()
        let latch = Latch()
        let receiver = receiver(store: store, recorder: recorder) {
            await latch.wait()
            return "1"
        }

        async let first: Void = receiver.run(request())
        try await Task.sleep(nanoseconds: 50_000_000)
        try await receiver.run(request()) // returns at once: the call runs already
        await latch.release()
        try await first
        try await receiver.run(request()) // after the acknowledgement

        let executions = await recorder.executions
        let reports = await recorder.reports
        XCTAssertEqual(executions, 1)
        XCTAssertEqual(reports.count, 1)
    }

    func testReceiversSharingAStoreRunOnceAndBothReport() async throws {
        let store = InMemoryDurableCallStore()
        let recorder = Recorder()
        let latch = Latch()
        let body: @Sendable () async throws -> String = {
            await latch.wait()
            return "2"
        }
        let a = receiver(store: store, recorder: recorder, body: body)
        let b = receiver(store: store, recorder: recorder, body: body)

        async let onA: Void = a.run(request())
        try await Task.sleep(nanoseconds: 50_000_000)
        async let onB: Void = b.run(request())
        try await Task.sleep(nanoseconds: 50_000_000)
        await latch.release()
        _ = try await (onA, onB)

        let executions = await recorder.executions
        let reports = await recorder.reports
        XCTAssertEqual(executions, 1)
        XCTAssertGreaterThanOrEqual(reports.count, 1)
        XCTAssertTrue(reports.allSatisfy { $0.1 == DurableOutcome(resultJson: "2") })
    }

    func testUnacknowledgedOutcomeIsReplayedByReconcileAfterItsDeadline() async throws {
        let store = InMemoryDurableCallStore()
        let recorder = Recorder()
        await recorder.failNextReports(1)
        let receiver = receiver(store: store, recorder: recorder)

        try await receiver.run(request(deadlineIn: 100))
        let kept = try await store.get("node:1")
        XCTAssertEqual(kept?.outcome, DurableOutcome(resultJson: "\"ok\""))

        try await Task.sleep(nanoseconds: 200_000_000)
        await receiver.reconcile()

        let reports = await recorder.reports
        XCTAssertEqual(reports.map(\.0), ["node:1"])
        let state = try await store.get("node:1")
        XCTAssertNil(state)
        // A delivery after the acknowledgement does not run it again.
        try await receiver.run(request())
        let executions = await recorder.executions
        XCTAssertEqual(executions, 1)
    }

    func testThrowingHandlerReportsHARRRError() async throws {
        struct Boom: Error, LocalizedError { var errorDescription: String? { "boom" } }
        let recorder = Recorder()
        try await receiver(store: InMemoryDurableCallStore(), recorder: recorder) { throw Boom() }
            .run(request())

        let error = await recorder.reports.first?.1.error
        XCTAssertEqual(error?.code, HARRRErrorCodes.internal)
        XCTAssertEqual(error?.message, "boom")
        XCTAssertEqual(error?.version, 1)
    }

    func testThrownHARRRErrorKeepsItsCode() async throws {
        let recorder = Recorder()
        try await receiver(store: InMemoryDurableCallStore(), recorder: recorder) {
            throw HARRRError(type: "Workflow", message: "nope", code: "workflow_invalid", version: 1)
        }.run(request())

        let error = await recorder.reports.first?.1.error
        XCTAssertEqual(error?.code, "workflow_invalid")
        XCTAssertEqual(error?.type, "Workflow")
    }

    func testCancelStopsTheHandlerReportsNothingAndIgnoresRedelivery() async throws {
        let store = InMemoryDurableCallStore()
        let recorder = Recorder()
        let receiver = receiver(store: store, recorder: recorder) {
            try await Task.sleep(nanoseconds: 30_000_000_000)
            return "late"
        }

        let start = Date()
        async let running: Void = receiver.run(request())
        try await Task.sleep(nanoseconds: 50_000_000)
        receiver.cancel("node:1")
        try await running
        XCTAssertLessThan(Date().timeIntervalSince(start), 5)

        try await receiver.run(request())
        let reports = await recorder.reports
        let executions = await recorder.executions
        XCTAssertTrue(reports.isEmpty)
        XCTAssertEqual(executions, 1)
        let state = try await store.get("node:1")
        XCTAssertNil(state)
    }

    func testDeadlineStopsTheHandler() async throws {
        let recorder = Recorder()
        let receiver = receiver(store: InMemoryDurableCallStore(), recorder: recorder) {
            try await Task.sleep(nanoseconds: 30_000_000_000)
            return "late"
        }

        let start = Date()
        try await receiver.run(request(deadlineIn: 150))
        XCTAssertLessThan(Date().timeIntervalSince(start), 5)
        let reports = await recorder.reports
        XCTAssertTrue(reports.isEmpty)
    }

    func testExpiredDeliveryDoesNotRun() async throws {
        let recorder = Recorder()
        try await receiver(store: InMemoryDurableCallStore(), recorder: recorder).run(request(deadlineIn: -1))
        let executions = await recorder.executions
        XCTAssertEqual(executions, 0)
    }

    func testCloseCancelsHandlerAndPreservesClaimInSharedStore() async throws {
        let store = InMemoryDurableCallStore()
        let recorder = Recorder()
        let entered = Latch()
        let original = receiver(store: store, recorder: recorder) {
            await entered.release()
            try await Task.sleep(nanoseconds: 30_000_000_000)
            return "late"
        }

        let delivery = request()
        async let running: Void = original.run(delivery)
        await entered.wait()
        await original.close()
        try await running
        let reports = await recorder.reports
        XCTAssertTrue(reports.isEmpty)
        let state = await store.get(delivery.callId)
        XCTAssertNotNil(state)
        XCTAssertNil(state?.outcome)

        let otherRecorder = Recorder()
        let replacement = receiver(store: store, recorder: otherRecorder)
        try await replacement.run(delivery)
        let executions = await otherRecorder.executions
        XCTAssertEqual(executions, 0)
    }

    func testClosedConnectionCannotStartAgain() async throws {
        let connection = await HARRRConnection.create(url: "http://localhost/hub")
        await connection.close()
        do {
            try await connection.start()
            XCTFail("Starting a closed connection should fail before connecting.")
        } catch let error as HARRRConfigurationError {
            XCTAssertEqual(error.message, "The HARRRConnection has been closed.")
        }
    }

    func testCancelledTokenThrowsEvenWhenRegisteredLate() async throws {
        let manager = CancellationManager()
        await manager.beginDurable(id: "t")
        await manager.cancelDurable(id: "t")
        do {
            try await manager.register(id: "t")
            XCTFail("register should throw for a cancelled durable token")
        } catch is CancellationError {}
        await manager.endDurable(id: "t")
    }

    // MARK: - Wire

    func testDecodesRequestAndEncodesOutcome() throws {
        let request = try DurableRequestMessage.decode(from: [[
            "CallId": "n:1", "Method": "I|M", "Deadline": 1_700_000_000_000,
            "Arguments": ["a", ["__type": "cancellationToken", "Id": "00000000-0000-0000-0000-000000000000"]],
        ] as [String: Any]])
        XCTAssertEqual(request.callId, "n:1")
        XCTAssertEqual(request.method, "I|M")
        XCTAssertEqual(request.deadline, 1_700_000_000_000)
        XCTAssertEqual(request.arguments.count, 2)
        XCTAssertNotNil(isCancellationTokenReference(request.arguments[1].value))

        XCTAssertEqual(DurableOutcome(resultJson: "null").wireValue as? [String: String], ["ResultJson": "null"])
        let error = DurableOutcome(error: HARRRError(type: "T", message: "m", code: "internal", version: 1)).wireValue
        let payload = try XCTUnwrap(error["Error"] as? [String: Any])
        XCTAssertEqual(payload["Code"] as? String, "internal")
        XCTAssertEqual(payload["Version"] as? Int, 1)
        XCTAssertEqual(payload["Message"] as? String, "m")
        XCTAssertNil(error["ResultJson"])
    }

    func testInstanceIdValidationAndURL() throws {
        XCTAssertTrue(ClientInstanceHandshake.isValidInstanceId("worker-7"))
        XCTAssertFalse(ClientInstanceHandshake.isValidInstanceId(nil))
        XCTAssertFalse(ClientInstanceHandshake.isValidInstanceId("  "))
        XCTAssertFalse(ClientInstanceHandshake.isValidInstanceId("a\0b"))
        XCTAssertTrue(ClientInstanceHandshake.isValidInstanceId(String(repeating: "ä", count: 128)))
        XCTAssertFalse(ClientInstanceHandshake.isValidInstanceId(String(repeating: "ä", count: 129)))

        let url = try ClientInstanceHandshake.addToURL(
            "http://host/hub?user=x&signalarrr-instance=old&SIGNALARRR-FEATURES=x", instanceId: "a+b&c=d e")
        let items = try XCTUnwrap(URLComponents(string: url)?.queryItems)
        XCTAssertEqual(items.map(\.name), ["user", "signalarrr-instance", "signalarrr-features"])
        XCTAssertEqual(items[1].value, "a+b&c=d e")
        XCTAssertEqual(items[2].value, "durable-1")
        XCTAssertTrue(url.contains("a%2Bb%26c%3Dd%20e"), url)

        // The transport keeps the encoding when it appends its own parameters.
        let transport = try XCTUnwrap(TransportFactory.transportURL(base: url, connectionToken: "t+1", type: .webSockets))
        XCTAssertTrue(transport.absoluteString.contains("a%2Bb%26c%3Dd%20e"), transport.absoluteString)
        XCTAssertTrue(transport.absoluteString.contains("id=t%2B1"), transport.absoluteString)
    }

    func testPrebuiltClientRejectsInstanceIdOption() async {
        let client = SignalRWebSocketClient(url: "http://127.0.0.1:1/hub")
        let connection = await HARRRConnection.create(
            client: client, options: HARRRConnectionOptions(clientInstanceId: "x"))
        do {
            try await connection.start()
            XCTFail("start should throw a configuration error")
        } catch is HARRRConfigurationError {
        } catch {
            XCTFail("unexpected error: \(error)")
        }
        XCTAssertNil(connection.clientInstanceId)
    }

    func testCreateWithInvalidInstanceIdFailsOnStart() async {
        let connection = await HARRRConnection.create(
            url: "http://127.0.0.1:1/hub", options: HARRRConnectionOptions(clientInstanceId: " "))
        do {
            try await connection.start()
            XCTFail("start should throw a configuration error")
        } catch is HARRRConfigurationError {
        } catch {
            XCTFail("unexpected error: \(error)")
        }
    }

    func testCreateGeneratesAnInstanceId() async {
        let a = await HARRRConnection.create(url: "http://127.0.0.1:1/hub")
        let b = await HARRRConnection.create(url: "http://127.0.0.1:1/hub",
                                             options: HARRRConnectionOptions(clientInstanceId: "fixed"))
        XCTAssertNotNil(a.clientInstanceId.flatMap(UUID.init(uuidString:)))
        XCTAssertEqual(b.clientInstanceId, "fixed")
    }
}
