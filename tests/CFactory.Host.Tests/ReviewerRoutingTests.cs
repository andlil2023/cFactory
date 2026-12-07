using System.Text.Json;
using CFactory.Core;

namespace CFactory.Host.Tests;

public class ReviewerRoutingTests
{
    [Fact]
    public void Old_routing_keys_load_but_are_not_saved_or_used_to_select_reviewers()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "config.json");
            File.WriteAllText(path, JsonSerializer.Serialize(new
            {
                reviewRouting = "changed-files",
                reviewers = new[] { new { name = "ui", paths = new[] { "src/UI/**" } } },
                repos = new { example = new { path = dir.FullName, reviewRouting = "changed-files" } }
            }));
            var config = ConfigLoader.Load(dir.FullName);
            Assert.Equal("ui", Assert.Single(config.ReviewersFor(config.Repos["example"])).Name);
            config.Save(path);
            using var saved = JsonDocument.Parse(File.ReadAllText(path));
            Assert.False(saved.RootElement.TryGetProperty("reviewRouting", out _));
            Assert.False(saved.RootElement.GetProperty("repos").GetProperty("example").TryGetProperty("reviewRouting", out _));
            Assert.False(saved.RootElement.GetProperty("reviewers")[0].TryGetProperty("paths", out _));
        }
        finally { dir.Delete(true); }
    }
}
