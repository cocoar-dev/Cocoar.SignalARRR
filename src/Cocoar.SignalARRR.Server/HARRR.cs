using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Cocoar.SignalARRR.Common;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cocoar.SignalARRR.Server {

    /// <summary>
    /// Base class for SignalARRR hubs. Extends standard SignalR Hub with enhanced features:
    /// - Method organization via ServerMethods&lt;T&gt;
    /// - Bidirectional RPC (server can call client and await response)
    /// - Enhanced ClientContext with authentication tracking
    /// - Interface-based method registration
    /// - HTTP stream references for large file transfers
    /// </summary>
    /// <remarks>
    /// HARRR hubs are fully backward compatible with standard SignalR clients.
    /// Clients can use either HARRRConnection or standard HubConnection to connect.
    /// </remarks>
    public abstract class HARRR : Hub {

        private IHARRRClientManager ClientManager { get; }
        private ServerMethodTable Methods { get; }

        /// <summary>
        /// Gets the service provider for dependency injection.
        /// </summary>
        protected IServiceProvider ServiceProvider { get; }

        /// <summary>
        /// Gets or sets the logger instance. Defaults to NullLogger if not set.
        /// </summary>
        public ILogger Logger { get; set; }

        private ClientContext? _clientContext;

        private readonly SignalARRRServerOptions? _options;
        private readonly bool _logClientIpAddresses;

        /// <summary>
        /// Everything logged while an invocation runs — including by user code inside the invoked
        /// method — carries the connection, method and invocation id, so two concurrent calls to
        /// the same method on the same connection stay distinguishable and a server line can be
        /// matched to the client line that caused it.
        /// </summary>
        private IDisposable? BeginInvocationLogScope(ClientRequestMessage clientMessage) =>
            Logger.BeginScope(new Dictionary<string, object?> {
                ["SignalARRRConnectionId"] = Context.ConnectionId,
                ["SignalARRRMethod"] = clientMessage.Method,
                ["SignalARRRInvocationId"] = clientMessage.InvocationId,
            });

        /// <summary>
        /// Writes the log entry of a <c>catch</c> block. A logging provider that throws — the EventLog
        /// provider of a disposed host does — would otherwise leave the <c>catch</c> in place of the
        /// exception it handles, and the client would get SignalR's generic error text. The logging
        /// failure is dropped: there is nowhere left to report it.
        /// </summary>
        private void LogSafely(Action<ILogger> log) {
            try {
                log(Logger);
            } catch (Exception) {
                // Dropped on purpose, see above.
            }
        }

        /// <summary>
        /// Gets the enhanced client context for the current connection.
        /// Provides access to client IP, user claims, authentication state, and custom attributes.
        /// </summary>
        public ClientContext ClientContext {
            // Stays non-nullable: inside a hub method the connection is registered by definition,
            // and making every hub author null-check this would be noise. The throw is for the one
            // case that is genuinely wrong — reaching for it before OnConnectedAsync has registered
            // the connection — which used to surface as a bare NullReferenceException somewhere
            // further down.
            get => _clientContext
                   ?? ClientManager.GetClient(Context.ConnectionId)
                   ?? throw new InvalidOperationException(
                       $"No ClientContext for connection '{Context.ConnectionId}'. It exists from " +
                       "OnConnectedAsync onwards; reading it earlier, or after the connection ended, cannot work.");
            set => _clientContext = value;
        }

        /// <summary>
        /// Initializes a new instance of the HARRR hub.
        /// </summary>
        /// <param name="serviceProvider">The service provider for dependency injection.</param>
        protected HARRR(IServiceProvider serviceProvider) {
            ServiceProvider = serviceProvider;

            ClientManager = serviceProvider.GetRequiredService<IHARRRClientManager>();

            // Nothing else ever assigned this, so every Logger.LogError/LogDebug in this class wrote
            // to NullLogger: invocation failures, connect/disconnect failures and stream write errors
            // were all invisible unless the consumer happened to set Logger themselves.
            Logger = LoggerCache.For(serviceProvider, GetType());

            // An IP address is personal data; it only appears in logs when the consumer opted in.
            _options = serviceProvider.GetService<SignalARRRServerOptions>();
            _logClientIpAddresses = _options?.LogClientIpAddresses ?? false;

            // The table AddSignalARRR built from the generated dispatch for this hub.
            Methods = serviceProvider.GetService<ServerMethodTables>()?.For(GetType()) ?? ServerMethodTable.Empty;
        }

        /// <summary>
        /// Called when a new connection is established to the hub.
        /// Registers the client in the ClientManager and initializes the ClientContext.
        /// </summary>
        /// <returns>A task that represents the asynchronous operation.</returns>
        public override async Task OnConnectedAsync() {
            try {
                var hubName = GetType().Name;
                var totalStopwatch = Stopwatch.StartNew();

                var registerStopwatch = Stopwatch.StartNew();
                var client = ClientManager.Register(this, Context);
                registerStopwatch.Stop();
                SignalARRRServerTelemetry.RecordConnectionPhase(
                    SignalARRRServerTelemetry.ConnectionSetupDuration, hubName, "register-local", registerStopwatch.Elapsed.TotalMilliseconds);

                var connectionRegistry = ServiceProvider.GetRequiredService<ISignalARRRConnectionRegistry>();

                var registryStopwatch = Stopwatch.StartNew();
                if (client.InstanceId is { } instanceId && client.InstanceOwner is { } owner
                    && await connectionRegistry.RegisterInstanceAsync(instanceId, owner, client.Id,
                        ServiceProvider.GetRequiredService<SignalARRRServerOptions>().MaxTrackedClientInstances).ConfigureAwait(false)) {
                    client.AcceptInstanceClaim();
                }
                await connectionRegistry.RegisterConnectionAsync(client).ConfigureAwait(false);
                if (client.HasInstanceClaim) {
                    ServiceProvider.GetRequiredService<DurableCallRegistry>().OnLocalRegistration(client.InstanceId!);
                }
                registryStopwatch.Stop();
                SignalARRRServerTelemetry.RecordConnectionPhase(
                    SignalARRRServerTelemetry.ConnectionSetupDuration, hubName, "register-registry", registryStopwatch.Elapsed.TotalMilliseconds);

                var baseStopwatch = Stopwatch.StartNew();
                await base.OnConnectedAsync().ConfigureAwait(false);
                baseStopwatch.Stop();
                totalStopwatch.Stop();
                SignalARRRServerTelemetry.RecordConnectionPhase(
                    SignalARRRServerTelemetry.ConnectionSetupDuration, hubName, "base", baseStopwatch.Elapsed.TotalMilliseconds);
                SignalARRRServerTelemetry.RecordConnectionPhase(
                    SignalARRRServerTelemetry.ConnectionSetupDuration, hubName, "total", totalStopwatch.Elapsed.TotalMilliseconds);

                SignalARRRServerTelemetry.ActiveConnections.Add(1,
                    new KeyValuePair<string, object?>("signalarrr.hub", hubName));

                if (Logger.IsEnabled(LogLevel.Debug)) {
                    Logger.LogDebug(
                        "HARRR '{HubName}' connected - {ClientIp} (ConnectionId: {ConnectionId})",
                        GetType().Name,
                        _logClientIpAddresses ? client.RemoteIp : null,
                        Context.ConnectionId);
                }
            } catch (Exception ex) {
                LogSafely(logger => logger.LogError(
                    ex,
                    "Error in HARRR '{HubName}' on OnConnectedAsync - {ClientIp} (ConnectionId: {ConnectionId})",
                    GetType().Name,
                    _logClientIpAddresses ? Context.GetHttpContext()?.Connection.RemoteIpAddress : null,
                    Context.ConnectionId));
                throw;
            }
        }

        /// <summary>
        /// Called when a connection to the hub is terminated.
        /// Unregisters the client from the ClientManager.
        /// </summary>
        /// <param name="exception">The exception that caused the disconnect, if any.</param>
        /// <returns>A task that represents the asynchronous operation.</returns>
        public override async Task OnDisconnectedAsync(Exception? exception) {
            try {
                var hubName = GetType().Name;
                var totalStopwatch = Stopwatch.StartNew();

                // Anything this connection was still streaming to us can never complete now. Without
                // this the channel is never completed and the server task awaiting it stays parked
                // for the process lifetime, holding the channel and everything buffered in it.
                ServiceProvider.GetRequiredService<ServerStreamManager>()
                    .CompleteStreamsFor(Context.ConnectionId, "The client disconnected while streaming.");

                // Same reasoning for the other direction: an upload slot this connection asked for
                // and never used can only be filled by that connection, so once it is gone the slot
                // is dead weight. It used to survive until the expiration sweep, which meant a
                // client could disconnect and reconnect to keep allocating past its cap.
                ServiceProvider.GetRequiredService<ServerPushStreamManager>()
                    .CancelUploadSlotsFor(Context.ConnectionId);

                var unregisterStopwatch = Stopwatch.StartNew();
                var client = ClientManager.UnRegister(Context.ConnectionId);
                unregisterStopwatch.Stop();
                SignalARRRServerTelemetry.RecordConnectionPhase(
                    SignalARRRServerTelemetry.ConnectionTeardownDuration, hubName, "unregister-local", unregisterStopwatch.Elapsed.TotalMilliseconds);

                SignalARRRServerTelemetry.ActiveConnections.Add(-1,
                    new KeyValuePair<string, object?>("signalarrr.hub", hubName));

                var connectionRegistry = ServiceProvider.GetRequiredService<ISignalARRRConnectionRegistry>();

                var registryStopwatch = Stopwatch.StartNew();
                await connectionRegistry.UnregisterConnectionAsync(Context.ConnectionId).ConfigureAwait(false);
                registryStopwatch.Stop();
                SignalARRRServerTelemetry.RecordConnectionPhase(
                    SignalARRRServerTelemetry.ConnectionTeardownDuration, hubName, "unregister-registry", registryStopwatch.Elapsed.TotalMilliseconds);

                var baseStopwatch = Stopwatch.StartNew();
                await base.OnDisconnectedAsync(exception).ConfigureAwait(false);
                baseStopwatch.Stop();
                totalStopwatch.Stop();
                SignalARRRServerTelemetry.RecordConnectionPhase(
                    SignalARRRServerTelemetry.ConnectionTeardownDuration, hubName, "base", baseStopwatch.Elapsed.TotalMilliseconds);
                SignalARRRServerTelemetry.RecordConnectionPhase(
                    SignalARRRServerTelemetry.ConnectionTeardownDuration, hubName, "total", totalStopwatch.Elapsed.TotalMilliseconds);

                if (Logger.IsEnabled(LogLevel.Debug)) {
                    if (exception != null) {
                        Logger.LogDebug(
                            exception,
                            "HARRR '{HubName}' disconnected with error - {ClientIp} (ConnectionId: {ConnectionId})",
                            GetType().Name,
                            // client is null when the connection was never registered, or when
                            // OnDisconnectedAsync runs twice — dereferencing it threw an NRE out of
                            // the teardown path, and the catch below rethrows.
                            _logClientIpAddresses ? client?.RemoteIp : null,
                            Context.ConnectionId);
                    } else {
                        Logger.LogDebug(
                            "HARRR '{HubName}' disconnected - {ClientIp} (ConnectionId: {ConnectionId})",
                            GetType().Name,
                            // client is null when the connection was never registered, or when
                            // OnDisconnectedAsync runs twice — dereferencing it threw an NRE out of
                            // the teardown path, and the catch below rethrows.
                            _logClientIpAddresses ? client?.RemoteIp : null,
                            Context.ConnectionId);
                    }
                }
            } catch (Exception ex) {
                LogSafely(logger => logger.LogError(
                    ex,
                    "Error in HARRR '{HubName}' on OnDisconnectedAsync - ConnectionId: {ConnectionId}",
                    GetType().Name,
                    Context.ConnectionId));
                throw;
            }
        }

        /// <summary>
        /// Invokes a hub method without returning a result (fire-and-forget).
        /// Used internally by SignalARRR protocol for void methods.
        /// </summary>
        /// <param name="clientMessage">The client request message containing method name and arguments.</param>
        /// <returns>A task that represents the asynchronous operation.</returns>
        public async Task InvokeMessage(ClientRequestMessage clientMessage) {
            using var invocation = SignalARRRServerTelemetry.StartInvocation(GetType().Name, clientMessage, Context.ConnectionId);
            using var logScope = BeginInvocationLogScope(clientMessage);
            try {
                if (Logger.IsEnabled(LogLevel.Debug)) {
                    Logger.LogDebug(
                        "InvokeMessage: {Method} from ConnectionId: {ConnectionId}",
                        clientMessage.Method,
                        Context.ConnectionId);
                }

                var messageHandler = new MessageHandler(this, ClientContext, Methods, ServiceProvider);
                await messageHandler.InvokeAsync(clientMessage, Context.ConnectionAborted).ConfigureAwait(false);

            } catch (Exception ex) {
                invocation.RecordFailure(ex);
                var wrapped = HARRRException.Wrap(ex, _options);
                LogSafely(logger => logger.LogError(
                    ex,
                    "Error invoking message '{Method}' from ConnectionId: {ConnectionId}. Correlation id: {CorrelationId}",
                    clientMessage.Method,
                    Context.ConnectionId,
                    wrapped.CorrelationId));
                throw wrapped;
            }
        }

        /// <summary>
        /// Invokes a hub method and returns the result.
        /// Used internally by SignalARRR protocol for methods with return values.
        /// </summary>
        /// <param name="clientMessage">The client request message containing method name and arguments.</param>
        /// <returns>The result of the method invocation.</returns>
        public async Task<object?> InvokeMessageResult(ClientRequestMessage clientMessage) {
            using var invocation = SignalARRRServerTelemetry.StartInvocation(GetType().Name, clientMessage, Context.ConnectionId);
            using var logScope = BeginInvocationLogScope(clientMessage);
            try {
                if (Logger.IsEnabled(LogLevel.Debug)) {
                    Logger.LogDebug(
                        "InvokeMessageResult: {Method} from ConnectionId: {ConnectionId}",
                        clientMessage.Method,
                        Context.ConnectionId);
                }

                var messageHandler = new MessageHandler(this, ClientContext, Methods, ServiceProvider);
                return await messageHandler.InvokeAsync(clientMessage, Context.ConnectionAborted).ConfigureAwait(false);

            } catch (Exception ex) {
                invocation.RecordFailure(ex);
                var wrapped = HARRRException.Wrap(ex, _options);
                LogSafely(logger => logger.LogError(
                    ex,
                    "Error invoking message result '{Method}' from ConnectionId: {ConnectionId}. Correlation id: {CorrelationId}",
                    clientMessage.Method,
                    Context.ConnectionId,
                    wrapped.CorrelationId));
                throw wrapped;
            }
        }

        /// <summary>
        /// Sends a message to invoke a hub method without waiting for completion (fire-and-forget).
        /// Used internally by SignalARRR protocol for async void methods.
        /// </summary>
        /// <param name="clientMessage">The client request message containing method name and arguments.</param>
        /// <returns>A task that completes when the target method has run. The client does not await a result.</returns>
        public async Task SendMessage(ClientRequestMessage clientMessage) {
            using var invocation = SignalARRRServerTelemetry.StartInvocation(GetType().Name, clientMessage, Context.ConnectionId);
            using var logScope = BeginInvocationLogScope(clientMessage);
            try {
                if (Logger.IsEnabled(LogLevel.Debug)) {
                    Logger.LogDebug(
                        "SendMessage: {Method} from ConnectionId: {ConnectionId}",
                        clientMessage.Method,
                        Context.ConnectionId);
                }

                var messageHandler = new MessageHandler(this, ClientContext, Methods, ServiceProvider);

                // Await within the hub invocation so the Hub instance (and its Context/Clients/Groups,
                // which MessageHandler injects into the server method) stays alive for the duration of
                // the call. The previous Task.Run fire-and-forget ran after SignalR had already disposed
                // the Hub, so any Context/Groups access (e.g. group joins) silently failed.
                // The client-side `send` is already non-blocking at the SignalR layer (no invocationId),
                // so awaiting here is transparent to the caller — it just doesn't return a result.
                //
                // ApplicationStopping rather than ConnectionAborted for the method's own token
                // (N-3): a fire-and-forget caller asked for the *work* — "write to the DB", "queue
                // the job" — and that work must not stop because the connection happened to drop
                // afterwards. The invoke paths keep ConnectionAborted: there, the answer would
                // reach nobody.
                var parameterCancellation = ServiceProvider
                    .GetService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>()?.ApplicationStopping
                    ?? CancellationToken.None;
                await messageHandler.InvokeAsync(clientMessage, parameterCancellation).ConfigureAwait(false);

            } catch (Exception ex) {
                invocation.RecordFailure(ex);
                var wrapped = HARRRException.Wrap(ex, _options);
                LogSafely(logger => logger.LogError(
                    ex,
                    "Error sending message '{Method}' from ConnectionId: {ConnectionId}. Correlation id: {CorrelationId}",
                    clientMessage.Method,
                    Context.ConnectionId,
                    wrapped.CorrelationId));
                throw wrapped;
            }
        }

        /// <summary>
        /// Invokes a streaming hub method that returns an async enumerable.
        /// Used internally by SignalARRR protocol for streaming operations.
        /// Supports IAsyncEnumerable&lt;T&gt;, ChannelReader&lt;T&gt;, and IObservable&lt;T&gt;.
        /// </summary>
        /// <param name="clientMessage">The client request message containing method name and arguments.</param>
        /// <param name="cancellationToken">Cancellation token to stop the stream.</param>
        /// <returns>An async enumerable stream of results.</returns>
        public async Task<IAsyncEnumerable<object>> StreamMessage(ClientRequestMessage clientMessage, CancellationToken cancellationToken) {
            // The scope covers resolution, authorization and the streaming method call itself; the
            // items then flow for as long as the consumer reads, which no request-shaped span can
            // honestly represent.
            using var invocation = SignalARRRServerTelemetry.StartInvocation(GetType().Name, clientMessage, Context.ConnectionId);
            using var logScope = BeginInvocationLogScope(clientMessage);
            try {
                if (Logger.IsEnabled(LogLevel.Debug)) {
                    Logger.LogDebug(
                        "StreamMessage: {Method} from ConnectionId: {ConnectionId}",
                        clientMessage.Method,
                        Context.ConnectionId);
                }

                var messageHandler = new MessageHandler(this, ClientContext, Methods, ServiceProvider);
                return await messageHandler.InvokeStreamAsync(clientMessage, cancellationToken).ConfigureAwait(false);

            } catch (Exception ex) {
                invocation.RecordFailure(ex);
                var wrapped = HARRRException.Wrap(ex, _options);
                LogSafely(logger => logger.LogError(
                    ex,
                    "Error streaming message '{Method}' from ConnectionId: {ConnectionId}. Correlation id: {CorrelationId}",
                    clientMessage.Method,
                    Context.ConnectionId,
                    wrapped.CorrelationId));
                throw wrapped;
            }
        }

        /// <summary>
        /// Receives a single stream item from the client for a server-initiated stream request.
        /// </summary>
        /// <param name="streamId">The stream correlation identifier.</param>
        /// <param name="item">The streamed item.</param>
        public async Task StreamItemToServer(Guid streamId, object item) {
            try {
                var streamManager = ServiceProvider.GetRequiredService<ServerStreamManager>();

                // Awaited, so a full buffer throttles this connection instead of letting it grow the
                // heap. The connection id is passed so that only the owner can feed the stream.
                if (!await streamManager.WriteItemAsync(streamId, item, Context.ConnectionId, Context.ConnectionAborted).ConfigureAwait(false)) {
                    Logger.LogWarning(
                        "Rejected a stream item for StreamId {StreamId} from connection {ConnectionId}: the stream is unknown, already finished, or owned by another connection.",
                        streamId, Context.ConnectionId);
                }
            } catch (Exception ex) {
                LogSafely(logger => logger.LogError(ex, "Error writing stream item for StreamId: {StreamId}", streamId));
            }
        }

        /// <summary>
        /// Signals completion of a client-to-server stream.
        /// </summary>
        /// <param name="streamId">The stream correlation identifier.</param>
        /// <param name="error">Optional error message if the stream failed.</param>
        public void StreamCompleteToServer(Guid streamId, string? error = null) {
            try {
                var streamManager = ServiceProvider.GetRequiredService<ServerStreamManager>();

                if (!streamManager.CompleteStream(streamId, Context.ConnectionId, error)) {
                    Logger.LogWarning(
                        "Rejected a stream completion for StreamId {StreamId} from connection {ConnectionId}: the stream is unknown, already finished, or owned by another connection.",
                        streamId, Context.ConnectionId);
                }
            } catch (Exception ex) {
                LogSafely(logger => logger.LogError(ex, "Error completing stream for StreamId: {StreamId}", streamId));
            }
        }

        /// <summary>Acknowledges the outcome of an invocation made to this client instance.</summary>
        public Task CompleteDurableCall(string callId, Cocoar.SignalARRR.Common.DurableOutcome outcome) =>
            ServiceProvider.GetRequiredService<DurableCallRegistry>().CompleteAsync(ClientContext, callId, outcome, Context.ConnectionAborted);

        /// <summary>
        /// Called by clients to request an upload URL for sending a Stream to the server.
        /// The client uploads the stream data via HTTP POST to the returned URL,
        /// then sends a StreamReference with that URL as a return value or argument.
        /// </summary>
        /// <returns>The upload URL where the client should POST the stream data.</returns>
        public string RequestUploadSlot() {
            var streamManager = ServiceProvider.GetRequiredService<ServerPushStreamManager>();
            var maxSlots = ServiceProvider.GetService<SignalARRRServerOptions>()?.MaxUploadSlotsPerConnection ?? 32;

            // Bound to this connection: the slot may only be consumed on behalf of the caller that
            // asked for it, and it is released when the connection goes away.
            return streamManager.CreateUploadSlot(ClientContext.ConnectedTo, Context.ConnectionId, maxSlots);
        }

    }
}
