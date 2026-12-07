using Cocoar.SignalARRR.ProxyGenerator;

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

        /// <summary>Creates a proxy that addresses the instance through its current connection.</summary>
        public T GetTypedMethods<T>() where T : class =>
            ProxyCreator.CreateInstanceFromInterface<T>(new ClientInstanceProxyCreatorHelper(_clients, InstanceId));

        private SignalARRRConnectionSnapshot? GetConnection() =>
            SyncOverAsync.Run(() => _clients.FindInstanceConnectionAsync(InstanceId, null));
    }
}
