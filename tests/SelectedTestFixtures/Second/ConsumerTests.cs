using Xunit;

namespace SelectedTestFixtures.Second;

public sealed class ConsumerTests
{
    [Fact]
    public void Shared_contract_regression() => Assert.Equal("delivered", First.SharedContract.Reply());
}
