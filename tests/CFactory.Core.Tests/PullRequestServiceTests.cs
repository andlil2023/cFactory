namespace CFactory.Core.Tests;

public class PullRequestServiceTests
{
    private const string Push = "git push origin cfactory/run-1";
    private const string Origin = "git remote get-url --push --all origin";
    private const string AzOk = """{"pullRequestId": 42, "repository": {"webUrl": "https://dev.azure.com/o/p/_git/r"}}""";

    private static FactoryConfig Config() => new()
    {
        Repos = new Dictionary<string, RepoConfig> { ["repo"] = new() { Path = "C:/r", BaseBranch = "develop" } },
    };

    private static async Task<(InMemoryRunStore Store, Run Run)> SeedAsync(string source = "pbi:7", bool succeeded = true,
        bool withRepo = true, bool withBranch = true)
    {
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync(source, "Add logout", PbiSnapshot.Create("b"), withRepo ? "repo" : null, withRepo ? "C:/r" : null);
        if (withBranch) await store.SetRunWorkspaceAsync(run.Id, $"cfactory/run-{run.Id}", "C:/w");
        if (succeeded)
        {
            await store.SetRunStateAsync(run.Id, RunState.Running);
            await store.SetRunStateAsync(run.Id, RunState.Succeeded);
        }
        return (store, run);
    }

    private static Task<string> Describe() => Task.FromResult("DESC");

    private static bool IsAz(string line) => line.StartsWith("az ", StringComparison.Ordinal);

    [Fact]
    public async Task Local_only_refuses_push_before_any_command()
    {
        var (store, run) = await SeedAsync();
        var commands = new FakeCommandRunner();
        var config = Config();
        config.Repos["repo"] = config.Repos["repo"] with { LocalOnly = true };
        var ex = await Assert.ThrowsAsync<PullRequestRefusedException>(() =>
            new PullRequestService(store, commands, config).OpenAsync(run.Id, Describe));
        Assert.Contains("local-only", ex.Message);
        Assert.Empty(commands.Requests);
    }

    [Fact]
    public async Task Unknown_run_returns_null()
    {
        var service = new PullRequestService(new InMemoryRunStore(), new FakeCommandRunner(), Config());
        Assert.Null(await service.OpenAsync(5, Describe));
    }

    [Fact]
    public async Task A_succeeded_benchmark_run_is_refused_and_no_command_runs()
    {
        var store = new InMemoryRunStore();
        var run = new InMemoryBenchStore(store);
        await run.CreateBenchAsync(null, 1, "{}", [new BenchRunSpec("alpha", 1, "T", PbiSnapshot.Create("b"), "repo", "C:/r", "abc1234")]);
        var benchRun = (await store.ListRunsAsync()).Single();
        await store.SetRunWorkspaceAsync(benchRun.Id, $"cfactory/run-{benchRun.Id}", "C:/w");
        await store.SetRunStateAsync(benchRun.Id, RunState.Running);
        await store.SetRunStateAsync(benchRun.Id, RunState.Succeeded);
        var commands = new FakeCommandRunner();

        var ex = await Assert.ThrowsAsync<PullRequestRefusedException>(
            () => new PullRequestService(store, new ScriptedAz(commands, AzOk), Config()).OpenAsync(benchRun.Id, Describe));

        Assert.Contains("benchmark run", ex.Message);
        Assert.Empty(commands.Requests);
        Assert.Null((await store.GetRunAsync(benchRun.Id))!.PullRequestUrl);
    }

    [Fact]
    public async Task Run_that_is_not_succeeded_is_refused_without_commands()
    {
        var (store, run) = await SeedAsync(succeeded: false);
        var commands = new FakeCommandRunner();
        var ex = await Assert.ThrowsAsync<PullRequestRefusedException>(() => new PullRequestService(store, commands, Config()).OpenAsync(run.Id, Describe));
        Assert.Contains("not Succeeded", ex.Message);
        Assert.Empty(commands.Requests);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Run_without_repository_or_branch_is_refused_without_commands(bool withRepo, bool withBranch)
    {
        var (store, run) = await SeedAsync(withRepo: withRepo, withBranch: withBranch);
        var commands = new FakeCommandRunner();
        var ex = await Assert.ThrowsAsync<PullRequestRefusedException>(() => new PullRequestService(store, commands, Config()).OpenAsync(run.Id, Describe));
        Assert.Contains("no repository or branch", ex.Message);
        Assert.Empty(commands.Requests);
    }

    [Fact]
    public async Task Repository_without_origin_is_refused_and_nothing_is_pushed()
    {
        var (store, run) = await SeedAsync();
        var commands = new FakeCommandRunner().On(Origin, FakeCommand.Fail(2, "error: No such remote 'origin'"));
        var ex = await Assert.ThrowsAsync<PullRequestRefusedException>(() => new PullRequestService(store, commands, Config()).OpenAsync(run.Id, Describe));
        Assert.Contains("no git remote 'origin'", ex.Message);
        Assert.Equal([Origin], commands.CommandLines);
    }

    [Fact]
    public async Task Run_that_already_has_a_pull_request_is_refused_with_its_url()
    {
        var (store, run) = await SeedAsync();
        await store.SetRunPullRequestAsync(run.Id, 3, "https://x/pullrequest/3");
        var commands = new FakeCommandRunner();
        var ex = await Assert.ThrowsAsync<PullRequestRefusedException>(() => new PullRequestService(store, commands, Config()).OpenAsync(run.Id, Describe));
        Assert.Contains("https://x/pullrequest/3", ex.Message);
        Assert.Empty(commands.Requests);
    }

    [Fact]
    public async Task Success_pushes_then_creates_a_draft_pull_request_and_stores_it()
    {
        var (store, run) = await SeedAsync();
        var commands = new FakeCommandRunner();
        var service = new PullRequestService(store, new ScriptedAz(commands, AzOk), Config());

        var updated = await service.OpenAsync(run.Id, Describe);

        Assert.Equal(42, updated!.PullRequestId);
        Assert.Equal("https://dev.azure.com/o/p/_git/r/pullrequest/42", updated.PullRequestUrl);
        Assert.Equal(updated, await store.GetRunAsync(run.Id));
        var lines = commands.CommandLines;
        Assert.Equal(new[] { Origin, Push }, lines.Take(2).ToArray());
        var az = commands.Requests[2];
        Assert.Equal("az", az.FileName);
        Assert.Equal(["repos", "pr", "create", "--draft", "--source-branch", "cfactory/run-1", "--target-branch", "develop",
            "--title", "Add logout", "--description", "DESC", "--output", "json", "--work-items", "7"], az.Args);
        Assert.All(commands.Requests, r => Assert.Equal("C:/r", r.WorkingDirectory));
    }

    [Theory]
    [InlineData("text")]
    [InlineData("https://github.com/acme/widgets/issues/7")]
    public async Task Non_work_item_source_leaves_the_Azure_description_unchanged(string source)
    {
        var (store, run) = await SeedAsync(source);
        var commands = new FakeCommandRunner();
        var created = await new PullRequestService(store, new ScriptedAz(commands, AzOk), Config()).OpenAsync(run.Id, Describe);
        Assert.Equal(42L, created!.PullRequestId);
        var az = commands.Requests.Single(r => r.FileName == "az");
        Assert.Equal(["repos", "pr", "create", "--draft", "--source-branch", "cfactory/run-1", "--target-branch", "develop",
            "--title", "Add logout", "--description", "DESC", "--output", "json"], az.Args);
    }

    [Fact]
    public async Task Failing_push_prints_its_output_and_stores_nothing()
    {
        var (store, run) = await SeedAsync();
        var commands = new FakeCommandRunner().On(Origin, FakeCommand.Pass("https://dev.azure.com/o/p/_git/r"))
            .On(Push, FakeCommand.Fail(1, "remote: denied"));
        var ex = await Assert.ThrowsAsync<PullRequestFailedException>(() => new PullRequestService(store, commands, Config()).OpenAsync(run.Id, Describe));
        Assert.Contains("remote: denied", ex.Message);
        Assert.DoesNotContain(commands.CommandLines, IsAz);
        Assert.Null((await store.GetRunAsync(run.Id))!.PullRequestId);
    }

    [Fact]
    public async Task Failing_az_prints_its_output_and_stores_nothing()
    {
        var (store, run) = await SeedAsync();
        var commands = new FakeCommandRunner();
        var ex = await Assert.ThrowsAsync<PullRequestFailedException>(() =>
            new PullRequestService(store, new ScriptedAz(commands, "ERROR: Please run 'az login'", 1), Config()).OpenAsync(run.Id, Describe));
        Assert.Contains("az login", ex.Message);
        var stored = (await store.GetRunAsync(run.Id))!;
        Assert.Null(stored.PullRequestId);
        Assert.Null(stored.PullRequestUrl);
    }

    [Fact]
    public async Task Az_that_cannot_be_started_is_a_failure()
    {
        var (store, run) = await SeedAsync();
        var commands = new FakeCommandRunner();
        var ex = await Assert.ThrowsAsync<PullRequestFailedException>(() =>
            new PullRequestService(store, new ScriptedAz(commands, "", 0, throws: true), Config()).OpenAsync(run.Id, Describe));
        Assert.Contains("az", ex.Message);
        Assert.Contains("not found", ex.Message);
        Assert.Null((await store.GetRunAsync(run.Id))!.PullRequestId);
    }

    [Fact]
    public async Task Unreadable_az_output_is_a_failure_and_stores_nothing()
    {
        var (store, run) = await SeedAsync();
        var ex = await Assert.ThrowsAsync<PullRequestFailedException>(() =>
            new PullRequestService(store, new ScriptedAz(new FakeCommandRunner(), "hello"), Config()).OpenAsync(run.Id, Describe));
        Assert.Contains("hello", ex.Message);
        Assert.Null((await store.GetRunAsync(run.Id))!.PullRequestId);
    }

    [Fact]
    public async Task After_a_creation_failure_a_second_call_pushes_again_and_creates()
    {
        var (store, run) = await SeedAsync();
        var commands = new FakeCommandRunner();
        var az = new ScriptedAz(commands, ("boom", 1), (AzOk, 0));
        var service = new PullRequestService(store, az, Config());

        await Assert.ThrowsAsync<PullRequestFailedException>(() => service.OpenAsync(run.Id, Describe));
        Assert.Null((await store.GetRunAsync(run.Id))!.PullRequestId);
        var updated = await service.OpenAsync(run.Id, Describe);

        Assert.Equal(2, commands.CommandLines.Count(l => l == Push));
        Assert.Equal(2, commands.Requests.Count(r => r.FileName == "az"));
        Assert.Equal(42, updated!.PullRequestId);
        Assert.Equal(42, (await store.GetRunAsync(run.Id))!.PullRequestId);
    }
}

/// <summary>Records every call in the inner fake runner; az calls answer with the scripted output and exit code.</summary>
public sealed class ScriptedAz : ICommandRunner
{
        private readonly FakeCommandRunner _inner;
        private readonly (string Output, int Exit)[] _answers;
        private readonly bool _throws;
        private int _calls;

        public ScriptedAz(FakeCommandRunner inner, string output, int exit = 0, bool throws = false)
            : this(inner, [(output, exit)]) => _throws = throws;

        public ScriptedAz(FakeCommandRunner inner, params (string Output, int Exit)[] answers)
        {
            _inner = inner.On("git remote get-url --push --all origin", FakeCommand.Pass("https://dev.azure.com/o/p/_git/r"));
            _answers = answers;
        }

        public async Task<CommandResult> RunAsync(CommandRequest request, Func<string, Task> onLine, CancellationToken ct)
        {
            if (request.FileName != "az") return await _inner.RunAsync(request, onLine, ct);
            await _inner.RunAsync(request, _ => Task.CompletedTask, ct);
            if (_throws) throw new CommandStartException("az: executable not found");
            var (output, exit) = _answers[Math.Min(_calls++, _answers.Length - 1)];
            await onLine(output);
            return new CommandResult(exit, false, TimeSpan.Zero);
        }
}
