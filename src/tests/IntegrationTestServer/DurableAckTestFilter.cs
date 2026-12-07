using System.Collections.Concurrent;
using Cocoar.SignalARRR.Common.Constants;
using Microsoft.AspNetCore.SignalR;

namespace IntegrationTestServer {
    /// <summary>Injects a missing acknowledgement or a transient completion failure.</summary>
    internal sealed class DurableAckTestFilter : IHubFilter {
        private readonly ConcurrentDictionary<string, byte> _held = new();
        private readonly ConcurrentDictionary<string, byte> _rejected = new();

        public async ValueTask<object?> InvokeMethodAsync(
            HubInvocationContext context, Func<HubInvocationContext, ValueTask<object?>> next) {
            if (context.HubMethodName != MethodNames.CompleteDurableCall || context.Hub is not ReconnectHub reconnect
                || reconnect.ClientContext.InstanceId is not { } instanceId) {
                return await next(context);
            }

            var query = context.Context.GetHttpContext()?.Request.Query;
            if (query?["rejectDurableCompletionOnce"].ToString() == "1" && _rejected.TryAdd(instanceId, 0)) {
                throw new HubException("Simulated transient failure forwarding the outcome.");
            }

            var result = await next(context);
            if (query?["holdDurableAck"].ToString() == "1" && _held.TryAdd(instanceId, 0)) {
                await Task.Delay(Timeout.InfiniteTimeSpan, context.Context.ConnectionAborted);
            }
            return result;
        }
    }
}
