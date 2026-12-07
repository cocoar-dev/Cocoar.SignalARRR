using TestShared;

namespace Cocoar.SignalARRR.Compat.LegacyClient;

public sealed class TestClientMethods : ITestClientMethods {
    public int? LastWaitSeconds { get; private set; }

    public bool WaitObservedCancellation { get; private set; }

    public void Nix() {
    }

    public List<string> GetContent(int count) =>
        Enumerable.Range(0, count).Select(i => $"item-{i}").ToList();

    public string GetById(string id) => id;

    public async Task<string> Wait(int seconds, CancellationToken cancellationToken) {
        LastWaitSeconds = seconds;
        try {
            await Task.Delay(TimeSpan.FromSeconds(seconds), cancellationToken);
            return "done";
        } catch (OperationCanceledException) {
            WaitObservedCancellation = true;
            throw;
        }
    }

    public async IAsyncEnumerable<int> StreamNumbers(int count) {
        for (var i = 0; i < count; i++) {
            await Task.Delay(10);
            yield return i;
        }
    }
}

public sealed class DurableTestClient : IDurableTestClient {
    private int _calls;

    /// <summary>How often the handler ran: the fallback must run it exactly once per call.</summary>
    public int Calls => Volatile.Read(ref _calls);

    public Task<string> Echo(string value) {
        Interlocked.Increment(ref _calls);
        return Task.FromResult(value);
    }
}
