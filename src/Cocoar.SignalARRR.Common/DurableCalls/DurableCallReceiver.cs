using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Cocoar.SignalARRR.Common.Exceptions;
using Microsoft.AspNetCore.SignalR;

namespace Cocoar.SignalARRR.Common {
    /// <summary>The shared durable receive path used by the two .NET clients.</summary>
    internal sealed class DurableCallReceiver : IDisposable {
        private static readonly ConditionalWeakTable<IDurableCallStore, StoreState> StoreStates = new();
        private static readonly TimeSpan UnknownDeadlineRetention = TimeSpan.FromHours(1);

        private readonly IDurableCallStore _store;
        private readonly StoreState _state;
        private readonly CancellationTokenSource _lifetime = new();
        private readonly CancellationToken _lifetimeToken;
        private readonly JsonSerializerOptions _json;
        private readonly Func<DurableRequestMessage, CancellationToken, Task<object?>> _invoke;
        private readonly Func<string, DurableOutcome, Task> _report;
        private readonly Action<Exception> _logFailure;
        private int _disposed;

        public DurableCallReceiver(IDurableCallStore store, JsonSerializerOptions json,
            Func<DurableRequestMessage, CancellationToken, Task<object?>> invoke,
            Func<string, DurableOutcome, Task> report, Action<Exception> logFailure) {
            _store = store;
            _state = StoreStates.GetValue(store, _ => new StoreState());
            _json = json;
            _invoke = invoke;
            _report = report;
            _logFailure = logFailure;
            _lifetimeToken = _lifetime.Token;
        }

        // SignalR awaits one-way handlers on its receive loop. An invocation may take hours and
        // sends a hub invoke of its own for the acknowledgement, so neither path can run there.
        public void Receive(DurableRequestMessage request) => _ = Task.Run(() => ObserveAsync(() => RunAsync(request)));

        public void Cancel(string callId) => _ = Task.Run(() => ObserveAsync(() => CancelAsync(callId)));

        public Task ReconcileAsync() => ObserveAsync(async () => {
            var completed = await _store.GetCompletedAsync().ConfigureAwait(false);
            foreach (var (callId, outcome) in completed) {
                await ReportAsync(callId, outcome).ConfigureAwait(false);
            }
        });

        private async Task RunAsync(DurableRequestMessage request) {
            var callId = request.CallId;
            RunningCall? newCall = null;
            RunningCall? otherCall = null;
            DurableOutcome? outcome = null;

            await _state.Gate.WaitAsync().ConfigureAwait(false);
            try {
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                _state.Prune(now);
                if (_lifetimeToken.IsCancellationRequested || request.Deadline <= now || _state.Terminal.ContainsKey(callId)) {
                    return;
                }

                _state.Deadlines[callId] = request.Deadline;
                var state = await _store.GetAsync(callId).ConfigureAwait(false);
                if (state == null) {
                    var remaining = Math.Min(request.Deadline - now, int.MaxValue);
                    await _store.MarkRunningAsync(callId).ConfigureAwait(false);
                    var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken);
                    cancellation.CancelAfter((int)remaining);
                    newCall = new RunningCall(this, cancellation);
                    _state.Running.Add(callId, newCall);
                } else if (state.Outcome != null) {
                    outcome = state.Outcome;
                } else if (_state.Running.TryGetValue(callId, out var running) && running.Receiver != this) {
                    otherCall = running;
                }
            } finally {
                _state.Gate.Release();
            }

            if (newCall != null) {
                outcome = await ExecuteAsync(request, newCall).ConfigureAwait(false);
            } else if (otherCall != null) {
                outcome = await otherCall.Outcome.Task.ConfigureAwait(false);
            }

            if (outcome != null) {
                await ReportAsync(callId, outcome).ConfigureAwait(false);
            }
        }

        private async Task<DurableOutcome?> ExecuteAsync(DurableRequestMessage request, RunningCall running) {
            var previous = DurableCallContext.Current;
            DurableOutcome? outcome = null;
            try {
                DurableCallContext.Current = request.CallId;
                running.Cancellation.Token.ThrowIfCancellationRequested();
                var result = await _invoke(request, running.Cancellation.Token).ConfigureAwait(false);
                outcome = new DurableOutcome {
                    ResultJson = result == null ? "null" : JsonSerializer.Serialize(result, _json.GetTypeInfo(result.GetType()))
                };
            } catch (Exception exception) when (!running.Cancellation.IsCancellationRequested) {
                outcome = new DurableOutcome { Error = HandlerError(exception) };
            } catch (Exception) when (running.Cancellation.IsCancellationRequested) {
                // Cancellation can surface as an application exception. Discard its outcome.
            } finally {
                DurableCallContext.Current = previous;
            }

            await _state.Gate.WaitAsync().ConfigureAwait(false);
            try {
                _state.Running.Remove(request.CallId);
                var serverCancelled = _state.Terminal.ContainsKey(request.CallId);
                if (running.Cancellation.IsCancellationRequested || serverCancelled) {
                    outcome = null;
                    // Closing this wrapper does not cancel the pending server call. Preserve
                    // its running claim so reusing the store cannot repeat the handler's effects.
                    if (!_lifetimeToken.IsCancellationRequested || serverCancelled ||
                        request.Deadline <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) {
                        await _store.RemoveAsync(request.CallId).ConfigureAwait(false);
                    }
                } else if (outcome != null) {
                    await _store.MarkCompletedAsync(request.CallId, outcome).ConfigureAwait(false);
                }
                running.Outcome.TrySetResult(outcome);
                return outcome;
            } finally {
                running.Outcome.TrySetResult(null);
                running.Cancellation.Dispose();
                _state.Gate.Release();
            }
        }

        private async Task CancelAsync(string callId) {
            CancellationTokenSource? cancellation = null;
            await _state.Gate.WaitAsync().ConfigureAwait(false);
            try {
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                _state.Prune(now);
                _state.Terminal[callId] = _state.GetDeadline(callId, now);
                if (_state.Running.TryGetValue(callId, out var running)) {
                    cancellation = running.Cancellation;
                }
                await _store.RemoveAsync(callId).ConfigureAwait(false);
            } finally {
                _state.Gate.Release();
            }

            // User cancellation callbacks may run arbitrary code. Call them outside the store lock.
            try {
                cancellation?.Cancel();
            } catch (ObjectDisposedException) {
                // The handler finished while cancellation was being delivered.
            }
        }

        private async Task ReportAsync(string callId, DurableOutcome outcome) {
            await _state.Gate.WaitAsync().ConfigureAwait(false);
            try {
                if (_state.Terminal.ContainsKey(callId) || _lifetimeToken.IsCancellationRequested) {
                    return;
                }
            } finally {
                _state.Gate.Release();
            }

            try {
                await _report(callId, outcome).ConfigureAwait(false);
            } catch (Exception exception) {
                _logFailure(exception);
                return;
            }

            await _state.Gate.WaitAsync().ConfigureAwait(false);
            try {
                await _store.RemoveAsync(callId).ConfigureAwait(false);
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                _state.Prune(now);
                _state.Terminal[callId] = _state.GetDeadline(callId, now);
                _state.Deadlines.Remove(callId);
            } finally {
                _state.Gate.Release();
            }
        }

        private async Task ObserveAsync(Func<Task> action) {
            try {
                await action().ConfigureAwait(false);
            } catch (Exception exception) {
                _logFailure(exception);
            }
        }

        private static HARRRError HandlerError(Exception exception) {
            if (exception is HARRRRemoteException remote) {
                return remote.Error;
            }

            if (exception is HubException hubException) {
                return HARRRError.Parse(hubException);
            }

            var code = exception switch {
                MethodResolutionException resolution => resolution.Code,
                OperationCanceledException => HARRRErrorCodes.Cancelled,
                _ => HARRRErrorCodes.Internal
            };
            return new HARRRError { Version = 1, Code = code, Message = exception.Message, Type = exception.GetType().Name };
        }

        public void Dispose() {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) {
                return;
            }

            try {
                _lifetime.Cancel();
            } catch (AggregateException exception) {
                _logFailure(exception);
            } finally {
                _lifetime.Dispose();
            }
        }

        private sealed class RunningCall {
            public RunningCall(DurableCallReceiver receiver, CancellationTokenSource cancellation) {
                Receiver = receiver;
                Cancellation = cancellation;
            }

            public DurableCallReceiver Receiver { get; }
            public CancellationTokenSource Cancellation { get; }
            public TaskCompletionSource<DurableOutcome?> Outcome { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private sealed class StoreState {
            public SemaphoreSlim Gate { get; } = new(1, 1);
            public Dictionary<string, RunningCall> Running { get; } = new(StringComparer.Ordinal);
            public Dictionary<string, long> Deadlines { get; } = new(StringComparer.Ordinal);
            public Dictionary<string, long> Terminal { get; } = new(StringComparer.Ordinal);

            public long GetDeadline(string callId, long now) =>
                Deadlines.TryGetValue(callId, out var deadline)
                    ? Math.Max(deadline, now)
                    : now + (long)UnknownDeadlineRetention.TotalMilliseconds;

            private long _nextPrune;

            public void Prune(long now) {
                if (now < _nextPrune) {
                    return;
                }
                _nextPrune = now + 1000;

                foreach (var id in Terminal.Where(entry => entry.Value <= now).Select(entry => entry.Key).ToArray()) {
                    Terminal.Remove(id);
                }
                foreach (var id in Deadlines.Where(entry => entry.Value <= now).Select(entry => entry.Key).ToArray()) {
                    Deadlines.Remove(id);
                }
            }
        }
    }
}
