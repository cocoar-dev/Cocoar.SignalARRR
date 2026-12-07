using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Cocoar.SignalARRR.Client;
using Cocoar.SignalARRR.Common;
using Cocoar.SignalARRR.Tests.SharedModels;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Xunit;

namespace Cocoar.SignalARRR.IntegrationTests {
    [Collection("Simple")]
    public sealed class DurableCallTests(SignalARRRServerInstanceFixture fixture) {
        private static readonly TimeSpan TestDeadline = TimeSpan.FromSeconds(25);

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ReconnectDeliversOneResultEvenIfTheTransportDropsBeforeTheAcknowledgement(bool loseAcknowledgement) {
            var ct = TestContext.Current.CancellationToken;
            await using var proxy = new SeverableTcpProxy(new Uri(fixture.ServerUrl));
            using var http = new HttpClient();
            var instanceId = Guid.NewGuid().ToString("N");
            var handler = new Handler();
            var store = new RecordingStore();
            var url = new Uri(proxy.BaseAddress, loseAcknowledgement ? "/signalr/reconnecthub?holdDurableAck=1" : "/signalr/reconnecthub");
            await using var connection = Connect(url, instanceId, handler, store);
            var reconnected = ListenForReconnect(connection);

            await connection.StartAsync(ct);
            Assert.True(await connection.InvokeAsync<bool>("IsDurableInstance", ct));
            var originalId = connection.ConnectionId;
            var serverCall = CallAsync(http, instanceId, ct);
            await handler.Entered.Task.WaitAsync(TestDeadline, ct);

            if (loseAcknowledgement) {
                handler.Release.TrySetResult(true);
                using var firstResponse = await serverCall.WaitAsync(TestDeadline, ct);
                Assert.Equal("value", await firstResponse.Content.ReadFromJsonAsync<string>(ct));
                Assert.Single(await store.GetCompletedAsync());
                Assert.False(store.Acknowledged.Task.IsCompleted);
            }

            Assert.True(proxy.SeverAll() > 0);
            var newId = await reconnected.Task.WaitAsync(TestDeadline, ct);
            Assert.NotEqual(originalId, newId);
            Assert.True(await connection.InvokeAsync<bool>("IsDurableInstance", ct));

            if (!loseAcknowledgement) {
                Assert.False(serverCall.IsCompleted);
                Assert.False(handler.ObservedCancellation.Task.IsCompleted);
                handler.Release.TrySetResult(true);
                using var response = await serverCall.WaitAsync(TestDeadline, ct);
                Assert.Equal("value", await response.Content.ReadFromJsonAsync<string>(ct));
            }

            await store.Acknowledged.Task.WaitAsync(TestDeadline, ct);
            Assert.Empty(await store.GetCompletedAsync());
            Assert.Equal(1, handler.Calls);
            Assert.NotNull(handler.CallId);
        }

        [Theory]
        [InlineData(null, HARRRErrorCodes.Timeout)]
        [InlineData(800, HARRRErrorCodes.Cancelled)]
        public async Task DeadlineAndCallerCancellationEndTheHandler(int? cancelAfterMs, string errorCode) {
            var ct = TestContext.Current.CancellationToken;
            using var http = new HttpClient();
            var instanceId = Guid.NewGuid().ToString("N");
            var handler = new Handler();
            await using var connection = Connect(new Uri($"{fixture.ServerUrl}/signalr/reconnecthub"), instanceId, handler);
            await connection.StartAsync(ct);
            Assert.True(await connection.InvokeAsync<bool>("IsDurableInstance", ct));

            var call = CallAsync(http, instanceId, ct, cancelAfterMs.HasValue ? $"&cancelAfterMs={cancelAfterMs}" : "");
            await handler.Entered.Task.WaitAsync(TestDeadline, ct);
            using var response = await call.WaitAsync(TestDeadline, ct);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            Assert.Equal(errorCode, (await response.Content.ReadFromJsonAsync<HARRRError>(ct))?.Code);
            await handler.ObservedCancellation.Task.WaitAsync(TestDeadline, ct);
            Assert.Equal(1, handler.Calls);

            // The test server allows one retained call per instance. A delivered cancellation
            // must free it promptly, even if the original deadline is still far away.
            for (var attempt = 0; attempt < 20; attempt++) {
                using var next = await CallAsync(http, instanceId, ct, "&method=echo");
                if (next.IsSuccessStatusCode) {
                    Assert.Equal("value", await next.Content.ReadFromJsonAsync<string>(ct));
                    return;
                }
                Assert.Equal(HARRRErrorCodes.DurableLimitReached, (await next.Content.ReadFromJsonAsync<HARRRError>(ct))?.Code);
                await Task.Delay(50, ct);
            }
            Assert.Fail("The server kept a completed cancellation in the instance's pending-call limit.");
        }

        [Theory]
        [InlineData("element")]
        [InlineData("object")]
        public async Task JsonResultsRemainReadableAfterTheServerProxyReturns(string method) {
            var ct = TestContext.Current.CancellationToken;
            using var http = new HttpClient();
            var instanceId = Guid.NewGuid().ToString("N");
            await using var connection = Connect(new Uri($"{fixture.ServerUrl}/signalr/reconnecthub"), instanceId, new Handler());
            connection.RegisterInterface<IDurableJsonTestClient>(new JsonHandler());
            await connection.StartAsync(ct);
            Assert.True(await connection.InvokeAsync<bool>("IsDurableInstance", ct));

            using var response = await CallAsync(http, instanceId, ct, $"&method={method}");
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            Assert.Equal("durable", result.GetProperty("value").GetString());
        }

        [Fact]
        public async Task HandlerErrorsAndTaskWithoutResultAreAcknowledged() {
            var ct = TestContext.Current.CancellationToken;
            using var http = new HttpClient();
            var instanceId = Guid.NewGuid().ToString("N");
            var handler = new Handler { EchoFailure = new InvalidOperationException("cannot echo") };
            var store = new RecordingStore();
            await using var connection = Connect(new Uri($"{fixture.ServerUrl}/signalr/reconnecthub"), instanceId, handler, store);
            await connection.StartAsync(ct);
            Assert.True(await connection.InvokeAsync<bool>("IsDurableInstance", ct));

            using var error = await CallAsync(http, instanceId, ct, "&method=echo");
            Assert.Equal(HttpStatusCode.UnprocessableEntity, error.StatusCode);
            var remote = await error.Content.ReadFromJsonAsync<HARRRError>(ct);
            Assert.Equal(HARRRErrorCodes.Internal, remote?.Code);
            Assert.Equal("cannot echo", remote?.Message);
            await store.Acknowledged.Task.WaitAsync(TestDeadline, ct);

            var finishing = CallAsync(http, instanceId, ct, "&method=finish");
            await handler.Entered.Task.WaitAsync(TestDeadline, ct);
            Assert.False(finishing.IsCompleted);
            handler.Release.TrySetResult(true);
            using var response = await finishing.WaitAsync(TestDeadline, ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        [Fact]
        public async Task OfflineCallsWaitForTheInstanceAndCancellationIsDeliveredWhenItReturns() {
            var ct = TestContext.Current.CancellationToken;
            using var http = new HttpClient();
            var instanceId = Guid.NewGuid().ToString("N");
            var handler = new Handler();
            await using var connection = Connect(new Uri($"{fixture.ServerUrl}/signalr/reconnecthub"), instanceId, handler);
            await connection.StartAsync(ct);
            Assert.True(await connection.InvokeAsync<bool>("IsDurableInstance", ct));
            await connection.StopAsync(ct);
            await WaitForOfflineAsync(http, instanceId, ct);

            var call = CallAsync(http, instanceId, ct, "&cancelAfterMs=2000");
            Assert.False(handler.Entered.Task.IsCompleted);
            await connection.StartAsync(ct);
            await handler.Entered.Task.WaitAsync(TestDeadline, ct);
            await connection.StopAsync(ct);
            await WaitForOfflineAsync(http, instanceId, ct);

            using var response = await call.WaitAsync(TestDeadline, ct);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            Assert.Equal(HARRRErrorCodes.Cancelled, (await response.Content.ReadFromJsonAsync<HARRRError>(ct))?.Code);
            Assert.False(handler.ObservedCancellation.Task.IsCompleted);

            await connection.StartAsync(ct);
            await handler.ObservedCancellation.Task.WaitAsync(TestDeadline, ct);
            Assert.Equal(1, handler.Calls);
        }

        [Fact]
        public async Task ReusingTheStoreAfterDisposalDoesNotRepeatAnInterruptedHandler() {
            var ct = TestContext.Current.CancellationToken;
            using var http = new HttpClient();
            var instanceId = Guid.NewGuid().ToString("N");
            var url = new Uri($"{fixture.ServerUrl}/signalr/reconnecthub");
            var store = new RecordingStore();
            var original = new Handler();
            var replacementHandler = new Handler();
            Task<HttpResponseMessage> call;
            await using (var connection = Connect(url, instanceId, original, store)) {
                await connection.StartAsync(ct);
                Assert.True(await connection.InvokeAsync<bool>("IsDurableInstance", ct));
                call = CallAsync(http, instanceId, ct, "&cancelAfterMs=2500");
                await original.Entered.Task.WaitAsync(TestDeadline, ct);
            }

            await original.ObservedCancellation.Task.WaitAsync(TestDeadline, ct);
            await Task.WhenAny(store.Acknowledged.Task, Task.Delay(150, ct));
            Assert.False(store.Acknowledged.Task.IsCompleted);
            Assert.NotNull(await store.GetAsync(original.CallId!));

            await using var replacement = Connect(url, instanceId, replacementHandler, store);
            await replacement.StartAsync(ct);
            Assert.True(await replacement.InvokeAsync<bool>("IsDurableInstance", ct));
            using var response = await call.WaitAsync(TestDeadline, ct);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            Assert.Equal(HARRRErrorCodes.Cancelled, (await response.Content.ReadFromJsonAsync<HARRRError>(ct))?.Code);
            Assert.Equal(1, original.Calls);
            Assert.Equal(0, replacementHandler.Calls);
        }

        private async Task WaitForOfflineAsync(HttpClient client, string instanceId, CancellationToken ct) {
            for (var attempt = 0; attempt < 50; attempt++) {
                var connections = await client.GetFromJsonAsync<Server.SignalARRRConnectionSnapshot[]>(
                    $"{fixture.ServerUrl}/__test/client-instance?instanceId={instanceId}", ct);
                if (connections is { Length: 0 }) {
                    return;
                }
                await Task.Delay(50, ct);
            }
            Assert.Fail("The server did not observe the disconnect.");
        }

        [Fact]
        public async Task LegacyInstanceCallStaysBoundToTheOriginalConnection() {
            var ct = TestContext.Current.CancellationToken;
            await using var proxy = new SeverableTcpProxy(new Uri(fixture.ServerUrl));
            using var http = new HttpClient();
            var instanceId = Guid.NewGuid().ToString("N");
            var handler = new Handler();
            var hub = new HubConnectionBuilder().WithUrl(
                new Uri(proxy.BaseAddress, $"/signalr/reconnecthub?{Cocoar.SignalARRR.Common.Constants.ClientInstanceHandshake.InstanceParameter}={instanceId}"),
                o => o.Transports = HttpTransportType.WebSockets).WithAutomaticReconnect().Build();
            await using var connection = HARRRConnection.Create(hub);
            connection.RegisterInterface<IDurableTestClient>(handler);
            var reconnected = ListenForReconnect(connection);
            await connection.StartAsync(ct);
            Assert.False(await connection.InvokeAsync<bool>("IsDurableInstance", ct));

            var call = CallAsync(http, instanceId, ct);
            await handler.Entered.Task.WaitAsync(TestDeadline, ct);
            Assert.True(proxy.SeverAll() > 0);
            using var response = await call.WaitAsync(TestDeadline, ct);
            Assert.False(response.IsSuccessStatusCode);
            await reconnected.Task.WaitAsync(TestDeadline, ct);
            Assert.False(await connection.InvokeAsync<bool>("IsDurableInstance", ct));
            handler.Release.TrySetResult(true);
            Assert.Equal(1, handler.Calls);
            Assert.Null(handler.CallId);
        }

        private Task<HttpResponseMessage> CallAsync(HttpClient client, string instanceId, CancellationToken ct, string query = "") =>
            client.PostAsync($"{fixture.ServerUrl}/__test/durable-call?instanceId={instanceId}&value=value{query}", null, ct);

        private static HARRRConnection Connect(Uri url, string id, Handler handler, IDurableCallStore? store = null) {
            var connection = HARRRConnection.Create(builder => builder
                .WithUrl(url, options => options.Transports = HttpTransportType.WebSockets)
                .WithAutomaticReconnect(), options => {
                    options.WithClientInstanceId(id);
                    if (store != null) {
                        options.WithDurableCallStore(store);
                    }
                });
            connection.RegisterInterface<IDurableTestClient>(handler);
            return connection;
        }

        private static TaskCompletionSource<string?> ListenForReconnect(HARRRConnection connection) {
            var reconnected = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            connection.Reconnected += id => {
                reconnected.TrySetResult(id);
                return Task.CompletedTask;
            };
            return reconnected;
        }

        private sealed class Handler : IDurableTestClient {
            public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource<bool> ObservedCancellation { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _calls;
            public int Calls => Volatile.Read(ref _calls);
            public string? CallId { get; private set; }
            public Exception? EchoFailure { get; init; }

            public Task<string> Echo(string value) =>
                EchoFailure == null ? Task.FromResult(value) : Task.FromException<string>(EchoFailure);

            public async Task<string> Run(string value, CancellationToken cancellationToken) {
                Interlocked.Increment(ref _calls);
                CallId = DurableCallContext.Current;
                Entered.TrySetResult(true);
                try {
                    await Release.Task.WaitAsync(cancellationToken);
                    return value;
                } catch (OperationCanceledException) {
                    ObservedCancellation.TrySetResult(true);
                    throw;
                }
            }

            public async Task Finish() {
                Entered.TrySetResult(true);
                await Release.Task;
            }
        }

        private sealed class JsonHandler : IDurableJsonTestClient {
            public Task<JsonElement> GetElement() {
                using var document = JsonDocument.Parse("""{ "value": "durable" }""");
                return Task.FromResult(document.RootElement.Clone());
            }

            public async Task<object> GetObject() => await GetElement();
        }

        private sealed class RecordingStore : IDurableCallStore {
            private readonly InMemoryDurableCallStore _inner = new();
            public TaskCompletionSource<bool> Acknowledged { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public ValueTask<DurableCallState?> GetAsync(string callId) => _inner.GetAsync(callId);
            public ValueTask MarkRunningAsync(string callId) => _inner.MarkRunningAsync(callId);
            public ValueTask MarkCompletedAsync(string callId, DurableOutcome outcome) => _inner.MarkCompletedAsync(callId, outcome);
            public ValueTask<IReadOnlyList<(string CallId, DurableOutcome Outcome)>> GetCompletedAsync() => _inner.GetCompletedAsync();

            public async ValueTask RemoveAsync(string callId) {
                await _inner.RemoveAsync(callId);
                Acknowledged.TrySetResult(true);
            }
        }
    }
}
