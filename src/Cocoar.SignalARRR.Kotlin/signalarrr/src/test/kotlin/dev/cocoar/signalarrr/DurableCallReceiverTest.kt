package dev.cocoar.signalarrr

import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.awaitCancellation
import kotlinx.coroutines.delay
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import okhttp3.HttpUrl.Companion.toHttpUrl
import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Assertions.assertFalse
import org.junit.jupiter.api.Assertions.assertNotNull
import org.junit.jupiter.api.Assertions.assertNull
import org.junit.jupiter.api.Assertions.assertThrows
import org.junit.jupiter.api.Assertions.assertTrue
import org.junit.jupiter.api.Test
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.atomic.AtomicInteger

class DurableCallReceiverTest {

    private class Harness(
        val store: DurableCallStore = InMemoryDurableCallStore(),
        val handler: suspend (DurableRequestMessage, kotlinx.coroutines.Job) -> Any? = { r, _ -> r.arguments.firstOrNull()?.let { (it as JsonPrimitive).content } },
    ) {
        val runs = AtomicInteger()
        val reports = CopyOnWriteArrayList<Pair<String, DurableOutcome>>()
        var failReports = false
        val reported = CompletableDeferred<Unit>()
        val receiver = DurableCallReceiver(
            store = store,
            json = dev.cocoar.signalarrr.serialization.JsonValues.defaultJson,
            invoke = { request, job -> runs.incrementAndGet(); handler(request, job) },
            sendCompletion = { id, outcome ->
                if (failReports) throw DisconnectedException()
                reports.add(id to outcome)
                reported.complete(Unit)
            },
            logFailure = {},
        )
    }

    private fun request(id: String = "node:1", deadlineMs: Long = 60_000, vararg args: String) =
        DurableRequestMessage(id, "TestShared.IDurableTestClient|Run", args.map { JsonPrimitive(it) }, System.currentTimeMillis() + deadlineMs)

    private suspend fun eventually(condition: suspend () -> Boolean) {
        withTimeout(5_000) { while (!condition()) delay(10) }
    }

    @Test
    fun `runs once, reports the result and removes it after the acknowledgement`() = runBlocking {
        val h = Harness()
        h.receiver.receive(request(args = arrayOf("value")))
        withTimeout(5_000) { h.reported.await() }
        assertEquals("\"value\"", h.reports.single().second.resultJson)
        eventually { h.store.getCompleted().isEmpty() && h.store.get("node:1") == null }
        assertEquals(1, h.runs.get())
    }

    @Test
    fun `duplicate deliveries while running and after the acknowledgement do not run again`() = runBlocking {
        val release = CompletableDeferred<Unit>()
        val h = Harness(handler = { _, _ -> release.await(); "done" })
        val r = request()
        h.receiver.receive(r)
        eventually { h.runs.get() == 1 }
        h.receiver.receive(r)
        release.complete(Unit)
        withTimeout(5_000) { h.reported.await() }
        eventually { h.store.get(r.callId) == null }

        h.receiver.receive(r) // a delayed duplicate, after the acknowledgement
        delay(200)
        assertEquals(1, h.runs.get())
        assertEquals(1, h.reports.size)
    }

    @Test
    fun `a completed outcome waits in the store and is reported by reconcile even past its deadline`() = runBlocking {
        val h = Harness()
        h.failReports = true
        h.receiver.receive(request(deadlineMs = 150, args = arrayOf("late")))
        eventually { h.store.getCompleted().isNotEmpty() }
        delay(300)

        h.failReports = false
        h.receiver.reconcile()
        assertEquals("\"late\"", h.reports.single().second.resultJson)
        assertTrue(h.store.getCompleted().isEmpty())
        assertEquals(1, h.runs.get())
    }

    @Test
    fun `cancel ends the running handler and reports nothing`() = runBlocking {
        val cancelled = CompletableDeferred<Throwable>()
        val h = Harness(handler = { _, _ ->
            try { awaitCancellation() } catch (e: Throwable) { cancelled.complete(e); throw e }
        })
        h.receiver.receive(request())
        eventually { h.runs.get() == 1 }
        h.receiver.cancel("node:1")
        assertTrue(withTimeout(5_000) { cancelled.await() } is ServerCancelledException)
        eventually { h.store.get("node:1") == null }
        h.receiver.receive(request()) // redelivered after the cancel: not run again
        delay(200)
        assertEquals(1, h.runs.get())
        assertTrue(h.reports.isEmpty())
    }

    @Test
    fun `the deadline ends the handler and the token reports it`() = runBlocking {
        val tokenCancelled = CompletableDeferred<Boolean>()
        val h = Harness(handler = { _, job ->
            val token = ServerCancellationToken("00000000-0000-0000-0000-000000000000", job)
            try { awaitCancellation() } finally { tokenCancelled.complete(token.isCancelled) }
        })
        h.receiver.receive(request(deadlineMs = 200))
        assertTrue(withTimeout(5_000) { tokenCancelled.await() })
        eventually { h.store.get("node:1") == null }
        assertTrue(h.reports.isEmpty())
    }

    @Test
    fun `an expired delivery is not run`() = runBlocking {
        val h = Harness()
        h.receiver.receive(request(deadlineMs = -1))
        delay(200)
        assertEquals(0, h.runs.get())
    }

    @Test
    fun `a handler error is the outcome`() = runBlocking {
        val h = Harness(handler = { _, _ -> throw IllegalStateException("cannot echo") })
        h.receiver.receive(request())
        withTimeout(5_000) { h.reported.await() }
        val outcome = h.reports.single().second
        assertNull(outcome.resultJson)
        assertEquals(HARRRErrorCodes.INTERNAL, outcome.error?.code)
        assertEquals("cannot echo", outcome.error?.message)

        val wire = DurableCallReceiver.encodeOutcome(outcome) as JsonObject
        assertEquals(setOf("Error"), wire.keys)
        assertEquals("internal", (wire["Error"] as JsonObject)["Code"].let { (it as JsonPrimitive).content })
    }

    @Test
    fun `a null result travels as the JSON text null`() = runBlocking {
        val h = Harness(handler = { _, _ -> Unit })
        h.receiver.receive(request())
        withTimeout(5_000) { h.reported.await() }
        val wire = DurableCallReceiver.encodeOutcome(h.reports.single().second) as JsonObject
        assertEquals(JsonPrimitive("null"), wire["ResultJson"])
        assertFalse(wire.containsKey("Error"))
    }

    @Test
    fun `the call context carries the call id`() = runBlocking {
        val seen = CompletableDeferred<String?>()
        val h = Harness(handler = { _, _ -> seen.complete(DurableCallContext.current()); null })
        h.receiver.receive(request(id = "node:ctx"))
        assertEquals("node:ctx", withTimeout(5_000) { seen.await() })
    }

    @Test
    fun `two receivers of one store run a call once`() = runBlocking {
        val store = InMemoryDurableCallStore()
        val release = CompletableDeferred<Unit>()
        val first = Harness(store) { _, _ -> release.await(); "one" }
        val second = Harness(store) { _, _ -> "two" }
        val r = request()
        first.receiver.receive(r)
        eventually { first.runs.get() == 1 }
        second.receiver.receive(r)
        delay(100)
        release.complete(Unit)
        eventually { first.reports.size + second.reports.size >= 1 }
        assertEquals(1, first.runs.get())
        assertEquals(0, second.runs.get())
        assertTrue((first.reports + second.reports).all { it.second.resultJson == "\"one\"" })
    }

    @Test
    fun `dispose ends the handler but a new receiver with the same store cannot rerun it`() = runBlocking {
        val store = InMemoryDurableCallStore()
        val cancelled = CompletableDeferred<Unit>()
        val first = Harness(store) { _, _ -> try { awaitCancellation() } finally { cancelled.complete(Unit) } }
        val delivery = request()
        first.receiver.receive(delivery)
        eventually { first.runs.get() == 1 }
        first.receiver.dispose()
        withTimeout(5_000) { cancelled.await() }
        delay(100)

        assertNotNull(store.get(delivery.callId))
        val replacement = Harness(store) { _, _ -> "must not run" }
        replacement.receiver.receive(delivery)
        delay(100)
        assertEquals(0, replacement.runs.get())
        assertTrue(first.reports.isEmpty())
        assertTrue(replacement.reports.isEmpty())

        replacement.receiver.cancel(delivery.callId)
        eventually { store.get(delivery.callId) == null }
    }

    @Test
    fun `a closed connection cannot start again`() = runBlocking {
        val connection = HARRRConnection.create("http://localhost/hub")
        connection.close()
        val failure = runCatching { connection.start() }.exceptionOrNull()
        assertTrue(failure is IllegalStateException)
        assertEquals("The HARRRConnection has been closed.", failure?.message)
    }

    @Test
    fun `instance handshake keeps other query parameters and replaces its own`() {
        val url = ClientInstanceHandshake.addToUrl("http://host/hub?a=1&SignalARRR-Instance=old&signalarrr-features=x", "worker 7").toHttpUrl()
        assertEquals("1", url.queryParameter("a"))
        assertEquals(listOf("worker 7"), url.queryParameterValues("signalarrr-instance"))
        assertEquals(listOf("durable-1"), url.queryParameterValues("signalarrr-features"))
        assertNull(url.queryParameter("SignalARRR-Instance"))
    }

    @Test
    fun `instance ids must be nonblank and fit in 256 UTF-8 bytes`() {
        assertTrue(ClientInstanceHandshake.isValidInstanceId("a".repeat(256)))
        assertFalse(ClientInstanceHandshake.isValidInstanceId("a".repeat(257)))
        assertFalse(ClientInstanceHandshake.isValidInstanceId("ä".repeat(129)))
        assertFalse(ClientInstanceHandshake.isValidInstanceId(" "))
        assertThrows(IllegalArgumentException::class.java) {
            HARRRConnection.create("http://localhost/hub") { clientInstanceId = "" }
        }
        val connection = HARRRConnection.create("http://localhost/hub") { clientInstanceId = "worker-7" }
        assertEquals("worker-7", connection.clientInstanceId)
        assertTrue(HARRRConnection.create("http://localhost/hub").clientInstanceId!!.isNotBlank())
    }
}
