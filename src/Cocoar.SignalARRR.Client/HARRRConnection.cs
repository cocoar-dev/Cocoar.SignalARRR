using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Cocoar.SignalARRR.Client.ExtensionMethods;
using Cocoar.SignalARRR.Common;
using Cocoar.SignalARRR.Common.Constants;
using Cocoar.SignalARRR.Common.Exceptions;
using Cocoar.SignalARRR.ProxyGenerator;
using Microsoft.AspNetCore.Http.Connections.Client;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cocoar.SignalARRR.Client {
    // IAsyncDisposable, declared rather than merely pattern-matched: `await using` compiled fine
    // without it, which is why the omission went unnoticed, but a DI container disposes what it
    // holds only through the interface. A connection registered as a singleton was therefore never
    // disposed and its HubConnection outlived host shutdown.
    public partial class HARRRConnection : IAsyncDisposable {
        private HubConnection HubConnection { get; }
        private readonly DurableCallReceiver _durableCalls;
        private ClientConnectionContext _connectionContext { get; }



        internal HARRRConnection(ClientConnectionContext connectionContext) {

            _connectionContext = connectionContext;
            HubConnection = connectionContext.GetHubConnection();
            var logger = connectionContext.GetService<ILoggerFactory>()?.CreateLogger<HARRRConnection>();
            _durableCalls = new DurableCallReceiver(connectionContext.DurableCallStore, connectionContext.JsonPayloadOptions,
                InvokeDurableRequestAsync, (callId, outcome) =>
                    HubConnection.InvokeCoreAsync(MethodNames.CompleteDurableCall, new object[] { callId, outcome }),
                exception => logger?.LogDebug(exception, "Could not process a durable client call."));
            HubConnection.On<DurableRequestMessage>(MethodNames.InvokeDurableRequest, _durableCalls.Receive);
            HubConnection.On<string>(MethodNames.CancelDurableCall, _durableCalls.Cancel);
            HubConnection.Reconnected += _ => _durableCalls.ReconcileAsync();


            // Native client results — return values are sent back to the server automatically by SignalR
            HubConnection.On<ServerRequestMessage, string?>(MethodNames.ChallengeAuthentication,
                (requestMessage) => _connectionContext.MessageHandler.ChallengeAuthentication(requestMessage));

            HubConnection.On<ServerRequestMessage, object?>(MethodNames.InvokeServerRequest,
                async (requestMessage) => {
                    OnServerRequestMessage?.Invoke(null, new ServerRequestEventArgs(requestMessage));
                    return await _connectionContext.MessageHandler.InvokeServerRequest(requestMessage);
                });

            // Fire-and-forget — no return value
            this.On<ServerRequestMessage>(MethodNames.CancelTokenFromServer, (requestMessage) => _connectionContext.MessageHandler.CancelTokenFromServer(requestMessage));

            this.On<ServerRequestMessage>(MethodNames.InvokeServerMessage,
                 (requestMessage) => {
                     OnServerRequestMessage?.Invoke(null, new ServerRequestEventArgs(requestMessage));
                     // Queued rather than awaited: an awaited handler occupies the receive loop, so
                     // a long-running fire-and-forget call would block every later server-to-client
                     // message — including the cancellation of its own token.
                     _connectionContext.MessageHandler.QueueServerMessage(requestMessage);
                 });

            // Lets every token bound into a running client handler observe the connection's end (N-2).
            HubConnection.Closed += _ => {
                _connectionContext.MessageHandler.OnConnectionClosed();
                return Task.CompletedTask;
            };
        }


        public T GetTypedMethods<T>() where T : class {
            var instance = ProxyCreator.CreateInstanceFromInterface<T>(new ClientProxyCreatorHelper(this));
            return instance;
        }

        public IDisposable On(string methodName, Type[] parameterTypes, Func<object?[], object, Task> handler, object state) {
            return HubConnection.On(methodName, parameterTypes, handler, state);
        }

        public async Task<object> InvokeCoreAsync(ClientRequestMessage message, Type returnType, CancellationToken cancellationToken = default) {
            await PrepareStreamArguments(message);
            message = (await message.WithAuthorizationAsync(_connectionContext.AuthorizationProvider)).WithInvocationId();
            using var activity = SignalARRRClientTelemetry.StartOutgoingCall(message);
            try {
                return await HubConnection.InvokeCoreAsync(MethodNames.InvokeMessageResultOnServer, returnType, new object[] { message }, cancellationToken) ?? null!;
            } catch (HubException hubException) when (hubException is not HARRRRemoteException) {
                SignalARRRClientTelemetry.RecordFailure(activity, hubException);
                throw HARRRRemoteException.FromReceived(hubException);
            } catch (Exception ex) {
                SignalARRRClientTelemetry.RecordFailure(activity, ex);
                throw;
            }
        }

        public async Task InvokeCoreAsync(ClientRequestMessage message, CancellationToken cancellationToken = default) {
            await PrepareStreamArguments(message);
            message = (await message.WithAuthorizationAsync(_connectionContext.AuthorizationProvider)).WithInvocationId();
            using var activity = SignalARRRClientTelemetry.StartOutgoingCall(message);
            try {
                await HubConnection.InvokeCoreAsync(MethodNames.InvokeMessageOnServer, new object[] { message }, cancellationToken);
            } catch (HubException hubException) when (hubException is not HARRRRemoteException) {
                SignalARRRClientTelemetry.RecordFailure(activity, hubException);
                throw HARRRRemoteException.FromReceived(hubException);
            } catch (Exception ex) {
                SignalARRRClientTelemetry.RecordFailure(activity, ex);
                throw;
            }
        }

        public Task<object> InvokeCoreAsync(string methodName, Type returnType, object[] args, CancellationToken cancellationToken = default) {
            var msg = new ClientRequestMessage(methodName, args);
            return InvokeCoreAsync(msg, returnType, cancellationToken);
        }

        public Task InvokeCoreAsync(string methodName, object[] args, CancellationToken cancellationToken = default) {
            var msg = new ClientRequestMessage(methodName, args);
            return InvokeCoreAsync(msg, cancellationToken);
        }

        public async Task<TResult> InvokeCoreAsync<TResult>(ClientRequestMessage message, CancellationToken cancellationToken = default) {
            await PrepareStreamArguments(message);
            message = (await message.WithAuthorizationAsync(_connectionContext.AuthorizationProvider)).WithInvocationId();
            using var activity = SignalARRRClientTelemetry.StartOutgoingCall(message);
            try {
                var resultMsg = await HubConnection.InvokeCoreAsync<TResult>(MethodNames.InvokeMessageResultOnServer, new object[] { message }, cancellationToken);
                return resultMsg;
            } catch (HubException hubException) when (hubException is not HARRRRemoteException) {
                SignalARRRClientTelemetry.RecordFailure(activity, hubException);
                throw HARRRRemoteException.FromReceived(hubException);
            } catch (Exception ex) {
                SignalARRRClientTelemetry.RecordFailure(activity, ex);
                throw;
            }
        }
        public Task<TResult> InvokeCoreAsync<TResult>(string methodName, object[] args, CancellationToken cancellationToken = default) {
            var msg = new ClientRequestMessage(methodName, args);
            return InvokeCoreAsync<TResult>(msg, cancellationToken);
        }

        public async Task SendCoreAsync(ClientRequestMessage message, CancellationToken cancellationToken = default) {
            await PrepareStreamArguments(message);
            message = (await message.WithAuthorizationAsync(_connectionContext.AuthorizationProvider)).WithInvocationId();
            using var activity = SignalARRRClientTelemetry.StartOutgoingCall(message);
            try {
                await HubConnection.SendCoreAsync(MethodNames.SendMessageToServer, new object[] { message }, cancellationToken);
            } catch (HubException hubException) when (hubException is not HARRRRemoteException) {
                SignalARRRClientTelemetry.RecordFailure(activity, hubException);
                throw HARRRRemoteException.FromReceived(hubException);
            } catch (Exception ex) {
                SignalARRRClientTelemetry.RecordFailure(activity, ex);
                throw;
            }
        }

        public Task SendCoreAsync(string methodName, object[] args, CancellationToken cancellationToken = default) {
            var msg = new ClientRequestMessage(methodName, args);
            return SendCoreAsync(msg, cancellationToken);
        }

        public async IAsyncEnumerable<TResult> StreamAsyncCore<TResult>(ClientRequestMessage message, [EnumeratorCancellation] CancellationToken cancellationToken = default) {
            await PrepareStreamArguments(message);
            // No span around a stream: it lives for as long as the consumer reads. The trace
            // context still travels with the message so the server span joins the caller's trace.
            message = (await message.WithAuthorizationAsync(_connectionContext.AuthorizationProvider)).WithInvocationId().WithTraceContext();
            await foreach (var item in HubConnection.StreamAsyncCore<TResult>(MethodNames.StreamMessageFromServer, new object[] { message }, cancellationToken)) {
                yield return item;
            }
        }

        public IAsyncEnumerable<TResult> StreamAsyncCore<TResult>(string methodName, object[] args, CancellationToken cancellationToken = default) {
            var msg = new ClientRequestMessage(methodName, args);
            return StreamAsyncCore<TResult>(msg, cancellationToken);
        }

        public async Task<ChannelReader<object>> StreamAsChannelCoreAsync(string methodName, Type returnType, object[] args, CancellationToken cancellationToken = default) {
            var msg = new ClientRequestMessage(methodName, args);
            await PrepareStreamArguments(msg);
            msg = (await msg.WithAuthorizationAsync(_connectionContext.AuthorizationProvider)).WithInvocationId().WithTraceContext();
            return (await HubConnection.StreamAsChannelCoreAsync(MethodNames.StreamMessageFromServer, returnType, new object[] { msg }, cancellationToken))!;
        }

        public async Task<ChannelReader<TResult>> StreamAsChannelCoreAsync<TResult>(string methodName, object[] args, CancellationToken cancellationToken = default) {
            var msg = new ClientRequestMessage(methodName, args);
            await PrepareStreamArguments(msg);
            msg = (await msg.WithAuthorizationAsync(_connectionContext.AuthorizationProvider)).WithInvocationId().WithTraceContext();
            return await HubConnection.StreamAsChannelCoreAsync<TResult>(MethodNames.StreamMessageFromServer, new object[] { msg }, cancellationToken);
        }




        /// <summary>
        /// Uploads any Stream arguments via HTTP and replaces them with StreamReferences.
        /// Called BEFORE the actual hub method invocation — no nested SignalR calls.
        /// </summary>
        private async Task PrepareStreamArguments(ClientRequestMessage message) {
            if (message.Arguments == null || message.Arguments.Length == 0) return;

            bool hasStream = false;
            for (int i = 0; i < message.Arguments.Length; i++) {
                if (message.Arguments[i] is System.IO.Stream) {
                    hasStream = true;
                    break;
                }
            }
            if (!hasStream) return;

            var args = message.Arguments.ToList();
            for (int i = 0; i < args.Count; i++) {
                if (args[i] is System.IO.Stream stream) {
                    // Request upload URL
                    var uploadUrl = await HubConnection.InvokeCoreAsync<string>(
                        "RequestUploadSlot", System.Array.Empty<object>(), default);

                    // Upload via HTTP POST
                    using var httpClient = new System.Net.Http.HttpClient();
                    using var content = new System.Net.Http.StreamContent(stream);
                    content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
                    using var request = await FileTransferHttp.AuthorizeAsync(
                        new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, uploadUrl) { Content = content },
                        _connectionContext.AuthorizationProvider);
                    var response = await httpClient.SendAsync(request);
                    response.EnsureSuccessStatusCode();

                    args[i] = new Common.RemoteReferenceTypes.StreamReference { Uri = uploadUrl };
                }
            }
            message.Arguments = args.ToArray();
        }

        private Task<object?> InvokeDurableRequestAsync(DurableRequestMessage request, CancellationToken cancellationToken) {
            var message = new ServerRequestMessage(request.Method, request.Arguments);
            OnServerRequestMessage?.Invoke(null, new ServerRequestEventArgs(message));
            return _connectionContext.MessageHandler.InvokeDurableRequest(message, cancellationToken);
        }

        public HubConnection AsSignalRHubConnection() {
            return HubConnection;
        }

        public static HARRRConnection Create(Action<HubConnectionBuilder> builder, Action<HARRRConnectionOptionsBuilder>? optionsBuilder = null) {
            var intermediateBuilder = new HubConnectionBuilder();
            builder(intermediateBuilder);
            var options = BuildOptions(optionsBuilder);
            var instanceId = options.ClientInstanceId ?? Guid.NewGuid().ToString("N");
            intermediateBuilder.Services.Configure<HttpConnectionOptions>(httpOptions => {
                if (httpOptions.Url != null) {
                    httpOptions.Url = ClientInstanceHandshake.AddToUrl(httpOptions.Url, instanceId);
                }
            });
            var connectionCredential = options.ConnectionCredential;
            if (connectionCredential != null) {
                // Registered after the caller's WithUrl, so it runs after the options WithUrl set.
                intermediateBuilder.Services.Configure<HttpConnectionOptions>(httpOptions => {
                    if (httpOptions.AccessTokenProvider != null) {
                        throw new InvalidOperationException(
                            "The connection credential is set twice: through SignalR's AccessTokenProvider in WithUrl and through SignalARRR's ConnectionCredential. Set only one of them.");
                    }
                    httpOptions.AccessTokenProvider = async () => await connectionCredential();
                });
            }
            var hubConnection = intermediateBuilder.Build();
            return new HARRRConnection(new ClientConnectionContext(hubConnection.GetServiceProvider(), options));
        }

        public static HARRRConnection Create(HubConnection hubConnection, Action<HARRRConnectionOptionsBuilder>? optionsBuilder = null) {
            var options = BuildOptions(optionsBuilder);
            if (options.ClientInstanceId != null) {
                throw new ArgumentException(
                    "A client instance identifier must be set on the URL before building a HubConnection. Use the builder overload of Create or ClientInstanceHandshake.AddToUrl.",
                    nameof(optionsBuilder));
            }
            if (options.ConnectionCredential != null) {
                throw new ArgumentException(
                    "A connection credential cannot be applied to a HubConnection that is already built: SignalR fixed its AccessTokenProvider when it was built. " +
                    "Use Create(builder => builder.WithUrl(...), ...) instead, or set AccessTokenProvider in WithUrl yourself and only the message credential here.",
                    nameof(optionsBuilder));
            }
            var connectionContext = new ClientConnectionContext(hubConnection.GetServiceProvider(), options);
            return new HARRRConnection(connectionContext);
        }

        private static HARRRConnectionOptions BuildOptions(Action<HARRRConnectionOptionsBuilder>? optionsBuilder) {
            var options = new HARRRConnectionOptionsBuilder();
            optionsBuilder?.Invoke(options);
            return options;
        }

        #region HubConnectionDecorator

        public event Func<Exception, Task> Closed {
            add => HubConnection.Closed += value;
            remove => HubConnection.Closed -= value;
        }

        public event Func<Exception, Task> Reconnecting {
            add => HubConnection.Reconnecting += value;
            remove => HubConnection.Reconnecting -= value;
        }

        public event Func<string, Task> Reconnected {
            add => HubConnection.Reconnected += value;
            remove => HubConnection.Reconnected -= value;
        }

        public TimeSpan ServerTimeout {
            get => HubConnection.ServerTimeout;
            set => HubConnection.ServerTimeout = value;
        }

        public TimeSpan KeepAliveInterval {
            get => HubConnection.KeepAliveInterval;
            set => HubConnection.KeepAliveInterval = value;
        }

        public TimeSpan HandshakeTimeout {
            get => HubConnection.HandshakeTimeout;
            set => HubConnection.HandshakeTimeout = value;
        }

        public string? ConnectionId => HubConnection.ConnectionId;

        public HubConnectionState State => HubConnection.State;

        /// <summary>
        /// Starts the connection. Where reflection-based JSON is off (NativeAOT), it first checks
        /// that every type the registered contracts send or receive can be serialized, and fails
        /// naming all that cannot.
        /// </summary>
        public async Task StartAsync(CancellationToken cancellation = default) {
            _connectionContext.MessageHandler.EnsureWireTypesSerializable();
            await HubConnection.StartAsync(cancellation).ConfigureAwait(false);
            await _durableCalls.ReconcileAsync().ConfigureAwait(false);
        }
        public Task StopAsync(CancellationToken cancellation = default) => HubConnection.StopAsync(cancellation);

        public ValueTask DisposeAsync() {
            _durableCalls.Dispose();
            return HubConnection.DisposeAsync();
        }

        /// <summary>Test seam for the cancellation-source leak regression test.</summary>
        internal int TrackedCancellationSourceCount => _connectionContext.MessageHandler.TrackedCancellationSourceCount;

        #endregion

    }
}