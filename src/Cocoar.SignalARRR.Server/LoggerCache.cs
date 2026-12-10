using System;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cocoar.SignalARRR.Server {

    /// <summary>
    /// Logger cache per <see cref="ILoggerFactory"/>. <c>LoggerFactory.CreateLogger</c> serializes on
    /// a lock, and the message pipeline used to call it per message — every RPC on every connection
    /// queued on that one lock (P-1). Loggers are immutable and category names are types here, so
    /// one instance per factory and type is exactly right.
    /// <para>
    /// The cache is keyed by the factory, not by the process: a process that runs several hosts one
    /// after the other must give each host the loggers of its own factory, or the later hosts write
    /// to the disposed providers of the first. The weak table lets the factory of a disposed host,
    /// and its loggers, be collected.
    /// </para>
    /// </summary>
    internal static class LoggerCache {

        private static readonly ConditionalWeakTable<ILoggerFactory, ConcurrentDictionary<string, ILogger>> Cache = new();

        internal static ILogger For(IServiceProvider serviceProvider, Type type) =>
            For(serviceProvider, type.FullName!);

        internal static ILogger For(IServiceProvider serviceProvider, string category) {
            // No factory only means no ILoggerFactory was registered in THIS scope's provider: the
            // fallback is not cached, so a later resolution with logging configured gets its logger.
            var factory = serviceProvider.GetService<ILoggerFactory>();
            if (factory is null) {
                return NullLogger.Instance;
            }

            return Cache.GetValue(factory, static _ => new ConcurrentDictionary<string, ILogger>())
                .GetOrAdd(category, static (name, f) => f.CreateLogger(name), factory);
        }
    }
}
