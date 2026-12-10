using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Cocoar.SignalARRR.Client;
using Cocoar.SignalARRR.Common;
using Cocoar.SignalARRR.Common.Attributes;
using Cocoar.SignalARRR.Common.Exceptions;
using Cocoar.SignalARRR.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Cocoar.SignalARRR.IntegrationTests {

    // Hubs of their own: the logger category is the hub's type name, and no other test of the
    // process may have created a logger for it first.
    public class LoggerIsolationHub : HARRR {
        public LoggerIsolationHub(IServiceProvider serviceProvider) : base(serviceProvider) { }
    }

    [MessageName("LoggerIsolation")]
    public class LoggerIsolationMethods : ServerMethods<LoggerIsolationHub> {
        public string Fail() => throw new HARRRException("isolation_failed", "The isolation method failed.");
        public void FailVoid() => throw new HARRRException("isolation_failed", "The isolation method failed.");
    }

    public class ThrowingLoggerHub : HARRR {
        public ThrowingLoggerHub(IServiceProvider serviceProvider) : base(serviceProvider) { }
    }

    [MessageName("ThrowingLogger")]
    public class ThrowingLoggerMethods : ServerMethods<ThrowingLoggerHub> {
        public string Fail() => throw new HARRRException("logging_broken", "The method failed while logging was broken.");
        public void FailVoid() => throw new HARRRException("logging_broken", "The method failed while logging was broken.");
    }

    /// <summary>
    /// A host's logs go to that host's own logging providers, and a logging provider that throws
    /// never replaces the error a client receives (issue #105).
    /// </summary>
    public class LoggerIsolationTests {

        [Fact]
        public async Task A_second_host_logs_to_its_own_providers_and_its_client_receives_the_HARRRException() {
            var ct = TestContext.Current.CancellationToken;

            // Host A: its provider throws on every write once disposed, as the EventLog provider does.
            var providerA = new DisposableThrowingProvider();
            var hostA = await StartHostAsync<LoggerIsolationHub>("/signalr/isolation", () => providerA);
            try {
                await using var connectionA = await ConnectAsync(hostA, "/signalr/isolation", ct);
                await Assert.ThrowsAsync<HARRRRemoteException>(() => connectionA.InvokeCoreAsync<string>(
                    new ClientRequestMessage("LoggerIsolation.Fail"), ct));
                await connectionA.StopAsync(ct);
            } finally {
                await hostA.StopAsync(ct);
                hostA.Dispose();
            }
            Assert.True(providerA.IsDisposed);
            var entriesOfAAtDisposal = providerA.Entries.Count;

            // Host B, same process, same hub type.
            var providerB = new RecordingProvider();
            var hostB = await StartHostAsync<LoggerIsolationHub>("/signalr/isolation", () => providerB);
            try {
                await using var connectionB = await ConnectAsync(hostB, "/signalr/isolation", ct);

                var ex = await Assert.ThrowsAsync<HARRRRemoteException>(() => connectionB.InvokeCoreAsync<string>(
                    new ClientRequestMessage("LoggerIsolation.Fail"), ct));
                Assert.Equal("isolation_failed", ex.Code);
                Assert.Equal("The isolation method failed.", ex.Message);

                await connectionB.StopAsync(ct);
            } finally {
                await hostB.StopAsync(ct);
                hostB.Dispose();
            }

            Assert.Contains(providerB.Entries, e =>
                e.Category == typeof(LoggerIsolationHub).FullName && e.Level == LogLevel.Error);
            Assert.Equal(entriesOfAAtDisposal, providerA.Entries.Count);
        }

        [Fact]
        public async Task A_logging_provider_that_throws_does_not_replace_the_error_of_a_call() {
            var ct = TestContext.Current.CancellationToken;

            var host = await StartHostAsync<ThrowingLoggerHub>("/signalr/throwinglogger", () => new AlwaysThrowingProvider());
            try {
                await using var connection = await ConnectAsync(host, "/signalr/throwinglogger", ct);

                var withResult = await Assert.ThrowsAsync<HARRRRemoteException>(() => connection.InvokeCoreAsync<string>(
                    new ClientRequestMessage("ThrowingLogger.Fail"), ct));
                Assert.Equal("logging_broken", withResult.Code);
                Assert.Equal("The method failed while logging was broken.", withResult.Message);

                var withoutResult = await Assert.ThrowsAsync<HARRRRemoteException>(() => connection.InvokeCoreAsync(
                    new ClientRequestMessage("ThrowingLogger.FailVoid"), ct));
                Assert.Equal("logging_broken", withoutResult.Code);
                Assert.Equal("The method failed while logging was broken.", withoutResult.Message);

                await connection.StopAsync(ct);
            } finally {
                await host.StopAsync(ct);
                host.Dispose();
            }
        }

        private static async Task<IHost> StartHostAsync<THub>(string path, Func<ILoggerProvider> provider) where THub : HARRR {
            var host = new HostBuilder()
                .ConfigureWebHost(webBuilder => webBuilder
                    .UseKestrel()
                    .UseUrls("http://127.0.0.1:0")
                    .ConfigureServices(services => {
                        services.AddLogging(logging => {
                            logging.ClearProviders();
                            logging.SetMinimumLevel(LogLevel.Information);
                        });
                        // Created by the container, so the container disposes it with the host,
                        // as it does the EventLog provider.
                        services.AddSingleton(_ => provider());
                        services.AddRouting();
                        services.AddSignalR().AddJsonProtocol(options => {
                            options.PayloadSerializerOptions.PropertyNamingPolicy = null;
                            options.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter());
                        });
                        services.AddSignalARRR(builder => builder.AddServerMethodsFrom(typeof(THub).Assembly));
                    })
                    .Configure(app => {
                        app.UseRouting();
                        app.UseEndpoints(endpoints => endpoints.MapSignalARRRHub<THub>(path));
                    }))
                .Build();
            await host.StartAsync(TestContext.Current.CancellationToken);
            return host;
        }

        private static async Task<HARRRConnection> ConnectAsync(IHost host, string path, System.Threading.CancellationToken ct) {
            var url = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            var connection = HARRRConnection.Create(builder => builder.WithUrl($"{url}{path}"));
            await connection.StartAsync(ct);
            return connection;
        }

        private sealed record Entry(string Category, LogLevel Level);

        private class RecordingProvider : ILoggerProvider {
            public ConcurrentQueue<Entry> Entries { get; } = new();
            public bool IsDisposed { get; private set; }

            public ILogger CreateLogger(string categoryName) => new RecordingLogger(this, categoryName);

            public void Dispose() => IsDisposed = true;

            protected virtual void OnLog(string category, LogLevel level) => Entries.Enqueue(new Entry(category, level));

            private sealed class RecordingLogger(RecordingProvider provider, string category) : ILogger {
                public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
                public bool IsEnabled(LogLevel logLevel) => true;
                public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                    provider.OnLog(category, logLevel);
            }
        }

        /// <summary>Stands in for the EventLog provider: every write after disposal throws.</summary>
        private sealed class DisposableThrowingProvider : RecordingProvider {
            protected override void OnLog(string category, LogLevel level) {
                ObjectDisposedException.ThrowIf(IsDisposed, this);
                base.OnLog(category, level);
            }
        }

        /// <summary>
        /// A provider whose loggers fail on every warning or error SignalARRR writes; the host's own
        /// categories (Kestrel, SignalR) log normally.
        /// </summary>
        private sealed class AlwaysThrowingProvider : RecordingProvider {
            protected override void OnLog(string category, LogLevel level) {
                if (level >= LogLevel.Warning && category.StartsWith("Cocoar.SignalARRR", StringComparison.Ordinal)) {
                    throw new InvalidOperationException("The logging provider failed.");
                }
                base.OnLog(category, level);
            }
        }
    }
}
