using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Cocoar.SignalARRR.Common;
using Cocoar.SignalARRR.Tests.SharedModels;
using Microsoft.AspNetCore.SignalR.Client;
using Xunit;

namespace Cocoar.SignalARRR.Client.FullFramework.Tests {
    [Collection("FullFramework")]
    public sealed class DurableCallTests(ServerFixture fixture) {
        [Fact]
        public async Task DurableHandlerReturnsItsResultAndCallId() {
            var instanceId = Guid.NewGuid().ToString("N");
            var connection = HARRRConnection.Create(
                builder => builder.WithUrl($"{fixture.ServerUrl}/signalr/reconnecthub"),
                options => options.WithClientInstanceId(instanceId));
            var handler = new Handler();
            connection.RegisterInterface<IDurableTestClient, Handler>(handler);
            try {
                await connection.StartAsync();
                Assert.True(await connection.InvokeAsync<bool>("IsDurableInstance"));

                using var http = new HttpClient();
                using var response = await http.PostAsync($"{fixture.ServerUrl}/__test/durable-call?instanceId={instanceId}&value=full-framework", null);
                response.EnsureSuccessStatusCode();
                Assert.Equal("full-framework", JsonSerializer.Deserialize<string>(await response.Content.ReadAsStringAsync()));
                Assert.NotNull(handler.CallId);
            } finally {
                await connection.DisposeAsync();
            }
        }

        private sealed class Handler : IDurableTestClient {
            public string CallId { get; private set; }

            public Task<string> Echo(string value) {
                CallId = DurableCallContext.Current;
                return Task.FromResult(value);
            }

            public Task<string> Run(string value, CancellationToken cancellationToken) => Echo(value);

            public Task Finish() => Task.CompletedTask;
        }
    }
}
