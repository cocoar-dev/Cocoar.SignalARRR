using System;

namespace Cocoar.SignalARRR.Server {
    /// <summary>A client identified independently of its current connection.</summary>
    public sealed class ClientInstance {
        private readonly ClientManager _clients;

        internal ClientInstance(ClientManager clients, string instanceId) {
            _clients = clients;
            InstanceId = instanceId;
        }

        public string InstanceId { get; }

        /// <summary>Whether the current connection advertises support for durable calls.</summary>
        public bool SupportsDurableCalls => ClientManager.SupportsDurableCalls(GetConnection());

        /// <summary>Gets the typed methods of the current connection.</summary>
        public T GetTypedMethods<T>() where T : class {
            var connection = GetConnection() ?? throw new InvalidOperationException($"Client instance is offline: {InstanceId}");
            return _clients.CreateTypedMethodsProxy<T>(connection.ConnectionId);
        }

        private SignalARRRConnectionSnapshot? GetConnection() =>
            SyncOverAsync.Run(() => _clients.FindInstanceConnectionAsync(InstanceId, null));
    }
}
