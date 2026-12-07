using System;
using System.Text.Json.Serialization;

namespace Cocoar.SignalARRR.Common {
    /// <summary>A server-to-client invocation that can be delivered again after reconnecting.</summary>
    public sealed class DurableRequestMessage {
        [JsonPropertyName("CallId")]
        public string CallId { get; set; } = "";

        [JsonPropertyName("Method")]
        public string Method { get; set; } = "";

        [JsonPropertyName("Arguments")]
        public object[] Arguments { get; set; } = Array.Empty<object>();

        /// <summary>The absolute deadline in Unix milliseconds.</summary>
        [JsonPropertyName("Deadline")]
        public long Deadline { get; set; }
    }

    /// <summary>A serialized result, or the handler error that takes its place.</summary>
    public sealed class DurableOutcome {
        [JsonPropertyName("ResultJson")]
        public string? ResultJson { get; set; }

        [JsonPropertyName("Error")]
        public HARRRError? Error { get; set; }
    }
}
