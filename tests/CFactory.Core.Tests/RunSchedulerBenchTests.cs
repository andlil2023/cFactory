using CFactory.Core;

namespace CFactory.Core.Tests;

public sealed class RunSchedulerBenchTests : IDisposable
{
    private readonly string state = Path.Combine(Path.GetTempPath(), "cfactory-benchsvc-" + Guid.NewGuid().ToString("N"));

    public RunSchedulerBenchTests() => Directory.CreateDirectory(state);

    public void Dispose() => Directory.Delete(state, true);

    private static FactoryConfig Config(string state, int maxAttempts = 5, List<ReviewerConfig>? reviewers = null) => new()
    {
        Repos = new() { ["cfactory"] = new RepoConfig { Path = Path.Combine(state, "repo") } },
        MaxAttempts = maxAttempts,
        Reviewers = reviewers,
    };

    private void AddCase(string name, string commit = "abc1234")
    {
        var dir = Path.Combine(state, "bench", name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "case.md"),
            $"---\nrepo: cfactory\nbaseCommit: {commit}\ntitle: Title {name}\n---\nPBI text of {name}.\n");
    }

    private void Write(string relative, string content)
    {
        var path = Path.Combine(state, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    [Fact]
    public void The_rules_hash_changes_when_a_rule_file_changes()
    {
        Write("rules/a.md", "one");
        var before = BenchConfigSnapshot.HashFiles(Path.Combine(state, "rules"), Path.Combine(state, "reviewers"), []);
        Assert.Equal(before, BenchConfigSnapshot.HashFiles(Path.Combine(state, "rules"), Path.Combine(state, "reviewers"), []));
        Write("rules/a.md", "two");
        Assert.NotEqual(before, BenchConfigSnapshot.HashFiles(Path.Combine(state, "rules"), Path.Combine(state, "reviewers"), []));
    }

    [Fact]
    public void The_rules_hash_changes_when_a_reviewer_prompt_file_changes()
    {
        Write("reviewers/focus.md", "one");
        string Hash() => BenchConfigSnapshot.HashFiles(Path.Combine(state, "rules"), Path.Combine(state, "reviewers"), ["focus.md"]);
        var before = Hash();
        Write("reviewers/focus.md", "two");
        Assert.NotEqual(before, Hash());
    }

    [Fact]
    public void The_snapshot_hash_covers_the_configured_prompt_files()
    {
        Write("reviewers/focus.md", "one");
        var config = Config(state, reviewers: [new ReviewerConfig { Name = "x", PromptFile = "focus.md" }]);
        var before = BenchConfigSnapshot.Capture(config, state, "v").RulesHash;
        Write("reviewers/focus.md", "two");
        Assert.NotEqual(before, BenchConfigSnapshot.Capture(config, state, "v").RulesHash);
    }

    [Theory]
    [InlineData("1.2.3+abcdef0123", "abcdef0123")]
    [InlineData("1.2.3", "unknown")]
    [InlineData("1.2.3+", "unknown")]
    [InlineData("", "unknown")]
    [InlineData(null, "unknown")]
    public void The_version_is_the_commit_after_the_plus(string? informational, string expected) =>
        Assert.Equal(expected, BenchConfigSnapshot.ParseVersion(informational));

    [Fact]
    public void The_snapshot_round_trips_through_json()
    {
        var snapshot = BenchConfigSnapshot.Capture(Config(state), state, "abc");
        var back = BenchConfigSnapshot.FromJson(snapshot.ToJson());
        Assert.Equal(5, back.MaxAttempts);
        Assert.Equal("abc", back.Version);
        Assert.Equal("sonnet", back.Models["implement"]);
        Assert.Equal("acceptance", Assert.Single(back.Reviewers).Name);
    }

    [Fact]
    public async Task Two_cases_with_k_2_queue_four_runs()
    {
        AddCase("alpha", "aaa1111");
        AddCase("beta", "bbb2222");
        var runs = new InMemoryRunStore();
        var service = new BenchService(new InMemoryBenchStore(runs), Config(state), new FakeWorkspaceProvider(), state);

        var started = await service.StartAsync([], 2, "first", CancellationToken.None);

        Assert.Equal(4, started.RunsQueued);
        Assert.Equal("first", started.Bench.Label);
        var all = await runs.ListRunsAsync();
        Assert.Equal(4, all.Count);
        Assert.All(all, r =>
        {
            Assert.Equal(RunState.Queued, r.State);
            Assert.Equal(started.Bench.Id, r.BenchId);
            Assert.Equal("cfactory", r.Repo);
        });
        Assert.Equal(["bench:alpha#1", "bench:alpha#2", "bench:beta#1", "bench:beta#2"], all.Select(r => r.Source));
        Assert.Equal(["aaa1111", "aaa1111", "bbb2222", "bbb2222"], all.Select(r => r.BaseCommit));
    }

    [Fact]
    public async Task K_defaults_to_3_and_the_scheduler_is_woken()
    {
        AddCase("alpha");
        var woken = 0;
        var runs = new InMemoryRunStore();
        var service = new BenchService(new InMemoryBenchStore(runs), Config(state), new FakeWorkspaceProvider(), state, () => woken++);

        var started = await service.StartAsync(["alpha"], null, null, CancellationToken.None);

        Assert.Equal(3, started.RunsQueued);
        Assert.Equal(3, started.Bench.K);
        Assert.Equal(1, woken);
    }

    [Fact]
    public async Task A_k_below_1_unknown_cases_and_invalid_cases_queue_nothing()
    {
        AddCase("alpha");
        var dir = Path.Combine(state, "bench", "broken");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "case.md"), "no front matter");
        var runs = new InMemoryRunStore();
        var bench = new InMemoryBenchStore(runs);
        var service = new BenchService(bench, Config(state), new FakeWorkspaceProvider(), state);

        await Assert.ThrowsAsync<BenchStartException>(() => service.StartAsync(["alpha"], 0, null, CancellationToken.None));
        var unknown = await Assert.ThrowsAsync<BenchStartException>(() => service.StartAsync(["ghost"], 1, null, CancellationToken.None));
        Assert.Contains("ghost", unknown.Message);
        var broken = await Assert.ThrowsAsync<BenchStartException>(() => service.StartAsync(["alpha", "broken"], 1, null, CancellationToken.None));
        Assert.Contains("Malformed: broken", broken.Message);
        await Assert.ThrowsAsync<BenchStartException>(() => service.StartAsync([], 1, null, CancellationToken.None));

        Assert.Empty(await runs.ListRunsAsync());
        Assert.Empty(await bench.ListBenchesAsync());
    }

    [Fact]
    public async Task A_stored_configuration_does_not_change_when_the_configuration_changes_later()
    {
        AddCase("alpha");
        var runs = new InMemoryRunStore();
        var bench = new InMemoryBenchStore(runs);
        var first = await new BenchService(bench, Config(state, 5), new FakeWorkspaceProvider(), state)
            .StartAsync([], 1, null, CancellationToken.None);
        var second = await new BenchService(bench, Config(state, 9), new FakeWorkspaceProvider(), state)
            .StartAsync([], 1, null, CancellationToken.None);

        var firstStored = await bench.GetBenchAsync(first.Bench.Id);
        var secondStored = await bench.GetBenchAsync(second.Bench.Id);

        Assert.Equal(5, BenchConfigSnapshot.FromJson(firstStored!.ConfigJson).MaxAttempts);
        Assert.Equal(first.Bench.ConfigJson, firstStored.ConfigJson);
        Assert.Equal(9, BenchConfigSnapshot.FromJson(secondStored!.ConfigJson).MaxAttempts);
    }
}
