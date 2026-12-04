using Xunit;

// Deliberately shares a fully qualified identity across two different projects.
namespace SelectedTestFixtures.First;

public class FixtureTests
{
    [Fact]
    public void Exact() { }
    [Fact]
    public void Unrelated() => Assert.True(false, "Unrelated test must never run");
}
