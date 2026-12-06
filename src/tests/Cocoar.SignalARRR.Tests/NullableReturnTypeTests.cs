using System.Linq;
using Xunit;

namespace Cocoar.SignalARRR.Tests;

/// <summary>
/// The generated proxy implements a contract with the nullability its methods declare: a return type that may be
/// null stays nullable in the proxy, so a caller is not told that an answer can never be null.
/// </summary>
public class NullableReturnTypeTests {

    private const string Contract = GeneratorHarness.Usings + @"
using System.Collections.Generic;
using Cocoar.SignalARRR.Contracts;

namespace NullableProbe;

public sealed record Item(string Name);

[SignalARRRContract]
public interface IMaybe {
    Task<Item?> Find(string name);
    Task<Item> Get(string name);
    Item? FindNow(string name);
    Task<string?[]> Names();
    IAsyncEnumerable<Item?> Stream();
}
";

    [Fact]
    public void A_nullable_return_type_stays_nullable_in_the_proxy() {
        var result = GeneratorHarness.Compile(Contract);

        Assert.Empty(result.Errors);
        // CS8613/CS8766: the proxy's return type differs in nullability from the contract it implements.
        // CS8619: what the proxy returns differs in nullability from its own return type.
        var nullability = result.Diagnostics.Where(d => d.Id is "CS8613" or "CS8766" or "CS8619" or "CS8603").ToArray();
        Assert.True(nullability.Length == 0, string.Join("\n", nullability.Select(d => d.ToString())));
    }
}
