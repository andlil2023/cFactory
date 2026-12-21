using System.Text.Json;
using CFactory.Core;

namespace CFactory.Core.Tests;

/// <summary>Repository runs whose plan has one or more tasks: the task loop implements and commits each in turn.</summary>
public partial class RunSchedulerTests
{
    private const string FirstSha = "1111111111111111111111111111111111111111";

    /// <summary>A clear investigation with one review criterion, AC1, and one task per title, each covering AC1.</summary>
    private static AgentResult Investigation(params string[] titles) => new(true, null, 5, 3,
        """{"summary":"S","criteria":[{"id":"AC1","text":"Logout works.","check":"review"}],"gaps":[],"tasks":[""" +
        string.Join(",", titles.Select(t => JsonSerializer.Serialize(new { title = t, description = $"Do {t}.", criteria = new[] { "AC1" } }))) +
        "]}");

    /// <summary>
    /// The investigation is answered with <paramref name="investigation"/>; every other call with what
    /// <paramref name="other"/> returns for it and its number among those calls (0-based), Ok by default.
    /// </summary>
    private static void Answer(Harness h, AgentResult investigation,
        Func<FakeCall, int, CancellationToken, Task<AgentResult>>? other = null)
    {
        h.Runner.AnswersInvestigation = false;
        var count = -1;
        h.Runner.Handler = (call, _, ct) => call.Request.Role == "investigate"
            ? Task.FromResult(investigation)
            : other?.Invoke(call, Interlocked.Increment(ref count), ct) ?? Task.FromResult(Ok);
    }

    private static List<AgentRequest> RequestsOf(Harness h, string role) => [.. h.Runner.Requests.Where(r => r.Role == role)];

    private static string TaskBlockOf(string prompt)
    {
        var start = prompt.IndexOf("<task>", StringComparison.Ordinal);
        var end = prompt.IndexOf("</task>", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "no task block");
        return prompt[start..end];
    }

    [Fact]
    public async Task Persisted_feedback_dispatch_proof_strategy_reaches_both_requests()
    {
        await using var h = new Harness(review: true, verify: BuildAndTest);
        h.Commands.OnRun = WriteReviewReport;
        Answer(h, new AgentResult(true, null, 5, 3,
            """{"summary":"Transport","criteria":[{"id":"AC1","text":"Deliver execution-keyed feedback through dispatch","check":"test","how":"Unit test proving delivery and integration test from persisted feedback lookup through dispatch"}],"gaps":[],"tasks":[{"title":"Transport","description":"Test persisted feedback lookup through dispatch","criteria":["AC1"]}]}"""),
            (call, _, _) => Task.FromResult(call.Request.Role != "review" ? Ok : IsFinalReview(call.Request) ? FinalApprove : Approve));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        var implement = Assert.Single(RequestsOf(h, "implement")).Prompt;
        var review = Assert.Single(RequestsOf(h, "review"), r => !IsFinalReview(r)).Prompt;
        foreach (var prompt in new[] { implement, review })
        {
            Assert.Contains("Unit test proving delivery and integration test from persisted feedback lookup through dispatch", prompt);
            Assert.DoesNotContain("When verification commands are configured, the test must run in those commands", prompt);
        }
        Assert.Contains("Use suitable existing verification where it proves the behavior", implement);
        AssertRequiredTestEvidenceGuidance(review);
    }

    [Fact]
    public async Task Verification_plan_is_persisted_and_reaches_implementation_and_both_reviews()
    {
        await using var h = new Harness(review: true, verify: BuildAndTest);
        h.Commands.OnRun = WriteReviewReport;
        Answer(h, new AgentResult(true, null, 5, 3, """
            {"summary":"verification","criteria":[
              {"id":"AC1","text":"Existing integration behavior","check":"test","verification":{"risk":"boundary","existingEvidence":"tests/Integration.cs: Existing","gaps":"none","level":"integration","ownership":"none"}},
              {"id":"AC2","text":"Missing behavior","check":"test","verification":{"risk":"failure path","existingEvidence":"unknown","gaps":"missing failure case","level":"integration","ownership":"Deliver"}},
              {"id":"AC3","text":"Explicit unit test","check":"test","verification":{"risk":"edge","existingEvidence":"unknown","gaps":"PBI requires unit test","level":"unit","ownership":"Deliver"}}
            ],"gaps":[],"tasks":[{"title":"Deliver","description":"Deliver behavior and verification","criteria":["AC1","AC2","AC3"]}]}
            """), (call, _, _) => Task.FromResult(call.Request.Role != "review" ? Ok : IsFinalReview(call.Request)
                ? new AgentResult(true, null, 5, 3, """{"approved":true,"summary":"ok","criteria":[{"id":"AC1","met":true,"reason":"ok"},{"id":"AC2","met":true,"reason":"ok"},{"id":"AC3","met":true,"reason":"ok"}],"findings":[]} """)
                : Approve));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        var spec = (await h.Store.GetSpecificationAsync(run.Id))!;
        Assert.Equal("tests/Integration.cs: Existing", spec.Criteria[0].Verification!.ExistingEvidence);
        Assert.Equal("missing failure case", spec.Criteria[1].Verification!.Gaps);
        Assert.Equal("unit", spec.Criteria[2].Verification!.Level);
        foreach (var request in h.Runner.Requests.Where(r => r.Role is "implement" or "review"))
        {
            Assert.Contains("tests/Integration.cs: Existing", request.Prompt);
            Assert.Contains("missing failure case", request.Prompt);
            Assert.Contains("PBI requires unit test", request.Prompt);
        }
        Assert.Contains(h.Runner.Requests, r => r.Role == "review" && IsFinalReview(r));
    }

    [Theory]
    [InlineData("missing failure case")]
    [InlineData("PBI requires unit test")]
    public async Task Required_verification_reported_missing_blocks_commit_and_final_review(string gap)
    {
        await using var h = new Harness(review: true, verify: BuildAndTest, maxAttempts: 1, maxReplans: 0);
        h.Commands.OnRun = WriteReviewReport;
        var investigation = new AgentResult(true, null, 5, 3, JsonSerializer.Serialize(new
        {
            summary = "verification",
            criteria = new[] { new { id = "AC1", text = "Required behavior", check = "test",
                verification = new { risk = "boundary", existingEvidence = "unknown", gaps = gap, level = "unit", ownership = "Deliver" } } },
            gaps = Array.Empty<object>(),
            tasks = new[] { new { title = "Deliver", description = "Implement and verify", criteria = new[] { "AC1" } } },
        }));
        var rejection = new AgentResult(true, null, 5, 3, JsonSerializer.Serialize(new
        {
            summary = "required verification missing",
            findings = new[] { new { severity = "must", criterion = "AC1", problem = gap,
                criterionEvidence = new { kind = "test-gap", trigger = "The required behavior is exercised", failure = "The required behavior is not verified",
                    inspection = new { result = "no-tests-found", searched = "Synthetic verification fixtures", missing = gap } } } },
        }));
        Answer(h, investigation, (call, _, _) => Task.FromResult(call.Request.Role == "review" ? rejection : Ok));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
        var review = Assert.Single(await h.Store.ListReviewsAsync(run.Id));
        Assert.False(review.Approved);
        Assert.Equal("AC1", Assert.Single(review.Findings).Criterion);
        Assert.Equal(RuleSeverity.Must, Assert.Single(review.Findings).Severity);
        Assert.Equal(gap, Assert.Single((await h.Store.GetSpecificationAsync(run.Id))!.Criteria).Verification!.Gaps);
        Assert.Empty(h.Workspaces.CommitMessages);
        Assert.DoesNotContain(h.Runner.Requests, IsFinalReview);
    }

    private static void AssertRequiredTestEvidenceGuidance(string review)
    {
        Assert.Contains("If required verification for an in-scope criterion is missing", review);
        Assert.Contains("cite the criterion and explain what behavior is not proved", review);
        Assert.Contains("Suitable existing tests at the appropriate level can suffice", review);
    }

    [Fact]
    public async Task One_task_runs_exactly_as_before()
    {
        await using var h = new Harness();
        Answer(h, Investigation("Only task"));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var executions = await h.Store.ListExecutionsAsync(run.Id);
        Assert.Equal(["load-rules", "prepare-workspace", "investigate", "implement", "commit"], executions.Select(e => e.Stage));
        Assert.Equal([null, null, null, 1, 1], executions.Select(e => e.Task));
        Assert.Contains("\"title\": \"Only task\"", TaskBlockOf(Assert.Single(RequestsOf(h, "implement")).Prompt));
        Assert.Equal("cfactory run 1: title\n\nSource: pbi:42", Assert.Single(h.Workspaces.CommitMessages));
        var task = Assert.Single(await h.Store.ListTasksAsync(run.Id));
        Assert.Equal(TaskState.Done, task.State);
    }

    [Fact]
    public async Task Case_free_singleton_supplies_whole_pbi_context_to_both_roles()
    {
        await using var h = new Harness(review: true);
        Answer(h, Investigation("Only task"),
            (call, _, _) => Task.FromResult(call.Request.Role != "review" ? Ok : IsFinalReview(call.Request) ? FinalApprove : Approve));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var implement = Assert.Single(RequestsOf(h, "implement")).Prompt;
        var review = Assert.Single(RequestsOf(h, "review"), r => !IsFinalReview(r)).Prompt;
        var task = Assert.Single(await h.Store.ListTasksAsync(run.Id));
        foreach (var prompt in new[] { implement, review })
        {
            using var json = JsonDocument.Parse(TaskBlockOf(prompt)["<task>".Length..]);
            Assert.Equal(task.Title, json.RootElement.GetProperty("title").GetString());
            Assert.Equal(task.Description, json.RootElement.GetProperty("description").GetString());
            Assert.False(json.RootElement.TryGetProperty("evidence", out _));
            Assert.Contains("<pbi>", prompt);
            Assert.DoesNotContain("planned evidence", prompt);
        }
        Assert.Contains("does not limit the required work", implement);
        Assert.DoesNotContain("Implement only the task", implement);
        Assert.DoesNotContain("Judge it against the task", review);
        Assert.DoesNotContain("Criteria covered by other tasks are not missing", review);
        Assert.Equal("cfactory run 1: title\n\nSource: pbi:42", Assert.Single(h.Workspaces.CommitMessages));
    }

    [Fact]
    public async Task Singleton_exhausted_rejection_keeps_step_failure_reason()
    {
        await using var h = new Harness(verify: BuildAndTest, maxReplans: 0);
        Answer(h, Investigation("Only task"));
        h.Commands.On(Build, FakeCommand.Fail(1));
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
        Assert.Equal("Step 'implement' did not succeed after 3 attempts: build failed with exit code 1.",
            (await h.Store.GetRunAsync(run.Id))!.FailureReason);
    }

    [Fact]
    public async Task Singleton_evidence_reaches_both_roles_without_changing_commit_scope()
    {
        await using var h = new Harness(review: true);
        Answer(h, new AgentResult(true, null, 5, 3,
            """{"summary":"S","criteria":[{"id":"AC1","text":"Boundary","check":"review"}],"gaps":[],"tasks":[{"title":"Only","description":"Check","criteria":["AC1"],"evidence":{"criterion":"AC1","condition":"before","expected":"excluded"}}]}"""),
            (call, _, _) => Task.FromResult(call.Request.Role != "review" ? Ok : IsFinalReview(call.Request) ? FinalApprove : Approve));
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        var implement = Assert.Single(RequestsOf(h, "implement")).Prompt;
        var review = Assert.Single(RequestsOf(h, "review"), r => !IsFinalReview(r)).Prompt;
        Assert.DoesNotContain("When the task needs no change", implement);
        Assert.DoesNotContain("Implement only the task", implement);
        Assert.DoesNotContain("Judge it against the task", review);
        Assert.DoesNotContain("Criteria covered by other tasks are not missing", review);
        Assert.Contains("does not limit the required work", implement);
        Assert.Contains("Assess the planned evidence observation", review);
        Assert.Contains("Before handoff, check the planned evidence observation", implement);
        foreach (var prompt in new[] { implement, review })
        {
            var block = TaskBlockOf(prompt)["<task>".Length..];
            using var json = JsonDocument.Parse(block);
            var evidence = json.RootElement.GetProperty("evidence");
            Assert.Equal("AC1", evidence.GetProperty("criterion").GetString());
            Assert.Equal("before", evidence.GetProperty("condition").GetString());
            Assert.Equal("excluded", evidence.GetProperty("expected").GetString());
        }
        Assert.Equal("cfactory run 1: title\n\nSource: pbi:42", Assert.Single(h.Workspaces.CommitMessages));
    }

    [Fact]
    public async Task Reopened_sqlite_singleton_reaches_both_roles_through_task_loop()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".db");
        try
        {
            var parsed = InvestigationResult.Parse("""
                {"summary":"docs","criteria":[{"id":"AC1","text":"Candidate dates","check":"review"}],"gaps":[],"tasks":[{"title":"Dates","description":"Compare implementation","criteria":["AC1"],"evidence":{"criterion":"AC1","condition":"candidate merged exactly 30 days later","expected":"included"}}]}
                """, false, 5, "docs")!;
            long id;
            await using (var original = new CFactory.Storage.SqliteRunStore(path, TimeProvider.System))
            {
                await original.InitializeAsync();
                var run = await original.AddRunAsync("pbi:42", "title", PbiSnapshot.Create("body"), repo: "r", repoPath: ".");
                id = run.Id;
                await original.AddTasksAsync(id, 1, parsed.Tasks);
            }
            await using var reopened = new CFactory.Storage.SqliteRunStore(path, TimeProvider.System);
            await reopened.InitializeAsync();
            await using var h = new Harness(review: true, investigate: false, startLoop: false, wrapStore: _ => reopened);
            h.Runner.Handler = (call, _, _) => Task.FromResult(call.Request.Role != "review" ? Ok : IsFinalReview(call.Request) ? FinalApprove : Approve);
            h.AttachLoop(h.Scheduler.RunLoopAsync(h.LoopToken));
            h.Scheduler.Wake();
            await h.Notifier.WaitForRunStateAsync(id, RunState.Succeeded);
            var implement = Assert.Single(RequestsOf(h, "implement")).Prompt;
            var review = Assert.Single(RequestsOf(h, "review"), r => !IsFinalReview(r)).Prompt;
            foreach (var prompt in new[] { implement, review })
            {
                using var json = JsonDocument.Parse(TaskBlockOf(prompt)["<task>".Length..]);
                var evidence = json.RootElement.GetProperty("evidence");
                Assert.Equal("AC1", evidence.GetProperty("criterion").GetString());
                Assert.Equal("candidate merged exactly 30 days later", evidence.GetProperty("condition").GetString());
                Assert.Equal("included", evidence.GetProperty("expected").GetString());
            }
            Assert.DoesNotContain("When the task needs no change", implement);
            Assert.Contains("Before handoff, check the planned evidence observation", implement);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task Sqlite_replan_delivers_replacement_case_to_both_roles()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".db");
        try
        {
            await using (var original = new CFactory.Storage.SqliteRunStore(path, TimeProvider.System))
                await original.InitializeAsync();
            await using var reopened = new CFactory.Storage.SqliteRunStore(path, TimeProvider.System);
            await reopened.InitializeAsync();
            await using var h = new Harness(verify: BuildAndTest, review: true, maxReplans: 1, startLoop: false, wrapStore: _ => reopened);
            var initial = new AgentResult(true, null, 5, 3, """
                {"summary":"docs","criteria":[{"id":"AC1","text":"Candidate dates","check":"review"}],"gaps":[],"tasks":[{"title":"Dates","description":"Compare implementation","criteria":["AC1"],"evidence":{"criterion":"AC1","condition":"candidate merged before original","expected":"excluded"}},{"title":"Overlapping verification","criteria":["AC1"]}]}
                """);
            var replacement = Replanned("""
                {"solvable":true,"reason":"replace","met":[],"planChange":"scope","tasks":[{"title":"Replacement","description":"Compare implementation","criteria":["AC1"],"blockerIds":["CURRENT-BLOCKER"],"evidence":{"criterion":"AC1","condition":"otherwise qualifying candidate merged exactly 30 days later","expected":"included"}}]}
                """);
            AnswerReviewReplan(h, initial, (_, _) => Task.FromResult(replacement), failingTasks: [1], store: reopened);
            h.AttachLoop(h.Scheduler.RunLoopAsync(h.LoopToken));
            var run = await h.SubmitRepoRunAsync();
            await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
            Assert.Single(await reopened.ListReplansAsync(run.Id));
            var stored = Assert.Single(await reopened.ListTasksAsync(run.Id), t => t.Plan == 2);
            Assert.Equal(new TaskEvidence("AC1", "otherwise qualifying candidate merged exactly 30 days later", "included"), stored.Evidence);
            var implement = RequestsOf(h, "implement").Last().Prompt;
            var review = RequestsOf(h, "review").Last(r => !IsFinalReview(r)).Prompt;
            Assert.Contains("Implement only the task", implement);
            Assert.Contains("<replan>", implement);
            Assert.Contains("\"reason\": \"replace\"", implement);
            Assert.Contains("Judge it against the task in the task block and the criteria that task covers", review);
            Assert.Contains("Criteria covered by other tasks are not missing", review);
            foreach (var prompt in new[] { implement, review })
            {
                using var json = JsonDocument.Parse(TaskBlockOf(prompt)["<task>".Length..]);
                Assert.Equal("Replacement", json.RootElement.GetProperty("title").GetString());
                Assert.Equal(1, json.RootElement.GetProperty("position").GetInt32());
                Assert.Equal(1, json.RootElement.GetProperty("of").GetInt32());
                Assert.Contains("\"state\": \"current\"", prompt);
                var evidence = json.RootElement.GetProperty("evidence");
                Assert.Equal("AC1", evidence.GetProperty("criterion").GetString());
                Assert.Equal("otherwise qualifying candidate merged exactly 30 days later", evidence.GetProperty("condition").GetString());
                Assert.Equal("included", evidence.GetProperty("expected").GetString());
                Assert.DoesNotContain("candidate merged before original", prompt);
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task Three_tasks_are_implemented_and_committed_in_order()
    {
        await using var h = new Harness();
        // Each task's commit gets its own sha: the implement call of task n sets the sha its commit returns.
        Answer(h, Investigation("First", "Second", "Third"), (_, index, _) =>
        {
            h.Workspaces.CommitSha = new string((char)('1' + index), 40);
            return Task.FromResult(Ok);
        });
        // ChangedFilesAsync is called twice per task: by the no-changes check, then by the commit.
        h.Workspaces.ChangedFiles = [["a"], ["a"], ["b", "a"], ["b", "a"], ["c"]];

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var executions = (await h.Store.ListExecutionsAsync(run.Id)).Skip(3).ToList();
        Assert.Equal(["implement", "commit", "implement", "commit", "implement", "commit"], executions.Select(e => e.Stage));
        Assert.Equal([1, 1, 2, 2, 3, 3], executions.Select(e => e.Task));
        Assert.Equal(
            [
                "cfactory run 1, task 1 of 3: First\n\nPBI: title\nSource: pbi:42",
                "cfactory run 1, task 2 of 3: Second\n\nPBI: title\nSource: pbi:42",
                "cfactory run 1, task 3 of 3: Third\n\nPBI: title\nSource: pbi:42",
            ],
            h.Workspaces.CommitMessages);

        var tasks = await h.Store.ListTasksAsync(run.Id);
        Assert.All(tasks, t => Assert.Equal(TaskState.Done, t.State));
        Assert.Equal([FirstSha, new string('2', 40), new string('3', 40)], tasks.Select(t => t.CommitSha));
        Assert.Equal([["a"], ["b", "a"], ["c"]], tasks.Select(t => t.ChangedFiles!));

        var stored = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Equal(RunState.Succeeded, stored.State);
        Assert.Equal(new string('3', 40), stored.CommitSha);
        Assert.Equal(["a", "b", "c"], stored.ChangedFiles);
    }

    [Fact]
    public async Task The_run_shows_its_commit_after_every_task()
    {
        await using var h = new Harness();
        Answer(h, Investigation("First", "Second"), (_, index, _) =>
        {
            h.Workspaces.CommitSha = new string((char)('1' + index), 40);
            return Task.FromResult(Ok);
        });

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var commits = h.Notifier.Runs.Where(r => r.Id == run.Id && r.CommitSha is not null).Select(r => r.CommitSha).Distinct();
        Assert.Equal([FirstSha, new string('2', 40)], commits);
    }

    [Fact]
    public async Task Each_finished_task_sends_a_run_change()
    {
        await using var h = new Harness();
        Answer(h, Investigation("First", "Second", "Third"), (_, index, _) =>
        {
            h.Workspaces.CommitSha = new string((char)('1' + index), 40);
            return Task.FromResult(Ok);
        });

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var changes = h.Notifier.Runs.Where(r => r.Id == run.Id && r.State == RunState.Running && r.CommitSha is not null);
        Assert.True(changes.Count() >= 3, $"run changes after the first commit: {changes.Count()}");
    }

    [Fact]
    public async Task A_task_that_starts_running_sends_a_run_change()
    {
        FlakyRunStore flaky = null!;
        await using var h = new Harness(wrapStore: inner => flaky = new FlakyRunStore(inner));
        // The store is asked for the re-plans as each task starts, right after it is marked Running and shown.
        var atStart = new List<int>();
        flaky.BeforeListReplans = _ =>
        {
            lock (atStart) atStart.Add(h.Notifier.Runs.Count);
            return Task.CompletedTask;
        };
        Answer(h, Investigation("First", "Second"));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        // Between the two starts: task 1 done, then task 2 running. Without the Running change only one would arrive.
        Assert.True(atStart.Count >= 2, $"task starts: {atStart.Count}");
        Assert.Equal(2, atStart[1] - atStart[0]);
    }

    [Fact]
    public async Task A_run_read_error_right_after_a_task_starts_fails_the_task_not_leaves_it_running()
    {
        FlakyRunStore flaky = null!;
        await using var h = new Harness(wrapStore: inner => flaky = new FlakyRunStore(inner));
        flaky.FailGetRunAfterTaskRunning = true;

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        var task = Assert.Single(await h.Store.ListTasksAsync(run.Id));
        Assert.Equal(TaskState.Failed, task.State);
    }

    [Fact]
    public async Task A_task_that_fails_sends_a_run_change()
    {
        FlakyRunStore flaky = null!;
        await using var h = new Harness(verify: BuildAndTest, maxReplans: 0, wrapStore: inner => flaky = new FlakyRunStore(inner));
        // Calls: task 1 starts, task 2 starts, task 2 has failed and its re-plans are counted.
        var counts = new List<int>();
        flaky.BeforeListReplans = _ =>
        {
            lock (counts) counts.Add(h.Notifier.Runs.Count);
            return Task.CompletedTask;
        };
        Answer(h, Investigation("First", "Second", "Third"));
        h.Commands.On(Build, FakeCommand.Pass(), FakeCommand.Fail(1, "error"));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.True(counts.Count >= 3, $"store calls: {counts.Count}");
        Assert.Equal(1, counts[2] - counts[1]);
    }

    [Fact]
    public async Task Each_task_gets_a_fresh_prompt_with_its_own_task_block()
    {
        await using var h = new Harness();
        Answer(h, Investigation("First", "Second"));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var prompts = RequestsOf(h, "implement").Select(r => r.Prompt).ToList();
        Assert.Equal(2, prompts.Count);
        Assert.Contains("\"title\": \"First\"", TaskBlockOf(prompts[0]));
        Assert.Contains("\"title\": \"Second\"", TaskBlockOf(prompts[1]));
        Assert.DoesNotContain("First", TaskBlockOf(prompts[1]));
        Assert.Contains("\"state\": \"done\"", prompts[1]);
        Assert.DoesNotContain("\"state\": \"done\"", prompts[0]);
    }

    [Fact]
    public async Task Attempts_and_feedback_are_per_task()
    {
        await using var h = new Harness(verify: BuildAndTest);
        Answer(h, Investigation("First", "Second", "Third"));
        // Task 1's build passes, task 2's first build fails, every later one passes.
        h.Commands.On(Build, FakeCommand.Pass(), FakeCommand.Fail(1, "error"), FakeCommand.Pass());

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var implements = await Implements(h.Store, run.Id);
        Assert.Equal([1, 2, 2, 3], implements.Select(e => e.Task));
        Assert.Equal([1, 1, 2, 1], implements.Select(e => e.Attempt));
        var prompts = RequestsOf(h, "implement").Select(r => r.Prompt).ToList();
        Assert.DoesNotContain("<previous_attempts>", prompts[1]);
        Assert.Contains("<previous_attempts>", prompts[2]);
        Assert.DoesNotContain("<previous_attempts>", prompts[3]);
        Assert.Single(await h.Store.ListFeedbackAsync(run.Id, "implement", task: 2));
        Assert.Empty(await h.Store.ListFeedbackAsync(run.Id, "implement", task: 3));
        Assert.Equal(("system", "implement, attempt 2 of 3"), (await OutputOf(h.Store, implements[2]))[0]);
    }

    [Fact]
    public async Task Reviews_are_per_task()
    {
        await using var h = new Harness(review: true);
        Answer(h, Investigation("First", "Second", "Third"),
            (call, _, _) => Task.FromResult(call.Request.Role != "review" ? Ok : IsFinalReview(call.Request) ? FinalApprove : Approve));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        // The three task reviews, then the final review, which has no task.
        Assert.Equal([1, 2, 3, null], (await h.Store.ListReviewsAsync(run.Id)).Select(r => r.Task));
        Assert.Equal([1, 2, 3], (await Reviews(h.Store, run.Id)).Select(e => e.Task));
        var second = RequestsOf(h, "review")[1].Prompt;
        Assert.Contains("\"title\": \"Second\"", TaskBlockOf(second));
        Assert.DoesNotContain("<previous_reviews>", second);
    }

    [Fact]
    public async Task A_failed_task_ends_the_run_and_keeps_earlier_commits()
    {
        await using var h = new Harness(verify: BuildAndTest, maxReplans: 0);
        Answer(h, Investigation("First", "Second", "Third"));
        h.Commands.On(Build, FakeCommand.Pass(), FakeCommand.Fail(1, "error"));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.Equal("Task 2 of 3 'Second' did not succeed after 3 attempts: build failed with exit code 1.",
            (await h.Store.GetRunAsync(run.Id))!.FailureReason);
        Assert.Equal([TaskState.Done, TaskState.Failed, TaskState.Pending], (await h.Store.ListTasksAsync(run.Id)).Select(t => t.State));
        Assert.Single(h.Workspaces.CommitMessages);
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => e.Task == 3);
        await AssertNoExecutionRunningAsync(h.Store, run.Id);
    }

    [Fact]
    public async Task A_task_that_changes_no_file_fails_with_the_stopped_text()
    {
        await using var h = new Harness(maxReplans: 0);
        Answer(h, Investigation("First", "Second", "Third"));
        h.Workspaces.ChangedFiles = [["a"], ["a"], []];

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.Equal($"Task 2 of 3 'Second' stopped after attempt 1: {NoChangesSummary}",
            (await h.Store.GetRunAsync(run.Id))!.FailureReason);
        Assert.Equal([TaskState.Done, TaskState.Failed, TaskState.Pending], (await h.Store.ListTasksAsync(run.Id)).Select(t => t.State));
    }

    [Fact]
    public async Task An_agent_error_in_a_task_fails_the_run_with_todays_reason_and_the_task()
    {
        await using var h = new Harness();
        Answer(h, Investigation("First", "Second"),
            (_, index, _) => Task.FromResult(index == 1 ? new AgentResult(false, "boom", 1, 2) : Ok));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.Equal("Step 'implement' failed: boom", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
        Assert.Equal([TaskState.Done, TaskState.Failed], (await h.Store.ListTasksAsync(run.Id)).Select(t => t.State));
        Assert.Empty(await h.Store.ListFeedbackAsync(run.Id));
    }

    [Fact]
    public async Task A_failed_commit_fails_the_run_with_todays_reason_and_the_task()
    {
        await using var h = new Harness();
        Answer(h, Investigation("First", "Second"));
        h.Workspaces.ThrowsOnCall["commit"] = (2, new WorkspaceException("workspace tampered: the .git file changed."));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        var stored = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Equal("Step 'commit' failed: workspace tampered: the .git file changed.", stored.FailureReason);
        Assert.Equal([TaskState.Done, TaskState.Failed], (await h.Store.ListTasksAsync(run.Id)).Select(t => t.State));
        Assert.Equal(h.Workspaces.CommitSha, stored.CommitSha);
    }

    [Fact]
    public async Task Stop_during_task_two_keeps_commit_one()
    {
        await using var h = new Harness();
        Answer(h, Investigation("First", "Second", "Third"), async (_, index, ct) =>
        {
            if (index == 1) await Task.Delay(Timeout.Infinite, ct);
            return Ok;
        });

        var run = await h.SubmitRepoRunAsync();
        await h.Runner.WaitForCallAsync(2); // investigate, task 1, task 2
        Assert.True(await h.Scheduler.StopAsync(run.Id));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Stopped);

        var stored = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Null(stored.FailureReason);
        Assert.Equal(h.Workspaces.CommitSha, stored.CommitSha);
        Assert.Equal([TaskState.Done, TaskState.Stopped, TaskState.Pending], (await h.Store.ListTasksAsync(run.Id)).Select(t => t.State));
        Assert.Single(h.Workspaces.CommitMessages);
        await AssertNoExecutionRunningAsync(h.Store, run.Id);
    }

    [Fact]
    public async Task A_run_without_investigation_gets_the_one_task()
    {
        await using var h = new Harness(investigate: false);
        h.Runner.Script(Ok);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var task = Assert.Single(await h.Store.ListTasksAsync(run.Id));
        Assert.Equal((1, 1, "title", TaskState.Done), (task.Number, task.Plan, task.Title, task.State));
        Assert.Empty(task.Criteria);
        Assert.Equal(["load-rules", "prepare-workspace", "implement", "commit"],
            (await h.Store.ListExecutionsAsync(run.Id)).Select(e => e.Stage));
        Assert.Equal("cfactory run 1: title\n\nSource: pbi:42", Assert.Single(h.Workspaces.CommitMessages));
    }

    /// <summary>A run that needs clarification, seeded with a specification and the given tasks; the loop is not started.</summary>
    private static async Task<Run> SeedNeedingClarificationAsync(Harness h, params TaskDraft[] tasks)
    {
        var original = await h.Store.AddRunAsync("pbi:42", "title", PbiSnapshot.Create("the PBI body"), "r", h.RepoPath);
        await h.Store.SetRunStateAsync(original.Id, RunState.Running);
        await h.Store.SetRunStateAsync(original.Id, RunState.NeedsClarification);
        await h.Store.AddSpecificationAsync(original.Id, new Specification(1, SpecificationOutcome.NeedsClarification, "S",
            [new Criterion("AC1", "Logout works.", null, CriterionCheck.Review, null)],
            [new Gap(GapSeverity.Blocking, "AC1", "Which button?", null)], []));
        if (tasks.Length > 0) await h.Store.AddTasksAsync(original.Id, 1, tasks);
        return original;
    }

    [Fact]
    public async Task Proceed_with_stored_test_criterion_keeps_test_evidence_requirement()
    {
        await CheckStoredCriterionAsync(false);
        await CheckStoredCriterionAsync(true);
    }

    private static async Task CheckStoredCriterionAsync(bool buildOnly)
    {
        await using var h = new Harness(startLoop: false, review: true, verify: buildOnly ? [BuildAndTest[0]] : []);
        var original = await h.Store.AddRunAsync("pbi:42", "title", PbiSnapshot.Create("the PBI body"), "r", h.RepoPath);
        await h.Store.SetRunStateAsync(original.Id, RunState.Running);
        await h.Store.SetRunStateAsync(original.Id, RunState.NeedsClarification);
        await h.Store.AddSpecificationAsync(original.Id, new Specification(1, SpecificationOutcome.NeedsClarification, "S",
            [new Criterion("AC1", "Deliver persisted feedback through dispatch.", null, CriterionCheck.Test, "Integration test through dispatch")],
            [new Gap(GapSeverity.Blocking, "AC1", "Which behavior?", null)], []));
        await h.Store.AddTasksAsync(original.Id, 1, [new TaskDraft("Transport", "Deliver feedback", ["AC1"], [])]);
        h.Runner.Handler = (call, _, _) => Task.FromResult(call.Request.Role != "review" ? Ok : IsFinalReview(call.Request) ? FinalApprove : Approve);

        var proceeded = (await h.Scheduler.ProceedAsync(original.Id))!;
        h.AttachLoop(h.Scheduler.RunLoopAsync(h.LoopToken));
        await h.Notifier.WaitForRunStateAsync(proceeded.Id, RunState.Succeeded);

        Assert.Equal(CriterionCheck.Test, Assert.Single((await h.Store.GetSpecificationAsync(proceeded.Id))!.Criteria).Check);
        var implement = Assert.Single(RequestsOf(h, "implement")).Prompt;
        var review = Assert.Single(RequestsOf(h, "review"), r => !IsFinalReview(r)).Prompt;
        foreach (var prompt in new[] { implement, review })
        {
            Assert.Contains("Deliver persisted feedback through dispatch.", prompt);
            Assert.DoesNotContain("When verification commands are configured, the test must run in those commands", prompt);
            Assert.DoesNotContain("run by the configured verification commands proves", prompt);
        }
        Assert.Contains("Use suitable existing verification where it proves the behavior", implement);
        AssertRequiredTestEvidenceGuidance(review);
    }

    [Fact]
    public async Task Failed_prerequisite_does_not_inherit_the_next_owners_failure_reason()
    {
        await using var h = new Harness(startLoop: false);
        var original = await SeedNeedingClarificationAsync(h, new TaskDraft("Original", "replace me", ["AC1"], []));
        var run = (await h.Scheduler.ProceedAsync(original.Id))!;
        await h.Store.ReplaceTasksAsync(run.Id, 2, [1], [new("Prerequisite", "establish fixture", [], []),
            new("Activation", "wire it", ["AC1"], [], AssignedBlockers: [new("R70-B1", new(RuleSeverity.Must, null, null, null, "Missing activation", null))])]);
        h.Runner.Script(Ok);
        h.Workspaces.ChangedFiles = [[]];
        h.AttachLoop(h.Scheduler.RunLoopAsync(h.LoopToken));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
        var reason = (await h.Store.GetRunAsync(run.Id))!.FailureReason;
        Assert.Contains("Prerequisite", reason);
        Assert.DoesNotContain("R70-B1", reason);
        var owner = Assert.Single(await h.Store.ListTasksAsync(run.Id), t => t.Title == "Activation");
        Assert.Equal(TaskState.Pending, owner.State);
        Assert.Equal("R70-B1", Assert.Single(owner.AssignedBlockers!).Id);
    }

    [Fact]
    public async Task Replacement_with_assigned_blockers_retries_clean_no_change_attempt()
    {
        await using var h = new Harness(startLoop: false, review: true, maxAttempts: 2, maxReplans: 0);
        var original = await SeedNeedingClarificationAsync(h,
            new TaskDraft("Original", "replace me", ["AC1"], []));
        var proceeded = (await h.Scheduler.ProceedAsync(original.Id))!;
        var replaced = await h.Store.ReplaceTasksAsync(proceeded.Id, 2, [1],
            [new TaskDraft("Blocked replacement", "repair blockers", ["AC1"], [],
                AssignedBlockers: [new AssignedBlocker("R2536-B1", new ReviewFinding(RuleSeverity.Must, null, null, null, "first blocker", null)), new AssignedBlocker("R2536-B2", new ReviewFinding(RuleSeverity.Must, null, null, null, "second blocker", null))]),
             new TaskDraft("Pending task", "remain pending", [], [])]);
        var task = Assert.Single(replaced, t => t.Title == "Blocked replacement");
        task = (await h.Store.ListTasksAsync(proceeded.Id)).Single(t => t.Number == 2);
        Assert.Equal(2, task.Number);
        Assert.Equal(["R2536-B1", "R2536-B2"], task.AssignedBlockers!.Select(b => b.Id));
        Assert.Empty(await h.Store.ListReviewsAsync(proceeded.Id));

        h.Runner.Handler = (call, _, _) => Task.FromResult(call.Request.Role == "review" && IsFinalReview(call.Request) ? FinalMust : Ok);
        h.Workspaces.ChangedFiles = [[], []];
        h.AttachLoop(h.Scheduler.RunLoopAsync(h.LoopToken));
        await h.Notifier.WaitForRunStateAsync(proceeded.Id, RunState.Failed);

        var requests = RequestsOf(h, "implement");
        Assert.Equal(2, requests.Count);
        var executions = await Implements(h.Store, proceeded.Id);
        Assert.Equal([1, 2], executions.Select(e => e.Attempt));
        Assert.Equal([task.Number, task.Number], executions.Select(e => e.Task));
        var second = requests[1];
        Assert.Equal("implement", second.Role);
        Assert.Contains("R2536-B1", second.Prompt);
        Assert.Contains("R2536-B2", second.Prompt);
        Assert.Contains("without changing any file", second.Prompt, StringComparison.OrdinalIgnoreCase);
        var previousAttempts = second.Prompt.Split("<previous_attempts>")[1].Split("</previous_attempts>")[0];
        Assert.Contains("\"attempt\": 1", previousAttempts);
        Assert.Contains("without changing any file", previousAttempts, StringComparison.OrdinalIgnoreCase);
        var failedTask = (await h.Store.ListTasksAsync(proceeded.Id)).Single(t => t.Number == task.Number);
        Assert.Equal(TaskState.Failed, failedTask.State);
        Assert.Equal(2, failedTask.AssignedBlockers!.Count);
        var run = await h.Store.GetRunAsync(proceeded.Id);
        Assert.Contains("Task 1 of 2 'Blocked replacement'", run!.FailureReason!);
        Assert.Contains("without changing any file", run.FailureReason!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"attempt {executions[^1].Attempt}", run.FailureReason!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ExecutionState.Failed, executions[^1].State);
        Assert.DoesNotContain("commit", h.Workspaces.Calls);
    }

    [Fact]
    public async Task Proceed_copies_the_tasks_as_pending()
    {
        await using var h = new Harness(startLoop: false);
        var original = await SeedNeedingClarificationAsync(h,
            new TaskDraft("Add the button", "d1", ["AC1"], ["src/ui"]), new TaskDraft("Tidy the menu", "d2", [], []));
        h.Runner.Script(Ok);

        var proceeded = (await h.Scheduler.ProceedAsync(original.Id))!;

        var copied = await h.Store.ListTasksAsync(proceeded.Id);
        Assert.Equal([1, 2], copied.Select(t => t.Number));
        Assert.All(copied, t => Assert.Equal((1, TaskState.Pending), (t.Plan, t.State)));
        Assert.Equal(["Add the button", "Tidy the menu"], copied.Select(t => t.Title));
        Assert.Equal(["d1", "d2"], copied.Select(t => t.Description));
        Assert.Equal([["AC1"], []], copied.Select(t => t.Criteria));
        Assert.Equal([["src/ui"], []], copied.Select(t => t.Areas));

        h.AttachLoop(h.Scheduler.RunLoopAsync(h.LoopToken));
        await h.Notifier.WaitForRunStateAsync(proceeded.Id, RunState.Succeeded);
        Assert.Equal([1, 2], (await Implements(h.Store, proceeded.Id)).Select(e => e.Task));
        Assert.All(await h.Store.ListTasksAsync(proceeded.Id), t => Assert.Equal(TaskState.Done, t.State));
        Assert.All(await h.Store.ListTasksAsync(original.Id), t => Assert.Equal(TaskState.Pending, t.State));
    }

    [Fact]
    public async Task Proceed_of_a_run_without_tasks_gets_the_one_task()
    {
        await using var h = new Harness(startLoop: false);
        var original = await SeedNeedingClarificationAsync(h);
        h.Runner.Script(Ok);

        var proceeded = (await h.Scheduler.ProceedAsync(original.Id))!;
        Assert.Empty(await h.Store.ListTasksAsync(proceeded.Id));

        h.AttachLoop(h.Scheduler.RunLoopAsync(h.LoopToken));
        await h.Notifier.WaitForRunStateAsync(proceeded.Id, RunState.Succeeded);
        var task = Assert.Single(await h.Store.ListTasksAsync(proceeded.Id));
        Assert.Equal(("title", TaskState.Done), (task.Title, task.State));
        Assert.Equal(["AC1"], task.Criteria);
        Assert.Equal(["load-rules", "prepare-workspace", "implement", "commit"],
            (await h.Store.ListExecutionsAsync(proceeded.Id)).Select(e => e.Stage));
    }
}
