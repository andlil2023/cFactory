using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using CFactory.Contracts;
using CFactory.Core;
using CFactory.Core.Tests;
using CFactory.Storage;

namespace CFactory.Host.Tests;

public sealed class BenchCliTests : IDisposable
{
    private readonly string state = Path.Combine(Path.GetTempPath(), "cfactory-benchcli-" + Guid.NewGuid().ToString("N"));
    private readonly string repo;
    private readonly string commit;

    public BenchCliTests()
    {
        repo = Path.Combine(state, "repo");
        Directory.CreateDirectory(repo);
        Git("init", "--quiet", "-b", "main");
        Git("config", "user.name", "t");
        Git("config", "user.email", "t@example.invalid");
        Git("config", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "a\n");
        Git("add", "-A");
        Git("commit", "--quiet", "-m", "initial");
        commit = Git("rev-parse", "HEAD");
        new FactoryConfig { Repos = new() { ["cfactory"] = new RepoConfig { Path = repo } } }
            .Save(ConfigLoader.ConfigPath(state));
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(state, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(state, true);
    }

    private string Git(params string[] args)
    {
        var psi = new ProcessStartInfo("git") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        psi.ArgumentList.Add("-C");
        psi.ArgumentList.Add(repo);
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
        return output.Trim();
    }

    private void AddCase(string name, string caseMd, string? commands = null)
    {
        var dir = Path.Combine(state, "bench", name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "case.md"), caseMd);
        if (commands is null) return;
        Directory.CreateDirectory(Path.Combine(dir, "grade"));
        File.WriteAllText(Path.Combine(dir, "grade", "commands.json"), commands);
    }

    private void CopyCases(string destinationState)
    {
        foreach (var dir in Directory.GetDirectories(Path.Combine(state, "bench")))
        {
            var target = Path.Combine(destinationState, "bench", Path.GetFileName(dir));
            Directory.CreateDirectory(target);
            foreach (var file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
            {
                var to = Path.Combine(target, Path.GetRelativePath(dir, file));
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Copy(file, to, true);
            }
        }
    }

    private string CaseMd(string repoName = "cfactory", string? baseCommit = null) =>
        $"---\nrepo: {repoName}\nbaseCommit: {baseCommit ?? commit}\ntitle: T\n---\nDo it.\n";

    private async Task<(int Exit, string Out, string Err)> CheckAsync()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var context = new CliContext(state, stdout, stderr, new FakeDashboardLauncher(),
            _ => new FakeAgentRunner(), _ => new CFactory.Workspaces.GitWorkspaceProvider(), TimeProvider.System);
        var exit = await Commands.RunAsync(["bench", "check"], context);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    [Fact]
    public async Task Run_queues_k_runs_per_case_and_prints_the_benchmark_id()
    {
        AddCase("alpha", CaseMd());
        AddCase("beta", CaseMd());
        var repos = new Dictionary<string, RepoConfig> { ["cfactory"] = new RepoConfig { Path = repo } };
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner { Hold = true }, repos: repos);
        CopyCases(factory.Directory);
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var context = new CliContext(factory.Directory, stdout, stderr, new FakeDashboardLauncher(),
            _ => new FakeAgentRunner(), _ => new CFactory.Workspaces.GitWorkspaceProvider(), TimeProvider.System);

        var exit = await Commands.RunAsync(["bench", "run", "--k", "2", "--label", "first"], context);

        Assert.Equal(0, exit);
        Assert.Equal("", stderr.ToString());
        Assert.Contains("Benchmark #1 queued: 4 runs.", stdout.ToString());
        var runs = await factory.Store.ListRunsAsync();
        var benchRuns = runs.Where(r => r.BenchId == 1).OrderBy(r => r.Source, StringComparer.Ordinal).ToList();
        Assert.Equal(4, benchRuns.Count);
        Assert.Equal(["bench:alpha#1", "bench:alpha#2", "bench:beta#1", "bench:beta#2"], benchRuns.Select(r => r.Source));
        Assert.All(benchRuns, r => Assert.Equal(commit, r.BaseCommit));
        var items = await ((IBenchStore)factory.Store).ListBenchItemsAsync(1);
        Assert.Equal(4, items.Count);
        Assert.Equal(4, items.Select(i => i.RunId).Distinct().Count());
    }

    [Fact]
    public async Task Run_refuses_an_unknown_case_and_queues_nothing()
    {
        AddCase("alpha", CaseMd());
        var repos = new Dictionary<string, RepoConfig> { ["cfactory"] = new RepoConfig { Path = repo } };
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner { Hold = true }, repos: repos);
        CopyCases(factory.Directory);
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var context = new CliContext(factory.Directory, stdout, stderr, new FakeDashboardLauncher(),
            _ => new FakeAgentRunner(), _ => new CFactory.Workspaces.GitWorkspaceProvider(), TimeProvider.System);

        Assert.Equal(1, await Commands.RunAsync(["bench", "run", "--case", "ghost"], context));
        Assert.Contains("ghost", stderr.ToString());
        Assert.Equal(1, await Commands.RunAsync(["bench", "run", "--k", "0"], context));
        Assert.Empty(await factory.Store.ListRunsAsync());
    }

    private static async Task<(int Exit, string Out, string Err)> RunCliAsync(TestFactory factory, params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var context = new CliContext(factory.Directory, stdout, stderr, new FakeDashboardLauncher(),
            _ => new FakeAgentRunner(), _ => new CFactory.Workspaces.GitWorkspaceProvider(), TimeProvider.System);
        var exit = await Commands.RunAsync(args, context);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    private static async Task WaitForAsync(Func<Task<bool>> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Timed out waiting for " + what);
            await Task.Delay(50);
        }
    }

    private async Task<TestFactory> StartWithCasesAsync(params string[] caseNames)
    {
        foreach (var name in caseNames) AddCase(name, CaseMd());
        var repos = new Dictionary<string, RepoConfig> { ["cfactory"] = new RepoConfig { Path = repo } };
        var factory = await TestFactory.StartAsync(new FakeAgentRunner { Hold = true }, repos: repos);
        CopyCases(factory.Directory);
        return factory;
    }

    [Fact]
    public async Task Status_lists_the_benchmarks_and_shows_the_items_of_one()
    {
        await using var factory = await StartWithCasesAsync("alpha", "beta");
        Assert.Equal(0, (await RunCliAsync(factory, "bench", "run", "--k", "1", "--label", "first")).Exit);

        var list = await RunCliAsync(factory, "bench", "status");
        Assert.Equal(0, list.Exit);
        Assert.Contains("Label", list.Out);
        Assert.Contains("#1", list.Out);
        Assert.Contains("first", list.Out);
        Assert.Contains("/2", list.Out);

        var one = await RunCliAsync(factory, "bench", "status", "1");
        Assert.Equal(0, one.Exit);
        Assert.Contains("Benchmark #1 first: k 1", one.Out);
        Assert.Contains("alpha", one.Out);
        Assert.Contains("beta", one.Out);
        Assert.Contains("Result", one.Out);

        var missing = await RunCliAsync(factory, "bench", "status", "99");
        Assert.Equal(1, missing.Exit);
        Assert.Contains("Benchmark #99 not found", missing.Err);
    }

    [Fact]
    public async Task Report_shows_the_stored_configuration_cases_and_totals()
    {
        await using var factory = await StartWithCasesAsync("alpha");
        Assert.Equal(0, (await RunCliAsync(factory, "bench", "run", "--k", "2")).Exit);

        var report = await RunCliAsync(factory, "bench", "report", "1");

        Assert.Equal(0, report.Exit);
        Assert.Contains("Configuration:", report.Out);
        Assert.Contains("maxAttempts", report.Out);
        Assert.Contains("rules and prompts hash:", report.Out);
        Assert.Contains("pass@k", report.Out);
        Assert.Contains("pass^k", report.Out);
        Assert.Contains("Total:", report.Out);
        Assert.Contains("Items with error: 0", report.Out);
        Assert.Equal(1, (await RunCliAsync(factory, "bench", "report", "99")).Exit);
    }

    // The test owns state, so closing the writer cannot delete the database before the reader opens it.
    private async Task<long> CreatePersistedBenchmarkAsync(FactoryConfig config)
    {
        await using var store = new SqliteRunStore(Path.Combine(state, "factory.db"), TimeProvider.System);
        await store.InitializeAsync();
        var service = new BenchService((IBenchStore)store, config, new CFactory.Workspaces.GitWorkspaceProvider(), state);
        return (await service.StartAsync(null, 1, null, CancellationToken.None)).Bench.Id;
    }

    [Theory]
    [InlineData(0, 7)]
    [InlineData(2, 0)]
    public async Task Start_persists_both_replan_caps_as_numbers_after_reopening(int newTasks, int replacedTasks)
    {
        AddCase("alpha", CaseMd());
        var config = new FactoryConfig
        {
            Repos = new() { ["cfactory"] = new RepoConfig { Path = repo } },
            MaxNewTasksPerReplan = newTasks,
            MaxReplacedTasksPerRun = replacedTasks,
        };
        var id = await CreatePersistedBenchmarkAsync(config);

        await using var store = new SqliteRunStore(Path.Combine(state, "factory.db"), TimeProvider.System);
        await store.InitializeAsync();
        var bench = await ((IBenchStore)store).GetBenchAsync(id);
        Assert.NotNull(bench);
        using var json = JsonDocument.Parse(bench.ConfigJson);
        var newCap = json.RootElement.GetProperty("maxNewTasksPerReplan");
        var replacedCap = json.RootElement.GetProperty("maxReplacedTasksPerRun");
        Assert.Equal(JsonValueKind.Number, newCap.ValueKind);
        Assert.Equal(newTasks, newCap.GetInt32());
        Assert.Equal(JsonValueKind.Number, replacedCap.ValueKind);
        Assert.Equal(replacedTasks, replacedCap.GetInt32());
    }

    [Fact]
    public async Task Report_api_and_cli_use_the_original_configuration_after_reopening()
    {
        AddCase("alpha", CaseMd());
        var repos = new Dictionary<string, RepoConfig> { ["cfactory"] = new RepoConfig { Path = repo } };
        var id = await CreatePersistedBenchmarkAsync(new FactoryConfig
        {
            Repos = repos, MaxAttempts = 5, MaxNewTasksPerReplan = 0, MaxReplacedTasksPerRun = 7,
        });
        long legacyId;
        await using (var writer = new SqliteRunStore(Path.Combine(state, "factory.db"), TimeProvider.System))
        {
            await writer.InitializeAsync();
            const string legacy = """{"models":{},"reviewers":[],"maxAttempts":5,"maxTasks":10,"maxReplans":2,"rulesHash":"old","version":"old"}""";
            legacyId = (await ((IBenchStore)writer).CreateBenchAsync("legacy", 1, legacy, [])).Id;
        }
        var reopened = new FactoryConfig
        {
            Repos = repos, MaxAttempts = 9, MaxNewTasksPerReplan = 4, MaxReplacedTasksPerRun = 8,
            ApiPort = TestPorts.Free(), DashboardPort = TestPorts.Free(),
        };
        reopened.Save(ConfigLoader.ConfigPath(state));

        await using var store = new SqliteRunStore(Path.Combine(state, "factory.db"), TimeProvider.System);
        await store.InitializeAsync();
        await using var app = FactoryApp.Build(reopened, store, new FakeAgentRunner { Hold = true },
            new FakeWorkspaceProvider(), new FakeCommandRunner(), [], Path.Combine(state, "work"), state);
        await app.StartAsync();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{reopened.ApiPort}") };
            using var json = JsonDocument.Parse(await http.GetStringAsync($"/api/bench/{id}"));
            var config = json.RootElement.GetProperty("config");
            Assert.Equal(5, config.GetProperty("maxAttempts").GetInt32());
            Assert.Equal(0, config.GetProperty("maxNewTasksPerReplan").GetInt32());
            Assert.Equal(7, config.GetProperty("maxReplacedTasksPerRun").GetInt32());
            using var legacyJson = JsonDocument.Parse(await http.GetStringAsync($"/api/bench/{legacyId}"));
            var legacyConfig = legacyJson.RootElement.GetProperty("config");
            foreach (var name in new[] { "maxNewTasksPerReplan", "maxReplacedTasksPerRun" })
                Assert.True(!legacyConfig.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null);

            var stdout = new StringWriter();
            var stderr = new StringWriter();
            var context = new CliContext(state, stdout, stderr, new FakeDashboardLauncher(),
                _ => new FakeAgentRunner(), _ => new CFactory.Workspaces.GitWorkspaceProvider(), TimeProvider.System);
            Assert.Equal(0, await Commands.RunAsync(["bench", "report", id.ToString()], context));
            Assert.Equal("", stderr.ToString());
            Assert.Contains("maxAttempts 5,", stdout.ToString());
            Assert.Contains("maxNewTasksPerReplan 0, maxReplacedTasksPerRun 7", stdout.ToString());

            stdout.GetStringBuilder().Clear();
            stderr.GetStringBuilder().Clear();
            Assert.Equal(0, await Commands.RunAsync(["bench", "report", legacyId.ToString()], context));
            Assert.Equal("", stderr.ToString());
            Assert.Contains("maxNewTasksPerReplan -, maxReplacedTasksPerRun -", stdout.ToString());
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task Report_with_compare_shows_the_differences_and_cases_in_only_one_benchmark()
    {
        await using var factory = await StartWithCasesAsync("alpha", "beta");
        Assert.Equal(0, (await RunCliAsync(factory, "bench", "run", "--k", "1")).Exit);
        var first = (await ((IBenchStore)factory.Store).GetBenchAsync(1))!;
        var changed = BenchConfigSnapshot.FromJson(first.ConfigJson) with { RulesHash = "different-hash" };
        await ((IBenchStore)factory.Store).CreateBenchAsync("second", 1, changed.ToJson(),
        [
            new BenchRunSpec("alpha", 1, "T", PbiSnapshot.Create("x"), "cfactory", repo, commit),
            new BenchRunSpec("gamma", 1, "T", PbiSnapshot.Create("x"), "cfactory", repo, commit),
        ]);

        var result = await RunCliAsync(factory, "bench", "report", "2", "--compare", "1");

        Assert.Equal(0, result.Exit);
        Assert.Contains("The configurations differ", result.Out);
        Assert.Contains("rulesHash: different-hash", result.Out);
        Assert.Contains("Only in #2, not compared: gamma", result.Out);
        Assert.Contains("Only in #1, not compared: beta", result.Out);
        Assert.Contains("Per case in both", result.Out);
        Assert.Equal(1, (await RunCliAsync(factory, "bench", "report", "2", "--compare", "77")).Exit);
    }

    [Theory]
    [InlineData(1, 10, 3, 10, "  maxNewTasksPerReplan: 1 (was 3)")]
    [InlineData(1, 10, 1, 12, "  maxReplacedTasksPerRun: 10 (was 12)")]
    [InlineData(1, 10, 3, 12, "  maxNewTasksPerReplan: 1 (was 3)|  maxReplacedTasksPerRun: 10 (was 12)")]
    [InlineData(1, 10, 1, 10, "")]
    [InlineData(null, null, 0, 0, "  maxNewTasksPerReplan: - (was 0)|  maxReplacedTasksPerRun: - (was 0)")]
    [InlineData(0, 0, null, null, "  maxNewTasksPerReplan: 0 (was -)|  maxReplacedTasksPerRun: 0 (was -)")]
    [InlineData(null, null, null, null, "")]
    public async Task Compare_reports_independent_caps_and_preserves_unknowns(int? newCap, int? replacedCap,
        int? otherNewCap, int? otherReplacedCap, string expected)
    {
        await using var factory = await StartWithCasesAsync("alpha");
        const string legacy = """{"models":{},"reviewers":[],"maxAttempts":5,"maxTasks":10,"maxReplans":2,"rulesHash":"old","version":"old"}""";
        async Task<long> SaveAsync(int? n, int? r)
        {
            var json = System.Text.Json.Nodes.JsonNode.Parse(legacy)!.AsObject();
            if (n.HasValue) json["maxNewTasksPerReplan"] = n.Value;
            if (r.HasValue) json["maxReplacedTasksPerRun"] = r.Value;
            return (await ((IBenchStore)factory.Store).CreateBenchAsync(null, 1, json.ToJsonString(), [])).Id;
        }
        var id = await SaveAsync(newCap, replacedCap);
        var otherId = await SaveAsync(otherNewCap, otherReplacedCap);
        var result = await RunCliAsync(factory, "bench", "report", id.ToString(), "--compare", otherId.ToString());
        Assert.Equal(0, result.Exit);
        var section = result.Out.Split("Per case in both", StringSplitOptions.None)[0]
            .Split("Compared with benchmark", StringSplitOptions.None)[1];
        var rows = section.Split('\n').Select(line => line.TrimEnd('\r'))
            .Where(line => line.StartsWith("  max", StringComparison.Ordinal)).ToArray();
        Assert.Equal(expected.Length == 0 ? [] : expected.Split('|'), rows);
        if (expected.Length == 0) Assert.Contains("The configurations do not differ.", section);
        else Assert.Contains("The configurations differ:", section);

        var comparison = await factory.Http.GetFromJsonAsync<BenchCompareDto>($"/api/bench/{id}/compare/{otherId}");
        Assert.NotNull(comparison);
        var expectedDifferences = new List<BenchConfigDifferenceDto>();
        if (newCap != otherNewCap)
            expectedDifferences.Add(new("maxNewTasksPerReplan", newCap?.ToString(), otherNewCap?.ToString()));
        if (replacedCap != otherReplacedCap)
            expectedDifferences.Add(new("maxReplacedTasksPerRun", replacedCap?.ToString(), otherReplacedCap?.ToString()));
        Assert.Equal(expectedDifferences, comparison.Differences);
        var saved = (await ((IBenchStore)factory.Store).GetBenchAsync(id))!;
        var otherSaved = (await ((IBenchStore)factory.Store).GetBenchAsync(otherId))!;
        var coreDifferences = BenchReport.ConfigDifferences(BenchConfigSnapshot.FromJson(saved.ConfigJson),
            BenchConfigSnapshot.FromJson(otherSaved.ConfigJson));
        Assert.Equal(expectedDifferences, coreDifferences.Select(d => new BenchConfigDifferenceDto(d.Field, d.Value, d.Other)));
    }

    [Fact]
    public async Task Bench_endpoints_answer_404_for_an_unknown_benchmark()
    {
        await using var factory = await StartWithCasesAsync("alpha");
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await factory.Http.GetAsync("/api/bench/42")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await factory.Http.GetAsync("/api/bench/42/compare/43")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await factory.Http.PostAsync("/api/bench/42/stop", null)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await factory.Http.GetAsync("/api/bench")).StatusCode);
    }

    [Fact]
    public async Task Stop_stops_the_runs_of_the_benchmark_and_leaves_an_ordinary_run_alone()
    {
        await using var factory = await StartWithCasesAsync("alpha");
        Assert.Equal(0, (await RunCliAsync(factory, "bench", "run", "--k", "2")).Exit);
        var submitted = await factory.Http.PostAsJsonAsync("/api/runs", new SubmitRequest("text", "ordinary", "Do it."));
        var ordinary = (await submitted.Content.ReadFromJsonAsync<RunDto>())!;

        var stop = await RunCliAsync(factory, "bench", "stop", "1");

        Assert.Equal(0, stop.Exit);
        Assert.Contains("Benchmark #1: stopping", stop.Out);
        var items = await ((IBenchStore)factory.Store).ListBenchItemsAsync(1);
        await WaitForAsync(async () =>
        {
            foreach (var item in items)
                if ((await factory.Store.GetRunAsync(item.RunId))!.State != RunState.Stopped) return false;
            return true;
        }, "the benchmark runs to stop");
        Assert.NotEqual(RunState.Stopped, (await factory.Store.GetRunAsync(ordinary.Id))!.State);

        var status = await RunCliAsync(factory, "bench", "status", "1");
        Assert.Contains("Stopped", status.Out);
        Assert.Contains("failed", status.Out);
        Assert.Equal(1, (await RunCliAsync(factory, "bench", "stop", "99")).Exit);
    }

    [Fact]
    public async Task Check_passes_for_valid_cases_without_a_running_factory()
    {
        AddCase("one", CaseMd());
        AddCase("two", CaseMd(), """[{ "name": "t", "command": "dotnet", "args": ["test"] }]""");
        var result = await CheckAsync();
        Assert.Equal(0, result.Exit);
        Assert.Equal("", result.Err);
    }

    [Fact]
    public async Task Check_prints_a_Malformed_line_for_each_problem_and_exits_1()
    {
        AddCase("good", CaseMd());
        AddCase("nokey", "---\nrepo: cfactory\ntitle: T\n---\nDo it.\n");
        AddCase("norepo", CaseMd("ghost"));
        AddCase("nocommit", CaseMd(baseCommit: "deadbeefdeadbeef"));
        AddCase("badcmd", CaseMd(), "{ nope");
        AddCase("Bad_Name", CaseMd());

        var result = await CheckAsync();

        Assert.Equal(1, result.Exit);
        Assert.Contains("Malformed: nokey: baseCommit is required", result.Err);
        Assert.Contains("Malformed: norepo: repository 'ghost' is not configured", result.Err);
        Assert.Contains("Malformed: nocommit: baseCommit 'deadbeefdeadbeef' does not exist", result.Err);
        Assert.Contains("Malformed: badcmd: commands.json", result.Err);
        Assert.Contains("Malformed: Bad_Name:", result.Err);
        Assert.DoesNotContain("Malformed: good", result.Err);
    }
}
