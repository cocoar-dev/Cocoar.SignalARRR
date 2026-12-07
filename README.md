# SignalARRR

[![CI](https://github.com/cocoar-dev/Cocoar.SignalARRR/actions/workflows/ci-pr-validation.yml/badge.svg)](https://github.com/cocoar-dev/Cocoar.SignalARRR/actions/workflows/ci-pr-validation.yml)
[![NuGet](https://img.shields.io/nuget/v/Cocoar.SignalARRR.Server?label=NuGet)](https://www.nuget.org/packages/Cocoar.SignalARRR.Server)
[![npm](https://img.shields.io/npm/v/@cocoar/signalarrr?label=npm)](https://www.npmjs.com/package/@cocoar/signalarrr)
[![License](https://img.shields.io/badge/license-Apache--2.0-blue.svg)](LICENSE)

Typed bidirectional RPC over ASP.NET Core SignalR.

Server and client call each other's methods through shared interfaces — with compile-time proxy generation, streaming, cancellation propagation, and ASP.NET Core authorization. Clients available for **.NET**, **TypeScript/JavaScript**, **Swift**, and **Kotlin/Android**.

> **[Read the full documentation](https://docs.cocoar.dev/signalarrr/)**

> **Upgrading from 5.x?** v6 runs the .NET client and the server under NativeAOT and removes the
> runtime proxy fallback and the server's reflection dispatch. What to change is in the **[migration guide](https://docs.cocoar.dev/signalarrr/guide/migration/from-v5)**;
> coming from 4.x, read the **[v4 guide](https://docs.cocoar.dev/signalarrr/guide/migration/from-v4)** first.

## Packages

### .NET

| Package | Purpose |
|---|---|
| [`Cocoar.SignalARRR.Contracts`](https://www.nuget.org/packages/Cocoar.SignalARRR.Contracts) | `[SignalARRRContract]` attribute — reference from shared interface projects (the source generator comes with Server and the clients) |
| [`Cocoar.SignalARRR.Server`](https://www.nuget.org/packages/Cocoar.SignalARRR.Server) | Server-side: HARRR hub, ServerMethods, authorization, ClientManager — runs under NativeAOT |
| [`Cocoar.SignalARRR.Client`](https://www.nuget.org/packages/Cocoar.SignalARRR.Client) | Client-side: HARRRConnection, typed proxies, event handlers — runs under NativeAOT |
| [`Cocoar.SignalARRR.Client.FullFramework`](https://www.nuget.org/packages/Cocoar.SignalARRR.Client.FullFramework) | Client for .NET Framework 4.6.2+ — typed proxies, streaming, file transfer |

### TypeScript / JavaScript

```
npm install @cocoar/signalarrr
```

### Swift (iOS / macOS)

```swift
.package(url: "https://github.com/cocoar-dev/Cocoar.SignalARRR.git", from: "5.0.0")
```

### Kotlin (Android / JVM)

```kotlin
implementation("dev.cocoar:signalarrr:5.2.0")
ksp("dev.cocoar:signalarrr-ksp:5.2.0")   // typed proxies via @HubProxy
```

## Quick Start

Define shared interfaces, set up the server, and call methods with full type safety:

```csharp
// Shared interface
[SignalARRRContract]
public interface IChatHub {
    Task SendMessage(string user, string message);
    Task<List<string>> GetHistory();
}

// Client usage — one line to get a typed proxy
var chat = connection.GetTypedMethods<IChatHub>();
await chat.SendMessage("Alice", "Hello!");
```

```typescript
// TypeScript client
const history = await connection.invoke<string[]>('ChatMethods.GetHistory');
```

```swift
// Swift client — @HubProxy macro generates the proxy
@HubProxy protocol IChatHub { ... }
let chat = connection.getTypedMethods(IChatHubProxy.self)
```

```kotlin
// Kotlin client — KSP generates the proxy from a @HubProxy interface
@HubProxy(name = "MyApp.Contracts.IChatHub") interface IChatHub { ... }
val chat = connection.getTypedMethods(IChatHubProxy)
chat.sendMessage("Alice", "Hello!")
```

For full setup guides, streaming, authorization, and server-to-client calls, see the **[documentation](https://docs.cocoar.dev/signalarrr/)**.

## Features

- **Typed bidirectional RPC** — server and client call each other through shared interfaces
- **Compile-time proxy generation** — Roslyn source generator (zero reflection), for client proxies and server dispatch
- **NativeAOT** — the .NET client and the server publish with `PublishAot`
- **Organized hub methods** — split logic across `ServerMethods<T>` classes with full DI
- **Streaming** — `IAsyncEnumerable<T>`, `IObservable<T>`, `ChannelReader<T>` in both directions
- **HTTP stream references** — file download/upload through SignalR hub methods
- **CancellationToken propagation** — server can cancel client operations remotely
- **Authorization** — method-level, class-level, and hub-level `[Authorize]`
- **Server-to-client calls from anywhere** — inject `ClientManager` in controllers, background services, etc.
- **Five clients** — .NET, .NET Framework, TypeScript/JavaScript, Swift, Kotlin/Android
- **Typed broadcasts** — `WithHub<T>().WithGroup().SendAsync<T>()` for groups and filtered clients
- **Multi-node backplane** — opt-in scale-out over Redis/Valkey/Garnet, or over the PostgreSQL you already run; with cluster subjects, server streams fed by an in-process observable become cluster-wide too

## Multi-node backplane

SignalARRR stays pure in-memory by default. If you do **not** configure a backplane, behavior remains single-node and process-local exactly as before.

For multi-node scale-out, add one of the two backplane packages and opt in. They are separate
packages, so single-node applications carry neither `StackExchange.Redis` nor `Npgsql`.

**Redis-compatible** — `Cocoar.SignalARRR.Server.Backplane.Redis`:

```csharp
builder.Services.AddSignalARRR(b =>
    b.AddServerMethodsFrom(typeof(ChatHub).Assembly));

builder.Services.AddSignalARRRRedisBackplane(options => options
    .WithConnectionString("localhost:6379,abortConnect=false")
    .WithChannelPrefix("my-app")
    .WithNodeId($"{Environment.MachineName}-api-1"));
```

This works with **Redis**, **Valkey**, and **Garnet** because SignalARRR talks to a Redis-compatible backend via `StackExchange.Redis`.

**PostgreSQL** — `Cocoar.SignalARRR.Server.Backplane.Postgres`, for deployments whose only stateful
dependency is Postgres. It uses `LISTEN`/`NOTIFY` for delivery and a row per connection and node
for the registry, and creates its schema on first start:

```csharp
builder.Services.AddSignalARRRPostgresBackplane(options => options
    .WithConnectionString(connectionString)
    .WithSchema("signalarrr")
    .WithNodeId($"{Environment.MachineName}-api-1"));
```

Both provide the same cluster behaviour. Redis has the far higher throughput ceiling; Postgres
spares you a second stateful service. The [backplane guide](https://docs.cocoar.dev/signalarrr/guide/server/backplane)
has the comparison and the operational notes (primary only, no transaction-pooling PgBouncer for the
listener, 8 kB notification boundary handled via a table).

### What becomes cluster-aware

- `GetTypedMethods<T>(connectionId)` send/invoke across nodes
- `WithHub<T>().SendAsync(...)` across all nodes
- `WithGroup(...)`, `WithUser(...)`, and `WithAttribute(...)` across nodes
- `InvokeAllAsync(...)` and `InvokeOneAsync(...)` across nodes
- `AddToGroupAsync(...)` / `RemoveFromGroupAsync(...)` for remote connections
- Presence APIs on `ClientManager`:
  - `GetConnectionsAsync<THub>()`
  - `GetConnectionsByUserAsync<THub>(...)`
  - `GetConnectionsInGroupAsync<THub>(...)`
  - `GetConnectionsByAttributeAsync<THub>(...)`
  - `GetOnlineUsersAsync<THub>()`
  - `IsUserOnlineAsync<THub>(...)`

### Cluster semantics

- **Transient transport**: the backplane distributes live messages; it is not a durable queue or event store.
- **Eventual convergence**: connection, group, user, and attribute metadata propagate quickly, but not atomically across all nodes. Right after connect/disconnect/group changes there can be a short convergence window.
- **Crash cleanup**: dead nodes are removed by heartbeat + timeout sweep. Tune `WithHeartbeatInterval(...)` and `WithNodeTimeout(...)` if you want faster stale-node cleanup.
- **Safe fallback**: without a backplane registration, all APIs continue to use the old in-memory single-node path.

## Agent skill

The server package ships an [Agent Skill](https://agentskills.io/): the documentation, page by
page, with an index that says which page answers what. Install it into your project with
[agentskills-cli](https://mysticmind.github.io/agentskills-cli/) and Claude Code, Copilot, Cursor
or Codex know the library:

```bash
agentskills-cli add Cocoar.SignalARRR.Server
```

The docs site also serves [llms.txt](https://docs.cocoar.dev/signalarrr/llms.txt) for assistants
that read documentation by URL.

## Connection loss semantics

What happens to in-flight work when a connection drops — worth knowing before you rely on it:

- **Connection-bound invocations fail on disconnect.** When the connection drops, outstanding connection-bound invokes fail right away — a 50 ms blip is no different from a long outage. After reconnecting it is a new connection with a new `ConnectionId`; the lost answer is gone for good. And if the drop happened *after* the server executed but *before* the response arrived, the caller cannot know whether the call took effect — retry only operations that are idempotent.
- **Durable server-to-client calls wait across a disconnect.** Mark a `Task` or `Task<T>` contract method with `[Durable]` and call it through `ClientManager.GetInstance(id)`. The server can deliver it again after reconnect, including after a cluster node switch. The client keeps the running handler or reports its saved outcome. The waiting task belongs to the owner server process. See the [durable calls guide](https://docs.cocoar.dev/signalarrr/guide/server/durable-calls).
- **SignalR's resilience features are available, but pass-through.** `MapSignalARRRHub<THub>(...)` returns SignalR's `HubEndpointConventionBuilder` (so `AllowStatefulReconnects()` can be applied), and `HARRRConnection.Create(...)` hands you the real `HubConnectionBuilder` (so `WithAutomaticReconnect()` / `WithStatefulReconnect()` work as documented by SignalR). SignalARRR does not interfere with either: its own lifetime signals hang off SignalR's, which Stateful Reconnect extends. **Under Stateful Reconnect the connection is resumed rather than replaced**, keeping its `ConnectionId`, and SignalARRR's `ClientManager` registration — including group membership — comes through intact; there is an integration test for exactly that, severing the transport underneath a live connection. Note that a resume raises no `Reconnecting`/`Reconnected` events: the connection never counts as lost. Two pieces of connection-bound state are *not* covered by that test and remain unverified: an in-flight stream's ownership, and an outstanding upload slot. `WithAutomaticReconnect()` on its own always yields a new `ConnectionId`, so nothing connection-bound carries over there, by design.
- **A fire-and-forget call to a client cannot report failure.** For a connection-bound contract member returning `void` or `Task`, the server's send completes when the message reaches the transport — before the client runs the method. If the handler then throws, the error is logged on the client and nowhere else; the server saw a successful send. Members returning `Task<T>` or `T` do surface client-side failures, as a `HubException`. Give a member a return value when the server needs to know it worked.
- **Deadlines run independently of connection state.** The stream upload wait (`StreamUploadTimeout`, default 2 minutes), the backplane invoke timeout (`WithInvokeTimeout(...)`, default 15 seconds) and the durable-call deadline (`DurableCallTimeout`, default 1 hour) continue through a reconnect.

## Framework Support

| Target | Version |
|---|---|
| .NET (server + client) | .NET 10 / .NET 11 |
| .NET Framework (client) | 4.6.2+ (via `Cocoar.SignalARRR.Client.FullFramework`) |
| TypeScript / JavaScript | Node.js 22 / modern browsers |
| Swift (iOS / macOS) | Swift 5.10+, iOS 14+ / macOS 11+ |
| Kotlin (Android / JVM) | Kotlin 2.0+, Android 5+ (API 21) / JVM 8+ |

## Building from Source

```bash
# .NET
dotnet build src/Cocoar.SignalARRR.slnx
dotnet test src/Cocoar.SignalARRR.slnx

# TypeScript
cd src/Cocoar.SignalARRR.Typescript && npm install && npm run build

# Swift
swift build && swift test

# Kotlin (needs a JDK 21 on JAVA_HOME)
cd src/Cocoar.SignalARRR.Kotlin && ./gradlew build
```

## License

Apache License 2.0 — see [LICENSE](LICENSE) for details.

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md) for guidelines.