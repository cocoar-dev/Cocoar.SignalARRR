using System;
using System.Runtime.CompilerServices;
using Cocoar.SignalARRR.Server;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Cocoar.SignalARRR.Tests;

/// <summary>
/// The logger cache is per <see cref="ILoggerFactory"/>: a host never gets a logger of another
/// host's factory, and a disposed host's factory is not held (issue #105).
/// </summary>
public class LoggerCacheTests {

    [Fact]
    public void Two_factories_get_their_own_loggers_for_the_same_category() {
        var category = Guid.NewGuid().ToString();
        var factoryA = new CountingLoggerFactory();
        var factoryB = new CountingLoggerFactory();

        var loggerA = LoggerCache.For(Provider(factoryA), category);
        var loggerB = LoggerCache.For(Provider(factoryB), category);

        Assert.Same(factoryA, ((CountingLogger)loggerA).Factory);
        Assert.Same(factoryB, ((CountingLogger)loggerB).Factory);
    }

    [Fact]
    public void The_same_factory_creates_a_logger_once_per_category() {
        var category = Guid.NewGuid().ToString();
        var factory = new CountingLoggerFactory();
        var provider = Provider(factory);

        var first = LoggerCache.For(provider, category);
        var second = LoggerCache.For(provider, category);
        var third = LoggerCache.For(Provider(factory), category);

        Assert.Same(first, second);
        Assert.Same(first, third);
        Assert.Equal(1, factory.Created);
    }

    [Fact]
    public void Without_a_factory_the_NullLogger_is_returned_and_not_cached() {
        var category = Guid.NewGuid().ToString();
        var factory = new CountingLoggerFactory();

        Assert.Same(NullLogger.Instance, LoggerCache.For(new ServiceCollection().BuildServiceProvider(), category));
        Assert.Same(factory, ((CountingLogger)LoggerCache.For(Provider(factory), category)).Factory);
    }

    [Fact]
    public void The_cache_does_not_keep_a_factory_alive() {
        var factory = CacheLoggerOfNewFactory();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.False(factory.TryGetTarget(out _));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<ILoggerFactory> CacheLoggerOfNewFactory() {
        var factory = new CountingLoggerFactory();
        LoggerCache.For(Provider(factory), "LoggerCacheTests.Weak");
        return new WeakReference<ILoggerFactory>(factory);
    }

    private static IServiceProvider Provider(ILoggerFactory factory) =>
        new ServiceCollection().AddSingleton(factory).BuildServiceProvider();

    private sealed class CountingLoggerFactory : ILoggerFactory {
        public int Created { get; private set; }

        public ILogger CreateLogger(string categoryName) {
            Created++;
            return new CountingLogger(this);
        }

        public void AddProvider(ILoggerProvider provider) { }

        public void Dispose() { }
    }

    private sealed class CountingLogger(CountingLoggerFactory factory) : ILogger {
        public CountingLoggerFactory Factory { get; } = factory;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => false;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) { }
    }
}
