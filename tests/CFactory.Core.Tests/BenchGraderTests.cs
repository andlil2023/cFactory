using System.Text.Json;
using CFactory.Core;

namespace CFactory.Core.Tests;

public sealed class BenchGraderTests : IDisposable
{
    private readonly string _state = Path.Combine(Path.GetTempPath(), "cfactory-grader-" + Guid.NewGuid().ToString("N"));
    private readonly string _worktree;
    private readonly InMemoryRunStore _runs = new();
    private readonly InMemoryBenchStore _bench;
    private readonly FakeCommandRunner _commands = new();
    private readonly FakeWorkspaceProvider _workspaces = new();

    public BenchGraderTests()
    {
        _worktree = Path.Combine(_state, "wt");
        Directory.CreateDirectory(_worktree);
        _bench = new InMemoryBenchStore(_runs);
    }

    public void Dispose() => Directory.Delete(_state, true);

    private FactoryConfig Config(params VerifyCommand[] verify) => new()
    {
        Repos = new() { ["r"] = new RepoConfig { Path = Path.Combine(_state, "repo"), Verify = [.. verify] } },
    };

    private BenchGrader Grader(FactoryConfig? config = null) =>
        new(_runs, _bench, _commands, _workspaces, config ?? Config(), _state);

    private void Write(string relative, string content)
    {
        var path = Path.Combine(_state, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private const string OneCommand = """[{"name":"grade","command":"dotnet","args":["test","grade"]}]""";

    private async Task<Run> SeedAsync(RunState end = RunState.Succeeded)
    {
        await _bench.CreateBenchAsync(null, 1, "{}", [new BenchRunSpec("alpha", 1, "T", PbiSnapshot.Create("b"), "r",
            Path.Combine(_state, "repo"), "abc1234")]);
        var run = (await _runs.ListRunsAsync()).Single();
        await _runs.SetRunWorkspaceAsync(run.Id, $"cfactory/run-{run.Id}", _worktree);
        await _runs.SetRunStateAsync(run.Id, RunState.Running);
        await _runs.SetRunStateAsync(run.Id, end);
        return (await _runs.GetRunAsync(run.Id))!;
    }

    private async Task<BenchItem> ItemAsync() => (await _bench.ListBenchItemsAsync(1)).Single();

    private async Task<BenchGrade> GradeOfAsync() =>
        JsonSerializer.Deserialize<BenchGrade>((await ItemAsync()).GradeJson!, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    [Fact]
    public async Task Files_are_copied_over_existing_ones_commands_run_in_the_worktree_and_the_worktree_is_removed()
    {
        Write("bench/alpha/grade/commands.json", OneCommand);
        Write("bench/alpha/grade/files/tests/G.cs", "answer");
        Write("wt/tests/G.cs", "old");
        var run = await SeedAsync();
        _commands.On("dotnet test grade", FakeCommand.Pass("all good"));

        await Grader().GradeAsync(run, CancellationToken.None);

        Assert.Equal("answer", File.ReadAllText(Path.Combine(_worktree, "tests", "G.cs")));
        var request = Assert.Single(_commands.Requests);
        Assert.Equal(_worktree, request.WorkingDirectory);
        var item = await ItemAsync();
        Assert.Equal(BenchResults.Passed, item.Result);
        var command = Assert.Single((await GradeOfAsync()).Commands);
        Assert.Equal("grade", command.Name);
        Assert.Equal(0, command.ExitCode);
        Assert.Equal(65, command.DurationSeconds);
        Assert.Contains("all good", command.Output);
        var removed = Assert.Single(_workspaces.Removed);
        Assert.Equal(_worktree, removed.WorktreePath);
        Assert.Equal($"cfactory/run-{run.Id}", removed.Branch);
        var stored = (await _runs.GetRunAsync(run.Id))!;
        Assert.Null(stored.WorktreePath);
        Assert.Equal($"cfactory/run-{run.Id}", stored.Branch);
    }

    [Fact]
    public async Task Without_commands_json_the_repository_verify_commands_grade()
    {
        var config = Config(new VerifyCommand { Name = "build", Command = "dotnet", Args = ["build"] },
            new VerifyCommand { Name = "test", Command = "dotnet", Args = ["test"] });
        var run = await SeedAsync();

        await Grader(config).GradeAsync(run, CancellationToken.None);

        Assert.Equal(["dotnet build", "dotnet test"], _commands.CommandLines);
        Assert.Equal(["build", "test"], (await GradeOfAsync()).Commands.Select(c => c.Name));
        Assert.Equal(BenchResults.Passed, (await ItemAsync()).Result);
    }

    [Fact]
    public async Task Only_the_last_8000_characters_of_the_output_are_stored()
    {
        Write("bench/alpha/grade/commands.json", OneCommand);
        var run = await SeedAsync();
        var lines = Enumerable.Range(0, 3000).Select(i => $"line {i:0000}").ToArray();
        _commands.On("dotnet test grade", FakeCommand.Pass(lines));

        await Grader().GradeAsync(run, CancellationToken.None);

        var output = Assert.Single((await GradeOfAsync()).Commands).Output;
        Assert.Equal(8000, output.Length);
        Assert.EndsWith("line 2999\n", output);
    }

    [Fact]
    public async Task A_non_zero_exit_and_a_timeout_are_failed()
    {
        Write("bench/alpha/grade/commands.json", OneCommand);
        var run = await SeedAsync();
        _commands.On("dotnet test grade", FakeCommand.Fail(1, "boom"));
        await Grader().GradeAsync(run, CancellationToken.None);
        Assert.Equal(BenchResults.Failed, (await ItemAsync()).Result);
        Assert.Equal(1, Assert.Single((await GradeOfAsync()).Commands).ExitCode);

        Assert.Equal(BenchResults.Failed, BenchGrader.ResultOf(RunState.Succeeded,
            new BenchGrade([new BenchGradeCommand("c", null, true, 1, "")])));
    }

    [Fact]
    public async Task A_command_that_cannot_be_started_is_error()
    {
        Write("bench/alpha/grade/commands.json", OneCommand);
        var run = await SeedAsync();
        _commands.On("dotnet test grade", new FakeCommand(Throws: new CommandStartException("no dotnet")));

        await Grader().GradeAsync(run, CancellationToken.None);

        Assert.Equal(BenchResults.Error, (await ItemAsync()).Result);
        Assert.Contains("no dotnet", (await GradeOfAsync()).Error);
    }

    [Fact]
    public async Task An_unreadable_commands_file_is_error()
    {
        Write("bench/alpha/grade/commands.json", "{ not json");
        var run = await SeedAsync();
        await Grader().GradeAsync(run, CancellationToken.None);
        Assert.Equal(BenchResults.Error, (await ItemAsync()).Result);
        Assert.Empty(_commands.Requests);
    }

    [Fact]
    public async Task No_commands_json_and_no_verify_commands_is_error()
    {
        var run = await SeedAsync();
        await Grader().GradeAsync(run, CancellationToken.None);
        Assert.Equal(BenchResults.Error, (await ItemAsync()).Result);
    }

    [Theory]
    [InlineData(RunState.ReviewFailed)]
    [InlineData(RunState.NeedsClarification)]
    [InlineData(RunState.Failed)]
    [InlineData(RunState.Stopped)]
    public async Task A_run_that_did_not_succeed_is_failed_and_nothing_is_copied_or_run(RunState end)
    {
        Write("bench/alpha/grade/commands.json", OneCommand);
        Write("bench/alpha/grade/files/tests/G.cs", "answer");
        var run = await SeedAsync(end);

        await Grader().GradeAsync(run, CancellationToken.None);

        Assert.Equal(BenchResults.Failed, (await ItemAsync()).Result);
        Assert.False(File.Exists(Path.Combine(_worktree, "tests", "G.cs")));
        Assert.Empty(_commands.Requests);
        Assert.Empty(_workspaces.Removed);
    }

    [Fact]
    public void The_result_follows_the_run_state_and_the_exit_codes()
    {
        BenchGrade Grade(params int[] exits) =>
            new([.. exits.Select((e, i) => new BenchGradeCommand($"c{i}", e, false, 1, ""))]);

        Assert.Equal(BenchResults.Passed, BenchGrader.ResultOf(RunState.Succeeded, Grade(0, 0)));
        Assert.Equal(BenchResults.Failed, BenchGrader.ResultOf(RunState.Succeeded, Grade(0, 2)));
        Assert.Equal(BenchResults.Error, BenchGrader.ResultOf(RunState.Succeeded, new BenchGrade([], "x")));
        Assert.Equal(BenchResults.Error, BenchGrader.ResultOf(RunState.Succeeded, null));
        foreach (var state in new[] { RunState.ReviewFailed, RunState.NeedsClarification, RunState.Failed, RunState.Stopped })
            Assert.Equal(BenchResults.Failed, BenchGrader.ResultOf(state, Grade(0)));
    }

    [Fact]
    public async Task A_succeeded_item_without_a_result_becomes_error_at_startup()
    {
        var run = await SeedAsync();

        await Grader().RecoverInterruptedAsync();

        var item = await ItemAsync();
        Assert.Equal(run.Id, item.RunId);
        Assert.Equal(BenchResults.Error, item.Result);
        Assert.Equal("grading interrupted", (await GradeOfAsync()).Error);
    }

    [Fact]
    public async Task Startup_leaves_items_of_other_run_states_alone()
    {
        await SeedAsync(RunState.Failed);

        await Grader().RecoverInterruptedAsync();

        Assert.Null((await ItemAsync()).Result);
    }

    [Theory]
    [InlineData("bench:alpha#2", true, "alpha", 2)]
    [InlineData("bench:a-1#10", true, "a-1", 10)]
    [InlineData("pbi:5", false, "", 0)]
    [InlineData("bench:Alpha#1", false, "", 0)]
    public void The_source_names_the_case_and_the_iteration(string source, bool ok, string name, int iteration)
    {
        Assert.Equal(ok, BenchGrader.TryParseSource(source, out var parsedName, out var parsedIteration));
        Assert.Equal(name, parsedName);
        Assert.Equal(iteration, parsedIteration);
    }
}
