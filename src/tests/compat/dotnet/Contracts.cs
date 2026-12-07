using Cocoar.SignalARRR.Contracts;

// Client-side copies of the server's contracts, declared as an app built on the published client
// declares them. The wire name of a server-to-client call is "<Namespace>.<Interface>|<Method>",
// so namespace and interface names must equal the server's; only the methods called here are listed.
namespace TestShared {

    [SignalARRRContract]
    public interface ITestClientMethods {
        void Nix();

        List<string> GetContent(int count);

        string GetById(string id);

        Task<string> Wait(int seconds, CancellationToken cancellationToken);

        IAsyncEnumerable<int> StreamNumbers(int count);
    }

    /// <summary>
    /// The server marks <c>Echo</c> as <c>[Durable]</c>. A released client knows no such marker: it
    /// registers the plain method under the same wire name, and the server must fall back to the
    /// connection-bound call for it.
    /// </summary>
    [SignalARRRContract]
    public interface IDurableTestClient {
        Task<string> Echo(string value);
    }
}
