using CFactory.Core;

namespace CFactory.Workspaces.Tests;

[Collection("Selected test fixtures")]
public sealed class SelectedTestFixtureTests(SelectedTestFixtureBuild fixtures)
{
    [Fact]
    public async Task Discovery_reports_method_identity_separately_from_deceptive_display_names_without_running_tests()
    {
        var target = fixtures.Targets["First"];
        // The build is shared with the execution tests, which run fixture bodies; start from no marker.
        var marker = Path.Combine(Path.GetDirectoryName(target.AssemblyPath)!, "executed.marker");
        File.Delete(marker);
        const string prefix = "SelectedTestFixtures.First.FixtureTests.";
        var discovery = new SelectedTestDiscovery();
        var result = await discovery.DiscoverAsync(target, $"FullyQualifiedName={prefix}Collision|FullyQualifiedName={prefix}Missing");
        Assert.True(result.Completed, result.Error);
        Assert.Equal(target, result.Target);
        Assert.Equal(new[] { prefix + "Collision", prefix + "collision" }, result.Tests.Select(t => t.Method).OrderBy(s => s, StringComparer.Ordinal));
        Assert.Contains(result.Tests, t => t.Method == prefix + "collision" && t.DisplayName == prefix + "Missing");
        var exact = await discovery.DiscoverAsync(target, $"FullyQualifiedName={prefix}Exact");
        Assert.True(exact.Completed, exact.Error);
        Assert.Contains(exact.Tests, t => t.Method == prefix + "Exact" && t.DisplayName == "Custom display");
        var empty = await discovery.DiscoverAsync(target, $"FullyQualifiedName={prefix}Absent");
        Assert.True(empty.Completed, empty.Error);
        Assert.Empty(empty.Tests);
        Assert.False(File.Exists(marker));
        var invalid = await discovery.DiscoverAsync(target, "FullyQualifiedName~FixtureTests");
        Assert.False(invalid.Completed);
        Assert.NotNull(invalid.Error);
        var failed = await discovery.DiscoverAsync(target with { ConsolePath = Path.Combine(fixtures.Directory, "missing.dll") }, $"FullyQualifiedName={prefix}Exact");
        Assert.False(failed.Completed);
        Assert.NotNull(failed.Error);
    }
}
