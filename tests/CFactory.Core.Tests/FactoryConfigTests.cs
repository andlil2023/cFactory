using CFactory.Core;

namespace CFactory.Core.Tests;

public class FactoryConfigTests
{
    [Fact]
    public void Load_missing_file_gives_defaults()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "config.json");
        var config = FactoryConfig.Load(path);
        Assert.Equal(5080, config.ApiPort);
        Assert.Equal(8080, config.DashboardPort);
        Assert.Equal(1, config.MaxActiveRuns);
        Assert.Equal("claude", config.ClaudePath);
        Assert.Equal("haiku", config.ModelFor("summarise"));
    }

    [Fact]
    public void Save_then_Load_roundtrips()
    {
        var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "config.json");
        try
        {
            var config = new FactoryConfig
            {
                MaxActiveRuns = 3,
                Models = new() { ["summarise"] = "haiku", ["implement"] = "opus" },
            };
            config.Save(path);
            var loaded = FactoryConfig.Load(path);
            Assert.Equal(3, loaded.MaxActiveRuns);
            Assert.Equal(config.Models.OrderBy(p => p.Key), loaded.Models.OrderBy(p => p.Key));
            Assert.Equal("opus", loaded.ModelFor("implement"));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void ModelFor_unknown_role_throws()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => new FactoryConfig().ModelFor("reviewer"));
        Assert.Contains("reviewer", ex.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void DefaultDirectory_without_override_is_under_local_app_data(string? value)
    {
        using var _ = new EnvVar(FactoryConfig.HomeVariable, value);
        var expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "cFactory");
        Assert.Equal(expected, FactoryConfig.DefaultDirectory);
    }

    [Fact]
    public void DefaultDirectory_uses_CFACTORY_HOME_when_set()
    {
        var home = Path.Combine(Path.GetTempPath(), "cfactory-home-test");
        using var _ = new EnvVar(FactoryConfig.HomeVariable, home);
        Assert.Equal(home, FactoryConfig.DefaultDirectory);
    }

    private sealed class EnvVar : IDisposable
    {
        private readonly string _name;
        private readonly string? _previous;

        public EnvVar(string name, string? value)
        {
            _name = name;
            _previous = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, value);
        }

        public void Dispose() => Environment.SetEnvironmentVariable(_name, _previous);
    }
}
