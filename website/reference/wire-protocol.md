---
description: The SignalR hub methods and message types SignalARRR uses on the wire — InvokeMessage, InvokeServerMessage, ChallengeAuthentication, CancelTokenFromServer, streaming — with the protocol flows and method name resolution, for custom clients
---

# Wire Protocol

SignalARRR communicates over standard SignalR using a fixed set of hub methods. This page documents the protocol for advanced use cases and custom client implementations.

## Hub method names

### Client → Server

| Hub method | Purpose | Payload | Returns |
|------------|---------|---------|---------|
| `InvokeMessage` | Fire-and-forget (void methods) | `ClientRequestMessage` | — |
| `InvokeMessageResult` | Call with return value | `ClientRequestMessage` | `object` |
| `SendMessage` | Fire-and-forget (Task methods) | `ClientRequestMessage` | — |
| `StreamMessage` | Open a server-to-client stream | `ClientRequestMessage` | `IAsyncEnumerable<object>` |
| `StreamItemToServer` | Send a stream item | `Guid streamId, object item` | — |
| `StreamCompleteToServer` | Complete a stream | `Guid streamId, string? error` | — |

### Server → Client

| Message | Purpose | Payload |
|---------|---------|---------|
| `InvokeServerRequest` | Call client method, expect reply (native client result) | `ServerRequestMessage` |
| `InvokeServerMessage` | Call client method, fire-and-forget | `ServerRequestMessage` |
| `ChallengeAuthentication` | Request fresh auth token | `ServerRequestMessage` |
| `CancelTokenFromServer` | Cancel a client operation | `ServerRequestMessage` (with `CancellationGuid`) |

### Durable server-to-client calls

The hub URL carries `signalarrr-instance=<id>` and `signalarrr-features=durable-1` for a capable
client. The server uses these messages for a method marked `[Durable]` and called by instance.

| Direction | Hub method | Arguments |
| --- | --- | --- |
| Server → Client | `InvokeDurableRequest` | One object with `CallId`, `Method`, `Arguments`, and `Deadline` in Unix milliseconds |
| Client → Server | `CompleteDurableCall` | `CallId` and an object containing exactly one of `ResultJson` (JSON text, including `"null"`) or `Error` (`HARRRError`) |
| Server → Client | `CancelDurableCall` | `CallId` |

`CallId` has the form `<nodeId>:<guid>`. `Method` uses the ordinary contract wire name.
A cancellation argument carries the `cancellationToken` reference marker and an all-zero
`Id`; the receiver binds it to the durable call. The return from `CompleteDurableCall` is the
acknowledgement. See [Durable calls](/guide/server/durable-calls) for retry and storage behavior.

## Message types

### ClientRequestMessage

Sent from client to server with every RPC call.

```json
{
    "Method": "ChatMethods.SendMessage",
    "Arguments": ["Alice", "Hello!"],
    "Authorization": "Bearer eyJ...",
    "GenericArguments": []
}
```

| Field | Type | Required | Description |
|-------|------|----------|-------------|
| `Method` | string | Yes | `ClassName.MethodName` or `InterfaceName\|MethodName` |
| `Arguments` | array | Yes | Serialized method arguments |
| `Authorization` | string | No | Bearer token for authenticated methods |
| `GenericArguments` | string[] | No | .NET type names of the type arguments of a generic server method |

The server accepts only the instantiations the method declares with [`[GenericArguments]`](/guide/server/server-methods#generic-methods). A name matches a declared type by its `FullName` — what the .NET proxy sends, `typeof(T).FullName` — or, for a name without a dot, as `System.<Name>` ignoring case, so `"Int32"` and `"string"` match `System.Int32` and `System.String`. Any other name is refused with an error naming `[GenericArguments]`.

### ServerRequestMessage

Sent from server to client for bidirectional RPC.

```json
{
    "Id": "550e8400-e29b-41d4-a716-446655440000",
    "Method": "GetClientName",
    "Arguments": [],
    "CancellationGuid": null,
    "StreamId": null
}
```

| Field | Type | Required | Description |
|-------|------|----------|-------------|
| `Id` | GUID | Yes | Correlation ID — used internally by SignalR's native client results |
| `Method` | string | Yes | Method name to invoke on client |
| `Arguments` | array | No | Method arguments |
| `GenericArguments` | string[] | No | Not sent since 6.0: the server refuses generic client methods, and a 6.0 .NET client answers a call that carries them with `method_not_found` |
| `CancellationGuid` | GUID | No | Links to `CancelTokenFromServer` for remote cancellation |
| `StreamId` | GUID | No | Stream correlation for client-to-server streams |

### CancellationTokenReference

Marker object placed in `Arguments` where a `CancellationToken` parameter exists. The client detects this and substitutes an `AbortSignal` (TypeScript) or `CancellationToken` (.NET).

```json
{
    "Id": "550e8400-e29b-41d4-a716-446655440001"
}
```

## Protocol flows

### Client calls server (with result)

```mermaid
sequenceDiagram
    participant Client
    participant Server
    Client->>Server: InvokeMessageResult(ClientRequestMessage)
    Server->>Server: Resolve method, authorize, execute
    Server-->>Client: Return result
```

### Server calls client (with result)

```mermaid
sequenceDiagram
    participant Server
    participant Client
    Server->>Client: InvokeServerRequest(ServerRequestMessage)
    Client->>Client: Dispatch to registered handler
    Note over Client: Handler returns result (native SignalR client result)
    Server-->>Server: InvokeCoreAsync completes with result
```

### Token challenge flow

```mermaid
sequenceDiagram
    participant Client
    participant Server
    Client->>Server: InvokeMessageResult (expired token)
    Server->>Client: ChallengeAuthentication(ServerRequestMessage)
    Client->>Client: Call the message credential
    Note over Client: Handler returns new token (native SignalR client result)
    Server-->>Server: InvokeCoreAsync completes with token
    Server->>Server: Validate new token, continue request
    Server-->>Client: Return result
```

### Client-to-server streaming

```mermaid
sequenceDiagram
    participant Client
    participant Server
    Client->>Server: StreamItemToServer(streamId, item1)
    Client->>Server: StreamItemToServer(streamId, item2)
    Client->>Server: StreamCompleteToServer(streamId, null)
```

## Method name resolution

The server resolves method names in two formats:

| Format | Example | Resolution |
|--------|---------|------------|
| `ClassName.MethodName` | `ChatMethods.SendMessage` | Direct lookup in method collection |
| `InterfaceName\|MethodName` | `IChatHub\|SendMessage` | Interface-based lookup (used by typed proxies) |

## Next steps

- [API Overview](/reference/api) — public API surface
- [Packages](/reference/packages) — package guide
- [Cancellation Propagation](/guide/advanced/cancellation) — cancellation protocol