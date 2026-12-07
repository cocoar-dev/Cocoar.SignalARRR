using System;
using System.Threading.Tasks;
using Cocoar.SignalARRR.Client;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Xunit;

namespace Cocoar.SignalARRR.IntegrationTests {
    [Collection("Simple")]
    public sealed class ClientInstanceReconnectTests(SignalARRRServerInstanceFixture fixture) {
        [Theory]
        [InlineData(null)]
        [InlineData("worker + / # ä")]
        public async Task InstanceIdSurvivesAutomaticReconnect(string? configuredId) {
            var ct = TestContext.Current.CancellationToken;
            await using var proxy = new SeverableTcpProxy(new Uri(fixture.ServerUrl));
            await using var connection = HARRRConnection.Create(builder => builder
                .WithUrl(new Uri(proxy.BaseAddress, "/signalr/reconnecthub?unrelated=keep"),
                    options => options.Transports = HttpTransportType.WebSockets)
                .WithAutomaticReconnect(), options => {
                    if (configuredId != null) {
                        options.WithClientInstanceId(configuredId);
                    }
                });

            var reconnected = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            connection.Reconnected += id => {
                reconnected.TrySetResult(id);
                return Task.CompletedTask;
            };
            await connection.StartAsync(ct);
            var firstConnection = connection.ConnectionId;
            var instance = await connection.InvokeAsync<string>("GetInstanceId", ct);
            if (configuredId == null) {
                Assert.True(Guid.TryParse(instance, out _));
            } else {
                Assert.Equal(configuredId, instance);
            }

            Assert.True(proxy.SeverAll() > 0);
            var nextConnection = await reconnected.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
            Assert.NotNull(nextConnection);
            Assert.NotEqual(firstConnection, nextConnection);
            Assert.Equal(instance, await connection.InvokeAsync<string>("GetInstanceId", ct));
            Assert.All(proxy.RequestLines, line => Assert.Contains("unrelated=keep", line));
        }
    }

    [Collection("Auth")]
    public sealed class ClientInstanceOwnershipTests(AuthTestServerFixture fixture) {
        [Fact]
        public async Task ASecondPrincipalCannotTakeAnInstanceEvenWhileItsOwnerIsOffline() {
            var ct = TestContext.Current.CancellationToken;
            var clients = fixture.Clients;
            var instanceId = Guid.NewGuid().ToString("N");
            Assert.Null(clients.GetInstance(instanceId));

            await using var owner = ConnectAs("owner", instanceId);
            await owner.StartAsync(ct);
            await owner.InvokeAsync<string>("GetName", ct);
            var instance = Assert.IsType<Server.ClientInstance>(clients.GetInstance(instanceId));
            Assert.True(instance.SupportsDurableCalls);
            Assert.Equal(owner.ConnectionId, Assert.Single(await clients.FindInstanceAsync<AuthTestHub>(instanceId, ct)).ConnectionId);
            await owner.StopAsync(ct);

            // StopAsync closes the client transport before the server necessarily unregisters it.
            var online = await clients.FindInstanceAsync<AuthTestHub>(instanceId, ct);
            for (var attempt = 0; online.Count > 0 && attempt < 100; attempt++) {
                await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
                online = await clients.FindInstanceAsync<AuthTestHub>(instanceId, ct);
            }
            if (online.Count > 0) {
                Assert.Fail($"Instance '{instanceId}' is still online on connection '{online[0].ConnectionId}' after StopAsync.");
            }

            await using var other = ConnectAs("other", instanceId);
            await other.StartAsync(ct);
            await other.InvokeAsync<string>("GetName", ct);
            Assert.NotNull(clients.GetInstance(instanceId));
            Assert.False(instance.SupportsDurableCalls);
            Assert.Empty(await clients.FindInstanceAsync<AuthTestHub>(instanceId, ct));

            await owner.StartAsync(ct);
            await owner.InvokeAsync<string>("GetName", ct);
            Assert.Equal(owner.ConnectionId, Assert.Single(await clients.FindInstanceAsync<AuthTestHub>(instanceId, ct)).ConnectionId);
        }

        private HARRRConnection ConnectAs(string user, string instanceId) =>
            HARRRConnection.Create(builder => builder.WithUrl($"{fixture.ServerUrl}/signalr/authtesthub", options => {
                options.Headers["Authorization"] = "Bearer test";
                options.Headers["X-Test-User"] = user;
            }), options => options.WithClientInstanceId(instanceId));
    }
}
