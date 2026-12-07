using Xunit;

namespace Cocoar.SignalARRR.Tests {
    public sealed class DurableContractGeneratorTests {
        [Theory]
        [InlineData("void Read();")]
        [InlineData("int Read();")]
        [InlineData("ValueTask Read();")]
        [InlineData("System.IO.Stream Read();")]
        [InlineData("Task<System.IO.MemoryStream> Read();")]
        [InlineData("Task<System.Collections.Generic.IAsyncEnumerable<string>> Read();")]
        [InlineData("System.Collections.Generic.IAsyncEnumerable<string> Read();")]
        [InlineData("Task Read(System.IO.Stream stream);")]
        public void InvalidSignatureIsAGeneratorError(string declaration) {
            var result = GeneratorHarness.Compile($$"""
                using System;
                using System.Threading.Tasks;
                using Cocoar.SignalARRR.Contracts;

                namespace DurableTest;
                [SignalARRRContract]
                public interface IInvalid {
                    [Durable] {{declaration}}
                }
                """);

            Assert.Contains(result.Errors, diagnostic => diagnostic.Id == "SIGNALARRR005");
        }

        [Fact]
        public void TaskMethodsWithAndWithoutAResultAreValid() {
            var result = GeneratorHarness.Compile("""
                using System.Threading;
                using System.Threading.Tasks;
                using Cocoar.SignalARRR.Contracts;

                namespace DurableTest;
                [SignalARRRContract]
                public interface IValid {
                    [Durable] Task Update(CancellationToken cancellationToken);
                    [Durable] Task<string?> Fetch(string query, CancellationToken cancellationToken);
                }
                """);
            Assert.Empty(result.Errors);
        }
    }
}
