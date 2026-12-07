using System.Threading.Tasks;
using Cocoar.SignalARRR.Server;
using Xunit;

namespace Cocoar.SignalARRR.Tests {
    public sealed class ClientInstanceRegistryTests {
        [Fact]
        public async Task CapacityLimitsNewClaimsWithoutReleasingExistingOwners() {
            var registry = new DisabledSignalARRRConnectionRegistry();
            var anonymous = ClientContext.AnonymousInstanceOwner;

            Assert.True(await registry.RegisterInstanceAsync("worker", anonymous, "first", capacity: 1));
            Assert.False(await registry.RegisterInstanceAsync("other", anonymous, "rejected", capacity: 1));
            Assert.Null(await registry.FindInstanceConnectionIdAsync("other"));
            Assert.True(await registry.RegisterInstanceAsync("worker", anonymous, "second", capacity: 1));
            Assert.False(await registry.RegisterInstanceAsync("worker", "user:alice", "rejected", capacity: 1));
            Assert.Equal("second", await registry.FindInstanceConnectionIdAsync("worker"));
            Assert.True(await registry.RegisterInstanceAsync("other", "user:alice", "accepted", capacity: 1));
        }
    }
}
