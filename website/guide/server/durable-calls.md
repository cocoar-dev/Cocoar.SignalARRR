---
description: "Mark server-to-client contract methods durable, address a stable client instance, and configure retries, deadlines, cancellation, and client stores"
---

# Durable calls

Use `[Durable]` on a server-to-client contract method when the server must keep waiting through a lost connection. Address the client by its instance ID. A reconnect can give the client a new connection ID or move it to a different Redis or Postgres backplane node.

```csharp
using Cocoar.SignalARRR.Contracts;

[SignalARRRContract]
public interface IAgentHost {
    [Durable]
    Task<string> RunTurn(string prompt, CancellationToken cancellationToken);

    Task<string> GetStatus();
}
```

```csharp
var instance = clients.GetInstance("factory-worker-7");
if (instance is null) {
    // When the app also supports old clients, obtain their connection ID from its session records.
    throw new InvalidOperationException("The worker has never registered an instance ID.");
}

var agent = instance.GetTypedMethods<IAgentHost>();
var result = await agent.RunTurn(prompt, cancellationToken);
```

`GetInstance` still returns a handle while a known client is offline. `FindInstanceAsync<THub>(id, cancellationToken)` finds its current connection in a specific hub across the cluster. Unmarked methods on an instance proxy use its current connection and have the usual connection-bound behavior.

Use `Task` when the caller must await completion without retrieving a value, or `Task<T>` for a result. The generator reports `SIGNALARRR005` for unsupported signatures, including streams, synchronous returns and `void`. The client registers its handler under the same wire name as an ordinary server call.

## Instance identity

Each client connection object generates an instance ID once and keeps it through reconnects. Supply a fixed ID to reuse it after recreating the client or restarting its process. Use a distinct ID for each worker. The server accepts one nonblank ID of at most 256 UTF-8 bytes.

The first successful claim binds the ID to the authenticated transport principal's name, or to the anonymous identity when the connection has no transport credentials. The latest connection for that identity becomes current. Use transport authentication for identities that must be private to an account. Message credentials arrive after the handshake. Anonymous clients share the same identity and should use unpredictable instance IDs.

`WithMaxTrackedClientInstances` caps retained IDs separately for authenticated and anonymous clients. The default is 100,000 per pool for the server registry or the shared backplane. Existing IDs keep their owners at the limit. Connections whose new ID cannot be admitted can still use the ordinary connection-bound API.

## Depending on your client

### .NET and .NET Framework

```csharp
var connection = HARRRConnection.Create(
    builder => builder.WithUrl(url).WithAutomaticReconnect(),
    options => options.WithClientInstanceId("factory-worker-7"));
connection.RegisterInterface<IAgentHost>(handler);
await connection.StartAsync();
```

Use `WithDurableCallStore(store)` with an implementation of `IDurableCallStore`.
`DurableCallContext.Current` contains the call ID inside a durable handler.
For an already built SignalR `HubConnection`, supply its URL with
`ClientInstanceHandshake.AddToUrl(url, id)` before building it.

### TypeScript

```ts
const connection = HARRRConnection.create(
  url,
  { clientInstanceId: 'factory-worker-7' },
  builder => builder.withAutomaticReconnect(),
);
connection.onServerMethod('MyApp.IAgentHost|RunTurn', (prompt, signal) =>
  runTurn(prompt, signal),
);
await connection.start();
```

Use the `durableCallStore` option for a custom `DurableCallStore`. Read the call ID with
`getDurableCallContext(signal)?.callId` when the handler receives a cancellation signal.
Omit the argument for the synchronous entry to a handler without a cancellation parameter.
A transport `stop()` preserves durable work. Use `close()` to end the wrapper.

### Kotlin

```kotlin
val connection = HARRRConnection.create(url) {
    clientInstanceId = "factory-worker-7"
}
```

Keep your normal `onServerMethod` handler registration. Use the `durableCallStore` option
with a custom `DurableCallStore` and read the ID with `DurableCallContext.current()` inside a
suspending handler. A transport `stop()` preserves durable work. Use `close()` to end the wrapper.

### Swift

```swift
let connection = await HARRRConnection.create(
    url: url,
    options: HARRRConnectionOptions(clientInstanceId: "factory-worker-7")
)
```

Register the handler with `onServerMethod` or your existing interface handler. Use the
`durableCallStore` option for a custom `DurableCallStore`. Read the ID with
`DurableCallContext.current` from the handler's task. A transport `stop()` preserves durable work.
Use `close()` to end the wrapper.


## What survives

| Event | Behavior |
| --- | --- |
| SignalR resumes a Stateful Reconnect | The same connection resumes and SignalR's buffering applies. |
| The client reconnects with a new connection or on another node | The server sends the pending call again. The client keeps a running handler or reports its saved outcome. The waiting server task completes once. |
| The client process restarts | The default in-memory store starts empty. A call may run again. A persistent store and a fixed instance ID let the app retain call IDs and completed outcomes across restarts. |
| The owner server process restarts, leaves the cluster, or loses its heartbeat lease | Its waiting server task is lost or fails with `no_client_responded`. Other nodes acknowledge and discard late results once the backplane no longer considers the owner live. A transient backplane disruption within a valid lease can recover on the same connection. |
| The client handler throws | The error becomes a stored outcome and reaches the caller as a structured `HARRRError`. |
| The caller cancels or the deadline expires | The waiting task fails with `cancelled` or `timeout`. The client receives cancellation when reachable, and its handler has a token tied to the call deadline. |

The default `DurableCallTimeout` is one hour. Set `WithDurableCallTimeout` for the server and give an individual invocation an earlier deadline with its cancellation token. `WithMaxDurableCallsPerInstance` defaults to 1,000 retained calls. The service reports `durable_limit_reached` when admitting another would exceed that limit.

## Client storage

The default store keeps entries in the client process. A store records a call as running before execution and stores its serialized outcome before reporting it. Acknowledgement from `CompleteDurableCall` lets the client remove a completed outcome. Supply the store through the connection options and keep it paired with the same instance ID.

For effects that need to survive a crash between the handler's work and the store write, use the call ID as an idempotency key and update your application state atomically with the effect. With the same store, a running claim prevents a replacement wrapper from executing that call
again. A claim restored without an active handler or an outcome stays unresolved until the
application recovers it or the server deadline expires. SignalARRR keeps the waiting server task
in memory. Recovery after the server process exits requires application-owned persistence and scheduling.

## Mixed versions

Deploy the server before updating the clients. An older client has no instance ID and still receives the usual connection-bound call through `GetClientById(connectionId)`. An instance connection that advertises no durable capability also uses the connection-bound path. A new client can use the normal API against an older server. On a cluster, enable durable calls after all nodes have been updated.

`CompleteDurableCall` is reserved as a SignalR hub method name. [Contract wire names](./contracts-wire-names) still determine which handler receives the request.
