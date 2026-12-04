using CFactory.Core;

namespace CFactory.Core.Tests;

public sealed class SelectedTestInvocationTests
{
    [Fact]
    public void Binds_every_argument_to_discovery_target()
    {
        using var fixture = new Fixture();
        Assert.True(fixture.Build(out var command, out var error), error);
        Assert.NotNull(command);
        Assert.Equal("dotnet", command.FileName);
        Assert.Equal(new[] { fixture.Target.ConsolePath, fixture.Target.AssemblyPath, "/Framework:net10.0",
            "/Settings:" + fixture.Settings, "/TestAdapterPath:" + fixture.Adapters,
            "/TestCaseFilter:FullyQualifiedName=Example.Tests.Fact", "/Logger:trx;LogFileName=results.trx",
            "/ResultsDirectory:" + fixture.Root }, command.Args);
        Assert.Equal(fixture.Root, command.WorkingDirectory);
        Assert.Equal(TimeSpan.FromMinutes(1), command.Timeout);
    }

    [Theory]
    [InlineData("other.testadapter.dll")]
    [InlineData("nested/other.testadapter.dll")]
    public void Refuses_additional_adapter_at_any_depth(string name)
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Adapters, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");
        Assert.False(fixture.Build(out var command, out var error));
        Assert.Null(command);
        Assert.NotNull(error);
    }

    [Fact]
    public void Refuses_semicolon_and_missing_adapter_and_mismatched_settings()
    {
        using var fixture = new Fixture("adapters;other");
        Assert.False(fixture.Build(out var command, out _));
        Assert.Null(command);
        using var other = new Fixture();
        File.Delete(other.Target.AdapterPath);
        Assert.False(other.Build(out command, out _));
        Assert.Null(command);
        File.WriteAllText(other.Target.AdapterPath, "");
        File.WriteAllText(other.Settings, "different");
        Assert.False(other.Build(out command, out _));
        Assert.Null(command);
    }

    [Fact]
    public void Refuses_adapter_paths_hidden_in_settings()
    {
        using var fixture = new Fixture();
        var settings = fixture.Target.RunSettings.Replace("</RunConfiguration>",
            "<TestAdaptersPaths>elsewhere</TestAdaptersPaths></RunConfiguration>");
        File.WriteAllText(fixture.Settings, settings);
        Assert.False(SelectedTestInvocation.TryBuild(fixture.Target with { RunSettings = settings },
            "FullyQualifiedName=Example.Tests.Fact", fixture.Settings, fixture.Root, "results.trx",
            TimeSpan.FromMinutes(1), out var command, out _));
        Assert.Null(command);
    }

    [Fact]
    public void Refuses_unbounded_filter()
    {
        using var fixture = new Fixture();
        Assert.False(SelectedTestInvocation.TryBuild(fixture.Target, "FullyQualifiedName~Tests", fixture.Settings,
            fixture.Root, "results.trx", TimeSpan.FromMinutes(1), out var command, out _));
        Assert.Null(command);
    }

    [Fact]
    public void Refuses_conflicting_discovery_framework()
    {
        using var fixture = new Fixture();
        var settings = fixture.Target.RunSettings.Replace("v10.0", "v8.0");
        File.WriteAllText(fixture.Settings, settings);
        Assert.False(SelectedTestInvocation.TryBuild(fixture.Target with { RunSettings = settings },
            "FullyQualifiedName=Example.Tests.Fact", fixture.Settings, fixture.Root, "results.trx",
            TimeSpan.FromMinutes(1), out var command, out _));
        Assert.Null(command);
    }

    [Fact]
    public void Refuses_wildcard_assembly_source()
    {
        if (OperatingSystem.IsWindows()) return; // Windows cannot create this literal filename.
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "Tests*.dll");
        File.WriteAllText(path, "");
        File.WriteAllText(Path.Combine(fixture.Root, "TestsOther.dll"), "");
        Assert.False(SelectedTestInvocation.TryBuild(fixture.Target with { AssemblyPath = path },
            "FullyQualifiedName=Example.Tests.Fact", fixture.Settings, fixture.Root, "results.trx",
            TimeSpan.FromMinutes(1), out var command, out _));
        Assert.Null(command);
    }

    [Fact]
    public void Refuses_adapter_directory_changed_by_trimming()
    {
        if (OperatingSystem.IsWindows()) return; // Windows normalizes trailing spaces.
        using var fixture = new Fixture("adapters ");
        var other = Path.Combine(fixture.Root, "adapters");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "other.testadapter.dll"), "");
        Assert.False(fixture.Build(out var command, out _));
        Assert.Null(command);
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "cf-invocation-" + Guid.NewGuid().ToString("N"));
        public string Adapters { get; }
        public string Settings { get; }
        public SelectedTestDiscoveryTarget Target { get; }
        public Fixture(string adapterDirectory = "adapters")
        {
            Directory.CreateDirectory(Root);
            Adapters = Path.Combine(Root, adapterDirectory);
            Directory.CreateDirectory(Adapters);
            string Touch(string path, string content = "") { File.WriteAllText(path, content); return path; }
            const string settings = "<RunSettings><RunConfiguration><TargetFrameworkVersion>.NETCoreApp,Version=v10.0</TargetFrameworkVersion></RunConfiguration></RunSettings>";
            Settings = Touch(Path.Combine(Root, "settings.runsettings"), settings);
            Target = new(Touch(Path.Combine(Root, "test.csproj")), "net10.0",
                Touch(Path.Combine(Root, "test.dll")), Touch(Path.Combine(Root, "vstest.console.dll")),
                Touch(Path.Combine(Adapters, "xunit.testadapter.dll")), settings);
        }
        public bool Build(out CommandRequest? command, out string? error) => SelectedTestInvocation.TryBuild(Target,
            "FullyQualifiedName=Example.Tests.Fact", Settings, Root, "results.trx", TimeSpan.FromMinutes(1), out command, out error);
        public void Dispose() => Directory.Delete(Root, true);
    }
}
