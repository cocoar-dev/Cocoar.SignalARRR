using System;

namespace Cocoar.SignalARRR.Contracts {
    /// <summary>
    /// Allows an awaited server-to-client call to survive the loss of its connection when
    /// the server addresses a client instance that supports durable calls.
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, Inherited = false)]
    public sealed class DurableAttribute : Attribute {
    }
}
