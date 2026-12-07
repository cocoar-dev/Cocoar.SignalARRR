using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Cocoar.SignalARRR.Common;
using Cocoar.SignalARRR.Common.Constants;
using Cocoar.SignalARRR.Common.Exceptions;
using Cocoar.SignalARRR.Common.RemoteReferenceTypes;
using Microsoft.Extensions.Logging;

namespace Cocoar.SignalARRR.Server {
    /// <summary>Keeps the server task and its deliveries associated with an instance, independent of the socket.</summary>
    internal sealed class DurableCallRegistry {
        private static readonly TimeSpan CancelSendTimeout = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan CancelRetentionAfterDeadline = TimeSpan.FromMinutes(5);

        private readonly object _gate = new();
        private readonly Dictionary<string, PendingCall> _calls = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<PendingCall>> _byInstance = new(StringComparer.Ordinal);
        private readonly ClientManager _clients;
        private readonly ISignalARRRConnectionRegistry _connections;
        private readonly ISignalARRRBackplane _backplane;
        private readonly SignalARRRServerOptions _options;
        private readonly ILogger<DurableCallRegistry> _logger;

        public DurableCallRegistry(ClientManager clients, ISignalARRRConnectionRegistry connections, ISignalARRRBackplane backplane,
            SignalARRRServerOptions options, ILogger<DurableCallRegistry> logger) {
            _clients = clients;
            _connections = connections;
            _backplane = backplane;
            _options = options;
            _logger = logger;
        }

        public async Task<CallResult> InvokeAsync(string instanceId, string method, object[] arguments,
            Func<string, CancellationToken, Task<object?>> legacy, CancellationToken cancellationToken) {
            var current = await _clients.FindInstanceConnectionAsync(instanceId, null).ConfigureAwait(false);
            if (current != null && !ClientManager.SupportsDurableCalls(current)) {
                return new CallResult(null, await legacy(current.ConnectionId, cancellationToken).ConfigureAwait(false));
            }

            var timeout = _options.DurableCallTimeout;
            using var timer = new CancellationTokenSource(timeout);
            using var delivery = CancellationTokenSource.CreateLinkedTokenSource(timer.Token, cancellationToken);
            var deadline = DateTimeOffset.UtcNow.Add(timeout);
            var call = new PendingCall(instanceId, new DurableRequestMessage {
                CallId = $"{_backplane.NodeId}:{Guid.NewGuid():N}",
                Method = method,
                Arguments = arguments.Select(argument => argument is CancellationToken
                    ? new CancellationTokenReference { Id = Guid.Empty }
                    : argument).ToArray(),
                Deadline = deadline.ToUnixTimeMilliseconds()
            }, legacy, cancellationToken, delivery.Token);

            Add(call);
            using var timeoutRegistration = timer.Token.Register(() => Stop(call, HARRRErrorCodes.Timeout, "The durable call reached its deadline."));
            using var cancellationRegistration = cancellationToken.Register(() => Stop(call, HARRRErrorCodes.Cancelled, "The caller cancelled the durable call."));
            _ = DeliverAsync(call);

            try {
                var result = await call.Completion.Task.ConfigureAwait(false);
                if (result.Outcome?.Error is { } error) {
                    throw new HARRRRemoteException(error);
                }
                return result;
            } finally {
                if (call.State != CallState.Stopped) {
                    Remove(call);
                }
            }
        }

        public void OnRegistered(string instanceId) {
            PendingCall[] calls;
            lock (_gate) {
                if (!_byInstance.TryGetValue(instanceId, out var pending)) {
                    return;
                }
                calls = pending.ToArray();
            }

            foreach (var call in calls) {
                _ = DeliverAsync(call);
            }
        }

        public async Task CompleteAsync(ClientContext client, string callId, DurableOutcome outcome) {
            if (!client.SupportsDurableCalls || client.InstanceId is not { } instanceId ||
                await _connections.FindInstanceConnectionIdAsync(instanceId).ConfigureAwait(false) != client.Id) {
                throw new HARRRException(HARRRErrorCodes.Unauthorized, "The connection does not own this durable client instance.");
            }
            if (string.IsNullOrEmpty(callId) || outcome == null ||
                (outcome.Error == null) == (outcome.ResultJson == null)) {
                throw new HARRRException(HARRRErrorCodes.ArgumentBindingFailed, "A durable result must contain an outcome or an error.");
            }

            PendingCall? call;
            lock (_gate) {
                _calls.TryGetValue(callId, out call);
            }

            if (call == null) {
                _logger.LogDebug("Acknowledging a result for unknown durable call {CallId}.", callId);
                return;
            }
            if (call.InstanceId != instanceId) {
                throw new HARRRException(HARRRErrorCodes.Unauthorized, "The connection does not own this durable call.");
            }

            lock (call) {
                if (call.State == CallState.Pending) {
                    call.State = CallState.Completed;
                    call.Completion.TrySetResult(new CallResult(outcome, null));
                }
            }
        }

        private async Task DeliverAsync(PendingCall call) {
            await call.Deliveries.WaitAsync().ConfigureAwait(false);
            try {
                var connection = await _clients.FindInstanceConnectionAsync(call.InstanceId, null).ConfigureAwait(false);
                if (connection == null) {
                    return;
                }

                bool cancel;
                bool legacy;
                var supportsDurable = ClientManager.SupportsDurableCalls(connection);
                lock (call) {
                    cancel = call.State == CallState.Stopped && supportsDurable && !call.CancellationSent;
                    legacy = call.State == CallState.Pending && !supportsDurable && !call.DurableDeliveryStarted;
                    if (legacy) {
                        call.State = CallState.Legacy;
                    } else if (!cancel && (call.State != CallState.Pending || !supportsDurable)) {
                        return;
                    }
                }

                if (legacy) {
                    _ = CompleteLegacyAsync(call, connection.ConnectionId);
                    return;
                }

                var client = _clients.GetClientById(connection.ConnectionId);
                if (client == null || !client.SupportsDurableCalls) {
                    return;
                }

                var dispatcher = ServerDispatchRegistry.Hub(client.HARRRType).Dispatcher(_clients.ServiceProvider);
                if (cancel) {
                    using var sendTimeout = new CancellationTokenSource(CancelSendTimeout);
                    await dispatcher.SendProtocolMessageAsync(client.Id, MethodNames.CancelDurableCall, call.Request.CallId, sendTimeout.Token)
                        .ConfigureAwait(false);
                    if (await _connections.FindInstanceConnectionIdAsync(call.InstanceId, sendTimeout.Token).ConfigureAwait(false) == client.Id) {
                        call.CancellationSent = true;
                        Remove(call);
                    }
                } else if (!cancel && call.LastRequestConnection != client.Id) {
                    lock (call) {
                        if (call.State != CallState.Pending) {
                            return;
                        }
                        call.DurableDeliveryStarted = true;
                    }
                    await dispatcher.SendProtocolMessageAsync(client.Id, MethodNames.InvokeDurableRequest, call.Request, call.DeadlineToken)
                        .ConfigureAwait(false);
                    call.LastRequestConnection = client.Id;
                }
            } catch (Exception exception) {
                _logger.LogDebug(exception, "Could not deliver durable call {CallId} to instance {InstanceId}.", call.Request.CallId, call.InstanceId);
            } finally {
                call.Deliveries.Release();
            }
        }

        private static async Task CompleteLegacyAsync(PendingCall call, string connectionId) {
            try {
                var result = await call.Legacy(connectionId, call.CallerToken).ConfigureAwait(false);
                call.Completion.TrySetResult(new CallResult(null, result));
            } catch (Exception exception) {
                call.Completion.TrySetException(exception);
            }
        }

        private void Stop(PendingCall call, string code, string message) {
            lock (call) {
                if (call.State != CallState.Pending) {
                    return;
                }

                call.State = CallState.Stopped;
                call.Completion.TrySetException(new HARRRRemoteException(new HARRRError {
                    Version = 1, Code = code, Message = message
                }));
            }

            _ = DeliverAsync(call);
            _ = ForgetStoppedCallAsync(call);
        }

        private async Task ForgetStoppedCallAsync(PendingCall call) {
            var deadline = DateTimeOffset.FromUnixTimeMilliseconds(call.Request.Deadline);
            var retention = deadline + CancelRetentionAfterDeadline - DateTimeOffset.UtcNow;
            if (retention > TimeSpan.Zero) {
                try {
                    await call.Removed.Task.WaitAsync(retention).ConfigureAwait(false);
                    return;
                } catch (TimeoutException) {
                    // The client stayed offline until the cancellation expired.
                }
            }
            Remove(call);
        }

        private void Add(PendingCall call) {
            lock (_gate) {
                _byInstance.TryGetValue(call.InstanceId, out var pending);
                if ((pending?.Count ?? 0) >= _options.MaxDurableCallsPerInstance) {
                    throw new HARRRRemoteException(new HARRRError {
                        Version = 1,
                        Code = HARRRErrorCodes.DurableLimitReached,
                        Message = "The client instance already has the maximum number of durable calls."
                    });
                }

                if (pending == null) {
                    pending = new HashSet<PendingCall>();
                    _byInstance.Add(call.InstanceId, pending);
                }

                pending.Add(call);
                _calls.Add(call.Request.CallId, call);
            }
        }

        private void Remove(PendingCall call) {
            lock (_gate) {
                if (!_calls.Remove(call.Request.CallId)) {
                    return;
                }

                call.Removed.TrySetResult();
                var pending = _byInstance[call.InstanceId];
                pending.Remove(call);
                if (pending.Count == 0) {
                    _byInstance.Remove(call.InstanceId);
                }
            }
        }

        internal readonly record struct CallResult(DurableOutcome? Outcome, object? LegacyResult);

        private enum CallState { Pending, Legacy, Completed, Stopped }

        private sealed class PendingCall {
            public PendingCall(string instanceId, DurableRequestMessage request, Func<string, CancellationToken, Task<object?>> legacy,
                CancellationToken callerToken, CancellationToken deadlineToken) {
                InstanceId = instanceId;
                Request = request;
                Legacy = legacy;
                CallerToken = callerToken;
                DeadlineToken = deadlineToken;
            }

            public string InstanceId { get; }
            public DurableRequestMessage Request { get; }
            public Func<string, CancellationToken, Task<object?>> Legacy { get; }
            public CancellationToken CallerToken { get; }
            public CancellationToken DeadlineToken { get; }
            public TaskCompletionSource<CallResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public SemaphoreSlim Deliveries { get; } = new(1, 1);
            public CallState State { get; set; }
            public bool DurableDeliveryStarted { get; set; }
            public string? LastRequestConnection { get; set; }
            public bool CancellationSent { get; set; }
            public TaskCompletionSource Removed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }
}
