package dev.cocoar.signalarrr.integration

import dev.cocoar.signalarrr.CompletedDurableCall
import dev.cocoar.signalarrr.ConsoleLogger
import dev.cocoar.signalarrr.DurableCallContext
import dev.cocoar.signalarrr.DurableCallState
import dev.cocoar.signalarrr.DurableCallStore
import dev.cocoar.signalarrr.DurableOutcome
import dev.cocoar.signalarrr.HARRRConnection
import dev.cocoar.signalarrr.InMemoryDurableCallStore
import dev.cocoar.signalarrr.LogLevel
import dev.cocoar.signalarrr.ReconnectPolicy
import dev.cocoar.signalarrr.TransportType
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.async
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.jupiter.api.AfterEach
import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Assertions.assertFalse
import org.junit.jupiter.api.Assertions.assertNotEquals
import org.junit.jupiter.api.Assertions.assertTrue
import org.junit.jupiter.api.Assumptions.assumeTrue
import org.junit.jupiter.api.BeforeEach
import org.junit.jupiter.api.Test
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import okhttp3.HttpUrl.Companion.toHttpUrl
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import java.util.UUID
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger

/** Durable server-to-client calls against `/signalr/reconnecthub`, dropped with `/__test/drop-instance`. */
class DurableCallTests {

    private val contract = "TestShared.IDurableTestClient"
    private val instanceId = UUID.randomUUID().toString()
    private val connections = mutableListOf<HARRRConnection>()

    private class Handler {
        val calls = AtomicInteger()
        val entered = CompletableDeferred<Unit>()
        val release = CompletableDeferred<Unit>()
        val observedCancellation = CompletableDeferred<Unit>()
        val callId = CompletableDeferred<String?>()
    }

    private class RecordingStore : DurableCallStore {
        private val inner = InMemoryDurableCallStore()
        val acknowledged = CompletableDeferred<Unit>()
        override suspend fun get(callId: String): DurableCallState? = inner.get(callId)
        override suspend fun markRunning(callId: String) = inner.markRunning(callId)
        override suspend fun markCompleted(callId: String, outcome: DurableOutcome) = inner.markCompleted(callId, outcome)
        override suspend fun getCompleted(): List<CompletedDurableCall> = inner.getCompleted()
        override suspend fun remove(callId: String) {
            if (inner.get(callId)?.outcome != null) acknowledged.complete(Unit)
            inner.remove(callId)
        }
    }

    @BeforeEach
    fun requireServer() {
        assumeTrue(IntegrationTestBase.serverUrl != null, "SIGNALARRR_TEST_SERVER_URL not set — skipping integration tests")
    }

    @AfterEach
    fun closeConnections() = runBlocking { connections.forEach { runCatching { it.close() } } }

    private fun connect(
        handler: Handler,
        store: DurableCallStore? = null,
        query: String = "",
        policy: ReconnectPolicy = ReconnectPolicy(listOf(kotlin.time.Duration.ZERO, kotlin.time.Duration.parse("200ms"), kotlin.time.Duration.parse("500ms"))),
    ): HARRRConnection {
        val connection = HARRRConnection.create("${IntegrationTestBase.serverUrl}/signalr/reconnecthub$query") {
            logger = ConsoleLogger(LogLevel.WARNING)
            allowedTransports = listOf(TransportType.WEB_SOCKETS)
            reconnectPolicy = policy
            clientInstanceId = instanceId
            store?.let { durableCallStore = it }
        }
        connection.onServerMethod("$contract|Run") { args ->
            handler.calls.incrementAndGet()
            handler.callId.complete(DurableCallContext.current())
            handler.entered.complete(Unit)
            val token = args.cancellationToken(1)
            try {
                handler.release.await()
                args.value<String>(0)
            } catch (e: Throwable) {
                if (token?.isCancelled == true) handler.observedCancellation.complete(Unit)
                throw e
            }
        }
        connection.onServerMethod("$contract|Echo") { args -> args.value<String>(0) }
        connections.add(connection)
        return connection
    }

    /** A durable call waits up to the server's deadline (15 s), longer than OkHttp's default read timeout. */
    private val http = OkHttpClient.Builder().readTimeout(30, TimeUnit.SECONDS).build()

    private suspend fun post(path: String, vararg params: Pair<String, String>): Pair<Int, String> = withContext(Dispatchers.IO) {
        val url = "${IntegrationTestBase.serverUrl}$path".toHttpUrl().newBuilder().apply {
            params.forEach { (k, v) -> addQueryParameter(k, v) }
        }.build()
        http.newCall(Request.Builder().url(url).post(ByteArray(0).toRequestBody(null)).build()).execute().use { it.code to it.body.string() }
    }

    private suspend fun call(vararg extra: Pair<String, String>) =
        post("/__test/durable-call", "instanceId" to instanceId, "value" to "value", *extra)

    private suspend fun drop() {
        val (status, body) = post("/__test/drop-instance/$instanceId")
        assertEquals(204, status, body)
    }

    private fun test(block: suspend kotlinx.coroutines.CoroutineScope.() -> Unit) = runBlocking { withTimeout(40_000) { coroutineScope { block() } } }

    @Test
    fun `durable handler returns its result with the call id`() = test {
        val handler = Handler().apply { release.complete(Unit) }
        val connection = connect(handler)
        connection.start()
        assertTrue(connection.invoke<Boolean>("IsDurableInstance"))
        assertEquals(instanceId, connection.invoke<String?>("GetInstanceId"))

        val (status, body) = call()
        assertEquals(200, status, body)
        assertEquals("\"value\"", body)
        assertTrue(!handler.callId.await().isNullOrEmpty())
    }

    @Test
    fun `a dropped connection comes back and the running call reports once`() = test {
        val handler = Handler()
        val store = RecordingStore()
        val connection = connect(handler, store)
        val back = CompletableDeferred<String>()
        connection.onReconnected { back.complete("reconnected") }
        connection.onClosed { back.complete("closed") }
        connection.start()
        assertTrue(connection.invoke<Boolean>("IsDurableInstance"))
        val originalId = connection.connectionId

        val serverCall = async { call() }
        handler.entered.await()
        drop()
        // The server's abort may close without allowing a reconnect: then the same wrapper starts again.
        if (back.await() == "closed") connection.start()
        assertNotEquals(originalId, connection.connectionId)
        assertTrue(connection.invoke<Boolean>("IsDurableInstance"))
        delay(300) // the server delivers the call again; it must not start a second run
        assertFalse(serverCall.isCompleted)
        assertFalse(handler.observedCancellation.isCompleted)

        handler.release.complete(Unit)
        val (status, body) = serverCall.await()
        assertEquals(200, status, body)
        assertEquals("\"value\"", body)
        store.acknowledged.await()
        assertTrue(store.getCompleted().isEmpty())
        assertEquals(1, handler.calls.get())
    }

    @Test
    fun `an outcome whose acknowledgement was lost is reported again after a restart`() = test {
        val handler = Handler()
        val store = RecordingStore()
        val connection = connect(handler, store, query = "?holdDurableAck=1", policy = ReconnectPolicy.Disabled)
        val closed = CompletableDeferred<Unit>()
        connection.onClosed { closed.complete(Unit) }
        connection.start()
        assertTrue(connection.invoke<Boolean>("IsDurableInstance"))

        val serverCall = async { call() }
        handler.entered.await()
        handler.release.complete(Unit)
        val (status, body) = serverCall.await()
        assertEquals(200, status, body)
        assertEquals(1, store.getCompleted().size)
        assertFalse(store.acknowledged.isCompleted)

        drop()
        closed.await()
        connection.start() // the same wrapper again, without stop()
        store.acknowledged.await()
        assertTrue(store.getCompleted().isEmpty())
        assertEquals(1, handler.calls.get())
    }

    @Test
    fun `the caller's cancellation ends the handler`() = test {
        val handler = Handler()
        val connection = connect(handler)
        connection.start()
        assertTrue(connection.invoke<Boolean>("IsDurableInstance"))

        val (status, body) = call("cancelAfterMs" to "800")
        assertEquals(422, status, body)
        assertTrue(body.contains("cancelled"), body)
        handler.observedCancellation.await()
        assertEquals(1, handler.calls.get())

        // The cancellation freed the instance's only pending-call slot.
        repeat(20) {
            val (next, nextBody) = call("method" to "echo")
            if (next == 200) {
                assertEquals("\"value\"", nextBody)
                return@test
            }
            delay(50)
        }
        throw AssertionError("The server kept the cancelled call in the instance's pending-call limit.")
    }

    @Test
    fun `the deadline ends the handler`() = test {
        val handler = Handler()
        val connection = connect(handler)
        connection.start()
        assertTrue(connection.invoke<Boolean>("IsDurableInstance"))

        val (status, body) = call()
        assertEquals(422, status, body)
        assertTrue(body.contains("timeout"), body)
        handler.observedCancellation.await()
        assertEquals(1, handler.calls.get())
    }

    @Test
    fun `a handler error is reported as a HARRRError`() = test {
        val handler = Handler()
        val connection = connect(handler)
        connection.onServerMethod("$contract|Echo") { throw IllegalStateException("cannot echo") }
        connection.start()
        assertTrue(connection.invoke<Boolean>("IsDurableInstance"))

        val (status, body) = call("method" to "echo")
        assertEquals(422, status, body)
        assertTrue(body.contains("internal") && body.contains("cannot echo"), body)
    }
}
