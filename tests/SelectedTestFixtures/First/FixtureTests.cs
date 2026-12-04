using Xunit;

namespace SelectedTestFixtures.First;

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
}
