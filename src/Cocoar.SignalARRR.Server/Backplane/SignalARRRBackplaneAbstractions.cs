using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Cocoar.SignalARRR.Common;

namespace Cocoar.SignalARRR.Server {
    internal enum SignalARRRBackplaneEnvelopeKind {
        Dispatch,
        InvokeRequest,
        InvokeResponse,
        InvokeQueryRequest,
        InvokeQueryResult,
        InvokeQueryCompleted,
        GroupCommand,

        /// <summary>
        /// An application event for a cluster subject (<see cref="IClusterSubject{T}"/>).
        /// Kinds go over the wire as numbers. Append new values so older nodes can ignore kinds
        /// for which they have no handler.
        /// </summary>
        ClusterEvent,
        DurableInstanceOnline,
        DurableDelivery,
        DurableCompletion
    }

    internal enum SignalARRRBackplaneTargetKind {
        Connections,
        All,
        Group,
        User
    }

    internal enum SignalARRRBackplaneGroupAction {
        Add,
        Remove
    }

    internal sealed class SignalARRRBackplaneEnvelope {
        public string OriginNodeId { get; set; } = string.Empty;
        public string? TargetNodeId { get; set; }
        public SignalARRRBackplaneEnvelopeKind Kind { get; set; }
        public string HubType { get; set; } = string.Empty;
        public SignalARRRBackplaneTargetKind TargetKind { get; set; } = SignalARRRBackplaneTargetKind.Connections;
        public string[] ConnectionIds { get; set; } = Array.Empty<string>();
        public string? GroupName { get; set; }
        public string? UserId { get; set; }
        public ServerRequestMessage? Message { get; set; }

        /// <summary>
        /// The SignalR method the receiving node sends the message under; null means the ordinary
        /// call path (<c>InvokeServerMessage</c>). Additive: an older node ignores the field and
        /// delivers a broadcast cancellation as a regular call, which the client then fails to
        /// resolve — degraded, not corrupted. Needed so a broadcast cancellation (N-4) can reach
        /// recipients on other nodes as <c>CancelTokenFromServer</c>.
        /// </summary>
        public string? SignalRMethod { get; set; }

        public Guid? RequestId { get; set; }
        public string? ResultType { get; set; }
        public string? ResultJson { get; set; }
        public string? ErrorMessage { get; set; }

        /// <summary>
        /// Serialized <see cref="Cocoar.SignalARRR.Common.HARRRError"/> of a failed remote invoke.
        /// Additive: older nodes send only <see cref="ErrorMessage"/>, which then rehydrates
        /// without a structured envelope. (<see cref="ErrorMessage"/> doubles as the
        /// single-result flag on request envelopes and stays untouched for that.)
        /// </summary>
        public string? ErrorJson { get; set; }
        public SignalARRRBackplaneGroupAction? GroupAction { get; set; }

        /// <summary>The subject an application event belongs to (<see cref="SignalARRRBackplaneEnvelopeKind.ClusterEvent"/>). Additive.</summary>
        public string? ClusterSubject { get; set; }

        /// <summary>The event, serialized by its subject's own serializer; the backplane never looks inside.</summary>
        public string? PayloadJson { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? InstanceId { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? DurableCallId { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DurableRequestMessage? DurableRequest { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DurableOutcome? DurableOutcome { get; set; }
    }

    internal sealed class SignalARRRConnectionRegistration {
        public string ConnectionId { get; set; } = string.Empty;
        public string NodeId { get; set; } = string.Empty;
        public string HubType { get; set; } = string.Empty;
        public string? UserId { get; set; }
        public string[] Groups { get; set; } = Array.Empty<string>();
        public SignalARRRConnectionAttribute[] Attributes { get; set; } = Array.Empty<SignalARRRConnectionAttribute>();
    }

    internal sealed class SignalARRRConnectionAttribute {
        public string Key { get; set; } = string.Empty;
        public string[] Values { get; set; } = Array.Empty<string>();
    }

    internal sealed class SignalARRRConnectionAttributeFilter {
        public string Key { get; set; } = string.Empty;
        public string? Value { get; set; }
    }

    internal sealed class SignalARRRBackplaneInvokeResult {
        public string ConnectionId { get; set; } = string.Empty;
        public object? Value { get; set; }
    }

    /// <summary>
    /// The distributed view of who is connected where. Implemented by the backplane package.
    /// </summary>
    /// <remarks>
    /// Internal on purpose: this and <see cref="ISignalARRRBackplane"/> are contracts between the
    /// server assembly and the first-party backplane package, not a supported extension point. They
    /// are registered with <c>TryAddSingleton</c> so that registration order cannot matter — read
    /// that as order-independence, not as an invitation to substitute your own (AF-3).
    /// <para>
    /// Opening them up is a deliberate decision, not a side effect: the shape below grew around
    /// Redis, <see cref="SignalARRRBackplaneEnvelope"/> is the inter-node wire format and publishing
    /// it would freeze it, and <c>LocalSignalARRRBackplaneDispatcher</c> — a concrete class — stands
    /// in the contract. A supported extension point would want a surface designed for the purpose.
    /// Internal is also the reversible direction: it can be opened later without breaking anyone.
    /// </para>
    /// </remarks>
    internal interface ISignalARRRConnectionRegistry {
        bool IsEnabled { get; }

        Task RegisterConnectionAsync(ClientContext clientContext, CancellationToken cancellationToken = default);

        Task<bool> RegisterInstanceAsync(string instanceId, string owner, string connectionId, int capacity, CancellationToken cancellationToken = default);

        Task<string?> FindInstanceConnectionIdAsync(string instanceId, CancellationToken cancellationToken = default);

        Task UnregisterConnectionAsync(string connectionId, CancellationToken cancellationToken = default);

        Task<SignalARRRConnectionRegistration?> FindConnectionAsync(string connectionId, CancellationToken cancellationToken = default);

        Task<IReadOnlyList<SignalARRRConnectionRegistration>> FindConnectionsAsync(
            Type hubType,
            string? groupName = null,
            string? userId = null,
            IReadOnlyList<SignalARRRConnectionAttributeFilter>? attributeFilters = null,
            CancellationToken cancellationToken = default);

        Task AddConnectionToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default);

        Task RemoveConnectionFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Moves calls and queries between nodes. Implemented by the backplane package.
    /// </summary>
    /// <remarks>Not a supported extension point — see <see cref="ISignalARRRConnectionRegistry"/>.</remarks>
    internal interface ISignalARRRBackplane {
        bool IsEnabled { get; }
        string NodeId { get; }

        Task PublishDispatchAsync(
            Type? hubType,
            SignalARRRBackplaneTargetKind targetKind,
            ServerRequestMessage message,
            IReadOnlyList<string>? connectionIds = null,
            string? groupName = null,
            string? userId = null,
            string? signalRMethodName = null,
            CancellationToken cancellationToken = default);

        Task<object?> InvokeConnectionAsync(
            Type? hubType,
            string connectionId,
            ServerRequestMessage message,
            Type resultType,
            CancellationToken cancellationToken = default);

        Task<IReadOnlyList<SignalARRRBackplaneInvokeResult>> InvokeQueryAsync(
            Type hubType,
            SignalARRRBackplaneTargetKind targetKind,
            ServerRequestMessage message,
            Type resultType,
            string? groupName = null,
            string? userId = null,
            bool singleResult = false,
            CancellationToken cancellationToken = default);

        Task PublishGroupCommandAsync(
            Type? hubType,
            string connectionId,
            string groupName,
            SignalARRRBackplaneGroupAction action,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// The nodes currently alive in the cluster, this one included. Empty when the backplane
        /// is disabled. Previously there was no way to ask (O-8).
        /// </summary>
        Task<IReadOnlyList<string>> GetActiveNodesAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Fans an application event out to the subject named <paramref name="subject"/> on every
        /// other node (<see cref="IClusterSubject{T}"/>). The payload is opaque to the backplane.
        /// </summary>
        Task PublishClusterEventAsync(string subject, string payloadJson, CancellationToken cancellationToken = default);

        Task PublishInstanceOnlineAsync(string instanceId);

        Task<bool> DeliverDurableCallAsync(string nodeId, string instanceId, string connectionId, string callId,
            DurableRequestMessage? request, CancellationToken cancellationToken);

        Task ForwardDurableOutcomeAsync(string nodeId, string instanceId, string connectionId, string callId,
            DurableOutcome outcome, CancellationToken cancellationToken);
    }

    /// <summary>
    /// Health surface of a backplane implementation, consumed by the SignalARRR health check.
    /// </summary>
    internal interface ISignalARRRBackplaneHealth {
        TimeSpan HeartbeatInterval { get; }

        /// <summary>When this node last wrote its heartbeat successfully; null before the first.</summary>
        DateTime? LastSuccessfulHeartbeatUtc { get; }

        /// <summary>The heartbeat loop died — nothing keeps this node registered anymore.</summary>
        bool HeartbeatLoopFaulted { get; }

        /// <summary>Round-trip to the backing store; null when unreachable.</summary>
        Task<TimeSpan?> PingAsync(CancellationToken cancellationToken = default);
    }

    internal sealed class DisabledSignalARRRBackplane : ISignalARRRBackplane {
        public bool IsEnabled => false;

        public string NodeId { get; } = Environment.MachineName;

        public Task PublishDispatchAsync(
            Type? hubType,
            SignalARRRBackplaneTargetKind targetKind,
            ServerRequestMessage message,
            IReadOnlyList<string>? connectionIds = null,
            string? groupName = null,
            string? userId = null,
            string? signalRMethodName = null,
            CancellationToken cancellationToken = default) {
            return Task.CompletedTask;
        }

        public Task<object?> InvokeConnectionAsync(
            Type? hubType,
            string connectionId,
            ServerRequestMessage message,
            Type resultType,
            CancellationToken cancellationToken = default) {
            throw new InvalidOperationException("SignalARRR backplane is not configured.");
        }

        public Task<IReadOnlyList<SignalARRRBackplaneInvokeResult>> InvokeQueryAsync(
            Type hubType,
            SignalARRRBackplaneTargetKind targetKind,
            ServerRequestMessage message,
            Type resultType,
            string? groupName = null,
            string? userId = null,
            bool singleResult = false,
            CancellationToken cancellationToken = default) {
            throw new InvalidOperationException("SignalARRR backplane is not configured.");
        }

        public Task PublishGroupCommandAsync(
            Type? hubType,
            string connectionId,
            string groupName,
            SignalARRRBackplaneGroupAction action,
            CancellationToken cancellationToken = default) {
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<string>> GetActiveNodesAsync(CancellationToken cancellationToken = default) {
            return Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        }

        public Task PublishClusterEventAsync(string subject, string payloadJson, CancellationToken cancellationToken = default) {
            return Task.CompletedTask;
        }

        public Task PublishInstanceOnlineAsync(string instanceId) => Task.CompletedTask;

        public Task<bool> DeliverDurableCallAsync(string nodeId, string instanceId, string connectionId, string callId,
            DurableRequestMessage? request, CancellationToken cancellationToken) => Task.FromResult(false);

        public Task ForwardDurableOutcomeAsync(string nodeId, string instanceId, string connectionId, string callId,
            DurableOutcome outcome, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    internal sealed class DisabledSignalARRRConnectionRegistry : ISignalARRRConnectionRegistry {
        private readonly object _instanceLock = new();
        private readonly Dictionary<string, (string Owner, string ConnectionId)> _instances = new(StringComparer.Ordinal);
        private int _anonymousInstances;

        public bool IsEnabled => false;

        public Task<bool> RegisterInstanceAsync(string instanceId, string owner, string connectionId, int capacity, CancellationToken cancellationToken = default) {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_instanceLock) {
                if (_instances.TryGetValue(instanceId, out var current)) {
                    if (current.Owner != owner) {
                        return Task.FromResult(false);
                    }

                    _instances[instanceId] = (owner, connectionId);
                    return Task.FromResult(true);
                }

                var anonymous = owner == ClientContext.AnonymousInstanceOwner;
                var count = anonymous ? _anonymousInstances : _instances.Count - _anonymousInstances;
                if (count >= capacity) {
                    return Task.FromResult(false);
                }

                _instances.Add(instanceId, (owner, connectionId));
                if (anonymous) {
                    _anonymousInstances++;
                }
                return Task.FromResult(true);
            }
        }

        public Task<string?> FindInstanceConnectionIdAsync(string instanceId, CancellationToken cancellationToken = default) {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_instanceLock) {
                return Task.FromResult(_instances.TryGetValue(instanceId, out var current) ? current.ConnectionId : null);
            }
        }

        public Task RegisterConnectionAsync(ClientContext clientContext, CancellationToken cancellationToken = default) {
            return Task.CompletedTask;
        }

        public Task UnregisterConnectionAsync(string connectionId, CancellationToken cancellationToken = default) {
            return Task.CompletedTask;
        }

        public Task<SignalARRRConnectionRegistration?> FindConnectionAsync(string connectionId, CancellationToken cancellationToken = default) {
            return Task.FromResult<SignalARRRConnectionRegistration?>(null);
        }

        public Task<IReadOnlyList<SignalARRRConnectionRegistration>> FindConnectionsAsync(
            Type hubType,
            string? groupName = null,
            string? userId = null,
            IReadOnlyList<SignalARRRConnectionAttributeFilter>? attributeFilters = null,
            CancellationToken cancellationToken = default) {
            return Task.FromResult<IReadOnlyList<SignalARRRConnectionRegistration>>(Array.Empty<SignalARRRConnectionRegistration>());
        }

        public Task AddConnectionToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) {
            return Task.CompletedTask;
        }

        public Task RemoveConnectionFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) {
            return Task.CompletedTask;
        }
    }
}
