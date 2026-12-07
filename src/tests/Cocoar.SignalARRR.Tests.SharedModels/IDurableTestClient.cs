using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Cocoar.SignalARRR.Common.Attributes;
using Cocoar.SignalARRR.Contracts;

namespace Cocoar.SignalARRR.Tests.SharedModels {
    [SignalARRRContract]
    [MessageName("TestShared.IDurableTestClient")]
    public interface IDurableTestClient {
        [Durable]
        Task<string> Echo(string value);

        [Durable]
        Task<string> Run(string value, CancellationToken cancellationToken);

        [Durable]
        Task Finish();
    }

    [SignalARRRContract]
    public interface IDurableJsonTestClient {
        [Durable]
        Task<JsonElement> GetElement();

        [Durable]
        Task<object> GetObject();
    }
}
