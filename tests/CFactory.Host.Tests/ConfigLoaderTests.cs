namespace CFactory.Host.Tests;

public sealed class ConfigLoaderTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "cfactory-config-" + Guid.NewGuid().ToString("N"));

    public ConfigLoaderTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, true);

    private ConfigInvalidException LoadInvalid(string json)
    {
        File.WriteAllText(ConfigLoader.ConfigPath(_directory), json);
        return Assert.Throws<ConfigInvalidException>(() => ConfigLoader.Load(_directory));
    }

    private string Reason(string json) =>
        LoadInvalid(json).Message[$"Config file is invalid: {ConfigLoader.ConfigPath(_directory)}: ".Length..];

    [Fact]
    public void Repos_null_is_refused() =>
        Assert.Equal("repos must not be null.", Reason("""{ "repos": null }"""));

    [Fact]
    public void A_null_repository_entry_is_refused() =>
        Assert.Equal("repos.cfactory must not be null.", Reason("""{ "repos": { "cfactory": null } }"""));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(@"repos\\cfactory")]
    [InlineData(@"\\repos\\cfactory")]
    [InlineData(@"C:repos\\cfactory")]
    public void A_repository_path_that_is_not_absolute_is_refused(string path) =>
        Assert.Equal("repos.cfactory.path must be an absolute path.",
            Reason($$"""{ "repos": { "cfactory": { "path": "{{path}}", "baseBranch": "main" } } }"""));

    [Fact]
    public void A_null_repository_path_is_refused() =>
        Assert.Equal("repos.cfactory.path must be an absolute path.",
            Reason("""{ "repos": { "cfactory": { "path": null, "baseBranch": "main" } } }"""));

    [Theory]
    [InlineData("\"\"")]
    [InlineData("\"  \"")]
    [InlineData("null")]
    public void An_empty_base_branch_is_refused(string baseBranch) =>
        Assert.Equal("repos.cfactory.baseBranch must not be empty.",
            Reason($$"""{ "repos": { "cfactory": { "path": "C:\\repos\\cfactory", "baseBranch": {{baseBranch}} } } }"""));

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void An_empty_repository_name_is_refused(string name) =>
        Assert.Equal("repos must not contain an empty repository name.",
            Reason($$"""{ "repos": { "{{name}}": { "path": "C:\\repos\\cfactory", "baseBranch": "main" } } }"""));

    [Fact]
    public void A_valid_config_with_two_repositories_loads()
    {
        File.WriteAllText(ConfigLoader.ConfigPath(_directory), """
            {
              "repos": {
                "cfactory": { "path": "C:\\repos\\cFactory", "baseBranch": "main" },
                "other": { "path": "D:\\src\\other", "baseBranch": "develop" }
              }
            }
            """);

        var config = ConfigLoader.Load(_directory);

        Assert.Equal(2, config.Repos.Count);
        Assert.Equal(@"C:\repos\cFactory", config.Repos["cfactory"].Path);
        Assert.Equal("develop", config.Repos["other"].BaseBranch);
    }
}
