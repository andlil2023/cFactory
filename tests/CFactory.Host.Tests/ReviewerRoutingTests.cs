using CFactory.Core;

namespace CFactory.Host.Tests;

public class ReviewerRoutingTests
{
    private static readonly ReviewerConfig[] Panel = [
        new() { Name = "acceptance" }, new() { Name = "code-quality" }, new() { Name = "test-coverage" },
        new() { Name = "edge-cases" }, new() { Name = "ui" }, new() { Name = "security" }];
    private static string[] Selected(string file) => ReviewerRouting.Select(Panel, [file], null).Where(d => d.Selected).Select(d => d.Name).ToArray();
    private static Specification Spec(string summary, params string[] criteria) => new(1, SpecificationOutcome.Clear, summary,
        criteria.Select((t, i) => new Criterion($"AC{i}", t, null, CriterionCheck.Test, null)).ToArray(), [], []);

    [Theory]
    [InlineData("README.md", "acceptance")]
    [InlineData("notes.txt", "acceptance")]
    [InlineData("docs/guide.rst", "acceptance")]
    [InlineData("tests/WidgetTests.cs", "acceptance,code-quality,test-coverage")]
    [InlineData("src/Widget.Tests/Widget.cs", "acceptance,code-quality,test-coverage")]
    [InlineData("src/widget.test.js", "acceptance,code-quality,test-coverage")]
    [InlineData("src/test_login.py", "acceptance,code-quality,test-coverage")]
    [InlineData("src/login.spec.ts", "acceptance,code-quality,test-coverage")]
    [InlineData("src/widget.SPEC.JS", "acceptance,code-quality,test-coverage")]
    [InlineData("src/testing_login.py", "acceptance,code-quality,test-coverage,edge-cases")]
    [InlineData("src/login.specification.ts", "acceptance,code-quality,test-coverage,edge-cases")]
    [InlineData("src/Contest.cs", "acceptance,code-quality,test-coverage,edge-cases")]
    [InlineData("src/WidgetUITests.cs", "acceptance,code-quality,test-coverage")]
    [InlineData("src/CFactory.Agents/pi-worker/session.mjs", "acceptance,code-quality,test-coverage,edge-cases")]
    [InlineData("src/CFactory.Dashboard/Components/ReviewPanelBlock.razor", "acceptance,code-quality,test-coverage,edge-cases,ui")]
    [InlineData("src/Widget.cs", "acceptance,code-quality,test-coverage,edge-cases")]
    [InlineData("src/View.xaml", "acceptance,code-quality,ui")]
    [InlineData("src/Auth/Login.cs", "acceptance,code-quality,test-coverage,edge-cases,security")]
    [InlineData("file.unknown", "acceptance,code-quality,security")]
    public void Default_exact_sets(string file, string expected) => Assert.Equal(expected.Split(','), Selected(file));

    [Theory]
    [InlineData("a.xaml")][InlineData("a.razor")][InlineData("a.cshtml")][InlineData("a.css")]
    [InlineData("a.html")][InlineData("a.tsx")][InlineData("a.jsx")][InlineData("Views/a.cs")][InlineData("x/Components/a.cs")]
    public void Ui_patterns(string file) => Assert.Contains("ui", Selected(file));

    [Theory]
    [InlineData("Auth.cs")][InlineData("Security.cs")][InlineData("Secret.cs")][InlineData("Credential.cs")]
    [InlineData("Token.cs")][InlineData("src/MyApi/a.cs")][InlineData("Process.cs")][InlineData("Command.cs")]
    [InlineData("a.json")][InlineData("a.config")][InlineData("a.yml")][InlineData("a.yaml")][InlineData("a.ps1")]
    public void Security_patterns(string file) => Assert.Contains("security", Selected(file));

    [Fact]
    public void Overrides_replace_defaults_and_use_rule_globs()
    {
        var ui = new ReviewerConfig { Name = "ui", Paths = ["custom*.cs"] };
        Assert.False(Assert.Single(ReviewerRouting.Select([ui], ["nested/view.xaml"], null)).Selected);
        Assert.True(Assert.Single(ReviewerRouting.Select([ui], ["CUSTOMThing.CS"], null)).Selected);
        Assert.False(Assert.Single(ReviewerRouting.Select([ui], ["nested/customThing.cs"], null)).Selected);
        Assert.True(Assert.Single(ReviewerRouting.Select([ui with { Paths = ["**/*.CS"] }], ["nested/a.cs"], null)).Selected);
        Assert.False(Assert.Single(ReviewerRouting.Select([ui with { Paths = [] }], ["view.xaml"], null)).Selected);
    }

    [Fact]
    public void Text_is_additive_and_only_eligible_names_are_considered()
    {
        Assert.Contains(ReviewerRouting.Select(Panel, ["README.md"], Spec("UI matters")), d => d.Name == "ui" && d.Selected);
        Assert.Contains(ReviewerRouting.Select(Panel, ["README.md"], Spec("neutral", "Check UI")), d => d.Name == "ui" && d.Selected);
        Assert.Contains(ReviewerRouting.Select(Panel, ["x.cs"], Spec("unrelated")), d => d.Name == "edge-cases" && d.Selected);
        Assert.DoesNotContain(ReviewerRouting.Select([Panel[0], Panel[4] with { Enabled = false }], ["README.md"], Spec("UI")), d => d.Name == "ui");
        Assert.DoesNotContain(ReviewerRouting.Select([Panel[0]], ["README.md"], Spec("security")), d => d.Name == "security");
        Assert.False(ReviewerRouting.Select(Panel, ["README.md"], Spec("building"))[4].Selected);
        Assert.True(Assert.Single(ReviewerRouting.Select([new ReviewerConfig { Name = "custom" }], ["README.md"], null)).Selected);
    }

    [Fact]
    public void Config_roundtrips_and_resolves_both_overrides()
    {
        var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "config.json");
            var repoPath = System.Text.Json.JsonSerializer.Serialize(dir);
            foreach (var (factoryMode, repoMode) in new[] { ("changed-files", "all"), ("all", "changed-files") })
            {
                File.WriteAllText(path, "{\"reviewRouting\":\"" + factoryMode + "\",\"reviewers\":[{\"name\":\"ui\",\"paths\":[\"*.cs\"]},{\"name\":\"acceptance\"}]," +
                    "\"repos\":{\"override\":{\"path\":" + repoPath + ",\"reviewRouting\":\"" + repoMode + "\"},\"inherit\":{\"path\":" + repoPath + "}}}");
                var config = ConfigLoader.Load(dir);
                Assert.Equal(repoMode, config.ReviewRoutingFor(config.Repos["override"]));
                Assert.Equal(factoryMode, config.ReviewRoutingFor(config.Repos["inherit"]));
                config.Save(path);
                var loaded = ConfigLoader.Load(dir);
                Assert.Equal(repoMode, loaded.ReviewRoutingFor(loaded.Repos["override"]));
                Assert.Equal(factoryMode, loaded.ReviewRoutingFor(loaded.Repos["inherit"]));
                Assert.Equal(new[] { "*.cs" }, loaded.Reviewers![0].Paths);
                Assert.Null(loaded.Reviewers[1].Paths);
            }
            File.WriteAllText(path, "{\"repos\":{\"default\":{\"path\":" + repoPath + "}}}");
            var defaults = ConfigLoader.Load(dir);
            Assert.Equal("all", defaults.ReviewRoutingFor(defaults.Repos["default"]));
            defaults.Save(path);
            defaults = ConfigLoader.Load(dir);
            Assert.Equal("all", defaults.ReviewRoutingFor(defaults.Repos["default"]));
            File.WriteAllText(path, "{\"reviewRouting\":\"invalid\"}");
            Assert.Throws<ConfigInvalidException>(() => ConfigLoader.Load(dir));
            var invalid = new FactoryConfig { Repos = new() { ["r"] = new RepoConfig { Path = dir, ReviewRouting = "invalid" } } };
            invalid.Save(path);
            Assert.Throws<ConfigInvalidException>(() => ConfigLoader.Load(dir));
        }
        finally { Directory.Delete(dir, true); }
    }
}
