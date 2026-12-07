package dev.cocoar.signalarrr

import dev.cocoar.signalarrr.serialization.JsonValues
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CompletableJob
import kotlinx.coroutines.CoroutineName
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.async
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.serialization.SerialName
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonNull
import okhttp3.HttpUrl.Companion.toHttpUrlOrNull
import java.util.WeakHashMap
import java.util.concurrent.ConcurrentHashMap
import kotlin.coroutines.AbstractCoroutineContextElement
import kotlin.coroutines.CoroutineContext

/**
 * The handshake that identifies a client across reconnects. Mirrors
 * `Cocoar.SignalARRR.Common.Constants.ClientInstanceHandshake` on the server.
 */
public object ClientInstanceHandshake {
    public const val INSTANCE_PARAMETER: String = "signalarrr-instance"
    public const val FEATURES_PARAMETER: String = "signalarrr-features"
    public const val DURABLE_CALLS_FEATURE: String = "durable-1"

    /** The maximum UTF-8 length of an instance identifier the server accepts. */
    public const val MAX_INSTANCE_ID_BYTES: Int = 256

    public fun isValidInstanceId(instanceId: String?): Boolean =
        instanceId != null &&
            instanceId.isNotBlank() &&
            instanceId.indexOf('\u0000') < 0 &&
            instanceId.toByteArray(Charsets.UTF_8).size <= MAX_INSTANCE_ID_BYTES

    /**
     * [url] with `signalarrr-instance=<instanceId>&signalarrr-features=durable-1`. Earlier values of
     * the two parameters are replaced; every other query parameter stays.
     */
    public fun addToUrl(url: String, instanceId: String): String {
        require(isValidInstanceId(instanceId)) {
            "A client instance identifier must be nonempty and fit in $MAX_INSTANCE_ID_BYTES UTF-8 bytes."
        }
        val parsed = url.toHttpUrlOrNull() ?: throw IllegalArgumentException("Invalid hub URL: $url")
        val builder = parsed.newBuilder()
        parsed.queryParameterNames
            .filter { it.equals(INSTANCE_PARAMETER, ignoreCase = true) || it.equals(FEATURES_PARAMETER, ignoreCase = true) }
            .forEach { builder.removeAllQueryParameters(it) }
        return builder
            .addQueryParameter(INSTANCE_PARAMETER, instanceId)
            .addQueryParameter(FEATURES_PARAMETER, DURABLE_CALLS_FEATURE)
            .build()
            .toString()
    }
}

/** A server-to-client call the server delivers again after a reconnect (`InvokeDurableRequest`). */
@Serializable
public data class DurableRequestMessage(
    @SerialName("CallId") val callId: String,
    @SerialName("Method") val method: String,
    @SerialName("Arguments") val arguments: List<JsonElement> = emptyList(),
    /** The absolute deadline in Unix milliseconds. */
    @SerialName("Deadline") val deadline: Long,
)

/** The outcome of a durable call: the result as JSON text (`"null"` for none), or the error in its place. */
@Serializable
public data class DurableOutcome(
    @SerialName("ResultJson") val resultJson: String? = null,
    @SerialName("Error") val error: HARRRError? = null,
)

/** A call the store knows. It is running while [outcome] is `null`. */
public data class DurableCallState(val outcome: DurableOutcome? = null)

/** A completed call whose outcome still waits for the server's acknowledgement. */
public data class CompletedDurableCall(val callId: String, val outcome: DurableOutcome)

/**
 * Client-side state of durable calls. A completed outcome stays here until the server
 * acknowledged it. The default, [InMemoryDurableCallStore], lives as long as the process; an app
 * that wants a call to survive a restart implements this persistently and sets a fixed
 * [HARRRConnectionOptions.clientInstanceId].
 */
public interface DurableCallStore {
    public suspend fun get(callId: String): DurableCallState?
    public suspend fun markRunning(callId: String)
    public suspend fun markCompleted(callId: String, outcome: DurableOutcome)
    public suspend fun remove(callId: String)
    public suspend fun getCompleted(): List<CompletedDurableCall>
}

/** The in-process [DurableCallStore]. */
public class InMemoryDurableCallStore : DurableCallStore {
    private val calls = ConcurrentHashMap<String, DurableCallState>()

    override suspend fun get(callId: String): DurableCallState? = calls[callId]

    override suspend fun markRunning(callId: String) {
        calls.putIfAbsent(callId, DurableCallState())
    }

    override suspend fun markCompleted(callId: String, outcome: DurableOutcome) {
        calls[callId] = DurableCallState(outcome)
    }

    override suspend fun remove(callId: String) {
        calls.remove(callId)
    }

    override suspend fun getCompleted(): List<CompletedDurableCall> =
        calls.mapNotNull { (id, state) -> state.outcome?.let { CompletedDurableCall(id, it) } }
}

/**
 * The coroutine context of a durable handler. A handler reads its call id with
 * `DurableCallContext.current()` to make its own work repeatable.
 */
public class DurableCallContext(public val callId: String) : AbstractCoroutineContextElement(DurableCallContext) {
    public companion object Key : CoroutineContext.Key<DurableCallContext> {
        /** The id of the durable call the current coroutine handles, or `null` outside one. */
        public suspend fun current(): String? = currentCoroutineContext()[DurableCallContext]?.callId
    }

    override fun toString(): String = "DurableCallContext($callId)"
}

/**
 * The receive path of durable calls: runs each call at most once per store, keeps its outcome
 * until the server acknowledges it, and ends it on `CancelDurableCall`, at its deadline, or when
 * the connection is closed. A dropped connection does not end it.
 *
 * The bookkeeping is shared by every receiver that uses the same store, so two connections of one
 * store neither run a call twice nor report one the other has finished.
 */
internal class DurableCallReceiver(
    private val store: DurableCallStore,
    private val json: Json,
    /** Runs the handler. [job] ends with the call: cancellation, deadline, or connection close. */
    private val invoke: suspend (request: DurableRequestMessage, job: Job) -> Any?,
    /** Sends `CompleteDurableCall`; returning normally is the acknowledgement. */
    private val sendCompletion: suspend (callId: String, outcome: DurableOutcome) -> Unit,
    private val logFailure: (Throwable) -> Unit,
    private val clock: () -> Long = System::currentTimeMillis,
) {
    private val state: StoreState = synchronized(storeStates) { storeStates.getOrPut(store) { StoreState() } }

    /** Parent of every running call of this receiver; cancelled by [dispose]. */
    private val lifetime = SupervisorJob()
    val isClosed: Boolean get() = lifetime.isCancelled

    /** Runs the bookkeeping. Not cancelled by [dispose], so a cancelled call still clears its state. */
    private val work = CoroutineScope(SupervisorJob() + Dispatchers.IO + CoroutineName("DurableCalls"))

    // The receive loop must not wait: a call may take hours, and its report is a hub invoke of its own.
    fun receive(request: DurableRequestMessage) {
        work.launch { observe { run(request) } }
    }

    fun cancel(callId: String) {
        work.launch { observe { cancelCall(callId) } }
    }

    /** Reports every completed outcome again; after every (re)connect. */
    suspend fun reconcile() = observe {
        for (completed in store.getCompleted()) report(completed.callId, completed.outcome)
    }

    fun dispose() {
        lifetime.cancel(CancellationException("The connection was closed"))
    }

    private suspend fun run(request: DurableRequestMessage) {
        val callId = request.callId
        var newCall: RunningCall? = null
        var otherCall: RunningCall? = null
        var outcome: DurableOutcome? = null

        state.gate.withLock {
            val now = clock()
            state.prune(now)
            if (lifetime.isCancelled || request.deadline <= now || state.terminal.containsKey(callId)) return
            state.deadlines[callId] = request.deadline
            val known = store.get(callId)
            when {
                known == null -> {
                    store.markRunning(callId)
                    newCall = RunningCall(this, SupervisorJob(lifetime)).also { state.running[callId] = it }
                }
                known.outcome != null -> outcome = known.outcome
                else -> state.running[callId]?.takeIf { it.receiver !== this }?.let { otherCall = it }
            }
        }

        newCall?.let { outcome = execute(request, it) }
        otherCall?.let { outcome = it.outcome.await() }
        outcome?.let { report(callId, it) }
    }

    private suspend fun execute(request: DurableRequestMessage, running: RunningCall): DurableOutcome? {
        val job = running.job
        val deadline = work.launch {
            delay((request.deadline - clock()).coerceAtLeast(0))
            job.cancel(CancellationException("The durable call ${request.callId} reached its deadline"))
        }
        var outcome: DurableOutcome? = null
        try {
            val result = work.async(job + DurableCallContext(request.callId)) { invoke(request, job) }.await()
            outcome = DurableOutcome(resultJson = resultJson(result))
        } catch (e: Throwable) {
            // A cancelled call reports nothing: the server has given up on it.
            if (!job.isCancelled) outcome = DurableOutcome(error = handlerError(e))
        } finally {
            deadline.cancel()
        }

        state.gate.withLock {
            try {
                state.running.remove(request.callId)
                when {
                    state.terminal.containsKey(request.callId) || request.deadline <= clock() -> {
                        outcome = null
                        store.remove(request.callId)
                    }
                    // Closing a wrapper does not cancel the pending server call. Retain the
                    // running claim so reusing this store cannot repeat the handler's effects.
                    job.isCancelled -> outcome = null
                    else -> outcome?.let { store.markCompleted(request.callId, it) }
                }
            } finally {
                job.complete()
                running.outcome.complete(outcome)
            }
        }
        return outcome
    }

    private suspend fun cancelCall(callId: String) {
        val job = state.gate.withLock {
            val now = clock()
            state.prune(now)
            state.terminal[callId] = state.retention(callId, now)
            store.remove(callId)
            state.running[callId]?.job
        }
        // Outside the gate: the handler's cancellation handlers may run arbitrary code.
        job?.cancel(ServerCancelledException(callId))
    }

    private suspend fun report(callId: String, outcome: DurableOutcome) {
        state.gate.withLock {
            if (state.terminal.containsKey(callId) || lifetime.isCancelled) return
        }
        try {
            sendCompletion(callId, outcome)
        } catch (e: CancellationException) {
            throw e
        } catch (e: Throwable) {
            // Stays in the store; the next reconcile reports it again.
            logFailure(e)
            return
        }
        state.gate.withLock {
            store.remove(callId)
            val now = clock()
            state.prune(now)
            // Remembered past the acknowledgement, so a delayed delivery does not run it again.
            state.terminal[callId] = state.retention(callId, now)
            state.deadlines.remove(callId)
        }
    }

    private fun resultJson(result: Any?): String {
        val element = if (result == null || result == Unit) JsonNull else JsonValues.encode(result, json)
        return json.encodeToString(JsonElement.serializer(), element)
    }

    private suspend fun observe(action: suspend () -> Unit) {
        try {
            action()
        } catch (e: CancellationException) {
            throw e
        } catch (e: Throwable) {
            logFailure(e)
        }
    }

    private class RunningCall(val receiver: DurableCallReceiver, val job: CompletableJob) {
        val outcome = CompletableDeferred<DurableOutcome?>()
    }

    private class StoreState {
        val gate = Mutex()
        val running = HashMap<String, RunningCall>()
        val deadlines = HashMap<String, Long>()
        val terminal = HashMap<String, Long>()
        private var nextPrune = 0L

        /** How long an ended call is remembered: until its deadline, or an hour when unknown. */
        fun retention(callId: String, now: Long): Long =
            deadlines[callId]?.let { maxOf(it, now) } ?: (now + UNKNOWN_DEADLINE_RETENTION_MS)

        fun prune(now: Long) {
            if (now < nextPrune) return
            nextPrune = now + 1_000
            terminal.values.removeAll { it <= now }
            deadlines.values.removeAll { it <= now }
        }
    }

    internal companion object {
        private const val UNKNOWN_DEADLINE_RETENTION_MS = 60 * 60 * 1000L
        private val storeStates: MutableMap<DurableCallStore, StoreState> = WeakHashMap()

        /** The wire form of [outcome]: exactly one of `ResultJson` and `Error`. */
        private val wireJson = Json { explicitNulls = false; encodeDefaults = true; ignoreUnknownKeys = true }

        fun encodeOutcome(outcome: DurableOutcome): JsonElement =
            wireJson.encodeToJsonElement(DurableOutcome.serializer(), outcome)

        fun handlerError(e: Throwable): HARRRError = when (e) {
            is HARRRException -> e.error
            is HubInvocationException -> HARRRError.parse(e)
            is CancellationException -> HARRRError(1, HARRRErrorCodes.CANCELLED, e::class.java.simpleName, e.message ?: "The operation was cancelled")
            is DurableMethodNotFoundException -> HARRRError(1, HARRRErrorCodes.METHOD_NOT_FOUND, e::class.java.simpleName, e.message ?: "")
            else -> HARRRError(1, HARRRErrorCodes.INTERNAL, e::class.java.simpleName, e.message ?: e.toString())
        }
    }
}

/** A durable call named a method this connection has no handler for. */
internal class DurableMethodNotFoundException(method: String) :
    SignalRException("No server-method handler registered for '$method'.")
