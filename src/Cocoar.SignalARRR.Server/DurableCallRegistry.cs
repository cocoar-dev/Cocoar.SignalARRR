using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Cocoar.SignalARRR.Common;
using Cocoar.SignalARRR.Common.Constants;
using Cocoar.SignalARRR.Common.Exceptions;
using Cocoar.SignalARRR.Common.RemoteReferenceTypes;
using Microsoft.Extensions.Logging;

namespace Cocoar.SignalARRR.Server {
    /// <summary>Keeps the server task and its deliveries associated with an instance, independent of the socket.</summary>
    internal sealed class DurableCallRegistry : IDisposable {
        private static readonly TimeSpan CancelSendTimeout = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan CancelRetentionAfterDeadline = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan ClusterRedeliveryInterval = TimeSpan.FromSeconds(2);
        private const string LostOwnershipMessage = "The owner node lost its durable-call backplane lease.";

        private readonly Timer? _leaseTimer;
        private long _leaseStart;
        private TimeSpan _leaseDuration;
        private long _leaseGeneration;
        private bool _leaseActive;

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
            if (backplane.IsEnabled) {
                _leaseTimer = new Timer(_ => CheckLease(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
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
                    ? new Dictionary<string, object> {
                        [RemoteReferenceKinds.PropertyName] = RemoteReferenceKinds.CancellationToken,
                        ["Id"] = Guid.Empty.ToString()
                    }
                    : argument).ToArray(),
                Deadline = deadline.ToUnixTimeMilliseconds()
            }, legacy, cancellationToken, delivery.Token);

            Add(call);
            using var timeoutRegistration = timer.Token.Register(() => Stop(call, HARRRErrorCodes.Timeout, "The durable call reached its deadline."));
            using var cancellationRegistration = cancellationToken.Register(() => Stop(call, HARRRErrorCodes.Cancelled, "The caller cancelled the durable call."));
            ScheduleDelivery(call);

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

        public void OnLocalRegistration(string instanceId) {
            OnRegistered(instanceId);
            if (_backplane.IsEnabled) {
                _ = AnnounceOnlineAsync(instanceId);
            }
        }

        private async Task AnnounceOnlineAsync(string instanceId) {
            try {
                await _backplane.PublishInstanceOnlineAsync(instanceId).ConfigureAwait(false);
            } catch (Exception exception) {
                _logger.LogDebug(exception, "Could not announce durable client instance {InstanceId}.", instanceId);
            }
        }

        // A forwarding node may discard a result once the heartbeat expires. A node that
        // misses that lease can no longer keep the tasks it owned, even if its process survives.
        public void RenewOwnershipLease(long heartbeatStartedAt, TimeSpan duration) {
            PendingCall[] fenced;
            lock (_gate) {
                fenced = HasOwnershipLease() ? Array.Empty<PendingCall>() : CloseOwnershipLease();
                var remaining = duration - TimeProvider.System.GetElapsedTime(heartbeatStartedAt);
                if (remaining > TimeSpan.Zero) {
                    _leaseStart = heartbeatStartedAt;
                    _leaseDuration = duration;
                    _leaseActive = true;
                    ArmLeaseTimer(remaining);
                }
            }

            FailFencedCalls(fenced);
        }

        public void FenceOwnershipLease() {
            PendingCall[] fenced;
            lock (_gate) {
                fenced = CloseOwnershipLease();
            }

            FailFencedCalls(fenced);
        }

        private void CheckLease() {
            PendingCall[] fenced;
            lock (_gate) {
                if (HasOwnershipLease()) {
                    ArmLeaseTimer(_leaseDuration - TimeProvider.System.GetElapsedTime(_leaseStart));
                    return;
                }
                fenced = CloseOwnershipLease();
            }

            FailFencedCalls(fenced);
        }

        private void ArmLeaseTimer(TimeSpan remaining) {
            var delay = TimeSpan.FromMilliseconds(Math.Clamp(Math.Ceiling(remaining.TotalMilliseconds), 1, int.MaxValue));
            _leaseTimer?.Change(delay, Timeout.InfiniteTimeSpan);
        }

        private bool HasOwnershipLease() => !_backplane.IsEnabled
            || (_leaseActive && TimeProvider.System.GetElapsedTime(_leaseStart) < _leaseDuration);

        private PendingCall[] CloseOwnershipLease() {
            if (!_leaseActive) {
                return Array.Empty<PendingCall>();
            }

            _leaseActive = false;
            _leaseGeneration++;
            return _calls.Values.ToArray();
        }

        private static void FailFencedCalls(PendingCall[] calls) {
            foreach (var call in calls) {
                lock (call) {
                    if (call.State == CallState.Pending) {
                        call.State = CallState.Completed;
                        call.Completion.TrySetException(LostOwnership());
                    }
                }
            }
        }

        private static HARRRRemoteException LostOwnership() => new(new HARRRError {
            Version = 1, Code = HARRRErrorCodes.NoClientResponded, Message = LostOwnershipMessage
        });

        public void Dispose() {
            FenceOwnershipLease();
            _leaseTimer?.Dispose();
        }

        public void RetryClusterDeliveries() {
            string[] instances;
            lock (_gate) {
                instances = _byInstance.Keys.ToArray();
            }

            // Redis Pub/Sub can lose an online notification. Re-resolve pending instances after
            // each successful heartbeat and let the delivery acknowledgement tell us what arrived.
            foreach (var instanceId in instances) {
                OnRegistered(instanceId);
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
                ScheduleDelivery(call);
            }
        }

        public async Task CompleteAsync(ClientContext client, string callId, DurableOutcome outcome, CancellationToken cancellationToken) {
            if (!client.SupportsDurableCalls || client.InstanceId is not { } instanceId ||
                await _connections.FindInstanceConnectionIdAsync(instanceId, cancellationToken).ConfigureAwait(false) != client.Id) {
                throw new HARRRException(HARRRErrorCodes.Unauthorized, "The connection does not own this durable client instance.");
            }
            var owner = ValidateOutcome(callId, outcome);
            if (_backplane.IsEnabled && owner != _backplane.NodeId) {
                await _backplane.ForwardDurableOutcomeAsync(owner, instanceId, client.Id, callId, outcome, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            AcceptOutcome(instanceId, callId, outcome);
        }

        internal async Task AcceptForwardedOutcomeAsync(string sourceNode, string instanceId, string connectionId,
            string callId, DurableOutcome outcome) {
            if (ValidateOutcome(callId, outcome) != _backplane.NodeId ||
                await _connections.FindInstanceConnectionIdAsync(instanceId).ConfigureAwait(false) != connectionId) {
                throw new HARRRException(HARRRErrorCodes.Unauthorized, "The connection does not own this durable call.");
            }
            var registration = await _connections.FindConnectionAsync(connectionId).ConfigureAwait(false);
            if (registration == null || registration.NodeId != sourceNode) {
                throw new HARRRException(HARRRErrorCodes.Unauthorized, "The result did not arrive from the current connection's node.");
            }

            AcceptOutcome(instanceId, callId, outcome);
        }

        private static string ValidateOutcome(string callId, DurableOutcome outcome) {
            var separator = callId?.LastIndexOf(':') ?? -1;
            if (callId == null || separator <= 0 || !Guid.TryParseExact(callId.AsSpan(separator + 1), "N", out _) ||
                outcome == null || (outcome.Error == null) == (outcome.ResultJson == null)) {
                throw new HARRRException(HARRRErrorCodes.ArgumentBindingFailed, "A durable result must contain a call identifier and exactly one outcome.");
            }

            return callId[..separator];
        }

        private void AcceptOutcome(string instanceId, string callId, DurableOutcome outcome) {
            PendingCall? call;
            lock (_gate) {
                _calls.TryGetValue(callId, out call);
                if (call != null && (!HasOwnershipLease() || call.LeaseGeneration != _leaseGeneration)) {
                    call = null;
                }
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

        private void ScheduleDelivery(PendingCall call) {
            lock (call) {
                call.DeliveryRequested = true;
                if (call.Delivering) {
                    return;
                }
                call.Delivering = true;
            }

            _ = DeliverLoopAsync(call);
        }

        private async Task DeliverLoopAsync(PendingCall call) {
            while (true) {
                lock (call) {
                    if (!call.DeliveryRequested) {
                        call.Delivering = false;
                        return;
                    }
                    call.DeliveryRequested = false;
                }

                try {
                    await DeliverAsync(call).ConfigureAwait(false);
                } catch (Exception exception) {
                    _logger.LogDebug(exception, "Could not deliver durable call {CallId} to instance {InstanceId}.",
                        call.Request.CallId, call.InstanceId);
                }
            }
        }

        private async Task DeliverAsync(PendingCall call) {
            lock (_gate) {
                if (!HasOwnershipLease() || call.LeaseGeneration != _leaseGeneration) {
                    return;
                }
            }

            var connection = await _clients.FindInstanceConnectionAsync(call.InstanceId, null).ConfigureAwait(false);
            if (connection == null) {
                return;
            }

            var supportsDurable = ClientManager.SupportsDurableCalls(connection);
            bool cancel;
            bool legacy;
            lock (call) {
                cancel = call.State == CallState.Stopped && supportsDurable && !call.CancellationSent;
                legacy = call.State == CallState.Pending && !supportsDurable && !call.DurableDeliveryStarted;
                if (legacy) {
                    call.State = CallState.Legacy;
                } else if (!cancel && (call.State != CallState.Pending || !supportsDurable || AlreadyDelivered(call, connection))) {
                    return;
                } else if (!cancel) {
                    call.DurableDeliveryStarted = true;
                }
            }

            if (legacy) {
                _ = CompleteLegacyAsync(call, connection.ConnectionId);
                return;
            }

            if (cancel) {
                using var sendTimeout = new CancellationTokenSource(CancelSendTimeout);
                if (await SendAsync(null, sendTimeout.Token).ConfigureAwait(false) &&
                    await _connections.FindInstanceConnectionIdAsync(call.InstanceId, sendTimeout.Token).ConfigureAwait(false) == connection.ConnectionId) {
                    call.CancellationSent = true;
                    Remove(call);
                }
            } else if (await SendAsync(call.Request, call.DeadlineToken).ConfigureAwait(false)) {
                call.LastRequestConnection = connection.ConnectionId;
                call.LastRequestDelivery = TimeProvider.System.GetTimestamp();
            }

            Task<bool> SendAsync(DurableRequestMessage? request, CancellationToken token) =>
                !_backplane.IsEnabled || connection.NodeId == _backplane.NodeId
                    ? SendLocalAsync(call.InstanceId, connection.ConnectionId, call.Request.CallId, request, token)
                    : _backplane.DeliverDurableCallAsync(connection.NodeId, call.InstanceId, connection.ConnectionId,
                        call.Request.CallId, request, token);
        }

        private bool AlreadyDelivered(PendingCall call, SignalARRRConnectionSnapshot connection) =>
            call.LastRequestConnection == connection.ConnectionId &&
            (!_backplane.IsEnabled || TimeProvider.System.GetElapsedTime(call.LastRequestDelivery) < ClusterRedeliveryInterval);

        internal async Task<bool> SendLocalAsync(string instanceId, string connectionId, string callId,
            DurableRequestMessage? request, CancellationToken cancellationToken) {
            var client = _clients.GetClientById(connectionId);
            if (client == null || !client.SupportsDurableCalls || client.InstanceId != instanceId ||
                await _connections.FindInstanceConnectionIdAsync(instanceId, cancellationToken).ConfigureAwait(false) != connectionId) {
                return false;
            }

            if (request != null && client.UsesBinaryProtocol && request.Arguments.Any(argument => argument is JsonElement)) {
                // A forwarded request arrives from the JSON backplane. MessagePack needs CLR
                // values instead of JsonElement wrappers. Keep the original JSON for JSON clients.
                request = new DurableRequestMessage {
                    CallId = request.CallId,
                    Method = request.Method,
                    Deadline = request.Deadline,
                    Arguments = request.Arguments.Select(argument =>
                        argument is JsonElement element ? ToWireValue(element)! : argument).ToArray()
                };
            }

            var dispatcher = ServerDispatchRegistry.Hub(client.HARRRType).Dispatcher(_clients.ServiceProvider);
            var method = request == null ? MethodNames.CancelDurableCall : MethodNames.InvokeDurableRequest;
            await dispatcher.SendProtocolMessageAsync(connectionId, method, (object?)request ?? callId, cancellationToken).ConfigureAwait(false);
            return true;
        }

        private static object? ToWireValue(JsonElement element) {
            switch (element.ValueKind) {
                case JsonValueKind.Object:
                    var properties = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var property in element.EnumerateObject()) {
                        properties[property.Name] = ToWireValue(property.Value);
                    }
                    return properties;
                case JsonValueKind.Array:
                    return element.EnumerateArray().Select(ToWireValue).ToArray();
                case JsonValueKind.String:
                    return element.GetString();
                case JsonValueKind.Number:
                    if (element.TryGetInt64(out var signed)) {
                        return signed;
                    }
                    if (element.TryGetUInt64(out var unsigned)) {
                        return unsigned;
                    }
                    return element.GetDouble();
                case JsonValueKind.True:
                case JsonValueKind.False:
                    return element.GetBoolean();
                default:
                    return null;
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

            ScheduleDelivery(call);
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
                if (!HasOwnershipLease()) {
                    throw LostOwnership();
                }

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

                call.LeaseGeneration = _leaseGeneration;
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
            public bool DeliveryRequested { get; set; }
            public bool Delivering { get; set; }
            public CallState State { get; set; }
            public bool DurableDeliveryStarted { get; set; }
            public string? LastRequestConnection { get; set; }
            public long LastRequestDelivery { get; set; }
            public long LeaseGeneration { get; set; }
            public bool CancellationSent { get; set; }
            public TaskCompletionSource Removed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }
}
