using System.Collections.Concurrent;
using Cocoar.SignalARRR.Common.Constants;
using Microsoft.AspNetCore.SignalR;

namespace IntegrationTestServer {
    /// <summary>Lets a test cut the transport after the server accepted a result but before SignalR acknowledges it.</summary>
    internal sealed class DurableAckTestFilter : IHubFilter {
        private readonly ConcurrentDictionary<string, byte> _held = new();

        public async ValueTask<object?> InvokeMethodAsync(
            HubInvocationContext context, Func<HubInvocationContext, ValueTask<object?>> next) {
            var result = await next(context);
            if (context.HubMethodName == MethodNames.CompleteDurableCall
                && context.Hub is ReconnectHub reconnect
                && context.Context.GetHttpContext()?.Request.Query["holdDurableAck"].ToString() == "1"
                && reconnect.ClientContext.InstanceId is { } instanceId
                && _held.TryAdd(instanceId, 0)) {
                await Task.Delay(Timeout.InfiniteTimeSpan, context.Context.ConnectionAborted);
            }
            return result;
        }
    }
}
