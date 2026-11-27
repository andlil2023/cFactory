using CFactory.Core;

namespace CFactory.Core.Tests;

/// <summary>Benchmark runs in the scheduler: when the grader runs, Review failed, the slot, and ordinary runs.</summary>
public partial class RunSchedulerTests
{
    private sealed class HookGrader : IBenchGrader
    {
        private readonly object _lock = new();
        private readonly List<long> _graded = [];
        public Func<Run, CancellationToken, Task> OnGrade { get; set; } = (_, _) => Task.CompletedTask;

        public IReadOnlyList<long> Graded
        {
            get { lock (_lock) return [.. _graded]; }
        }

        public async Task GradeAsync(Run run, CancellationToken ct)
        {
            lock (_lock) _graded.Add(run.Id);
            await OnGrade(run, ct);
        }

        public Task RecoverInterruptedAsync() => Task.CompletedTask;
    }

    private static string GradeFile => Path.Combine("tests", "GradeTests.cs");

    private static async Task QueueBenchRunsAsync(Harness h, InMemoryBenchStore bench, params string[] cases)
    {
        await bench.CreateBenchAsync(null, 1, "{}",
            [.. cases.Select(c => new BenchRunSpec(c, 1, $"T {c}", PbiSnapshot.Create($"body {c}"), "r", h.RepoPath, "abc1234"))]);
    }

    private static void WriteCase(string state, string name, bool withFile = true)
    {
        var grade = Path.Combine(state, "bench", name, "grade");
        Directory.CreateDirectory(grade);
        File.WriteAllText(Path.Combine(grade, "commands.json"), """[{"name":"grade","command":"dotnet","args":["test"]}]""");
        if (!withFile) return;
        var file = Path.Combine(grade, "files", GradeFile);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "// answer");
    }

    private static void StartLoop(Harness h) => h.AttachLoop(h.Scheduler.RunLoopAsync(h.LoopToken));

    [Fact]
    public async Task Grader_files_are_copied_only_after_the_run_is_stored_as_Succeeded()
    {
        var hook = new HookGrader();
        await using var h = new Harness(startLoop: false, grader: hook);
        var state = Path.Combine(h.WorkRoot, "state");
        WriteCase(state, "alpha");
        WriteCase(state, "beta");
        var bench = new InMemoryBenchStore(h.Store);
        var real = new BenchGrader(h.Store, bench, h.Commands, h.Workspaces, h.Config, state);

        var sawFile = new List<bool>();
        var failing = false;
        h.Runner.AnswersInvestigation = false;
        h.Runner.Handler = (call, _, _) =>
        {
            var dir = call.Request.WorkingDirectory;
            Directory.CreateDirectory(dir);
            lock (sawFile) sawFile.Add(File.Exists(Path.Combine(dir, GradeFile)));
            if (call.Request.Role == "investigate") return Task.FromResult(Investigation("Only task"));
            return Task.FromResult(Volatile.Read(ref failing) ? new AgentResult(false, "boom", 1, 1) : Ok);
        };

        var stateSeen = new List<RunState>();
        var existedBefore = new List<bool>();
        string? worktree = null;
        hook.OnGrade = async (run, ct) =>
        {
            var stored = (await h.Store.GetRunAsync(run.Id))!;
            worktree = stored.WorktreePath;
            stateSeen.Add(stored.State);
            existedBefore.Add(File.Exists(Path.Combine(stored.WorktreePath!, GradeFile)));
            await real.GradeAsync(run, ct);
            // The next run starts only after this one: it is the one that fails.
            Volatile.Write(ref failing, true);
        };

        await QueueBenchRunsAsync(h, bench, "alpha", "beta");
        var runs = await h.Store.ListRunsAsync();
        StartLoop(h);
        await h.Notifier.WaitForRunStateAsync(runs[0].Id, RunState.Succeeded);
        await h.Notifier.WaitForRunStateAsync(runs[1].Id, RunState.Failed);
        await Eventually(async () => (await bench.ListBenchItemsAsync(1)).Any(i => i.Result is not null));

        lock (sawFile) Assert.All(sawFile, saw => Assert.False(saw));
        Assert.Equal([RunState.Succeeded], stateSeen);
        Assert.Equal([false], existedBefore);
        // Only the succeeded run was graded; the failed one never was.
        Assert.Equal([runs[0].Id], hook.Graded);
        Assert.True(File.Exists(Path.Combine(worktree!, GradeFile)));
        var items = await bench.ListBenchItemsAsync(1);
        Assert.Equal(BenchResults.Passed, items.Single(i => i.CaseName == "alpha").Result);
        Assert.Null(items.Single(i => i.CaseName == "beta").Result);
    }

    private static async Task Eventually(Func<Task<bool>> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!await condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("condition not met");
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task A_benchmark_run_that_ends_Review_failed_is_stopped_without_a_decision_and_counts_as_failed()
    {
        var hook = new HookGrader();
        await using var h = new Harness(startLoop: false, review: true, reviewers: Panel(("acceptance", null), ("code-quality", null)),
            grader: hook);
        var state = Path.Combine(h.WorkRoot, "state");
        var bench = new InMemoryBenchStore(h.Store);
        hook.OnGrade = (run, ct) => new BenchGrader(h.Store, bench, h.Commands, h.Workspaces, h.Config, state).GradeAsync(run, ct);
        Answer(h, Investigation("Only task"), (call, _, _) =>
        {
            if (call.Request.Role != "review") return Task.FromResult(Ok);
            if (IsFinalReview(call.Request)) return Task.FromResult(FinalApprove);
            return Task.FromResult(IsPanelReviewer(call.Request, "code-quality") ? PanelMust : Approve);
        });
        await QueueBenchRunsAsync(h, bench, "alpha");
        var run = (await h.Store.ListRunsAsync()).Single();
        StartLoop(h);

        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Stopped);

        var states = h.Notifier.StatesOf(run.Id).ToList();
        Assert.Equal([RunState.ReviewFailed, RunState.Stopped], states.Skip(states.Count - 2));
        Assert.Empty(await h.Store.ListReviewDecisionsAsync(run.Id));
        await Eventually(async () => (await bench.ListBenchItemsAsync(1)).Single().Result is not null);
        Assert.Equal(BenchResults.Failed, (await bench.ListBenchItemsAsync(1)).Single().Result);
        Assert.Empty(h.Workspaces.Removed);
    }

    [Fact]
    public async Task A_run_that_is_not_a_benchmark_run_is_never_graded_and_keeps_its_worktree()
    {
        var hook = new HookGrader();
        await using var h = new Harness(grader: hook);
        h.Runner.Script(Ok);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        await Task.Delay(100);

        Assert.Empty(hook.Graded);
        Assert.NotNull((await h.Store.GetRunAsync(run.Id))!.WorktreePath);
        Assert.Empty(h.Workspaces.Removed);
    }

    [Fact]
    public async Task A_run_keeps_its_slot_while_it_is_graded()
    {
        var hook = new HookGrader();
        await using var h = new Harness(maxActiveRuns: 1, startLoop: false, grader: hook);
        var bench = new InMemoryBenchStore(h.Store);
        h.Runner.Script(Ok);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hook.OnGrade = async (_, ct) =>
        {
            entered.TrySetResult();
            await gate.Task.WaitAsync(ct);
        };
        await QueueBenchRunsAsync(h, bench, "alpha", "beta");
        var runs = await h.Store.ListRunsAsync();
        StartLoop(h);

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await h.Notifier.WaitForRunStateAsync(runs[0].Id, RunState.Succeeded);
        await Task.Delay(200);
        Assert.Equal(RunState.Queued, (await h.Store.GetRunAsync(runs[1].Id))!.State);

        gate.SetResult();
        await h.Notifier.WaitForRunStateAsync(runs[1].Id, RunState.Succeeded);
    }
}
