using System.Text.Json;
using CFactory.Core;

namespace CFactory.Core.Tests;

public partial class RunSchedulerTests
{
    private const string BuildFailed = "build failed with exit code 1.";

    /// <summary>A clear investigation with criteria AC1 to AC3 and the given tasks as (title, criterion ids).</summary>
    private static AgentResult PlanOf(params (string Title, string[] Criteria)[] tasks) => new(true, null, 5, 3,
        """{"summary":"S","criteria":[""" +
        """{"id":"AC1","text":"One.","check":"review"},{"id":"AC2","text":"Two.","check":"review"},{"id":"AC3","text":"Three.","check":"review"}""" +
        """],"gaps":[],"tasks":[""" +
        string.Join(",", tasks.Select(t => JsonSerializer.Serialize(new { title = t.Title, description = $"Do {t.Title}.", criteria = t.Criteria }))) +
        "]}");

    private static readonly AgentResult ThreeTasks = PlanOf(("First", ["AC1"]), ("Second", ["AC2", "AC3"]), ("Third", ["AC3"]));

    /// <summary>The re-planner's final message.</summary>
    private static AgentResult Replanned(string json) => new(true, null, 4, 2, json);

    private static readonly AgentResult SplitInTwo = Replanned(
        """{"solvable":true,"reason":"Too large; split in two.","planChange":"scope","tasks":[{"title":"Split A","description":"Part A.","criteria":["AC2"],"blockerIds":["CURRENT-BLOCKER"]},{"title":"Split B","description":"Part B.","criteria":["AC3"]}]}""");

    private static bool IsReplan(AgentRequest request) =>
        request.Role == "investigate" && request.Prompt.Contains("\"solvable\"", StringComparison.Ordinal);

    /// <summary>
    /// The investigation is answered with <paramref name="investigation"/>, re-plan n (0-based) with
    /// <paramref name="replan"/>, every other call with <paramref name="other"/> (Ok by default).
    /// </summary>
    private static void AnswerReplan(Harness h, AgentResult investigation, Func<int, CancellationToken, Task<AgentResult>> replan,
        Func<FakeCall, CancellationToken, Task<AgentResult>>? other = null)
    {
        h.Runner.AnswersInvestigation = false;
        var replans = -1;
        h.Runner.Handler = (call, _, ct) =>
            IsReplan(call.Request) ? replan(Interlocked.Increment(ref replans), ct)
            : call.Request.Role == "investigate" ? Task.FromResult(investigation)
            : other?.Invoke(call, ct) ?? Task.FromResult(Ok);
    }

    private static void AnswerReplan(Harness h, AgentResult investigation, params AgentResult[] replans) =>
        AnswerReplan(h, investigation, (index, _) => Task.FromResult(replans[Math.Min(index, replans.Length - 1)]));

    private static AgentResult WithConflict(AgentResult review, int task, int? owner = null)
    {
        var verdict = System.Text.Json.Nodes.JsonNode.Parse(review.FinalText!)!;
        verdict["findings"]![0]!["planConflict"] = JsonSerializer.SerializeToNode(new
        {
            task, owner, prerequisite = "Versioned saved-total storage contract",
            whyBefore = "Reload cannot read the new total until the old records have a compatible schema; the writer task cannot migrate storage."
        });
        return review with { FinalText = verdict.ToJsonString() };
    }

    /// <summary>Pass verification, but independently report the missing prerequisite on the specified tasks (task 2 by default).</summary>
    private static void AnswerReviewReplan(Harness h, AgentResult investigation, Func<int, CancellationToken, Task<AgentResult>> replan,
        Func<FakeCall, CancellationToken, Task<AgentResult>>? implement = null, int[]? failingTasks = null, IRunStore? store = null)
    {
        store ??= h.Store;
        failingTasks ??= [2];
        AnswerReplan(h, investigation, async (index, ct) =>
        {
            var result = await replan(index, ct);
            if (result.FinalText?.Contains("CURRENT-BLOCKER", StringComparison.Ordinal) != true) return result;
            var latest = (await store.ListReviewsAsync(1)).Last(r => !r.Approved);
            return result with { FinalText = result.FinalText.Replace("CURRENT-BLOCKER", $"R{latest.ExecutionId}-B1", StringComparison.Ordinal) };
        }, async (call, ct) =>
        {
            if (call.Request.Role == "implement")
                return CompleteRepairClaims(call.Request, implement is null ? Ok : await implement(call, ct));
            if (IsFinalReview(call.Request))
            {
                var spec = (await store.GetSpecificationAsync(1))!;
                return FinalApprove with { FinalText = JsonSerializer.Serialize(new
                {
                    summary = "fits", findings = Array.Empty<object>(),
                    criteria = spec.Criteria.Select(c => new { id = c.Id, met = true, reason = "done" })
                }) };
            }
            var task = (await store.ListExecutionsAsync(1)).Last(e => e.Stage == "review").Task!.Value;
            if (!failingTasks.Contains(task)) return Approve;
            var prior = (await store.ListReviewsAsync(1)).LastOrDefault(r => r.Task == task && !r.Approved);
            return WithConflict(prior is null ? Reject : StillFails(prior.ExecutionId), task);
        });
    }

    private static void AnswerReviewReplan(Harness h, AgentResult investigation, params AgentResult[] replans) =>
        AnswerReviewReplan(h, investigation, (index, _) => Task.FromResult(replans[Math.Min(index, replans.Length - 1)]));

    private static async Task<List<AgentExecution>> ReplanExecutions(InMemoryRunStore store, long runId) =>
        [.. (await store.ListExecutionsAsync(runId)).Where(e => e.Stage == "replan")];

    private static async Task<List<string>> SystemLines(InMemoryRunStore store, AgentExecution execution) =>
        [.. (await OutputOf(store, execution)).Where(o => o.Kind == "system").Select(o => o.Text)];

    private static async Task<IReadOnlyList<TaskState>> States(Harness h, long runId) =>
        [.. (await h.Store.ListTasksAsync(runId)).Select(t => t.State)];

    private static async Task<string?> ReasonOf(Harness h, long runId) => (await h.Store.GetRunAsync(runId))!.FailureReason;

    private static async Task AssertPlannerReceiptAsync(Harness h, long runId, AgentExecution execution,
        AgentRequest request, params string[] includedIds)
    {
        Assert.Equal(("investigate", h.Config.ModelFor("investigate"), ToolProfile.WorktreeRead),
            (request.Role, request.Model, request.Tools));
        Assert.Equal((request.Role, request.Model), (execution.Role, execution.Model));

        var snapshot = (await h.Store.GetRuleSnapshotAsync(runId))!;
        var receipt = Assert.Single(await h.Store.ListRequestPoliciesAsync(runId), p => p.ExecutionId == execution.Id);
        Assert.True(receipt.Prepared);
        Assert.Equal(RequestDispatchEvidence.RunnerReturned, receipt.Dispatch);
        Assert.Equal(snapshot.Revision, receipt.PolicyRevision);
        Assert.NotNull(receipt.IncludedRules);
        var definitions = includedIds.Select(id => Assert.Single(snapshot.Inventory, r => r.Id == id)).ToArray();
        Assert.Equal(definitions.Select(r => new RequestRuleReference(r.Position, r.Revision)), receipt.IncludedRules);

        if (definitions.Length == 0)
            Assert.DoesNotContain("<rules>", request.Prompt);
        else
        {
            var policy = Assert.Single(request.Prompt.Split("<rules>", StringSplitOptions.None).Skip(1));
            var end = policy.IndexOf("</rules>", StringComparison.Ordinal);
            Assert.True(end >= 0);
            Assert.Equal(RulePrompt.Block(definitions.Select(r => snapshot.Definitions.Rules[r.Position]).ToArray()),
                "<rules>" + policy[..end] + "</rules>");
        }
    }

    [Fact]
    public async Task Review_exhaustion_replans_with_scoped_rules_and_the_run_goes_on()
    {
        using var rules = new TempRules(
            ("src.md", "---\nkind: coding\nroles: replan\npaths: src/**\n---\nsrc-marker"),
            ("earlier.md", "---\nkind: coding\nroles: replan\npaths: earlier/**\n---\nearlier-marker"),
            ("docs.md", "---\nkind: coding\nroles: [investigate, replan]\npaths: docs/**\n---\ndocs-marker"),
            ("both.md", "---\nkind: coding\nroles: [investigate, replan]\n---\nboth-marker"),
            ("initial.md", "---\nkind: coding\nroles: investigate\n---\ninitial-marker"),
            ("foreign.md", "---\nkind: coding\nrepos: other\nroles: [investigate, replan]\n---\nforeign-marker"),
            ("legacy.md", "---\nkind: coding\n---\nlegacy-marker"));
        await using var h = new Harness(review: true, verify: BuildAndTest, maxReplans: 1, rulesFolder: rules.Folder);
        h.Workspaces.ChangedFiles = [["earlier/a.cs"]];
        var implements = 0;
        // The resets the workspace had seen when each agent call started.
        var seen = new List<(bool Replan, string Role, int Resets)>();
        AnswerReviewReplan(h, ThreeTasks, (_, _) =>
        {
            lock (seen) seen.Add((true, "investigate", h.Workspaces.Calls.Count(c => c == "reset")));
            return Task.FromResult(SplitInTwo);
        }, (call, _) =>
        {
            lock (seen) seen.Add((false, call.Request.Role, h.Workspaces.Calls.Count(c => c == "reset")));
            if (call.Request.Role == "implement" && Interlocked.Increment(ref implements) >= 4)
                h.Workspaces.ChangedFiles = [["src/a.cs"]];
            return Task.FromResult(Ok);
        });

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var tasks = await h.Store.ListTasksAsync(run.Id);
        Assert.Equal([TaskState.Done, TaskState.Failed, TaskState.Replaced, TaskState.Done, TaskState.Done], tasks.Select(t => t.State));
        Assert.Equal([1, 1, 1, 2, 2], tasks.Select(t => t.Plan));
        Assert.Equal(["Split A", "Split B"], tasks.Skip(3).Select(t => t.Title));

        var replan = Assert.Single(await ReplanExecutions(h.Store, run.Id));
        Assert.Equal((2, "investigate", 1, ExecutionState.Succeeded), (replan.Task, replan.Role, replan.Attempt, replan.State));
        var request = Assert.Single(h.Runner.Requests, IsReplan);
        Assert.Equal(ToolProfile.WorktreeRead, request.Tools);
        await AssertPlannerReceiptAsync(h, run.Id, replan, request, "both", "src");
        var initial = Assert.Single(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "investigate");
        Assert.Null(initial.Task);
        Assert.Equal(1, initial.Attempt);
        var initialRequest = Assert.Single(h.Runner.Requests, r => r.Role == "investigate" && !IsReplan(r));
        await AssertPlannerReceiptAsync(h, run.Id, initial, initialRequest, "both", "initial");
        var snapshot = (await h.Store.GetRuleSnapshotAsync(run.Id))!;
        Assert.Equal(new[] { "both", "docs", "earlier", "foreign", "initial", "legacy", "src" },
            snapshot.Inventory.Select(r => r.Id));
        Assert.Contains("\"trigger\":\"ReviewExhaustion\"", request.Prompt);
        var source = (await h.Store.ListReviewsAsync(run.Id)).Last(r => r.Task == 2);
        Assert.Contains($"\"conflictBlockerId\":\"R{source.ExecutionId}-B1\"", request.Prompt);
        Assert.Contains("Versioned saved-total storage contract", request.Prompt);
        Assert.Contains("src-marker", request.Prompt);
        Assert.DoesNotContain("docs-marker", request.Prompt);
        Assert.DoesNotContain("earlier-marker", request.Prompt);
        Assert.Contains("resets the worktree to its last committed task", request.Prompt);
        Assert.Contains("new files you can inspect now will not survive that reset", request.Prompt);
        Assert.Contains("explicitly assign recreation", request.Prompt);
        Assert.Contains("unless it is committed or an earlier replacement task will create it", request.Prompt);

        Assert.Single(h.Workspaces.Calls, c => c == "reset");
        var index = seen.FindIndex(s => s.Replan);
        Assert.Equal(0, seen[index].Resets);
        Assert.Equal(("implement", 1), (seen[index + 1].Role, seen[index + 1].Resets));
        Assert.Contains(h.Runner.Requests, r => r.Role == "implement" &&
            r.Prompt.Contains("Recreate missing implementation/tests required by your task", StringComparison.Ordinal) &&
            r.Prompt.Contains("do not report their absence alone as an external impediment", StringComparison.Ordinal));

        Assert.Equal(
            [
                "cfactory run 1, task 1 of 3: First\n\nPBI: title\nSource: pbi:42",
                "cfactory run 1, task 2 of 3: Split A\n\nPBI: title\nSource: pbi:42",
                "cfactory run 1, task 3 of 3: Split B\n\nPBI: title\nSource: pbi:42",
            ],
            h.Workspaces.CommitMessages);

        var stored = Assert.Single(await h.Store.ListReplansAsync(run.Id));
        Assert.True(stored.Solvable);
        Assert.Equal("Too large; split in two.", stored.Reason);
        Assert.Equal((2, 2, replan.Id), (stored.FailedTask, stored.Plan, stored.ExecutionId));
        Assert.Empty(stored.Met);
    }

    [Fact]
    public async Task Review_exhaustion_uses_post_verification_paths_for_replan()
    {
        using var rules = new TempRules(
            ("generated.md", "---\nkind: coding\nroles: replan\npaths: generated/**\n---\ngenerated-marker"),
            ("before.md", "---\nkind: coding\nroles: replan\npaths: before/**\n---\nbefore-marker"));
        await using var h = new Harness(review: true, verify: BuildAndTest, maxReplans: 1, rulesFolder: rules.Folder);
        h.Workspaces.ChangedFiles = [["before/a.cs"]];
        h.Commands.OnRun = _ => h.Workspaces.ChangedFiles = [["generated/a.cs"]];
        var reviews = 0;
        var plan = PlanOf(("First", ["AC1"]), ("Second", ["AC2"]), ("Third", ["AC3"]));
        AnswerReplan(h, plan, (_, _) => Task.FromResult(Replanned("{\"solvable\":false,\"reason\":\"Needs operator.\"}")), async (call, _) =>
        {
            if (call.Request.Role == "implement") h.Workspaces.ChangedFiles = [["before/a.cs"]];
            if (call.Request.Role != "review") return CompleteRepairClaims(call.Request, Ok);
            var number = Interlocked.Increment(ref reviews);
            return number == 1 ? Approve : WithConflict(number == 2 ? Reject : StillFails((await h.Store.ListReviewsAsync(1)).Last().ExecutionId), 2, 3);
        });
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
        var request = Assert.Single(h.Runner.Requests, IsReplan);
        Assert.Contains("generated-marker", request.Prompt);
        Assert.DoesNotContain("before-marker", request.Prompt);
        var replan = Assert.Single(await ReplanExecutions(h.Store, run.Id));
        Assert.Equal((2, 1), (replan.Task, replan.Attempt));
        await AssertPlannerReceiptAsync(h, run.Id, replan, request, "generated");

        // This run has captured rules, but none apply to the initial request.
        var initial = Assert.Single(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "investigate");
        var initialRequest = Assert.Single(h.Runner.Requests, r => r.Role == "investigate" && !IsReplan(r));
        await AssertPlannerReceiptAsync(h, run.Id, initial, initialRequest);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Changed_blocked_pair_requires_a_current_plan_conflict_and_uses_the_second_repair_paths(bool conflict)
    {
        using var rules = new TempRules(
            ("first.md", "---\nkind: coding\nroles: replan\npaths: first/**\n---\nfirst-repair-marker"),
            ("second.md", "---\nkind: coding\nroles: replan\npaths: second/**\n---\nsecond-repair-marker"));
        await using var h = new Harness(review: true, verify: BuildAndTest,
            maxAttempts: 4, maxReplans: 1, rulesFolder: rules.Folder);
        h.Runner.AnswersInvestigation = false;
        h.Runner.Handler = async (call, index, _) =>
        {
            if (IsReplan(call.Request)) return Replanned("""{"solvable":false,"reason":"Needs a decision."}""");
            if (index == 0) return PlanOf(("Writer", ["AC1"]), ("Schema", ["AC2", "AC3"]));
            if (index == 1) return Ok;
            if (index == 2) return conflict ? WithConflict(Reject, 1, 2) : Reject;
            Assert.InRange(index, 3, 4);
            var repair = index == 3 ? "first" : "second";
            h.Workspaces.BlockedTree = repair;
            h.Workspaces.ChangedFiles = [[$"{repair}/a.cs"]];
            var review = Assert.Single(await h.Store.ListReviewsAsync(1));
            return Ok with { FinalText = Claim($"R{review.ExecutionId}-B1", "blocked") };
        };
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        if (!conflict)
        {
            Assert.Contains("no corroborated plan conflict", await ReasonOf(h, run.Id));
            Assert.DoesNotContain(h.Runner.Requests, IsReplan);
            Assert.DoesNotContain("reset", h.Workspaces.Calls);
            Assert.Empty(await h.Store.ListReplansAsync(run.Id));
            return;
        }
        Assert.Equal(new[] { "investigate", "implement", "review", "implement", "implement", "investigate" }, h.Runner.Requests.Select(r => r.Role));
        Assert.Equal(2, h.Commands.Requests.Count); // Only the first implementation was verified.
        var request = Assert.Single(h.Runner.Requests, IsReplan);
        var execution = Assert.Single(await h.Store.ListExecutionsAsync(run.Id), e => e.Role == "investigate" && e.Task == 1);
        Assert.Equal(("replan-blocked-pair", 1, 1), (execution.Stage, execution.Task, execution.Attempt));
        Assert.Equal(execution.Id, Assert.Single(await h.Store.ListReplansAsync(run.Id)).ExecutionId);
        await AssertPlannerReceiptAsync(h, run.Id, execution, request, "second");
    }

    [Theory]
    [InlineData("ordinary")]
    [InlineData("old-only")]
    [InlineData("uncorroborated")]
    [InlineData("wrong-task")]
    [InlineData("unknown-owner")]
    [InlineData("done-owner")]
    public async Task Review_exhaustion_and_overlapping_criteria_do_not_prove_a_plan_defect(string scenario)
    {
        await using var h = new Harness(review: true, verify: BuildAndTest, maxAttempts: 2, maxReplans: 2);
        AnswerReplan(h, ThreeTasks, (_, _) => Task.FromResult(SplitInTwo), async (call, _) =>
        {
            if (call.Request.Role == "implement") return CompleteRepairClaims(call.Request, Ok);
            var task = (await h.Store.ListExecutionsAsync(1)).Last(e => e.Stage == "review").Task;
            if (task == 1) return Approve;
            Assert.Contains("planConflict", call.Request.Prompt);
            var prior = (await h.Store.ListReviewsAsync(1)).LastOrDefault(r => r.Task == task);
            if (prior is null) return scenario == "old-only" ? WithConflict(Reject, 2, 3) : Reject;
            var current = StillFails(prior.ExecutionId);
            return scenario switch
            {
                "uncorroborated" => WithConflict(current, 2),
                "wrong-task" => WithConflict(current, 1, 3),
                "unknown-owner" => WithConflict(current, 2, 90),
                "done-owner" => WithConflict(current, 2, 1),
                _ => current
            };
        });
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
        var reason = await ReasonOf(h, run.Id);
        Assert.Contains("no corroborated plan conflict", reason);
        Assert.Contains("Open blockers:", reason);
        Assert.DoesNotContain(h.Runner.Requests, IsReplan);
        Assert.DoesNotContain("reset", h.Workspaces.Calls);
        Assert.Single(h.Workspaces.CommitMessages);
        Assert.Equal([TaskState.Done, TaskState.Failed, TaskState.Pending], await States(h, run.Id));
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage.StartsWith("replan"));
    }

    [Fact]
    public async Task Appending_unrelated_work_does_not_change_the_conflicted_boundary()
    {
        await using var h = new Harness(review: true, verify: BuildAndTest, maxAttempts: 2, maxReplans: 1);
        var unrelated = Replanned("""{"solvable":true,"reason":"Append a task.","planChange":"scope","tasks":[{"title":"Same","criteria":["AC2","AC3"],"blockerIds":["CURRENT-BLOCKER"]},{"title":"Later","criteria":["AC3"]},{"title":"Unrelated","criteria":["AC1"]}]}""");
        AnswerReviewReplan(h, ThreeTasks, unrelated, SplitInTwo);
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        var requests = h.Runner.Requests.Where(IsReplan).ToArray();
        Assert.Equal(2, requests.Length);
        Assert.Contains("unchanged obligations and owners", requests[1].Prompt);
        Assert.Single(await h.Store.ListReplansAsync(run.Id));
        Assert.DoesNotContain(await h.Store.ListTasksAsync(run.Id), t => t.Title == "Unrelated");
    }

    [Fact]
    public async Task A_re_plan_sends_a_run_change()
    {
        await using var h = new Harness(review: true, verify: BuildAndTest, maxReplans: 1);
        var atReplan = -1;
        var atNextImplement = -1;
        AnswerReviewReplan(h, ThreeTasks, (_, _) =>
        {
            atReplan = h.Notifier.Runs.Count;
            return Task.FromResult(SplitInTwo);
        }, (call, _) =>
        {
            if (atReplan >= 0 && atNextImplement < 0 && call.Request.Role == "implement") atNextImplement = h.Notifier.Runs.Count;
            return Task.FromResult(Ok);
        });

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        // Between the re-planner's answer and the next implement call: the stored plan, then the next task running.
        // The failed task was shown before the re-planner answered; only these two can come in between.
        Assert.Equal(2, atNextImplement - atReplan);
    }

    [Fact]
    public async Task The_default_config_re_plans_once()
    {
        // maxReplans is not set: the factory's default applies.
        await using var h = new Harness(review: true, verify: BuildAndTest, maxReplans: null);
        Assert.Equal(1, h.Config.MaxReplans);
        AnswerReviewReplan(h, ThreeTasks, SplitInTwo);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        Assert.Single(await ReplanExecutions(h.Store, run.Id));
    }

    [Fact]
    public async Task The_next_implementer_gets_the_replan_block_and_not_the_old_feedback()
    {
        await using var h = new Harness(review: true, verify: BuildAndTest, maxReplans: 1);
        AnswerReviewReplan(h, ThreeTasks, SplitInTwo);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var implements = RequestsOf(h, "implement");
        // Task 1, three attempts at task 2, then the first new task.
        var next = implements[4].Prompt;
        Assert.Contains("<replan>", next);
        Assert.Contains("\"reason\": \"Too large; split in two.\"", next);
        Assert.Contains("\"failedTask\": \"Second\"", next);
        Assert.DoesNotContain("<previous_attempts>", next);
        Assert.Contains("<previous_attempts>", implements[3].Prompt);
    }

    [Fact]
    public async Task Replan_system_lines()
    {
        await using var h = new Harness(review: true, verify: BuildAndTest, maxReplans: 1);
        AnswerReviewReplan(h, ThreeTasks, Replanned(
            """{"solvable":true,"reason":"AC2 is met by the menu code.","planChange":"scope","tasks":[{"title":"Split A","criteria":["AC3"],"blockerIds":["CURRENT-BLOCKER"]},{"title":"Split B"}],"met":["ac2"]}"""));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var replan = Assert.Single(await ReplanExecutions(h.Store, run.Id));
        var review = (await h.Store.ListReviewsAsync(run.Id)).Last(r => r.Task == 2);
        Assert.Equal(
            [
                "replan",
                "replan after task 2 of 3 'Second' failed",
                "replan: 2 tasks",
                "task 4: Split A (AC3)",
                $"task 4 owns: R{review.ExecutionId}-B1",
                "task 5: Split B (no criteria)",
                "replan: already met: AC2",
                "replan: discarded failed-task edits; replacement starts from committed code",
            ],
            await SystemLines(h.Store, replan));
        Assert.Equal(["AC2"], Assert.Single(await h.Store.ListReplansAsync(run.Id)).Met);
    }

    [Fact]
    public async Task Cannot_be_solved_without_checkpoint_support_fails_without_resetting_the_worktree()
    {
        await using var h = new Harness(review: true, verify: BuildAndTest, maxReplans: 1);
        AnswerReviewReplan(h, ThreeTasks, Replanned("""{"solvable":false,"reason":"The PBI needs another repository."}"""));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.StartsWith("Task 2 of 3 'Second' failed and cannot be solved by a new plan: The PBI needs another repository. Open blockers:",
            await ReasonOf(h, run.Id));
        Assert.DoesNotContain("reset", h.Workspaces.Calls);
        Assert.Equal([TaskState.Done, TaskState.Failed, TaskState.Pending], await States(h, run.Id));
        var stored = Assert.Single(await h.Store.ListReplansAsync(run.Id));
        Assert.False(stored.Solvable);
        Assert.Equal((2, 2), (stored.FailedTask, stored.Plan));
        var replan = Assert.Single(await ReplanExecutions(h.Store, run.Id));
        Assert.Equal(ExecutionState.Succeeded, replan.State);
        Assert.Equal("replan: cannot be solved: The PBI needs another repository.", (await SystemLines(h.Store, replan))[^1]);
        await AssertNoExecutionRunningAsync(h.Store, run.Id);
    }

    [Fact]
    public async Task A_reason_longer_than_500_characters_is_cut_in_the_run_reason()
    {
        await using var h = new Harness(review: true, verify: BuildAndTest, maxReplans: 1);
        var reason = new string('x', 499) + "yz" + new string('w', 99);
        AnswerReviewReplan(h, ThreeTasks, Replanned(JsonSerializer.Serialize(new { solvable = false, reason })));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.StartsWith($"Task 2 of 3 'Second' failed and cannot be solved by a new plan: {new string('x', 499)}y Open blockers:",
            await ReasonOf(h, run.Id));
        // The stored re-plan keeps the whole reason.
        Assert.Equal(reason, Assert.Single(await h.Store.ListReplansAsync(run.Id)).Reason);
    }

    [Fact]
    public async Task An_unreadable_re_plan_runs_once_more()
    {
        await using var h = new Harness(review: true, verify: BuildAndTest, maxReplans: 1);
        AnswerReviewReplan(h, ThreeTasks, Replanned("I could not decide."), SplitInTwo);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var replans = await ReplanExecutions(h.Store, run.Id);
        Assert.Equal([1, 2], replans.Select(e => e.Attempt));
        Assert.Equal([2, 2], replans.Select(e => e.Task));
        Assert.Equal((ExecutionState.Failed, "result unreadable"), (replans[0].State, replans[0].Error));
        Assert.Equal(ExecutionState.Succeeded, replans[1].State);
        Assert.Contains("replan: result unreadable, running the re-plan once more", await SystemLines(h.Store, replans[0]));
        // Both runs count as one re-plan.
        Assert.Single(await h.Store.ListReplansAsync(run.Id));
        Assert.Equal(2, h.Runner.Requests.Count(IsReplan));
    }

    [Theory]
    [InlineData("Scope and ownership: separate the callers from the query.")]
    [InlineData("Scope")]
    [InlineData("scope, ordering")]
    public async Task Replan_shows_the_blocker_contract_before_dispatch_and_explains_invalid_categories(string prose)
    {
        await using var h = new Harness(review: true, verify: BuildAndTest, maxReplans: 1);
        var invalid = Replanned(SplitInTwo.FinalText!.Replace("\"scope\"", JsonSerializer.Serialize(prose)));
        AnswerReviewReplan(h, ThreeTasks, invalid, SplitInTwo);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var executions = await ReplanExecutions(h.Store, run.Id);
        Assert.Equal([ExecutionState.Failed, ExecutionState.Succeeded], executions.Select(e => e.State));
        Assert.Contains("planChange must be exactly one lowercase string", executions[0].Error);
        Assert.DoesNotContain("unreadable", executions[0].Error);
        Assert.Single(await h.Store.ListReplansAsync(run.Id));
        var prompts = h.Runner.Requests.Where(IsReplan).Select(r => r.Prompt).ToArray();
        Assert.Equal(2, prompts.Length);
        foreach (var prompt in prompts)
        {
            var example = prompt.Split("Finish with your result: one JSON object in this form.")[1].Split("When no plan can work")[0];
            var decision = new TaskRecoveryDecision("ordinary review rejection", RecoveryTrigger.ReviewExhaustion, [],
                [new AssignedBlocker("EXAMPLE-BLOCKER", new ReviewFinding(RuleSeverity.Must, null, null, null, "Missing filter", null, "AC1"))]);
            var plan = ReplanResult.Parse(example, ["AC1", "AC2"], ["AC1", "AC2"], new HashSet<string>(), 3, [], [], decision, out var error);
            Assert.Null(error);
            Assert.NotNull(plan);
            Assert.Equal("EXAMPLE-BLOCKER", Assert.Single(Assert.Single(plan.Tasks).AssignedBlockers!).Id);
            Assert.Contains("task count", prompt);
            var reminder = prompt.Split("</previous_attempts>")[^1];
            Assert.Contains("scope, ordering, prerequisite, ownership", reminder);
            Assert.Contains("blockerIds", reminder);
        }
        Assert.Contains("The factory rejected your previous answer: planChange must be exactly one lowercase string", prompts[1]);
    }

    [Fact]
    public async Task A_re_plan_that_leaves_a_criterion_uncovered_is_logged_and_the_reason_is_sent_again()
    {
        await using var h = new Harness(review: true, verify: BuildAndTest, maxReplans: 1);
        AnswerReviewReplan(h, ThreeTasks, Replanned(
            """{"solvable":true,"reason":"Only AC2.","tasks":[{"title":"Only","description":"Do.","criteria":["AC2"]}]}"""), SplitInTwo);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var replans = await ReplanExecutions(h.Store, run.Id);
        var lines = await SystemLines(h.Store, replans[0]);
        Assert.Contains("replan: result not valid: criteria not covered: AC3", lines);
        Assert.Equal("replan: result not valid: criteria not covered: AC3", replans[0].Error);
        Assert.DoesNotContain(lines, l => l.Contains("result unreadable"));
        var prompts = h.Runner.Requests.Where(IsReplan).Select(r => r.Prompt).ToList();
        Assert.Equal(2, prompts.Count);
        Assert.DoesNotContain("criteria not covered", prompts[0]);
        var second = prompts[1];
        Assert.True(second.IndexOf("criteria not covered: AC3", StringComparison.Ordinal)
            > second.IndexOf("</previous_attempts>", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_re_plan_need_not_cover_a_manual_criterion()
    {
        await using var h = new Harness(review: true, verify: BuildAndTest, maxReplans: 1, reviewers: [], maxAcceptanceCriteria: 14);
        h.Commands.OnRun = WriteReviewReport;
        var criteria = string.Join(",", Enumerable.Range(1, 14).Select(i =>
            $$"""{"id":"AC{{i}}","text":"C{{i}}.","check":"{{(i == 14 ? "manual" : i % 2 == 0 ? "test" : "review")}}"}"""));
        string Task(string title, int from, int to, string[]? blockerIds = null) => JsonSerializer.Serialize(new
        {
            title, description = $"Do {title}.", criteria = Enumerable.Range(from, to - from + 1).Select(i => $"AC{i}").ToArray(),
            blockerIds = blockerIds ?? []
        });
        var investigation = new AgentResult(true, null, 5, 3,
            $$"""{"summary":"S","criteria":[{{criteria}}],"gaps":[],"tasks":[{{Task("First", 1, 6)}},{{Task("Second", 7, 11)}},{{Task("Third", 11, 13)}}]}""");
        var answer = Replanned(
            $$"""{"solvable":true,"reason":"Split.","planChange":"scope","tasks":[{{Task("Split A", 7, 8, ["CURRENT-BLOCKER"])}},{{Task("Split B", 9, 10)}},{{Task("Third", 11, 13)}}]}""");
        AnswerReviewReplan(h, investigation, answer);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var replan = Assert.Single(await ReplanExecutions(h.Store, run.Id));
        Assert.Equal(ExecutionState.Succeeded, replan.State);
        Assert.Contains("replan: manual verification outstanding: AC14", await SystemLines(h.Store, replan));
        Assert.DoesNotContain("AC14", Assert.Single(await h.Store.ListReplansAsync(run.Id)).Met);
    }

    [Fact]
    public async Task Two_unreadable_re_plans_fail_the_run()
    {
        await using var h = new Harness(review: true, verify: BuildAndTest, maxReplans: 1);
        AnswerReviewReplan(h, ThreeTasks, Replanned("I could not decide."));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.StartsWith("Task 2 of 3 'Second' failed and the re-plan produced no result. The task's own failure: Review found 1 blocking finding.",
            await ReasonOf(h, run.Id));
        Assert.Equal([ExecutionState.Failed, ExecutionState.Failed], (await ReplanExecutions(h.Store, run.Id)).Select(e => e.State));
        Assert.Empty(await h.Store.ListReplansAsync(run.Id));
        Assert.DoesNotContain("reset", h.Workspaces.Calls);
        Assert.Equal([TaskState.Done, TaskState.Failed, TaskState.Pending], await States(h, run.Id));
    }

    [Fact]
    public async Task A_re_planner_agent_error_fails_the_run()
    {
        await using var h = new Harness(review: true, verify: BuildAndTest, maxReplans: 1);
        AnswerReviewReplan(h, ThreeTasks, new AgentResult(false, "boom", 1, 1));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.StartsWith("Step 'replan' failed: boom Open blockers:", await ReasonOf(h, run.Id));
        var replan = Assert.Single(await ReplanExecutions(h.Store, run.Id));
        Assert.Equal((ExecutionState.Failed, "boom"), (replan.State, replan.Error));
        Assert.Empty(await h.Store.ListReplansAsync(run.Id));
        Assert.Equal([TaskState.Done, TaskState.Failed, TaskState.Pending], await States(h, run.Id));
    }

    [Fact]
    public async Task A_second_failed_task_after_a_re_plan_fails_the_run()
    {
        await using var h = new Harness(review: true, verify: BuildAndTest, maxReplans: 1);
        AnswerReviewReplan(h, ThreeTasks, (_, _) => Task.FromResult(SplitInTwo), failingTasks: [2, 4]);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.Single(await ReplanExecutions(h.Store, run.Id));
        Assert.StartsWith("Task 2 of 3 'Split A' did not succeed after 3 attempts: Review found 1 blocking finding.", await ReasonOf(h, run.Id));
        Assert.Contains("Lifetime replan budget exhausted (1/1)", await ReasonOf(h, run.Id));
        Assert.Equal([TaskState.Done, TaskState.Failed, TaskState.Replaced, TaskState.Failed, TaskState.Pending], await States(h, run.Id));
    }

    [Fact]
    public async Task A_reset_that_fails_fails_the_run_as_a_replan_error()
    {
        await using var h = new Harness(review: true, verify: BuildAndTest, maxReplans: 1);
        AnswerReviewReplan(h, ThreeTasks, SplitInTwo);
        h.Workspaces.ThrowsOnCall["reset"] = (1, new WorkspaceException("workspace tampered: the .git file changed."));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.StartsWith("Step 'replan' failed: workspace tampered: the .git file changed. Open blockers:", await ReasonOf(h, run.Id));
        Assert.Equal(ExecutionState.Failed, Assert.Single(await ReplanExecutions(h.Store, run.Id)).State);
        // Task 1 and three attempts at task 2: no new task ran.
        Assert.Equal(4, RequestsOf(h, "implement").Count);
        await AssertNoExecutionRunningAsync(h.Store, run.Id);
    }

    [Fact]
    public async Task maxReplans_zero_never_re_plans()
    {
        await using var h = new Harness(review: true, verify: BuildAndTest, maxReplans: 0);
        AnswerReviewReplan(h, ThreeTasks, SplitInTwo);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.Empty(await ReplanExecutions(h.Store, run.Id));
        Assert.DoesNotContain(h.Runner.Requests, IsReplan);
        Assert.Contains("Lifetime replan budget exhausted (0/0)", await ReasonOf(h, run.Id));
    }

    [Fact]
    public async Task No_change_is_not_evidence_of_satisfaction_or_a_plan_problem()
    {
        await using var h = new Harness(maxReplans: 1);
        AnswerReplan(h, ThreeTasks, SplitInTwo);
        h.Workspaces.ChangedFiles = [["a"], ["a"], [], ["b"]];
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
        Assert.Equal([TaskState.Done, TaskState.Failed, TaskState.Pending], await States(h, run.Id));
        Assert.Empty(await ReplanExecutions(h.Store, run.Id));
        Assert.Contains("without changing any file", await ReasonOf(h, run.Id));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Exhausted_verification_does_not_dispatch_replan_even_with_shared_criteria(bool overlap, bool timeout)
    {
        await using var h = new Harness(verify: BuildAndTest, maxAttempts: 2, maxVerifyRepairs: 1, maxReplans: 1);
        AnswerReplan(h, PlanOf(("Current", overlap ? ["AC1", "AC3"] : ["AC1"]),
            ("Later", ["AC2", "AC3"])),
            Replanned("""{"solvable":false,"reason":"Unexpected planner dispatch."}"""));
        h.Commands.On(Build, timeout ? FakeCommand.Timeout() : FakeCommand.Fail(1));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.DoesNotContain(h.Runner.Requests, IsReplan);
        var executions = await h.Store.ListExecutionsAsync(run.Id);
        var decisions = await h.Store.ListReplansAsync(run.Id);
        Assert.DoesNotContain(executions, e => e.Stage is "replan" or TaskRecoveryDecision.BlockedPairStage);
        Assert.Empty(decisions);
        Assert.Equal(new ReplanBudget(0, true), ReplanBudget.Read(executions, decisions, 1, h.Config.EffectiveMaxReplans));
        var tasks = await h.Store.ListTasksAsync(run.Id);
        Assert.Equal([(1, 1, TaskState.Failed), (2, 1, TaskState.Pending)], tasks.Select(t => (t.Number, t.Plan, t.State)));
        Assert.Equal(overlap, tasks[0].Criteria.Intersect(tasks[1].Criteria).Any());
        Assert.All(tasks, t => Assert.Null(t.CommitSha));
        Assert.Empty(h.Workspaces.CommitMessages);
        Assert.DoesNotContain("reset", h.Workspaces.Calls);
        Assert.Equal([Build, Build, Build, Build], h.Commands.CommandLines);
        Assert.Equal(2, executions.Count(e => e.Stage == "implement-repair"));
        var summary = timeout ? "build did not finish within 15 minutes." : BuildFailed;
        Assert.Equal($"Task 1 of 2 'Current' did not succeed after 2 attempts: {summary}", await ReasonOf(h, run.Id));
        var feedback = (await h.Store.ListFeedbackAsync(run.Id, "implement", 1)).Last().Feedback;
        Assert.Equal(("build", timeout ? "timeout" : "exit-code", summary), (feedback.Source, feedback.Reason, feedback.Summary));
        var lastAttempt = Assert.Single(executions, e => e is { Stage: "implement", Attempt: 2, State: ExecutionState.Failed });
        Assert.Contains(await SystemLines(h.Store, lastAttempt), line => line.StartsWith(
            timeout ? "verify build: timed out" : "verify build: failed with exit code 1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task One_ordinary_rejection_does_not_borrow_a_rejection_from_another_task()
    {
        await using var h = new Harness(review: true, investigate: false, maxAttempts: 1, maxReplans: 1, startLoop: false);
        var run = await h.SubmitRepoRunAsync();
        await h.Store.AddReviewAsync(run.Id, new Review(1, 9000, false, "other review", [],
            [new ReviewFinding(RuleSeverity.Must, null, null, null, "other blocker", null)], Task: 99));
        h.Runner.Script(Ok, Reject);
        h.AttachLoop(h.Scheduler.RunLoopAsync(h.LoopToken));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
        Assert.Empty(await ReplanExecutions(h.Store, run.Id));
        var current = Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.Task == 1);
        Assert.Contains($"R{current.ExecutionId}-B1", await ReasonOf(h, run.Id));
        Assert.DoesNotContain("other blocker", await ReasonOf(h, run.Id));
    }

    [Fact]
    public async Task An_agent_error_in_a_task_does_not_lead_to_a_re_plan()
    {
        await using var h = new Harness(maxReplans: 1);
        var implements = -1;
        AnswerReplan(h, ThreeTasks, (_, _) => Task.FromResult(SplitInTwo), (call, _) =>
            Task.FromResult(call.Request.Role == "implement" && Interlocked.Increment(ref implements) == 1
                ? new AgentResult(false, "boom", 1, 2)
                : Ok));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.Equal("Step 'implement' failed: boom", await ReasonOf(h, run.Id));
        Assert.Empty(await ReplanExecutions(h.Store, run.Id));
        Assert.Equal([TaskState.Done, TaskState.Failed, TaskState.Pending], await States(h, run.Id));
    }

    [Theory]
    [InlineData(3, 3, 2, "Use at most 2 tasks.")]
    [InlineData(8, 4, 3, "Use at most 3 tasks.")]
    public async Task The_limit_named_is_the_lesser_of_remaining_capacity_and_the_proposal_cap(int maxTasks, int taskCount, int failing, string expected)
    {
        await using var h = new Harness(review: true, verify: BuildAndTest, maxReplans: 1, maxTasks: maxTasks);
        var plan = Enumerable.Range(1, taskCount)
            .Select(i => ($"Task{i}", i == taskCount ? new[] { "AC1", "AC2", "AC3" } : i == failing ? ["AC3"] : Array.Empty<string>())).ToArray();
        AnswerReviewReplan(h, PlanOf(plan), (_, _) => Task.FromResult(Replanned("""{"solvable":false,"reason":"No."}""")),
            failingTasks: [failing]);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        var prompt = Assert.Single(h.Runner.Requests, IsReplan).Prompt;
        Assert.Contains(expected, prompt);
        Assert.Equal(failing - 1, (await h.Store.ListTasksAsync(run.Id)).Count(t => t.State == TaskState.Done));
    }

    [Fact]
    public async Task Stop_during_the_re_plan_stops_the_run()
    {
        await using var h = new Harness(review: true, verify: BuildAndTest, maxReplans: 1);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        AnswerReviewReplan(h, ThreeTasks, async (_, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return SplitInTwo;
        });

        var run = await h.SubmitRepoRunAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(await h.Scheduler.StopAsync(run.Id));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Stopped);

        Assert.Null(await ReasonOf(h, run.Id));
        Assert.Equal(ExecutionState.Stopped, Assert.Single(await ReplanExecutions(h.Store, run.Id)).State);
        Assert.Equal([TaskState.Done, TaskState.Failed, TaskState.Pending], await States(h, run.Id));
        Assert.DoesNotContain("reset", h.Workspaces.Calls);
        Assert.Empty(await h.Store.ListReplansAsync(run.Id));
        await AssertNoExecutionRunningAsync(h.Store, run.Id);
    }

    [Fact]
    public async Task A_store_error_while_a_task_starts_fails_the_task()
    {
        FlakyRunStore flaky = null!;
        await using var h = new Harness(wrapStore: inner => flaky = new FlakyRunStore(inner));
        var failures = 0;
        flaky.BeforeListReplans = _ => Interlocked.Increment(ref failures) == 1
            ? throw new InvalidOperationException("database is busy")
            : Task.CompletedTask;
        Answer(h, Investigation("First", "Second"));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.Equal("Unexpected error: database is busy", await ReasonOf(h, run.Id));
        Assert.Equal([TaskState.Failed, TaskState.Pending], await States(h, run.Id));
    }

    [Fact]
    public async Task An_error_while_a_stop_lands_never_leaves_the_task_running()
    {
        FlakyRunStore flaky = null!;
        await using var h = new Harness(wrapStore: inner => flaky = new FlakyRunStore(inner));
        var calls = 0;
        // The stop is requested, then the store fails with an error that is not a cancellation.
        flaky.BeforeListReplans = async runId =>
        {
            if (Interlocked.Increment(ref calls) != 1) return;
            await h.Scheduler.StopAsync(runId);
            throw new InvalidOperationException("database is busy");
        };
        Answer(h, Investigation("First", "Second"));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.Equal([TaskState.Failed, TaskState.Pending], await States(h, run.Id));
    }
}
