using System;
using Cocoar.SignalARRR.Server;

namespace IntegrationTestServer {

    /// <summary>
    /// An exception type of the application, exposed in Program.cs with
    /// <c>ExposeException&lt;WorkflowException&gt;("workflow_invalid")</c>.
    /// </summary>
    public sealed class WorkflowException : Exception {
        public WorkflowException(string message) : base(message) { }
    }

    public partial class TestHub {
        // Called directly through SignalR, not through SignalARRR's invoke messages.
        public string ThrowWorkflowDirect() => throw new WorkflowException("Step 3 has no input.");
    }
}
