using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Cocoar.SignalARRR.Common {
    public sealed class InMemoryDurableCallStore : IDurableCallStore {
        private readonly ConcurrentDictionary<string, DurableCallState> _calls = new(StringComparer.Ordinal);

        public ValueTask<DurableCallState?> GetAsync(string callId) =>
            new(_calls.TryGetValue(callId, out var state) ? state : null);

        public ValueTask MarkRunningAsync(string callId) {
            _calls.TryAdd(callId, new DurableCallState());
            return default;
        }

        public ValueTask MarkCompletedAsync(string callId, DurableOutcome outcome) {
            _calls[callId] = new DurableCallState(outcome);
            return default;
        }

        public ValueTask RemoveAsync(string callId) {
            _calls.TryRemove(callId, out _);
            return default;
        }

        public ValueTask<IReadOnlyList<(string CallId, DurableOutcome Outcome)>> GetCompletedAsync() =>
            new(_calls.Where(call => call.Value.Outcome != null)
                .Select(call => (call.Key, call.Value.Outcome!))
                .ToArray());
    }
}
