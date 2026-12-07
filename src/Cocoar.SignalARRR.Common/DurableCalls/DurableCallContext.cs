using System.Threading;

namespace Cocoar.SignalARRR.Common {
    /// <summary>Context that flows through the execution of a durable handler.</summary>
    public static class DurableCallContext {
        private static readonly AsyncLocal<string?> CallId = new();

        /// <summary>The durable call identifier, if the current work is executing a durable handler.</summary>
        public static string? Current {
            get => CallId.Value;
            internal set => CallId.Value = value;
        }
    }
}
