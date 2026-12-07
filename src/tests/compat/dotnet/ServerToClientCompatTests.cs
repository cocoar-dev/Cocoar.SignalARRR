using System.Net.Http.Json;
using Cocoar.SignalARRR.Client;
using Microsoft.AspNetCore.SignalR.Client;
using TestShared;
using Xunit;

namespace Cocoar.SignalARRR.Compat.LegacyClient;

/// <summary>
/// Server-to-client calls of the published .NET client against the server of this checkout. A
/// failure here means a newer server breaks apps that still run the released client.
/// </summary>
public sealed class ServerToClientCompatTests : IAsyncLifetime {
    private static readonly string ServerUrl =
        Environment.GetEnvironmentVariable("SIGNALARRR_TEST_SERVER_URL")
        ?? throw new InvalidOperationException(
            "SIGNALARRR_TEST_SERVER_URL is not set; run scripts/run-integration-tests.sh compat.");

    private readonly HttpClient _http = new();
    private readonly TestClientMethods _clientMethods = new();
    private readonly DurableTestClient _durableClient = new();
    private HARRRConnection _connection = null!;

    public async ValueTask InitializeAsync() {
        var ct = TestContext.Current.CancellationToken;
        _connection = HARRRConnection.Create(builder => builder.WithUrl($"{ServerUrl}/signalr/testhub"));
        _connection.RegisterInterface<ITestClientMethods, TestClientMethods>(_clientMethods);
        _connection.RegisterInterface<IDurableTestClient, DurableTestClient>(_durableClient);
        await _connection.StartAsync(ct);
        await WaitForRegistrationAsync(ct);
    }

    public async ValueTask DisposeAsync() {
        await _connection.StopAsync();
        await _connection.DisposeAsync();
        _http.Dispose();
    }

    [Fact]
    public async Task TypedVoidCall_ReachesClient() {
        Assert.Equal("Sent", await TriggerAsync<string>("__test/trigger-client-typed-call"));
    }

    [Fact]
    public async Task CallWithResult_ReturnsClientValue() {
        Assert.Equal("compat-dotnet", await TriggerAsync<string>("__test/trigger-client-getbyid", ("id", "compat-dotnet")));
    }

    [Fact]
    public async Task CallWithListResult_ReturnsClientList() {
        Assert.Equal(
            new[] { "item-0", "item-1", "item-2" },
            await TriggerAsync<string[]>("__test/trigger-client-getcontent", ("count", "3")));
    }

    [Fact]
    public async Task StreamingCall_ReturnsAllItems() {
        Assert.Equal(new[] { 0, 1, 2, 3 }, await TriggerAsync<int[]>("__test/trigger-client-stream", ("count", "4")));
    }

    [Fact]
    public async Task ServerCancellation_ReachesClientToken() {
        await TriggerAsync<string>("__test/trigger-client-cancellation", ("delayMs", "200"));

        await WaitForAsync(() => _clientMethods.LastWaitSeconds != null, "the client to receive the Wait call");
        Assert.Equal(30, _clientMethods.LastWaitSeconds);
        await WaitForAsync(() => _clientMethods.WaitObservedCancellation, "the client's token to fire");
    }

    /// <summary>
    /// A [Durable] method called on a released client: it announces no durable-call capability, so
    /// the server must call it bound to the connection, as before, and get the result once.
    /// </summary>
    [Fact]
    public async Task DurableContractMethod_FallsBackToConnectionBoundCall() {
        Assert.Equal(
            "compat-durable-dotnet",
            await TriggerAsync<string>("__test/trigger-durable-legacy", ("value", "compat-durable-dotnet")));
        Assert.Equal(1, _durableClient.Calls);
    }

    private async Task<T> TriggerAsync<T>(string endpoint, params (string Name, string Value)[] parameters) {
        var ct = TestContext.Current.CancellationToken;
        var query = string.Join("&", parameters
            .Prepend(("connectionId", _connection.ConnectionId!))
            .Select(p => $"{p.Item1}={Uri.EscapeDataString(p.Item2)}"));
        using var response = await _http.PostAsync($"{ServerUrl}/{endpoint}?{query}", content: null, ct);
        if (!response.IsSuccessStatusCode) {
            Assert.Fail($"{endpoint} returned {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(ct)}");
        }

        var result = await response.Content.ReadFromJsonAsync<T>(ct);
        Assert.NotNull(result);
        return result;
    }

    private async Task WaitForRegistrationAsync(CancellationToken ct) {
        var connectionId = Uri.EscapeDataString(_connection.ConnectionId ?? string.Empty);
        for (var i = 0; i < 50; i++) {
            var body = await _http.GetStringAsync($"{ServerUrl}/__test/client-exists?connectionId={connectionId}", ct);
            if (body.Contains("true")) {
                return;
            }

            await Task.Delay(100, ct);
        }

        throw new TimeoutException("The client was not registered in the ClientManager within 5 seconds.");
    }

    private static async Task WaitForAsync(Func<bool> condition, string what) {
        var ct = TestContext.Current.CancellationToken;
        for (var i = 0; i < 100; i++) {
            if (condition()) {
                return;
            }

            await Task.Delay(50, ct);
        }

        Assert.Fail($"Timed out waiting for {what}.");
    }
}
