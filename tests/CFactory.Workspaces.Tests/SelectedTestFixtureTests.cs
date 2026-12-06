using CFactory.Core;

namespace CFactory.Workspaces.Tests;

public sealed class SelectedTestFixtureTests
{
    [Fact]
    public async Task Discovery_reports_method_identity_separately_from_deceptive_display_names_without_running_tests()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "CFactory.slnx")))
            root = Directory.GetParent(root)?.FullName ?? throw new InvalidOperationException("Repository root not found");
        var fixture = Path.Combine(root, "tests", "SelectedTestFixtures", "First");
        var dir = Path.Combine(Path.GetTempPath(), "cf-discovery-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            foreach (var file in Directory.GetFiles(fixture)) File.Copy(file, Path.Combine(dir, Path.GetFileName(file)));
            var runner = new ProcessCommandRunner();
            var lines = new List<string>();
            var build = await runner.RunAsync(new("dotnet", ["build", "First.csproj", "--nologo"], dir, TimeSpan.FromMinutes(2)),
                s => { lines.Add(s); return Task.CompletedTask; }, default);
            Assert.True(build.ExitCode == 0 && !build.TimedOut, string.Join(Environment.NewLine, lines));
            lines.Clear();
            var sdks = await runner.RunAsync(new("dotnet", ["--list-sdks"], dir, TimeSpan.FromMinutes(1)),
                s => { lines.Add(s); return Task.CompletedTask; }, default);
            Assert.Equal(0, sdks.ExitCode);
            var sdk = lines.Where(s => s.StartsWith("10.") && s.Contains('[')).Last();
            var version = sdk.Split(' ')[0];
            var sdkDir = sdk[(sdk.IndexOf('[') + 1)..sdk.LastIndexOf(']')];
            var output = Path.Combine(dir, "bin", "Debug", "net10.0");
            var target = new SelectedTestDiscoveryTarget(Path.Combine(dir, "First.csproj"), "net10.0",
                Path.Combine(output, "First.dll"), Path.Combine(sdkDir, version, "vstest.console.dll"),
                Path.Combine(output, "xunit.runner.visualstudio.testadapter.dll"),
                "<RunSettings><RunConfiguration><TargetFrameworkVersion>.NETCoreApp,Version=v10.0</TargetFrameworkVersion></RunConfiguration></RunSettings>");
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
            Assert.False(File.Exists(Path.Combine(output, "executed.marker")));
            var invalid = await discovery.DiscoverAsync(target, "FullyQualifiedName~FixtureTests");
            Assert.False(invalid.Completed);
            Assert.NotNull(invalid.Error);
            var failed = await discovery.DiscoverAsync(target with { ConsolePath = Path.Combine(dir, "missing.dll") }, $"FullyQualifiedName={prefix}Exact");
            Assert.False(failed.Completed);
            Assert.NotNull(failed.Error);
        }
        finally { Directory.Delete(dir, true); }
    }
}
