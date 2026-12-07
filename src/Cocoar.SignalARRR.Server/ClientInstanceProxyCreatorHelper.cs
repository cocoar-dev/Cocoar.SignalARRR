using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Cocoar.SignalARRR.Common.Serialization;
using Cocoar.SignalARRR.ProxyGenerator;
using Microsoft.Extensions.DependencyInjection;

namespace Cocoar.SignalARRR.Server {
    internal sealed class ClientInstanceProxyCreatorHelper : ProxyCreatorHelper {
        private readonly ClientManager _clients;
        private readonly string _instanceId;

        public ClientInstanceProxyCreatorHelper(ClientManager clients, string instanceId) {
            _clients = clients;
            _instanceId = instanceId;
        }

        private async Task<ProxyCreatorHelper> CurrentAsync(CancellationToken cancellationToken) {
            var connection = await _clients.FindInstanceConnectionAsync(_instanceId, null, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Client instance is offline: {_instanceId}");
            return _clients.CreateConnectionHelper(connection.ConnectionId);
        }

        public override void Send(string methodName, IEnumerable<object> arguments, string[] genericArguments, CancellationToken cancellationToken = default) =>
            SyncOverAsync.Run(() => SendAsync(methodName, arguments, genericArguments, cancellationToken));

        public override async Task SendAsync(string methodName, IEnumerable<object> arguments, string[] genericArguments, CancellationToken cancellationToken = default) =>
            await (await CurrentAsync(cancellationToken).ConfigureAwait(false))
                .SendAsync(methodName, arguments, genericArguments, cancellationToken).ConfigureAwait(false);

        public override T Invoke<T>(string methodName, IEnumerable<object> arguments, string[] genericArguments, CancellationToken cancellationToken = default) =>
            SyncOverAsync.Run(() => InvokeAsync<T>(methodName, arguments, genericArguments, cancellationToken));

        public override async Task<T> InvokeAsync<T>(string methodName, IEnumerable<object> arguments, string[] genericArguments, CancellationToken cancellationToken = default) =>
            await (await CurrentAsync(cancellationToken).ConfigureAwait(false))
                .InvokeAsync<T>(methodName, arguments, genericArguments, cancellationToken).ConfigureAwait(false);

        public override IAsyncEnumerable<T> StreamAsync<T>(
            string methodName, IEnumerable<object> arguments, string[] genericArguments, CancellationToken cancellationToken = default) =>
            SyncOverAsync.Run(() => CurrentAsync(cancellationToken)).StreamAsync<T>(methodName, arguments, genericArguments, cancellationToken);

        public override async Task<T> InvokeDurableAsync<T>(
            string methodName, IEnumerable<object> arguments, CancellationToken cancellationToken, string[]? genericArguments = null) {
            ServerToClientGenericArguments.Reject(methodName, genericArguments ?? Array.Empty<string>());
            var args = arguments.ToArray();
            var result = await Registry.InvokeAsync(_instanceId, methodName, args, async (id, ct) =>
                await _clients.CreateConnectionHelper(id)
                    .InvokeAsync<T>(methodName, args, Array.Empty<string>(), ct).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
            if (result.Outcome == null) {
                return (T)result.LegacyResult!;
            }

            var json = result.Outcome.ResultJson ?? "null";
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (typeof(T).IsInstanceOfType(root)) {
                return (T)(object)root.Clone();
            }

            var serializer = _clients.ServiceProvider.GetRequiredService<IProtocolSerializer>();
            return (T)serializer.ConvertTo(root, typeof(T))!;
        }

        public override async Task InvokeDurableAsync(
            string methodName, IEnumerable<object> arguments, CancellationToken cancellationToken, string[]? genericArguments = null) {
            ServerToClientGenericArguments.Reject(methodName, genericArguments ?? Array.Empty<string>());
            var args = arguments.ToArray();
            await Registry.InvokeAsync(_instanceId, methodName, args, async (id, ct) => {
                await _clients.CreateConnectionHelper(id)
                    .SendAsync(methodName, args, Array.Empty<string>(), ct).ConfigureAwait(false);
                return null;
            }, cancellationToken).ConfigureAwait(false);
        }

        private DurableCallRegistry Registry => _clients.ServiceProvider.GetRequiredService<DurableCallRegistry>();
    }
}
