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
}
