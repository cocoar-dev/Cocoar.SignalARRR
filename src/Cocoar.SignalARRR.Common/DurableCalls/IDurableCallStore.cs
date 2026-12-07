using System.Collections.Generic;
using System.Threading.Tasks;

namespace Cocoar.SignalARRR.Common {
    /// <summary>Client-side state for durable invocations. Completed outcomes stay here until acknowledged.</summary>
    public interface IDurableCallStore {
        ValueTask<DurableCallState?> GetAsync(string callId);
        ValueTask MarkRunningAsync(string callId);
        ValueTask MarkCompletedAsync(string callId, DurableOutcome outcome);
        ValueTask RemoveAsync(string callId);
        ValueTask<IReadOnlyList<(string CallId, DurableOutcome Outcome)>> GetCompletedAsync();
    }

    /// <summary>A known invocation. It is running while no completed outcome is present.</summary>
    public sealed class DurableCallState {
        public DurableCallState(DurableOutcome? outcome = null) {
            Outcome = outcome;
        }

        public DurableOutcome? Outcome { get; }
    }
}
