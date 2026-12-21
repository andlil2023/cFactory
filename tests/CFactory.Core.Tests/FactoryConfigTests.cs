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
        Assert.Equal(8088, config.DashboardPort);
        Assert.Equal(1, config.MaxActiveRuns);
        Assert.Equal("claude", config.ClaudePath);
        Assert.Equal("haiku", config.ModelFor("summarise"));
    }

    [Fact]
    public void External_dependencies_round_trip_through_save_and_load()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "config.json");
        try
        {
            new FactoryConfig
            {
                Repos = new() { ["r"] = new RepoConfig { ExternalDependencies = [new ExternalDependency { Name = "serverAPI", Description = "NuGet" }] } },
            }.Save(path);
            var loaded = FactoryConfig.Load(path);
            var dep = Assert.Single(loaded.Repos["r"].ExternalDependencies!);
            Assert.Equal("serverAPI", dep.Name);
            Assert.Equal("NuGet", dep.Description);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    private static FactoryConfig WithReviewers(params string[] names) => new()
    {
        Reviewers = names.Select(n => new ReviewerConfig { Name = n }).ToList(),
    };

    [Fact]
    public void No_reviewers_list_gives_only_acceptance()
    {
        var r = Assert.Single(new FactoryConfig().ReviewersFor(new RepoConfig()));
        Assert.Equal("acceptance", r.Name);
        Assert.Null(r.Model);
        Assert.True(r.Enabled);
    }

    [Fact]
    public void Repo_reviewers_list_selects_by_name_ignoring_case()
    {
        var config = WithReviewers("acceptance", "code-quality", "edge-cases");
        var r = Assert.Single(config.ReviewersFor(new RepoConfig { Reviewers = ["Edge-Cases"] }));
        Assert.Equal("edge-cases", r.Name);
    }

    [Fact]
    public void Disabled_reviewer_stays_off_even_when_named_by_repo()
    {
        var config = new FactoryConfig
        {
            Reviewers = [new ReviewerConfig { Name = "acceptance" }, new ReviewerConfig { Name = "ui", Enabled = false }],
        };
        Assert.Equal("acceptance", Assert.Single(config.ReviewersFor(new RepoConfig { Reviewers = ["acceptance", "ui"] })).Name);
        Assert.Equal("acceptance", Assert.Single(config.ReviewersFor(new RepoConfig())).Name);
    }

    [Fact]
    public void Review_off_gives_no_reviewers() =>
        Assert.Empty(new FactoryConfig().ReviewersFor(new RepoConfig { Review = false }));

    [Fact]
    public void ModelFor_reviewer_falls_back_to_review_role()
    {
        var config = new FactoryConfig { Models = new() { ["review"] = "opus" } };
        Assert.Equal("opus", config.ModelFor(new ReviewerConfig { Name = "acceptance" }));
        Assert.Equal("haiku", config.ModelFor(new ReviewerConfig { Name = "ui", Model = "haiku" }));
    }

    [Fact]
    public void Repository_Pi_models_are_isolated_and_benchmarks_keep_the_recorded_factory_models()
    {
        const string local = "local-example/qwen";
        var config = new FactoryConfig
        {
            AgentBackend = AgentBackends.Pi,
            Pi = new() { DefaultModel = "default", Models = new() { ["implement"] = "code" } },
            Repos = new() { ["demo"] = new() { PiModels = new()
                { ["implement"] = local, ["implement-escalation"] = "stronger", ["review"] = "judge" } } }
        };
        var run = new Run(1, "text", "test", PbiSnapshot.Create("test"), RunState.Running, null,
            default, null, null, Repo: "Demo", AgentBackend: AgentBackends.Pi);
        var scoped = config.ForRun(run);
        Assert.Equal(local, scoped.ModelFor("implement"));
        Assert.Equal("stronger", scoped.ImplementEscalationModel());
        Assert.Equal("default", scoped.ModelFor("investigate"));
        Assert.Equal("judge", scoped.ModelFor(new ReviewerConfig { Name = "panel" }));
        Assert.Equal("pinned", scoped.ModelFor(new ReviewerConfig { Name = "panel", PiModel = "pinned" }));
        Assert.Equal("code", config.ModelFor("implement"));
        Assert.Null(config.ImplementEscalationModel());
        Assert.Same(config, config.ForRun(run with { Repo = "other" }));
        Assert.Same(config, config.ForRun(run with { BenchId = 1 }));
        Assert.Equal(["code", "default", "judge", local, "stronger"], config.PiModelIds().Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Pi_models_are_resolved_separately_from_Claude_and_in_benchmark_snapshots()
    {
        var config = new FactoryConfig
        {
            AgentBackend = AgentBackends.Pi,
            Pi = new() { DefaultModel = "gpt-default", Models = new() { ["implement"] = "gpt-code" } },
            Models = new() { ["review"] = "opus" },
            Reviewers = [new() { Name = "acceptance", Model = "haiku", PiModel = "gpt-panel" }],
        };
        var reviewer = Assert.Single(config.Reviewers);
        Assert.Equal("gpt-default", config.ModelFor("review"));
        Assert.Equal("gpt-code", config.ModelFor("implement"));
        Assert.Equal("gpt-panel", config.ModelFor(reviewer));
        Assert.Equal("haiku", (config with { AgentBackend = AgentBackends.ClaudeCode }).ModelFor(reviewer));
        var snapshot = BenchConfigSnapshot.Capture(config, Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        Assert.Equal("openai", snapshot.Provider);
        Assert.Equal("pi", snapshot.AgentBackend);
        Assert.Equal("gpt-panel", Assert.Single(snapshot.Reviewers).Model);
        Assert.True(BenchConfigSnapshot.FromJson(snapshot.ToJson()).MatchesAgentSetup(config));
        Assert.False(snapshot.MatchesAgentSetup(config with { Pi = config.Pi with { DefaultModel = "gpt-other" } }));
    }

    [Fact]
    public void ResolveReviewersPath_defaults_next_to_state()
    {
        Assert.Equal(Path.Combine("state", "reviewers"), new FactoryConfig().ResolveReviewersPath("state"));
        Assert.Equal(@"C:\r", new FactoryConfig { ReviewersPath = @"C:\r" }.ResolveReviewersPath("state"));
    }

    [Fact]
    public void MaxReviewRounds_defaults_to_3_and_is_at_least_1()
    {
        Assert.Equal(3, new FactoryConfig().EffectiveMaxReviewRounds);
        Assert.Equal(1, new FactoryConfig { MaxReviewRounds = 0 }.EffectiveMaxReviewRounds);
    }

    static readonly VerifyCommand[] DotnetTest = [new() { Name = "t", Command = "dotnet", Args = ["test"] }];

    [Fact]
    public void Test_impact_without_test_assemblies_fails_validation_naming_the_key()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => new CFactory.Core.TestImpact.TestImpactConfig { Replaces = ["t"] }.Validate(DotnetTest));
        Assert.Contains("testAssemblies", ex.Message);
    }

    [Theory]
    [InlineData("/abs/x.dll")]
    [InlineData("a\\b.dll")]
    [InlineData("a/../b.dll")]
    [InlineData("a/b.exe")]
    public void Test_impact_rejects_bad_assembly_patterns(string pattern) =>
        Assert.Contains("testAssemblies", Assert.Throws<InvalidOperationException>(() =>
            new CFactory.Core.TestImpact.TestImpactConfig { Replaces = ["t"], TestAssemblies = [pattern] }.Validate(DotnetTest)).Message);

    [Theory]
    [InlineData(0)]
    [InlineData(3601)]
    public void Test_impact_rejects_out_of_range_budget(int seconds) =>
        Assert.Contains("budgetSeconds", Assert.Throws<InvalidOperationException>(() =>
            new CFactory.Core.TestImpact.TestImpactConfig { Replaces = ["t"], TestAssemblies = ["a/b.dll"], BudgetSeconds = seconds }.Validate(DotnetTest)).Message);

    [Fact]
    public void Test_impact_budget_defaults_to_120_and_valid_config_passes()
    {
        var config = new CFactory.Core.TestImpact.TestImpactConfig { Replaces = ["t"], TestAssemblies = ["tests/*/bin/*.Tests.dll"] };
        Assert.Equal(120, config.BudgetSeconds);
        config.Validate(DotnetTest);
    }

    [Fact]
    public void Legacy_test_impact_properties_still_load()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, """{"repos":{"r":{"testImpact":{"replaces":["t"],"projects":["a"],"assignedProjects":["b"],"standaloneFinalGateEvidence":true,"testAssemblies":["a/b.dll"]}}}}""");
            var impact = FactoryConfig.Load(path).Repos["r"].TestImpact!;
            Assert.Equal(["t"], impact.Replaces);
            Assert.Equal(120, impact.BudgetSeconds);
        }
        finally { File.Delete(path); }
    }

    private static VerifyCommand LoadVerify(string commandJson)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, $$"""{ "repos": { "r": { "verify": [ {{commandJson}} ] } } }""");
            return Assert.Single(FactoryConfig.Load(path).Repos["r"].Verify);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Verify_env_is_read_from_json()
    {
        var command = LoadVerify("""{ "name": "build", "command": "msbuild.exe", "env": { "PATH": "%PATH%;C:\\x", "A": "b" } }""");

        Assert.Equal(new Dictionary<string, string> { ["PATH"] = "%PATH%;C:\\x", ["A"] = "b" }, command.Env);
    }

    [Fact]
    public void Verify_without_env_has_an_empty_dictionary() =>
        Assert.Empty(LoadVerify("""{ "name": "build", "command": "dotnet" }""").Env);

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

    [Fact]
    public void Defaults_for_the_new_settings()
    {
        var config = new FactoryConfig();
        Assert.Empty(config.Repos);
        Assert.Equal(3, config.MaxAttempts);
        Assert.Null(config.WorktreeRoot);
        Assert.Equal("sonnet", config.ModelFor("implement"));
    }

    [Fact]
    public void A_slice1_config_file_loads_with_defaults()
    {
        var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "config.json");
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(path, """{"apiPort":5080,"dashboardPort":8080,"maxActiveRuns":1,"claudePath":"claude","models":{"summarise":"haiku"}}""");
            var loaded = FactoryConfig.Load(path);
            Assert.Equal(3, loaded.MaxAttempts);
            Assert.Empty(loaded.Repos);
            Assert.Equal("sonnet", loaded.ModelFor("implement"));
            Assert.Equal("haiku", loaded.ModelFor("summarise"));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData(null, 6, 6)]
    [InlineData(3, 3, 3)]
    [InlineData(0, 0, 1)]
    [InlineData(-2, -2, 1)]
    public void Repo_acceptance_criteria_limit_round_trips_raw_and_effective(int? configured, int expectedRaw, int expectedEffective)
    {
        var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "config.json");
        try
        {
            Directory.CreateDirectory(dir);
            var jsonValue = configured is null ? "" : $", \"maxAcceptanceCriteria\":{configured.Value}";
            File.WriteAllText(path, "{\"repos\":{\"r\":{\"path\":\"repo\"" + jsonValue + "}}}");
            var loaded = FactoryConfig.Load(path).Repos["r"];
            Assert.Equal(expectedRaw, loaded.MaxAcceptanceCriteria);
            Assert.Equal(expectedEffective, loaded.EffectiveMaxAcceptanceCriteria);
            new FactoryConfig { Repos = new() { ["r"] = loaded } }.Save(path);
            var saved = File.ReadAllText(path);
            Assert.Contains($"\"maxAcceptanceCriteria\": {expectedRaw}", saved);
            Assert.DoesNotContain("effectiveMaxAcceptanceCriteria", saved, StringComparison.OrdinalIgnoreCase);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public void Repos_round_trip_and_match_ignoring_case()
    {
        var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "config.json");
        try
        {
            new FactoryConfig
            {
                Repos = new() { ["cfactory"] = new RepoConfig { Path = @"C:\x y\repo", BaseBranch = "origin/main" } },
            }.Save(path);
            var loaded = FactoryConfig.Load(path);
            Assert.True(loaded.TryGetRepo("CFactory", out var name, out var repo));
            Assert.Equal("cfactory", name);
            Assert.Equal(@"C:\x y\repo", repo.Path);
            Assert.Equal("origin/main", repo.BaseBranch);
            Assert.False(loaded.TryGetRepo("nope", out _, out _));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void A_repo_without_baseBranch_defaults_to_main()
    {
        var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "config.json");
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(path, """{"repos":{"r":{"path":"C:\\r"}}}""");
            Assert.True(FactoryConfig.Load(path).TryGetRepo("r", out _, out var repo));
            Assert.Equal("main", repo.BaseBranch);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Worktree_root_defaults_under_the_state_directory()
    {
        Assert.Equal(Path.Combine(@"C:\state", "worktrees"), new FactoryConfig().ResolveWorktreeRoot(@"C:\state"));
        Assert.Equal(@"C:\cf", new FactoryConfig { WorktreeRoot = @"C:\cf" }.ResolveWorktreeRoot(@"C:\state"));
        Assert.Equal(Path.Combine(@"C:\state", "worktrees"), new FactoryConfig { WorktreeRoot = "" }.ResolveWorktreeRoot(@"C:\state"));
    }

    [Fact]
    public void An_explicit_model_for_implement_wins()
    {
        var config = new FactoryConfig { Models = new() { ["implement"] = "opus" } };
        Assert.Equal("opus", config.ModelFor("implement"));
    }

    [Fact]
    public void An_unknown_role_still_throws()
    {
        Assert.Throws<InvalidOperationException>(() => new FactoryConfig().ModelFor("nonsense"));
    }

    [Fact]
    public void Defaults_for_the_review_settings()
    {
        var config = new FactoryConfig();

        Assert.Null(config.RulesPath);
        Assert.Equal("sonnet", config.ModelFor("review"));
        Assert.True(new RepoConfig().Review);
        Assert.Equal(new RulesLocation(@"C:\s\rules", false), config.ResolveRules(@"C:\s"));
        Assert.Equal(new RulesLocation(@"D:\r", true), (config with { RulesPath = @"D:\r" }).ResolveRules(@"C:\s"));
    }

    [Fact]
    public void The_investigate_model_defaults_to_sonnet()
    {
        Assert.Equal("sonnet", new FactoryConfig().ModelFor("investigate"));
        Assert.Equal("opus", new FactoryConfig { Models = new() { ["investigate"] = "opus" } }.ModelFor("investigate"));
        Assert.True(new RepoConfig().Investigate);
    }

    [Fact]
    public void A_config_file_without_the_new_keys_loads_with_defaults()
    {
        var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "config.json");
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(path, """{"repos":{"x":{"path":"C:\\x","baseBranch":"main"}}}""");

            var config = FactoryConfig.Load(path);

            Assert.True(config.Repos["x"].Review);
            Assert.Null(config.RulesPath);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void MaxTasks_and_MaxReplans_default_to_8_and_1()
    {
        var config = new FactoryConfig();

        Assert.Equal(8, config.MaxTasks);
        Assert.Equal(1, config.MaxReplans);
        Assert.Equal(8, config.EffectiveMaxTasks);
        Assert.Equal(1, config.EffectiveMaxReplans);
    }

    [Fact]
    public void UsageLimitWaitMinutes_defaults_to_30_and_is_at_least_1()
    {
        Assert.Equal(30, new FactoryConfig().UsageLimitWaitMinutes);
        Assert.Equal(30, new FactoryConfig().EffectiveUsageLimitWaitMinutes);
        Assert.Equal(1, new FactoryConfig { UsageLimitWaitMinutes = 0 }.EffectiveUsageLimitWaitMinutes);
        Assert.Equal(1, new FactoryConfig { UsageLimitWaitMinutes = -5 }.EffectiveUsageLimitWaitMinutes);
        Assert.Equal(45, new FactoryConfig { UsageLimitWaitMinutes = 45 }.EffectiveUsageLimitWaitMinutes);
    }

    [Fact]
    public void Values_below_the_floor_count_as_the_floor()
    {
        var config = new FactoryConfig { MaxTasks = 0, MaxReplans = -3 };

        Assert.Equal(1, config.EffectiveMaxTasks);
        Assert.Equal(0, config.EffectiveMaxReplans);
    }

    [Fact]
    public void maxTasks_and_maxReplans_are_read_from_json()
    {
        var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "config.json");
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(path, """{"maxTasks":3,"maxReplans":0}""");

            var config = FactoryConfig.Load(path);

            Assert.Equal(3, config.MaxTasks);
            Assert.Equal(0, config.MaxReplans);
            Assert.Equal(3, config.EffectiveMaxTasks);
            Assert.Equal(0, config.EffectiveMaxReplans);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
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
