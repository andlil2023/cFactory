using System.Text.Json;
using CFactory.Core;
using CFactory.Core.Tests;

namespace CFactory.Host.Tests;

public sealed class ConfigLoaderTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "cfactory-config-" + Guid.NewGuid().ToString("N"));

    public ConfigLoaderTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, true);

    [Fact]
    public void Automatic_final_review_repair_defaults_off_when_config_is_missing()
    {
        Assert.False(ConfigLoader.Load(_directory).AutoFinalReviewRepair);
    }

    [Theory]
    [InlineData("{}", false)]
    [InlineData("{\"maxReviewRounds\":4}", false)]
    [InlineData("{\"autoFinalReviewRepair\":false}", false)]
    [InlineData("{\"autoFinalReviewRepair\":true}", true)]
    public void Automatic_final_review_repair_requires_explicit_true_and_round_trips(string json, bool enabled)
    {
        var path = ConfigLoader.ConfigPath(_directory);
        File.WriteAllText(path, json);
        var config = ConfigLoader.Load(_directory);
        Assert.Equal(enabled, config.AutoFinalReviewRepair);
        config.Save(path);
        Assert.Equal(enabled, ConfigLoader.Load(_directory).AutoFinalReviewRepair);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("{}", true)]
    [InlineData("""{"autoFinalSuiteRepair":false}""", true)]
    [InlineData("""{"autoFinalVerificationRetry":false}""", false)]
    [InlineData("""{"autoFinalVerificationRetry":true}""", true)]
    public void Final_verification_retry_is_independent_and_defaults_on(string? json, bool enabled)
    {
        var path = ConfigLoader.ConfigPath(_directory);
        if (json is not null) File.WriteAllText(path, json);
        var config = ConfigLoader.Load(_directory);
        Assert.Equal(enabled, config.AutoFinalVerificationRetry);
        config.Save(path);
        Assert.Equal(enabled, ConfigLoader.Load(_directory).AutoFinalVerificationRetry);
    }

    [Theory]
    [InlineData(null, true, false)]
    [InlineData("{}", true, false)]
    [InlineData("""{"autoFinalReviewRepair":true}""", true, true)]
    [InlineData("""{"autoFinalSuiteRepair":true}""", true, false)]
    [InlineData("""{"autoFinalSuiteRepair":false}""", false, false)]
    [InlineData("""{"autoFinalSuiteRepair":false,"autoFinalReviewRepair":true}""", false, true)]
    public void Final_command_repair_defaults_on_and_respects_saved_opt_out(string? json, bool suite, bool review)
    {
        var path = ConfigLoader.ConfigPath(_directory);
        if (json is not null) File.WriteAllText(path, json);
        var loaded = ConfigLoader.Load(_directory);
        Assert.Equal((suite, review), (loaded.AutoFinalSuiteRepair, loaded.AutoFinalReviewRepair));
        loaded.Save(path);
        var reopened = ConfigLoader.Load(_directory);
        Assert.Equal((suite, review), (reopened.AutoFinalSuiteRepair, reopened.AutoFinalReviewRepair));
    }

    [Theory]
    [InlineData("http://127.0.0.1:8080/v1", "implement", "local-demo/qwen", true)]
    [InlineData("http://127.0.0.1:8080/v1", "implement", "gpt-other", true)]
    [InlineData("http://127.0.0.1:8080/v1", "implement", "local-demo/wrong", false)]
    [InlineData("http://127.0.0.1:8080/v1", "typo", "local-demo/qwen", false)]
    [InlineData("http://example.org:8080/v1", "implement", "local-demo/qwen", false)]
    [InlineData("http://127.0.0.1:99999/v1", "implement", "local-demo/qwen", false)]
    [InlineData("http://127.0.0.1:8080/v1?secret", "implement", "local-demo/qwen", false)]
    public void Pi_repository_routes_require_exact_model_and_loopback_provider(string url, string role, string id, bool valid)
    {
        var path = ConfigLoader.ConfigPath(_directory);
        new FactoryConfig
        {
            AgentBackend = "pi",
            Pi = new() { DefaultModel = "gpt-default", LocalProviders = [new("local-demo", url, "qwen", 8192, 1024)] },
            Repos = new() { ["test"] = new() { Path = _directory, PiModels = new() { [role] = id } } }
        }.Save(path);
        if (valid) Assert.Equal(id, ConfigLoader.Load(_directory).Repos["test"].PiModels[role]);
        else Assert.Throws<ConfigInvalidException>(() => ConfigLoader.Load(_directory));
    }

    [Theory]
    [InlineData("test", true)]
    [InlineData("build", false)]
    public void Task_result_capture_requires_a_compatible_test_command(string operation, bool valid)
    {
        new FactoryConfig { Repos = new() { ["example"] = new()
        {
            Path = _directory, CaptureTaskTestResults = true,
            Verify = [new() { Name = "check", Command = "dotnet", Args = [operation] }]
        } } }.Save(ConfigLoader.ConfigPath(_directory));
        if (valid) Assert.True(ConfigLoader.Load(_directory).Repos["example"].CaptureTaskTestResults);
        else Assert.Contains("captureTaskTestResults", Assert.Throws<ConfigInvalidException>(() => ConfigLoader.Load(_directory)).Message);
    }

    private ConfigInvalidException LoadInvalid(string json)
    {
        File.WriteAllText(ConfigLoader.ConfigPath(_directory), json);
        return Assert.Throws<ConfigInvalidException>(() => ConfigLoader.Load(_directory));
    }

    private string Reason(string json) =>
        LoadInvalid(json).Message[$"Config file is invalid: {ConfigLoader.ConfigPath(_directory)}: ".Length..];

    private const string ArtifactExample = """{"enabled":true,"projects":{"core-tests":{"project":"tests/Core.Tests/Core.Tests.csproj","baselineInputs":["tests/Core.Tests/Generators/**/*.cs"]}},"allowedExtensions":[".txt",".verified.txt"],"allowedDestinations":["tests/**/TestData/**"],"protectedPaths":["tests/**/TestData/Baselines/**"]}""";

    private string ArtifactJson(string section) =>
        "{\"repos\":{\"sample\":{\"path\":" + JsonSerializer.Serialize(Path.Combine(_directory, "missing-checkout")) +
        ",\"artifactGeneration\":" + section + "}}}";

    private FactoryConfig LoadArtifact(string section)
    {
        File.WriteAllText(ConfigLoader.ConfigPath(_directory), ArtifactJson(section));
        return ConfigLoader.Load(_directory);
    }

    private static readonly string[] LimitKeys = ["maxCallsPerAttempt", "timeoutSeconds", "maxFiles", "maxFileBytes", "maxGenerationBytes", "maxRunBytes"];

    private static long[] Limits(ArtifactGenerationConfig c) =>
        [c.MaxCallsPerAttempt, c.TimeoutSeconds, c.MaxFiles, c.MaxFileBytes, c.MaxGenerationBytes, c.MaxRunBytes];

    [Fact]
    public void Pi_models_accept_the_implement_escalation_entry()
    {
        File.WriteAllText(ConfigLoader.ConfigPath(_directory),
            """{ "agentBackend": "pi", "pi": { "defaultModel": "gpt-5", "models": { "implement": "gpt-5-mini", "implement-escalation": "gpt-5" } } }""");
        Assert.Equal("gpt-5", ConfigLoader.Load(_directory).ImplementEscalationModel());
    }

    [Fact]
    public void Artifact_limits_default_override_and_round_trip_per_repository()
    {
        var path = JsonSerializer.Serialize(Path.Combine(_directory, "missing-checkout"));
        var explicitLimits = "\"maxCallsPerAttempt\":4,\"timeoutSeconds\":121,\"maxFiles\":33,\"maxFileBytes\":100,\"maxGenerationBytes\":200,\"maxRunBytes\":300";
        var partial = "\"timeoutSeconds\":99,\"maxGenerationBytes\":9000000";
        string Section(string extra) => ArtifactExample.Insert(1, extra.Length == 0 ? "" : extra + ",");
        File.WriteAllText(ConfigLoader.ConfigPath(_directory),
            "{\"repos\":{\"defaults\":{\"path\":" + path + ",\"artifactGeneration\":" + Section("") + "}," +
            "\"explicit\":{\"path\":" + path + ",\"artifactGeneration\":" + Section(explicitLimits) + "}," +
            "\"partial\":{\"path\":" + path + ",\"artifactGeneration\":" + Section(partial) + "}}}");
        var expected = new Dictionary<string, long[]> {
            ["defaults"] = [3, 120, 32, 2097152, 8388608, 67108864],
            ["explicit"] = [4, 121, 33, 100, 200, 300],
            ["partial"] = [3, 99, 32, 2097152, 9000000, 67108864] };
        var config = ConfigLoader.Load(_directory);
        void Check(FactoryConfig value)
        {
            foreach (var (name, limits) in expected)
                Assert.Equal(limits, Limits(value.Repos[name].ArtifactGeneration!));
        }
        Check(config);
        config.Save(ConfigLoader.ConfigPath(_directory));
        using var saved = JsonDocument.Parse(File.ReadAllText(ConfigLoader.ConfigPath(_directory)));
        foreach (var (name, limits) in expected)
        {
            var section = saved.RootElement.GetProperty("repos").GetProperty(name).GetProperty("artifactGeneration");
            for (var i = 0; i < LimitKeys.Length; i++) Assert.Equal(limits[i], section.GetProperty(LimitKeys[i]).GetInt64());
        }
        Check(ConfigLoader.Load(_directory));
    }

    [Theory]
    [InlineData("maxCallsPerAttempt", "2147483648")]
    [InlineData("timeoutSeconds", "2147483648")]
    [InlineData("maxFiles", "2147483648")]
    [InlineData("maxFileBytes", "9223372036854775808")]
    [InlineData("maxGenerationBytes", "9223372036854775808")]
    [InlineData("maxRunBytes", "9223372036854775808")]
    public void Artifact_limit_binding_is_strict_even_when_disabled(string key, string overflow)
    {
        foreach (var value in new[] { "\"1\"", "1.5", "null", "true", overflow, "1e" })
        {
            var error = Reason(ArtifactJson("{\"enabled\":false,\"" + key + "\":" + value + "}"));
            Assert.Contains("sample", error);
            Assert.Contains(key, error);
        }
        File.WriteAllText(ConfigLoader.ConfigPath(_directory), "{\"maxAttempts\":\"4\"}");
        Assert.Equal(4, ConfigLoader.Load(_directory).MaxAttempts);
    }

    [Theory]
    [InlineData("maxCallsPerAttempt")]
    [InlineData("timeoutSeconds")]
    [InlineData("maxFiles")]
    [InlineData("maxFileBytes")]
    [InlineData("maxGenerationBytes")]
    [InlineData("maxRunBytes")]
    public void Enabled_artifact_limits_must_be_positive(string key)
    {
        foreach (var value in new[] { 0, -1 })
            Assert.Contains("repos.sample.artifactGeneration." + key,
                Reason(ArtifactJson(ArtifactExample.Insert(1, "\"" + key + "\":" + value + ","))));
    }

    [Theory]
    [InlineData("\"maxFileBytes\":8388609", "maxFileBytes")]
    [InlineData("\"maxGenerationBytes\":67108865", "maxGenerationBytes")]
    public void Enabled_artifact_byte_limits_reject_adjacent_inversions(string limits, string key)
    {
        Assert.Contains("repos.sample.artifactGeneration." + key, Reason(ArtifactJson(ArtifactExample.Insert(1, limits + ","))));
    }

    [Fact]
    public void Artifact_byte_order_allows_equality_and_is_only_semantic_when_enabled()
    {
        var equal = ArtifactExample.Insert(1, "\"maxFileBytes\":5,\"maxGenerationBytes\":5,\"maxRunBytes\":5,");
        Assert.Equal(new long[] { 3, 120, 32, 5, 5, 5 }, Limits(LoadArtifact(equal).Repos["sample"].ArtifactGeneration!));
        const string inverted = "\"maxFileBytes\":10,\"maxGenerationBytes\":5,\"maxRunBytes\":20";
        Assert.Contains("maxFileBytes", Reason(ArtifactJson(ArtifactExample.Insert(1, inverted + ","))));
        foreach (var enabled in new[] { "", "\"enabled\":false," })
        {
            var config = LoadArtifact("{" + enabled + inverted + ",\"maxFiles\":0}");
            Assert.False(config.Repos["sample"].ArtifactGeneration!.Enabled);
            config.Save(ConfigLoader.ConfigPath(_directory));
            Assert.False(ConfigLoader.Load(_directory).Repos["sample"].ArtifactGeneration!.Enabled);
        }
        Assert.Contains("maxFileBytes", Reason(ArtifactJson("{\"enabled\":false,\"maxFileBytes\":\"10\"}")));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"enabled\":false}")]
    [InlineData("{\"enabled\":false,\"allowedExtensions\":[\".exe\"],\"allowedDestinations\":[\"../unsafe\"]}")]
    public void Artifact_generation_is_repository_local_and_round_trips(string disabled)
    {
        var path = JsonSerializer.Serialize(Path.Combine(_directory, "missing-checkout"));
        File.WriteAllText(ConfigLoader.ConfigPath(_directory),
            "{\"repos\":{\"sample\":{\"path\":" + path + ",\"artifactGeneration\":" + ArtifactExample + "}," +
            "\"missing\":{\"path\":" + path + "},\"disabled\":{\"path\":" + path + ",\"artifactGeneration\":" + disabled + "}}}");
        var config = ConfigLoader.Load(_directory);
        Assert.True(config.Repos["sample"].ArtifactGeneration!.Enabled);
        Assert.Null(config.Repos["missing"].ArtifactGeneration);
        Assert.NotEqual(true, config.Repos["disabled"].ArtifactGeneration?.Enabled);
        config.Save(ConfigLoader.ConfigPath(_directory));
        using var saved = JsonDocument.Parse(File.ReadAllText(ConfigLoader.ConfigPath(_directory)));
        var repos = saved.RootElement.GetProperty("repos");
        Assert.False(repos.GetProperty("missing").TryGetProperty("artifactGeneration", out _));
        Assert.True(repos.GetProperty("sample").GetProperty("artifactGeneration").GetProperty("enabled").GetBoolean());
        config = ConfigLoader.Load(_directory);
        var artifacts = config.Repos["sample"].ArtifactGeneration!;
        Assert.True(artifacts.Enabled);
        Assert.Equal("tests/Core.Tests/Core.Tests.csproj", artifacts.Projects!["core-tests"].Project);
        Assert.Equal(new[] { "tests/Core.Tests/Generators/**/*.cs" }, artifacts.Projects["core-tests"].BaselineInputs);
        Assert.Equal(new[] { ".txt", ".verified.txt" }, artifacts.AllowedExtensions);
        Assert.Equal(new[] { "tests/**/TestData/**" }, artifacts.AllowedDestinations);
        Assert.Equal(new[] { "tests/**/TestData/Baselines/**" }, artifacts.ProtectedPaths);
        Assert.Null(config.Repos["missing"].ArtifactGeneration);
        Assert.NotEqual(true, config.Repos["disabled"].ArtifactGeneration?.Enabled);
        Assert.All(config.Repos.Values, r => Assert.Empty(r.PiQuickChecks));
    }

    [Theory]
    [InlineData("null", "projects")]
    [InlineData("{}", "projects")]
    [InlineData("{\"bad alias\":{\"project\":\"a.csproj\"}}", "projects.bad alias")]
    [InlineData("{\"a\":null}", "projects.a")]
    [InlineData("{\"a\":{}}", "projects.a.project")]
    [InlineData("{\"a\":{\"project\":null}}", "projects.a.project")]
    [InlineData("{\"a\":{\"project\":\"  \"}}", "projects.a.project")]
    [InlineData("{\"a\":{\"project\":\"/root/a.csproj\"}}", "projects.a.project")]
    [InlineData("{\"a\":{\"project\":\"../a.csproj\"}}", "projects.a.project")]
    [InlineData("{\"a\":{\"project\":\"a.txt\"}}", "projects.a.project")]
    [InlineData("{\"core-tests\":{\"project\":\"NUL.csproj\"}}", "projects.core-tests.project")]
    [InlineData("{\"a\":{\"project\":\"tests/com1.data/a.csproj\"}}", "projects.a.project")]
    [InlineData("{\"a\":{\"project\":\"aux .csproj\"}}", "projects.a.project")]
    public void Invalid_artifact_projects_are_rejected(string projects, string setting)
    {
        var section = System.Text.Json.Nodes.JsonNode.Parse(ArtifactExample)!.AsObject();
        section["projects"] = System.Text.Json.Nodes.JsonNode.Parse(projects);
        Assert.Contains("repos.sample.artifactGeneration." + setting, Reason(ArtifactJson(section.ToJsonString())));
    }

    [Fact]
    public void Missing_artifact_projects_are_rejected()
    {
        var section = System.Text.Json.Nodes.JsonNode.Parse(ArtifactExample)!.AsObject();
        section.Remove("projects");
        Assert.Contains("repos.sample.artifactGeneration.projects", Reason(ArtifactJson(section.ToJsonString())));
    }

    [Theory]
    [InlineData("allowedExtensions")]
    [InlineData("allowedDestinations")]
    [InlineData("protectedPaths")]
    public void Required_artifact_lists_reject_missing_empty_and_blank_members(string name)
    {
        var companion = name == "allowedExtensions" ? ".txt" : "valid";
        foreach (var value in new string?[] { null, "null", "[]", $"[\"{companion}\",null]", $"[\"{companion}\",\"\"]", $"[\"{companion}\",\"  \"]" })
        {
            var section = System.Text.Json.Nodes.JsonNode.Parse(ArtifactExample)!.AsObject();
            if (value is null) section.Remove(name);
            else section[name] = System.Text.Json.Nodes.JsonNode.Parse(value);
            Assert.Contains("repos.sample.artifactGeneration." + name, Reason(ArtifactJson(section.ToJsonString())));
        }
        Assert.True(LoadArtifact(ArtifactExample).Repos["sample"].ArtifactGeneration!.Enabled);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("null", true)]
    [InlineData("[]", true)]
    [InlineData("[\"some/**/*.cs\"]", true)]
    [InlineData("[\"valid\",null]", false)]
    [InlineData("[\"valid\",\"\"]", false)]
    [InlineData("[\"valid\",\"  \"]", false)]
    public void Baseline_inputs_are_optional_but_members_must_not_be_blank(string? value, bool valid)
    {
        var section = System.Text.Json.Nodes.JsonNode.Parse(ArtifactExample)!.AsObject();
        var project = section["projects"]!["core-tests"]!.AsObject();
        if (value is null) project.Remove("baselineInputs");
        else project["baselineInputs"] = System.Text.Json.Nodes.JsonNode.Parse(value);
        if (!valid)
            Assert.Contains("repos.sample.artifactGeneration.projects.core-tests.baselineInputs", Reason(ArtifactJson(section.ToJsonString())));
        else
        {
            var inputs = LoadArtifact(section.ToJsonString()).Repos["sample"].ArtifactGeneration!.Projects!["core-tests"].BaselineInputs;
            if (value == "[\"some/**/*.cs\"]") Assert.Equal(new[] { "some/**/*.cs" }, inputs);
            else Assert.True(inputs is null || inputs.Count == 0);
        }
    }

    [Theory]
    [InlineData("/root")]
    [InlineData("C:relative")]
    [InlineData("C:/root")]
    [InlineData("dir\\file")]
    [InlineData("dir//file")]
    [InlineData("dir/./file")]
    [InlineData("dir/../file")]
    [InlineData("dir/NUL.txt")]
    [InlineData("dir/com1.data")]
    [InlineData("cOnIn$")]
    [InlineData("CONOUT$")]
    [InlineData("dir/CONIN$.txt")]
    [InlineData("dir/conout$.data")]
    [InlineData("dir/name.")]
    [InlineData("dir/name ")]
    [InlineData("dir/file:stream")]
    [InlineData("dir/\u0001file")]
    [InlineData("dir/.Git/file")]
    public void Unsafe_artifact_paths_are_rejected_in_each_declaration(string unsafePath)
    {
        foreach (var slot in new[] { "project", "baselineInputs", "allowedDestinations", "protectedPaths" })
        {
            var section = System.Text.Json.Nodes.JsonNode.Parse(ArtifactExample)!.AsObject();
            var project = section["projects"]!["core-tests"]!.AsObject();
            if (slot == "project") project[slot] = unsafePath + "/a.csproj";
            else if (slot == "baselineInputs") project[slot] = new System.Text.Json.Nodes.JsonArray(unsafePath);
            else section[slot] = new System.Text.Json.Nodes.JsonArray(unsafePath);
            var location = slot == "project" || slot == "baselineInputs" ? "projects.core-tests." + slot : slot;
            Assert.Contains("repos.sample.artifactGeneration." + location, Reason(ArtifactJson(section.ToJsonString())));
        }
    }

    [Theory]
    [InlineData(".txt")]
    [InlineData(".MD")]
    [InlineData(".json")]
    [InlineData(".xml")]
    [InlineData(".csv")]
    [InlineData(".yaml")]
    [InlineData(".snap")]
    [InlineData(".verified.txt")]
    [InlineData(".VeRiFiEd.TxT")]
    public void Supported_artifact_suffixes_load_without_modification(string suffix)
    {
        var section = System.Text.Json.Nodes.JsonNode.Parse(ArtifactExample)!.AsObject();
        section["allowedExtensions"] = new System.Text.Json.Nodes.JsonArray(suffix);
        Assert.Equal(new[] { suffix }, LoadArtifact(section.ToJsonString()).Repos["sample"].ArtifactGeneration!.AllowedExtensions);
    }

    [Theory]
    [InlineData(".cs")]
    [InlineData(".csproj")]
    [InlineData(".dll")]
    [InlineData(".exe")]
    [InlineData(".txt.exe")]
    [InlineData(".*")]
    [InlineData(".t?t")]
    public void Unsupported_artifact_suffixes_are_rejected(string suffix)
    {
        var section = System.Text.Json.Nodes.JsonNode.Parse(ArtifactExample)!.AsObject();
        section["allowedExtensions"] = new System.Text.Json.Nodes.JsonArray(suffix);
        Assert.Contains("repos.sample.artifactGeneration.allowedExtensions", Reason(ArtifactJson(section.ToJsonString())));
    }

    [Theory]
    [InlineData("tests/*/a.csproj")]
    [InlineData("tests/?/a.csproj")]
    public void Wildcards_are_allowed_in_patterns_but_not_project_paths(string path)
    {
        var section = System.Text.Json.Nodes.JsonNode.Parse(ArtifactExample)!.AsObject();
        section["allowedDestinations"] = new System.Text.Json.Nodes.JsonArray("tests/?/**");
        section["protectedPaths"] = new System.Text.Json.Nodes.JsonArray("tests/*/**");
        section["projects"]!["core-tests"]!["baselineInputs"] = new System.Text.Json.Nodes.JsonArray("tests/?/**/*.cs");
        Assert.True(LoadArtifact(section.ToJsonString()).Repos["sample"].ArtifactGeneration!.Enabled);
        section["projects"]!["core-tests"]!["project"] = path;
        Assert.Contains("repos.sample.artifactGeneration.projects.core-tests.project", Reason(ArtifactJson(section.ToJsonString())));
    }

    [Fact]
    public void Verification_repairs_default_to_three()
    {
        File.WriteAllText(ConfigLoader.ConfigPath(_directory), "{ }");
        Assert.Equal(3, ConfigLoader.Load(_directory).MaxVerifyRepairs);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public void Verification_repair_limit_is_read(int repairs)
    {
        File.WriteAllText(ConfigLoader.ConfigPath(_directory), $$"""{ "maxVerifyRepairs": {{repairs}} }""");
        Assert.Equal(repairs, ConfigLoader.Load(_directory).MaxVerifyRepairs);
    }

    [Fact]
    public void Negative_verification_repairs_are_refused() =>
        Assert.Equal("maxVerifyRepairs must be at least 0.", Reason("""{ "maxVerifyRepairs": -1 }"""));

    [Theory]
    [InlineData("{}", 3)]
    [InlineData("{\"maxNewTasksPerReplan\":0}", 0)]
    [InlineData("{\"maxNewTasksPerReplan\":6}", 6)]
    public void Replacement_proposal_cap_is_read(string json, int expected)
    {
        File.WriteAllText(ConfigLoader.ConfigPath(_directory), json);
        Assert.Equal(expected, ConfigLoader.Load(_directory).MaxNewTasksPerReplan);
    }

    [Fact]
    public void Negative_replacement_proposal_cap_is_refused() =>
        Assert.Equal("maxNewTasksPerReplan must be at least 0.", Reason("""{ "maxNewTasksPerReplan": -1 }"""));

    [Theory]
    [InlineData("{}", 10)]
    [InlineData("{\"maxReplacedTasksPerRun\":0}", 0)]
    [InlineData("{\"maxReplacedTasksPerRun\":20}", 20)]
    public void Lifetime_replacement_cap_is_read(string json, int expected)
    {
        File.WriteAllText(ConfigLoader.ConfigPath(_directory), json);
        Assert.Equal(expected, ConfigLoader.Load(_directory).MaxReplacedTasksPerRun);
    }

    [Fact]
    public void Negative_lifetime_replacement_cap_is_refused() =>
        Assert.Equal("maxReplacedTasksPerRun must be at least 0.", Reason("""{ "maxReplacedTasksPerRun": -1 }"""));

    [Fact]
    public void PrSyncMinutes_defaults_to_60_when_missing()
    {
        File.WriteAllText(ConfigLoader.ConfigPath(_directory), "{ }");
        Assert.Equal(60, ConfigLoader.Load(_directory).PrSyncMinutes);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(15)]
    public void PrSyncMinutes_is_read(int minutes)
    {
        File.WriteAllText(ConfigLoader.ConfigPath(_directory), $$"""{ "prSyncMinutes": {{minutes}} }""");
        Assert.Equal(minutes, ConfigLoader.Load(_directory).PrSyncMinutes);
    }

    [Fact]
    public void A_negative_PrSyncMinutes_is_refused() =>
        Assert.Equal("prSyncMinutes must be at least 0.", Reason("""{ "prSyncMinutes": -1 }"""));

    [Fact]
    public void Hosting_defaults_to_Azure_and_can_be_overridden_per_repository()
    {
        Assert.Equal("azure-devops", ConfigLoader.Load(_directory).HostingProvider);
        File.WriteAllText(ConfigLoader.ConfigPath(_directory), """
            { "hostingProvider": "github", "repos": {
              "web": { "path": "C:\\repos\\web", "githubRepository": "acme/web" },
              "azure": { "path": "C:\\repos\\azure", "hostingProvider": "azure-devops" }
            } }
            """);
        var config = ConfigLoader.Load(_directory);
        Assert.Equal("github", config.HostingFor(config.Repos["web"]));
        Assert.Equal("acme/web", config.Repos["web"].GitHubRepository);
        Assert.Equal("azure-devops", config.HostingFor(config.Repos["azure"]));
    }

    [Theory]
    [InlineData("""{"hostingProvider":"gitlab"}""", "hostingProvider")]
    [InlineData("""{"repos":{"r":{"path":"C:\\repos\\r","hostingProvider":"github"}}}""", "repos.r.githubRepository")]
    [InlineData("""{"hostingProvider":"github","repos":{"r":{"path":"C:\\repos\\r","githubRepository":"https://github.com/a/b"}}}""", "repos.r.githubRepository")]
    public void Invalid_hosting_config_is_refused(string json, string key) => Assert.StartsWith(key, Reason(json));

    [Theory]
    [InlineData("""[{"issue":"https://github.com/wrong/web/issues/4","pullRequests":[7]}]""")]
    [InlineData("""[{"issue":"https://github.com/acme/web/issues/4","requiredIssues":[]}]""")]
    [InlineData("""[{"issue":"https://github.com/acme/web/issues/4","requiredIssues":[4]}]""")]
    [InlineData("""[{"issue":"https://github.com/acme/web/issues/4","pullRequests":[7,7]}]""")]
    [InlineData("""[{"issue":"https://github.com/acme/web/issues/4","pullRequests":[7],"requiredIssues":[8]}]""")]
    [InlineData("""[{"issue":"https://github.com/acme/web/issues/4","pullRequests":[7]},{"issue":"https://github.com/Acme/Web/issues/4","pullRequests":[9]}]""")]
    [InlineData("""[{"issue":"https://github.com/acme/web/issues/4","requiredIssues":[5]},{"issue":"https://github.com/acme/web/issues/5","requiredIssues":[6]}]""")]
    [InlineData("""[{"issue":"https://github.com/acme/web/issues/12","requiredIssues":[13]},{"issue":"https://github.com/acme/web/issues/13","pullRequests":[12]}]""")]
    [InlineData("""[{"issue":"https://github.com/acme/web/issues/4","pullRequests":[7]},{"issue":"https://github.com/acme/web/issues/5","requiredIssues":[7]}]""")]
    [InlineData("""[{"issue":"https://github.com/acme/web/issues/4","pullRequests":[7]},{"issue":"https://github.com/acme/web/issues/7","pullRequests":[8]}]""")]
    public void GitHub_delivery_links_reject_mis_scoped_or_ambiguous_mappings(string mappings) =>
        Assert.StartsWith("repos.web.githubDeliveries", Reason($$"""
            { "hostingProvider":"github", "repos": { "web": {
              "path":"C:\\repos\\web", "githubRepository":"acme/web", "githubDeliveries":{{mappings}}
            } } }
            """));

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
    public void A_changed_tests_quick_check_loads_without_test_impact()
    {
        // At run time such a check reports "not run"; the configuration itself is valid.
        File.WriteAllText(ConfigLoader.ConfigPath(_directory), """
            { "repos": { "cfactory": { "path": "C:\\repos\\cfactory", "baseBranch": "main",
              "piQuickChecks": { "changed": { "operation": "changed-tests", "project": "tests/Unit.csproj" } } } } }
            """);
        var repo = ConfigLoader.Load(_directory).Repos["cfactory"];
        Assert.Null(repo.TestImpact);
        Assert.Equal("changed-tests", repo.PiQuickChecks["changed"].Operation);
    }

    [Theory]
    [InlineData("default", 10)]
    [InlineData("limited", 2)]
    public async Task Selected_repository_caps_launches_and_every_attempt_gets_a_fresh_budget(string repoName, int cap)
    {
        var path = ConfigLoader.ConfigPath(_directory);
        var repoPath = JsonSerializer.Serialize(_directory);
        const string checks = """
            { "unit": { "operation": "test", "project": "tests/Unit.csproj", "filter": "FullyQualifiedName~Case" },
              "build": { "project": "src/App.csproj" } }
            """;
        File.WriteAllText(path, $$"""
            { "agentBackend": "pi", "pi": { "defaultModel": "gpt-5" }, "repos": {
              "default": { "path": {{repoPath}}, "piQuickChecks": {{checks}} },
              "limited": { "path": {{repoPath}}, "piQuickChecks": {{checks}}, "piQuickCheckMaxCalls": 2 }
            } }
            """);
        var config = ConfigLoader.Load(_directory);
        var repo = config.Repos[repoName];
        Assert.Equal(cap, repo.PiQuickCheckMaxCalls);
        config.Save(path);
        Assert.Equal(cap, ConfigLoader.Load(_directory).Repos[repoName].PiQuickCheckMaxCalls);

        var commands = new FakeCommandRunner().On(
            "dotnet test ./tests/Unit.csproj --nologo --disable-build-servers --filter FullyQualifiedName~Case",
            FakeCommand.Fail(1, "regression failure"));
        var pipeline = new PipelineSelector(new InMemoryRunStore(), new FakeWorkspaceProvider(), config,
            "trees", commands, new("no-rules", false));
        var run = new Run(1, "pbi:42", "title", PbiSnapshot.Create("task"), RunState.Running, null,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, repoName, repo.Path, AgentBackend: AgentBackends.Pi);
        var checksForRepo = Assert.Single(pipeline.For(run).OfType<TaskLoopStep>()).Implement.QuickChecks;
        Assert.NotNull(checksForRepo);
        var workspace = new Workspace(repo.Path, "work", "branch", "git", "gitfile");

        var launches = 0;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var check = checksForRepo.Bind(workspace);
            for (var slot = 0; slot < cap; slot++)
            {
                Assert.StartsWith("Denied", await check("missing", null, default));
                Assert.StartsWith("Denied", await check("unit", "", default));
                Assert.StartsWith("Denied", await check("build", "FullyQualifiedName~Case", default));
                Assert.Equal(launches, commands.Requests.Count);

                if (slot == 0)
                    Assert.StartsWith("unit: failed (exit 1)", await check("unit", null, default));
                else
                    Assert.StartsWith("build: passed", await check("build", null, default));
                launches++;
                Assert.Equal(launches, commands.Requests.Count);
            }

            var denial = await check("build", null, default);
            Assert.StartsWith("Denied: no more quick checks", denial);
            Assert.Contains("Continue any needed implementation and test edits with the available file tools.", denial);
            Assert.Equal((attempt + 1) * cap, commands.Requests.Count);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Nonpositive_Pi_quick_check_caps_are_refused(int cap) =>
        Assert.Equal("repos.r.piQuickCheckMaxCalls must be at least 1.",
            Reason($$"""{ "repos": { "r": { "path": {{JsonSerializer.Serialize(_directory)}}, "piQuickCheckMaxCalls": {{cap}} } } }"""));

    private string VerifyReason(string verify) =>
        Reason($$"""{ "repos": { "cfactory": { "path": "C:\\repos\\cfactory", "baseBranch": "main", "verify": {{verify}} } } }""");

    private string DependenciesJson(string dependencies) =>
        $$"""{ "repos": { "cfactory": { "path": "C:\\repos\\cfactory", "baseBranch": "main", "externalDependencies": {{dependencies}} } } }""";

    [Fact]
    public void External_dependencies_are_read()
    {
        File.WriteAllText(ConfigLoader.ConfigPath(_directory), DependenciesJson(
            """[ { "name": "serverAPI", "description": "New NuGet" }, { "name": "other" } ]"""));
        var deps = ConfigLoader.Load(_directory).Repos["cfactory"].ExternalDependencies;
        Assert.NotNull(deps);
        Assert.Equal(2, deps.Count);
        Assert.Equal("serverAPI", deps[0].Name);
        Assert.Equal("New NuGet", deps[0].Description);
        Assert.Equal("", deps[1].Description);
    }

    [Fact]
    public void A_missing_external_dependencies_list_means_none()
    {
        File.WriteAllText(ConfigLoader.ConfigPath(_directory),
            """{ "repos": { "cfactory": { "path": "C:\\repos\\cfactory", "baseBranch": "main" } } }""");
        Assert.Null(ConfigLoader.Load(_directory).Repos["cfactory"].ExternalDependencies);
    }

    [Theory]
    [InlineData("\"\"")]
    [InlineData("\"  \"")]
    [InlineData("null")]
    public void A_blank_external_dependency_name_is_refused(string name) =>
        Assert.Equal("repos.cfactory.externalDependencies[1].name must not be empty.",
            Reason(DependenciesJson($$"""[ { "name": "a" }, { "name": {{name}} } ]""")));

    [Fact]
    public void External_dependency_names_differing_only_in_case_are_refused()
    {
        var reason = Reason(DependenciesJson("""[ { "name": "serverAPI" }, { "name": "SERVERapi" } ]"""));
        Assert.Contains("repos.cfactory.externalDependencies", reason);
        Assert.Contains("'SERVERapi' more than once", reason);
    }

    [Fact]
    public void Verify_null_is_refused() =>
        Assert.Equal("repos.cfactory.verify must not be null.", VerifyReason("null"));

    [Fact]
    public void A_null_verify_entry_is_refused() =>
        Assert.Equal("repos.cfactory.verify[1] must not be null.",
            VerifyReason("""[ { "name": "build", "command": "dotnet" }, null ]"""));

    [Theory]
    [InlineData("\"\"")]
    [InlineData("null")]
    public void An_empty_verify_name_is_refused(string name) =>
        Assert.Equal("repos.cfactory.verify[0].name must not be empty.",
            VerifyReason($$"""[ { "name": {{name}}, "command": "dotnet" } ]"""));

    [Theory]
    [InlineData("-build")]
    [InlineData(".build")]
    [InlineData("build it")]
    [InlineData("build/x")]
    [InlineData("build\\n")]
    [InlineData("bygg\u00e5")]
    public void A_verify_name_with_other_characters_is_refused(string name) =>
        Assert.StartsWith("repos.cfactory.verify[0].name must start with a letter or digit",
            VerifyReason($$"""[ { "name": {{System.Text.Json.JsonSerializer.Serialize(name)}}, "command": "dotnet" } ]"""));

    [Fact]
    public void Duplicate_verify_names_are_refused_ignoring_case() =>
        Assert.Equal("repos.cfactory.verify[1].name 'Build' is used more than once.",
            VerifyReason("""[ { "name": "build", "command": "dotnet" }, { "name": "Build", "command": "dotnet" } ]"""));

    [Theory]
    [InlineData("\"\"")]
    [InlineData("\"  \"")]
    [InlineData("null")]
    public void An_empty_verify_command_is_refused(string command) =>
        Assert.Equal("repos.cfactory.verify[1].command must not be empty.",
            VerifyReason($$"""[ { "name": "build", "command": "dotnet" }, { "name": "test", "command": {{command}} } ]"""));

    [Fact]
    public void Null_verify_args_are_refused() =>
        Assert.Equal("repos.cfactory.verify[0].args must not be null.",
            VerifyReason("""[ { "name": "build", "command": "dotnet", "args": null } ]"""));

    [Fact]
    public void A_null_verify_argument_is_refused() =>
        Assert.Equal("repos.cfactory.verify[0].args[1] must not be null.",
            VerifyReason("""[ { "name": "build", "command": "dotnet", "args": [ "build", null ] } ]"""));

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void A_verify_timeout_below_one_minute_is_refused(int minutes) =>
        Assert.Equal("repos.cfactory.verify[0].timeoutMinutes must be at least 1.",
            VerifyReason($$"""[ { "name": "build", "command": "dotnet", "timeoutMinutes": {{minutes}} } ]"""));

    [Fact]
    public void An_empty_env_variable_name_is_refused() =>
        Assert.Equal("repos.cfactory.verify 'build' env variable name must not be empty.",
            VerifyReason("""[ { "name": "build", "command": "dotnet", "env": { "": "x" } } ]"""));

    [Fact]
    public void Final_trx_path_is_reserved_case_insensitively() =>
        Assert.Contains("reserved for final TRX capture", VerifyReason("""[ { "name":"test", "command":"run", "env": { "cfactory_final_trx_path":"stale" } } ]"""));

    [Fact]
    public void An_env_variable_name_with_equals_is_refused() =>
        Assert.Equal("repos.cfactory.verify 'build' env variable 'A=B': the name must not contain '='.",
            VerifyReason("""[ { "name": "build", "command": "dotnet", "env": { "A=B": "x" } } ]"""));

    [Fact]
    public void A_repository_without_verify_has_none()
    {
        File.WriteAllText(ConfigLoader.ConfigPath(_directory),
            """{ "repos": { "cfactory": { "path": "C:\\repos\\cFactory", "baseBranch": "main" } } }""");

        Assert.Empty(ConfigLoader.Load(_directory).Repos["cfactory"].Verify);
    }

    [Fact]
    public void Investigate_is_on_unless_the_repository_turns_it_off()
    {
        // A config.json from the previous increment has no "investigate" key.
        File.WriteAllText(ConfigLoader.ConfigPath(_directory),
            """{ "repos": { "myrepo": { "path": "C:\\src\\myrepo", "baseBranch": "main", "review": true } } }""");
        Assert.True(ConfigLoader.Load(_directory).Repos["myrepo"].Investigate);

        File.WriteAllText(ConfigLoader.ConfigPath(_directory),
            """{ "repos": { "myrepo": { "path": "C:\\src\\myrepo", "baseBranch": "main", "investigate": false } } }""");
        Assert.False(ConfigLoader.Load(_directory).Repos["myrepo"].Investigate);
    }

    [Fact]
    public void SelfVerify_is_on_unless_the_repository_turns_it_off()
    {
        File.WriteAllText(ConfigLoader.ConfigPath(_directory),
            """{ "repos": { "myrepo": { "path": "C:\\src\\myrepo" } } }""");
        Assert.True(ConfigLoader.Load(_directory).Repos["myrepo"].SelfVerify);

        File.WriteAllText(ConfigLoader.ConfigPath(_directory),
            """{ "repos": { "myrepo": { "path": "C:\\src\\myrepo", "selfVerify": true } } }""");
        Assert.True(ConfigLoader.Load(_directory).Repos["myrepo"].SelfVerify);

        File.WriteAllText(ConfigLoader.ConfigPath(_directory),
            """{ "repos": { "myrepo": { "path": "C:\\src\\myrepo", "selfVerify": false } } }""");
        Assert.False(ConfigLoader.Load(_directory).Repos["myrepo"].SelfVerify);
    }

    [Fact]
    public void Verify_commands_load_and_round_trip()
    {
        File.WriteAllText(ConfigLoader.ConfigPath(_directory), """
            {
              "repos": {
                "cfactory": {
                  "path": "C:\\repos\\cFactory", "baseBranch": "main",
                  "verify": [
                    { "name": "build", "command": "dotnet", "args": ["build", "CFactory.slnx", "--nologo"], "timeoutMinutes": 15 },
                    { "name": "test", "command": "dotnet", "args": ["test", "--nologo"] }
                  ]
                }
              }
            }
            """);

        var config = ConfigLoader.Load(_directory);
        var verify = config.Repos["cfactory"].Verify;
        Assert.Equal(["build", "test"], verify.Select(v => v.Name));
        Assert.Equal(["build", "CFactory.slnx", "--nologo"], verify[0].Args);
        Assert.Equal([15, 30], verify.Select(v => v.TimeoutMinutes));

        config.Save(ConfigLoader.ConfigPath(_directory));
        var again = ConfigLoader.Load(_directory).Repos["cfactory"].Verify;
        Assert.Equal(verify.Select(v => (v.Name, v.Command, string.Join("|", v.Args), v.TimeoutMinutes)),
            again.Select(v => (v.Name, v.Command, string.Join("|", v.Args), v.TimeoutMinutes)));
    }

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

    [Fact]
    public void A_relative_rulesPath_is_refused() =>
        Assert.Contains("rulesPath must be an absolute path.", Reason("""{ "rulesPath": "rules" }"""));

    [Fact]
    public void A_relative_benchPath_is_refused() =>
        Assert.Contains("benchPath must be an absolute path.", Reason("""{ "benchPath": "bench" }"""));

    [Fact]
    public void An_absolute_benchPath_loads()
    {
        File.WriteAllText(ConfigLoader.ConfigPath(_directory), """{ "benchPath": "C:\\cases" }""");
        Assert.Equal(@"C:\cases", ConfigLoader.Load(_directory).BenchPath);
    }

    [Fact]
    public void Reviewer_mode_other_than_manual_is_refused() =>
        Assert.Contains("reviewers.code-quality.mode must be \"manual\".",
            Reason("""{ "reviewers": [ { "name": "code-quality", "mode": "auto" } ] }"""));

    [Fact]
    public void Duplicate_reviewer_names_ignoring_case_are_refused() =>
        Assert.Contains("reviewers contains \"Code-Quality\" twice.",
            Reason("""{ "reviewers": [ { "name": "code-quality" }, { "name": "Code-Quality" } ] }"""));

    [Fact]
    public void A_bad_reviewer_name_is_refused() =>
        Assert.Contains("reviewers.Code Quality.name must match [a-z0-9-]+.",
            Reason("""{ "reviewers": [ { "name": "Code Quality", "promptFile": "x.md" } ] }"""));

    [Fact]
    public void Security_loads_without_a_prompt_file()
    {
        File.WriteAllText(ConfigLoader.ConfigPath(_directory), """{ "reviewers": [ { "name": "security" } ] }""");
        var reviewer = Assert.Single(ConfigLoader.Load(_directory).Reviewers!);
        Assert.Equal("security", reviewer.Name);
        Assert.Null(reviewer.PromptFile);
    }

    [Fact]
    public void A_repo_cannot_select_security_without_global_configuration() =>
        Assert.Contains("repos.app.reviewers names unknown reviewer \"security\".",
            Reason("""{ "repos": { "app": { "path": "C:\\repos\\app", "baseBranch": "main", "reviewers": ["security"] } } }"""));

    [Fact]
    public void A_custom_reviewer_without_promptFile_is_refused() =>
        Assert.Contains("reviewers.custom.promptFile is required for a custom reviewer.",
            Reason("""{ "reviewers": [ { "name": "custom" } ] }"""));

    [Fact]
    public void A_repo_naming_an_unknown_reviewer_is_refused() =>
        Assert.Contains("repos.app.reviewers names unknown reviewer \"nope\".",
            Reason("""
                { "reviewers": [ { "name": "acceptance" } ],
                  "repos": { "app": { "path": "C:\\repos\\app", "baseBranch": "main", "reviewers": ["nope"] } } }
                """));

    [Fact]
    public void A_relative_reviewersPath_is_refused() =>
        Assert.Contains("reviewersPath must be an absolute path.", Reason("""{ "reviewersPath": "reviewers" }"""));

    [Theory]
    [InlineData(@"C:\cf\rules", @"C:\cf\rules", true)]
    [InlineData(@"C:\cf\wt\rules", @"C:\cf\wt", true)]
    [InlineData(@"C:\cf", @"C:\CF\wt", true)]
    [InlineData(@"C:\cf\rules", @"C:\cf\rules2", false)]
    [InlineData(@"C:\cf\rules", @"C:\cf\wt", false)]
    public void Rules_folder_and_worktree_root_must_not_contain_each_other(string rules, string root, bool conflict)
    {
        var config = new CFactory.Core.FactoryConfig { RulesPath = rules, WorktreeRoot = root };
        var message = ConfigLoader.RulesWorktreeConflict(config, _directory);
        if (conflict)
            Assert.Equal($"The rules folder '{rules}' and the worktree root '{root}' must not contain each other.", message);
        else
            Assert.Null(message);
    }

    [Fact]
    public void The_default_locations_do_not_conflict() =>
        Assert.Null(ConfigLoader.RulesWorktreeConflict(new CFactory.Core.FactoryConfig(), _directory));
}
