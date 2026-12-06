using System.Linq;
using Xunit;

namespace Cocoar.SignalARRR.Tests;

/// <summary>
/// A contract may live in the global namespace: its proxy and dispatcher then go into the namespace
/// <c>SignalARRR</c>, as those of <c>Some.Namespace.IContract</c> go into <c>Some.Namespace.SignalARRR</c>.
/// </summary>
public class GlobalNamespaceContractTests {

    private const string Contract = GeneratorHarness.Usings + @"
using Cocoar.SignalARRR.Contracts;

[SignalARRRContract]
public interface IAgentHost {
    Task<string> Echo(string text);
}
";

    [Fact]
    public void A_contract_in_the_global_namespace_compiles() {
        var result = GeneratorHarness.Compile(Contract);

        Assert.True(!result.Errors.Any(), string.Join("\n", result.Errors.Select(d => d.ToString())));
        Assert.NotNull(result.Assembly!.GetType("SignalARRR.AgentHostProxy"));
        Assert.NotNull(result.Assembly.GetType("SignalARRR.AgentHostDispatcher"));
    }
}
