using Xunit;

namespace SelectedTestFixtures.First;

public static class SharedContract
{
    public static string Reply() => "delivered";
}

public class FixtureTests
{
    private static void Executed() => File.WriteAllText(Path.Combine(Path.GetDirectoryName(typeof(FixtureTests).Assembly.Location)!, "executed.marker"), "executed");
    [Fact(DisplayName = "Custom display")]
    public void Exact() => Executed();
    [Fact]
    public void Collision() => Executed();
    [Fact(DisplayName = "SelectedTestFixtures.First.FixtureTests.Missing")]
    public void collision() => Executed();
    [Fact]
    public void Unrelated() => Executed();
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Rows(int value) => Assert.True(value > 0);
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void FailingRows(int value) => Assert.Equal(1, value);
    [Fact(Skip = "Deliberate fixture skip")]
    public void Skipped() { }
    [Fact]
    public void Failure() => Assert.True(false, "Deliberate fixture failure");
}
