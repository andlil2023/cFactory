using CFactory.Core;

namespace CFactory.Workspaces.Tests;

// Copies tests/SelectedTestFixtures to a temporary folder and builds it once for every class in the collection.
// Building Second also builds First through its project reference, so one SDK build serves discovery and execution.
public sealed class SelectedTestFixtureBuild : IAsyncLifetime
{
    public const string RunSettings =
        "<RunSettings><RunConfiguration><TargetFrameworkVersion>.NETCoreApp,Version=v10.0</TargetFrameworkVersion></RunConfiguration></RunSettings>";

    public string Directory { get; } = Path.Combine(Path.GetTempPath(), "cf-selected-fixtures-" + Guid.NewGuid().ToString("N"));
    public Dictionary<string, SelectedTestDiscoveryTarget> Targets { get; } = [];

    public async Task InitializeAsync()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "CFactory.slnx")))
            root = System.IO.Directory.GetParent(root)?.FullName ?? throw new InvalidOperationException("Repository root not found");
        System.IO.Directory.CreateDirectory(Directory);
        var runner = new ProcessCommandRunner();
        var lines = new List<string>();
        await runner.RunAsync(new("dotnet", ["--list-sdks"], Directory, TimeSpan.FromMinutes(1)),
            s => { lines.Add(s); return Task.CompletedTask; }, default);
        var sdk = lines.Last(s => s.StartsWith("10.") && s.Contains('['));
        var console = Path.Combine(sdk[(sdk.IndexOf('[') + 1)..sdk.LastIndexOf(']')], sdk.Split(' ')[0], "vstest.console.dll");
        foreach (var name in new[] { "First", "Second" })
        {
            var projectDir = Path.Combine(Directory, name);
            System.IO.Directory.CreateDirectory(projectDir);
            foreach (var file in System.IO.Directory.GetFiles(Path.Combine(root, "tests", "SelectedTestFixtures", name)))
                File.Copy(file, Path.Combine(projectDir, Path.GetFileName(file)));
        }

        lines.Clear();
        var build = await runner.RunAsync(new("dotnet", ["build", "Second.csproj", "--nologo", "-nodeReuse:false", "-p:UseSharedCompilation=false"],
            Path.Combine(Directory, "Second"), TimeSpan.FromMinutes(3)), s => { lines.Add(s); return Task.CompletedTask; }, default);
        Assert.True(build.ExitCode == 0 && !build.TimedOut, string.Join(Environment.NewLine, lines));
        foreach (var name in new[] { "First", "Second" })
        {
            var projectDir = Path.Combine(Directory, name);
            var output = Path.Combine(projectDir, "bin", "Debug", "net10.0");
            Targets[name] = new(Path.Combine(projectDir, name + ".csproj"), "net10.0", Path.Combine(output, name + ".dll"), console,
                Path.Combine(output, "xunit.runner.visualstudio.testadapter.dll"), RunSettings);
        }
    }

    public Task DisposeAsync()
    {
        System.IO.Directory.Delete(Directory, true);
        return Task.CompletedTask;
    }
}

[CollectionDefinition("Selected test fixtures")]
public sealed class SelectedTestFixtureCollection : ICollectionFixture<SelectedTestFixtureBuild>;
