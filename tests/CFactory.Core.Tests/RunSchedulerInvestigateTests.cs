using CFactory.Core;

namespace CFactory.Core.Tests;

/// <summary>Repository runs whose repository has investigate on: the investigate step before implement.</summary>
public partial class RunSchedulerTests
{
    private static readonly AgentResult ClearInvestigation = new(true, null, 5, 3,
        """{"summary":"S","criteria":[{"id":"AC1","text":"Logout works.","check":"review"}],"gaps":[]}""");

    private static readonly AgentResult BlockingInvestigation = new(true, null, 5, 3,
        """{"summary":"S","criteria":[{"id":"AC1","text":"Logout works.","check":"review"}]""" +
        ""","gaps":[{"severity":"blocking","criterion":"AC1","problem":"Which button?"}]}""");

    private static readonly AgentResult UnreadableInvestigation = new(true, null, 5, 3, "sorry");

    private static async Task<List<AgentExecution>> Investigations(InMemoryRunStore store, long runId) =>
        [.. (await store.ListExecutionsAsync(runId)).Where(e => e.Stage == "investigate")];

    /// <summary>A harness whose fake runner does not answer the investigation itself: the test scripts every call.</summary>
    private static Harness Investigating(bool investigate = true, IReadOnlyList<VerifyCommand>? verify = null)
    {
        var h = new Harness(investigate: investigate, verify: verify);
        h.Runner.AnswersInvestigation = false;
        return h;
    }

    private sealed class ClarifyingStep : IFactoryStep
    {
        public string Name => "clarify";
        public Task<StepResult> ExecuteAsync(RunContext context, Func<string, string, Task> write, CancellationToken ct) =>
            Task.FromResult(StepResult.Clarify("Needs clarification: 1 blocking gap."));
    }

    [Fact]
    public async Task A_factory_step_that_asks_for_clarification_succeeds_and_ends_the_run()
    {
        await using var h = new Harness(steps: [new ClarifyingStep(), new TestStep("after", "summarise")]);

        var run = await h.Scheduler.SubmitAsync("text", "t", "body");
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.NeedsClarification);

        Assert.Equal("Needs clarification: 1 blocking gap.", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
        var execution = Assert.Single(await h.Store.ListExecutionsAsync(run.Id));
        Assert.Equal(ExecutionState.Succeeded, execution.State);
        Assert.Null(execution.Error);
        Assert.Empty(h.Runner.Calls);
    }

    [Fact]
    public async Task Initial_investigation_request_delivers_limit_and_investigate_only_split_rule()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "CFactory.slnx"))) root = root.Parent;
        Assert.NotNull(root);
        await using var h = new Harness(rulesFolder: Path.Combine(root.FullName, "rules"), maxAcceptanceCriteria: 3);
        h.Runner.AnswersInvestigation = false;
        h.Runner.Script(ClearInvestigation, Ok);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var request = Assert.Single(h.Runner.Requests, r => r.Role == "investigate");
        Assert.Contains("Return at most 3 acceptance criteria total, counting every test, review, and manual criterion together; this is separate from the task ceiling above.", request.Prompt);
        var rulePath = Path.Combine(root.FullName, "rules", "planning", "investigation-criteria-split.md");
        var ruleBody = string.Join("\n", File.ReadAllLines(rulePath).Skip(5)).Trim();
        var dispatchedPrompt = request.Prompt.Replace(Environment.NewLine, "\n", StringComparison.Ordinal);
        Assert.Contains(ruleBody, dispatchedPrompt);
    }

    [Fact]
    public async Task A_clear_investigation_stores_the_specification_and_the_run_goes_on()
    {
        await using var h = Investigating();
        h.Runner.Script(ClearInvestigation, Ok);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var executions = await h.Store.ListExecutionsAsync(run.Id);
        Assert.Equal(["load-rules", "prepare-workspace", "investigate", "implement", "commit"], executions.Select(e => e.Stage));
        var investigate = executions[2];
        Assert.Equal(ExecutionState.Succeeded, investigate.State);

        var specification = await h.Store.GetSpecificationAsync(run.Id);
        Assert.NotNull(specification);
        Assert.Equal(SpecificationOutcome.Clear, specification.Outcome);
        Assert.Equal(investigate.Id, specification.ExecutionId);
        Assert.Equal("Logout works.", Assert.Single(specification.Criteria).Text);

        var stored = (await h.Store.GetRunAsync(run.Id))!;
        var request = h.Runner.Requests[0];
        Assert.Equal("investigate", request.Role);
        Assert.Equal(ToolProfile.WorktreeRead, request.Tools);
        Assert.Equal(stored.WorktreePath, request.WorkingDirectory);
        Assert.Contains("the PBI body", request.Prompt);
        Assert.Contains("one coherent owned behavior, scoped acceptance criteria and an observable proof strategy", request.Prompt);
        Assert.Contains("different failure modes or test harness needs", request.Prompt);
        Assert.Contains("new primary path and ambiguous legacy compatibility", request.Prompt);
        Assert.Contains("Apply the following general check-selection guidance to the remaining criteria", request.Prompt);
        Assert.Contains("suitable automated verification run by the verify commands", request.Prompt);
        Assert.Contains("behavior observable at a software, API or integration boundary", request.Prompt);
        Assert.Contains("focused unit behavior and actual request delivery, dispatch, selection, and persistence or reload", request.Prompt);
        Assert.Contains("whether a prompt contains prescribed wording is review, while whether the dispatched request actually delivers that wording is test", request.Prompt);
        Assert.Contains("internal arrangement, prescribed literal wording, and documentation", request.Prompt);
        Assert.Contains("Explicit PBI test levels, required test execution, and safety or regulatory obligations remain \"test\" obligations", request.Prompt);
        Assert.Contains("If obligations conflict or required proof cannot be obtained, report a blocking gap", request.Prompt);
        Assert.Contains("dispatch for dispatch behavior, durable storage for persistence behavior", request.Prompt);
        Assert.Contains("persisted lookup through dispatch when the obligation spans both", request.Prompt);
        Assert.Contains("Existing suitable verification can satisfy a criterion without a new test", request.Prompt);
        Assert.Contains("Never downgrade explicit PBI test levels or safety and regulatory obligations", request.Prompt);
        Assert.Contains("When evidence or a required execution is unavailable, label it unknown", request.Prompt);
        Assert.Contains("necessary wiring and tests together", request.Prompt);
        Assert.Contains("unbuildable or unsafe intermediate state", request.Prompt);
        Assert.Contains("as a ceiling, not a target", request.Prompt);
        Assert.Contains("Return at most 6 acceptance criteria total, counting every test, review, and manual criterion together", request.Prompt);
        Assert.Contains("separate from the task ceiling above", request.Prompt);
        Assert.Contains("Use at most 8 tasks", request.Prompt);
        Assert.Contains("Do not infer behavioral non-progress from matching prose or a model's label alone", request.Prompt);
        Assert.Contains("identical review text can conceal a partial repair", request.Prompt);
        Assert.Contains("When the PBI states no acceptance criteria, derive them from its description.", request.Prompt);
        Assert.Contains("For a preservation obligation that says nothing else changes, include it in the accounting above and, when represented as a criterion, default to check: review and use existing tests as evidence, unless the PBI names a behavior that must be proven by a test; testability alone does not override this default. Apply the following general check-selection guidance to the remaining criteria.", request.Prompt);
        Assert.Contains("Explicit PBI test levels, required test execution, and safety or regulatory obligations remain \"test\" obligations", request.Prompt);
        var investigationGuidance = request.Prompt[..request.Prompt.IndexOf("<pbi>", StringComparison.Ordinal)];
        Assert.DoesNotContain("checked by \"test\" where a test can prove it", investigationGuidance);
        Assert.DoesNotContain("preservation as test merely because it is testable", investigationGuidance);
        Assert.Contains("If a defensible reading preserves the requirement, record the assumption as a note", request.Prompt);
        Assert.Contains("If satisfying a material requirement needs a decision the evidence cannot settle, report a blocking gap with a specific clarification question, alternatives and their trade-offs", request.Prompt);
        Assert.Contains("Do not silently weaken or replace the requirement or invent certainty", request.Prompt);
        Assert.Contains("implementable code obligations and deployment-only operational observations explicit as separate criteria with separate proof strategies", request.Prompt);
        Assert.Contains("manual criterion to say what to measure later", request.Prompt);
        Assert.Contains("passing repository checks does not prove that the later outcome occurred", request.Prompt);
        Assert.Contains("Do not claim a measurement result before it exists", request.Prompt);
        Assert.Contains("A deployment-only follow-up that is not a prerequisite for implementation does not by itself require a blocking gap", request.Prompt);
        Assert.Contains("keep blocking clarification for unresolved decisions or prerequisites that prevent implementation", request.Prompt);
        Assert.Contains("work this run must deliver outside this repository, even when local implementation can start", request.Prompt);
        Assert.Contains("a gateway route this run must deliver in another repository", request.Prompt);
        Assert.Contains("A deployment-only follow-up observation that is not an implementation prerequisite is not itself required delivery work", request.Prompt);
        Assert.Equal("implement", h.Runner.Requests[1].Role);
        Assert.Contains("<specification>", h.Runner.Requests[1].Prompt);
        Assert.Equal(h.Workspaces.CommitSha, stored.CommitSha);

        Assert.Equal(
            [
                ("system", "investigate"),
                ("system", "criterion AC1 [review]: Logout works."),
                ("system", "investigation: clear (1 criterion, 0 notes)"),
            ],
            (await OutputOf(h.Store, investigate)).Where(o => o.Kind == "system"));
    }

    [Theory]
    [InlineData(null, 7, "Return at most 6 acceptance criteria")]
    [InlineData(3, 4, "Return at most 3 acceptance criteria")]
    [InlineData(0, 2, "Return at most 1 acceptance criteria")]
    public async Task Criterion_overflow_clarifies_preserving_result_and_advertises_repository_limit(int? configuredLimit, int count, string promptText)
    {
        await using var h = new Harness(verify: [new VerifyCommand { Name = "test", Command = "dotnet", Args = ["test"] }], maxAcceptanceCriteria: configuredLimit);
        h.Runner.AnswersInvestigation = false;
        var criteria = System.Text.Json.JsonSerializer.Serialize(Enumerable.Range(1, count).Select(i => new
        {
            id = $"AC{i}", text = $"Criterion {i}", check = i % 3 == 0 ? "manual" : i % 2 == 0 ? "review" : "test"
        }));
        h.Runner.Script(new AgentResult(true, null, 5, 3, $"{{\"criteria\":{criteria},\"gaps\":[]}}"));
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.NeedsClarification);
        var investigationRequest = Assert.Single(h.Runner.Requests, r => r.Role == "investigate");
        Assert.Contains(promptText, investigationRequest.Prompt);
        Assert.Contains("Use at most 8 tasks", investigationRequest.Prompt);
        Assert.Contains("separate from the task ceiling above", investigationRequest.Prompt);
        Assert.Contains("counting every test, review, and manual criterion together", investigationRequest.Prompt);
        var spec = (await h.Store.GetSpecificationAsync(run.Id))!;
        Assert.Equal(count, spec.Criteria.Count);
        Assert.Equal(1, spec.Gaps.Count(g => g.Problem.Contains("Count-based starting point")));
        Assert.Equal(Enumerable.Range(1, count).Select(i => $"AC{i}"), spec.Criteria.Select(c => c.Id));
        var countGap = Assert.Single(spec.Gaps, g => g.Problem.Contains("Count-based starting point"));
        Assert.Null(countGap.Criterion);
        Assert.Equal(GapSeverity.Blocking, countGap.Severity);
        Assert.Equal(SpecificationOutcome.NeedsClarification, spec.Outcome);
        Assert.Single(await Investigations(h.Store, run.Id));
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage is "implement" or "replan");
        Assert.Single(h.Runner.Calls);
        Assert.DoesNotContain(await h.Store.ListRunsAsync(), r => r.Id != run.Id);
    }

    [Theory]
    [InlineData(null, "Return at most 6 acceptance criteria")]
    [InlineData(3, "Return at most 3 acceptance criteria")]
    [InlineData(0, "Return at most 1 acceptance criteria")]
    public async Task A_result_at_the_effective_criterion_limit_proceeds(int? configuredLimit, string promptText)
    {
        var effectiveLimit = configuredLimit is null ? 6 : Math.Max(1, configuredLimit.Value);
        await using var h = new Harness(verify: [new VerifyCommand { Name = "test", Command = "dotnet", Args = ["test"] }], maxAcceptanceCriteria: configuredLimit);
        h.Runner.AnswersInvestigation = false;
        var criteria = System.Text.Json.JsonSerializer.Serialize(Enumerable.Range(1, effectiveLimit).Select(i => new
        {
            id = $"AC{i}", text = $"Criterion {i}", check = i % 3 == 0 ? "manual" : i % 2 == 0 ? "review" : "test"
        }));
        h.Runner.Script(new AgentResult(true, null, 5, 3, $"{{\"criteria\":{criteria},\"gaps\":[]}}"), Ok);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var investigationRequest = Assert.Single(h.Runner.Requests, r => r.Role == "investigate");
        Assert.Contains(promptText, investigationRequest.Prompt);
        Assert.Contains("Use at most 8 tasks", investigationRequest.Prompt);
        Assert.Contains("counting every test, review, and manual criterion together", investigationRequest.Prompt);
        Assert.Contains("separate from the task ceiling above", investigationRequest.Prompt);
        Assert.Equal(effectiveLimit, (await h.Store.GetSpecificationAsync(run.Id))!.Criteria.Count);
        Assert.Empty((await h.Store.GetSpecificationAsync(run.Id))!.Gaps);
        Assert.Single(await Investigations(h.Store, run.Id));
        Assert.Single(await Implements(h.Store, run.Id));
    }

    [Fact]
    public async Task A_blocking_gap_ends_the_run_as_needs_clarification()
    {
        await using var h = Investigating();
        h.Runner.Script(BlockingInvestigation, Ok);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.NeedsClarification);

        var stored = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Equal(RunState.NeedsClarification, stored.State);
        Assert.Equal("Needs clarification: 1 blocking gap.", stored.FailureReason);
        Assert.Null(stored.WorktreePath);
        Assert.Equal("cfactory/run-1", stored.Branch);
        Assert.Null(stored.CommitSha);

        var executions = await h.Store.ListExecutionsAsync(run.Id);
        Assert.Equal(["load-rules", "prepare-workspace", "investigate"], executions.Select(e => e.Stage));
        Assert.Equal(ExecutionState.Succeeded, executions[2].State);
        Assert.Null(executions[2].Error);
        Assert.Single(h.Runner.Calls);

        var specification = await h.Store.GetSpecificationAsync(run.Id);
        Assert.NotNull(specification);
        Assert.Equal(SpecificationOutcome.NeedsClarification, specification.Outcome);
        Assert.Equal(executions[2].Id, specification.ExecutionId);

        Assert.Equal([(h.RepoPath, Path.Combine(h.WorktreeRoot, $"run-{run.Id}"), (string?)"cfactory/run-1")], h.Workspaces.Removed);
        Assert.Single(h.Workspaces.Calls, c => c == "remove");
        Assert.DoesNotContain("commit", h.Workspaces.Calls);

        var lines = (await OutputOf(h.Store, executions[2])).Where(o => o.Kind == "system").ToList();
        Assert.Equal(
            [
                ("system", "investigate"),
                ("system", "criterion AC1 [review]: Logout works."),
                ("system", "gap [blocking] AC1: Which button?"),
                ("system", "investigation: needs clarification (1 blocking gap)"),
            ],
            lines);
        Assert.Equal(RunState.NeedsClarification, h.Notifier.StatesOf(run.Id)[^1]);
        Assert.Null(h.Notifier.Runs.Last(r => r.Id == run.Id).WorktreePath);
    }

    [Fact]
    public async Task Unsupported_non_progress_claim_is_preserved_with_a_blocking_decision()
    {
        await using var h = Investigating();
        const string claim = "Confirm behavioral non-progress only when obligations are actually unchanged.";
        const string question = "Identical review text may conceal a partial repair. Is authoritative evidence of unchanged obligations available, or is an indeterminate outcome acceptable? Authoritative evidence supports confirmation but requires a reliable source; indeterminate avoids false confirmation but cannot always decide.";
        h.Runner.Script(new AgentResult(true, null, 5, 3,
            """{"summary":"S","criteria":[{"id":"AC1","text":"Confirm behavioral non-progress only when obligations are actually unchanged.","check":"review"}],"gaps":[{"severity":"blocking","criterion":"AC1","problem":"Identical review text may conceal a partial repair. Is authoritative evidence of unchanged obligations available, or is an indeterminate outcome acceptable? Authoritative evidence supports confirmation but requires a reliable source; indeterminate avoids false confirmation but cannot always decide."}]}"""));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.NeedsClarification);

        var specification = (await h.Store.GetSpecificationAsync(run.Id))!;
        Assert.Equal(SpecificationOutcome.NeedsClarification, specification.Outcome);
        var criterion = Assert.Single(specification.Criteria);
        Assert.Equal("AC1", criterion.Id);
        Assert.Equal(claim, criterion.Text);
        var gap = Assert.Single(specification.Gaps);
        Assert.Equal(GapSeverity.Blocking, gap.Severity);
        Assert.Equal(criterion.Id, gap.Criterion);
        Assert.Equal(question, gap.Problem);
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "implement");
        Assert.DoesNotContain(h.Runner.Requests, r => r.Role == "implement");
    }

    [Fact]
    public async Task Two_blocking_gaps_are_counted_in_the_reason()
    {
        await using var h = Investigating();
        h.Runner.Script(new AgentResult(true, null, 5, 3,
            """{"criteria":[],"gaps":[{"severity":"blocking","criterion":null,"problem":"Outside this repository."}]}"""));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.NeedsClarification);

        Assert.Equal("Needs clarification: 2 blocking gaps.", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
        var investigate = Assert.Single(await Investigations(h.Store, run.Id));
        var lines = await OutputOf(h.Store, investigate);
        Assert.Contains(("system", "gap [blocking]: Outside this repository."), lines);
        Assert.Contains(("system", "investigation: needs clarification (2 blocking gaps)"), lines);
    }

    [Fact]
    public async Task A_failed_worktree_removal_keeps_the_state_and_writes_a_line()
    {
        await using var h = Investigating();
        h.Runner.Script(BlockingInvestigation);
        h.Workspaces.Throws["remove"] = new WorkspaceException("locked");

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.NeedsClarification);

        var stored = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Equal("Needs clarification: 1 blocking gap.", stored.FailureReason);
        Assert.Equal(Path.Combine(h.WorktreeRoot, $"run-{run.Id}"), stored.WorktreePath);
        var investigate = Assert.Single(await Investigations(h.Store, run.Id));
        Assert.Equal(ExecutionState.Succeeded, investigate.State);
        Assert.Equal(("system", $"Worktree could not be removed: locked. Remove it later with: cfactory clean {run.Id}"),
            (await OutputOf(h.Store, investigate))[^1]);
    }

    [Fact]
    public async Task Notes_and_manual_criteria_never_stop_a_run()
    {
        await using var h = Investigating();
        h.Runner.Script(new AgentResult(true, null, 5, 3,
            """{"summary":"S","criteria":[{"id":"AC1","text":"The button looks right.","check":"manual"}]""" +
            ""","gaps":[{"severity":"note","criterion":null,"problem":"Colour not given.","assumption":"Grey."}]}"""), Ok);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var specification = await h.Store.GetSpecificationAsync(run.Id);
        Assert.NotNull(specification);
        Assert.Equal(SpecificationOutcome.Clear, specification.Outcome);
        var investigate = Assert.Single(await Investigations(h.Store, run.Id));
        var lines = await OutputOf(h.Store, investigate);
        Assert.Contains(("system", "criterion AC1 [manual]: The button looks right."), lines);
        Assert.Contains(("system", "gap [note]: Colour not given."), lines);
        Assert.Equal(("system", "investigation: clear (1 criterion, 1 note)"), lines[^1]);
        Assert.Empty(h.Workspaces.Removed);
        Assert.Single(await Implements(h.Store, run.Id));
    }

    [Fact]
    public async Task The_clear_line_counts_criteria_and_notes_in_the_plural()
    {
        await using var h = Investigating();
        h.Runner.Script(new AgentResult(true, null, 5, 3,
            """{"summary":"S","criteria":[{"id":"AC1","text":"One.","check":"review"},{"id":"AC2","text":"Two.","check":"review"}]""" +
            ""","gaps":[{"severity":"note","criterion":null,"problem":"A.","assumption":"a"},""" +
            """{"severity":"note","criterion":null,"problem":"B.","assumption":"b"}]}"""), Ok);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var investigate = Assert.Single(await Investigations(h.Store, run.Id));
        Assert.Equal(("system", "investigation: clear (2 criteria, 2 notes)"), (await OutputOf(h.Store, investigate))[^1]);
    }

    [Fact]
    public async Task An_unreadable_result_is_investigated_once_more()
    {
        await using var h = Investigating();
        h.Runner.Script(UnreadableInvestigation, ClearInvestigation, Ok);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var investigations = await Investigations(h.Store, run.Id);
        Assert.Equal([ExecutionState.Failed, ExecutionState.Succeeded], investigations.Select(e => e.State));
        Assert.Equal(["result unreadable", null], investigations.Select(e => e.Error));
        Assert.Equal([1, 2], investigations.Select(e => e.Attempt));
        Assert.Equal(("system", "investigation: result unreadable, running the investigation once more"),
            (await OutputOf(h.Store, investigations[0]))[^1]);
        Assert.Equal(h.Runner.Requests[0].Prompt, h.Runner.Requests[1].Prompt);

        Assert.Equal(investigations[1].Id, (await h.Store.GetSpecificationAsync(run.Id))!.ExecutionId);
        // The investigation's own re-run is not a rejected implement attempt.
        Assert.Empty(await h.Store.ListFeedbackAsync(run.Id));
        var implement = Assert.Single(await Implements(h.Store, run.Id));
        Assert.Equal(1, implement.Attempt);
        Assert.Equal(("system", "implement, attempt 1 of 3"), (await OutputOf(h.Store, implement))[0]);
    }

    [Fact]
    public async Task Uncovered_review_is_logged_and_corrected_plan_is_accepted_on_retry()
    {
        await using var h = Investigating();
        const string invalid = """
            {"criteria":[{"id":"AC1","text":"Record latency","check":"review"},
                         {"id":"AC2","text":"Review wiring","check":"review"}],
             "gaps":[],"tasks":[{"title":"Record latency","criteria":["AC1"]}]}
            """;
        const string corrected = """
            {"criteria":[{"id":"AC1","text":"Record latency","check":"review"},
                         {"id":"AC2","text":"Review wiring","check":"review"}],
             "gaps":[],"tasks":[{"title":"Record latency","criteria":["AC1","AC2"]}]}
            """;
        h.Runner.Script(new AgentResult(true, null, 5, 3, invalid), new AgentResult(true, null, 5, 3, corrected), Ok);
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        var investigations = await Investigations(h.Store, run.Id);
        Assert.Equal(2, investigations.Count);
        Assert.Equal(new[] { ExecutionState.Failed, ExecutionState.Succeeded }, investigations.Select(e => e.State));
        Assert.Contains(("system", "investigation: task plan not valid: criterion AC2 is not covered by any task"),
            await OutputOf(h.Store, investigations[0]));
        Assert.Equal(investigations[1].Id, (await h.Store.GetSpecificationAsync(run.Id))!.ExecutionId);
        Assert.Equal(h.Runner.Requests[0].Prompt, h.Runner.Requests[1].Prompt);
    }

    [Fact]
    public async Task Two_rejected_task_plans_log_their_reasons_and_fail_the_run()
    {
        await using var h = Investigating();
        const string uncovered =
            """{"summary":"S","criteria":[{"id":"AC1","text":"One.","check":"review"},{"id":"AC2","text":"Two.","check":"review"}]""" +
            ""","gaps":[],"areas":[],"tasks":[{"title":"T","description":"D","criteria":["AC1"],"areas":[]}]}""";
        h.Runner.Script(new AgentResult(true, null, 5, 3, uncovered), new AgentResult(true, null, 5, 3, uncovered), Ok);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.Equal("Step 'investigate' failed: investigation produced no result", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
        Assert.Equal(2, h.Runner.Calls.Count);
        var investigations = await Investigations(h.Store, run.Id);
        Assert.Equal(2, investigations.Count);
        var reason = ("system", "investigation: task plan not valid: criterion AC2 is not covered by any task");
        var first = await OutputOf(h.Store, investigations[0]);
        Assert.Contains(reason, first);
        Assert.Equal(("system", "investigation: result unreadable, running the investigation once more"), first[^1]);
        var second = await OutputOf(h.Store, investigations[1]);
        Assert.Contains(reason, second);
        Assert.DoesNotContain(("system", "investigation: result unreadable, running the investigation once more"), second);
    }

    private static AgentResult BlockedPlan(string blockedOn, string gaps = "") => new(true, null, 5, 3,
        """{"summary":"S","criteria":[{"id":"AC1","text":"One.","check":"review"}]""" +
        $$""","gaps":[{{gaps}}],"areas":[],"tasks":[{"title":"Use API","description":"D","criteria":["AC1"],"areas":[],"blockedOn":"{{blockedOn}}","blockedReason":"Not published yet"}]}""");

    private static readonly List<ExternalDependency> ServerApi =
        [new ExternalDependency { Name = "serverAPI", Description = "The serverAPI NuGet package" }];

    [Fact]
    public async Task A_task_blocked_on_a_declared_dependency_is_stored_as_a_Blocked_task()
    {
        await using var h = new Harness(dependencies: ServerApi);
        h.Runner.AnswersInvestigation = false;
        // A blocking gap ends the run after the plan is stored, so the task loop does not touch the task.
        h.Runner.Script(BlockedPlan("SERVERAPI",
            """{"severity":"blocking","criterion":"AC1","problem":"Which button?"}"""));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.NeedsClarification);

        var task = Assert.Single(await h.Store.ListTasksAsync(run.Id));
        Assert.Equal(TaskState.Blocked, task.State);
        Assert.Equal("serverAPI", task.BlockedOn);
        Assert.Equal("Not published yet", task.BlockedReason);
        Assert.Contains("put the wait on the dependent task using blockedOn, not a blocking gap solely because the prerequisite has not arrived", h.Runner.Requests[0].Prompt);
        Assert.Contains("This applies even when every task waits; a separate unresolved material decision still needs clarification", h.Runner.Requests[0].Prompt);
        Assert.Contains("serverAPI", h.Runner.Requests[0].Prompt);
        Assert.Contains("The serverAPI NuGet package", h.Runner.Requests[0].Prompt);
    }

    [Fact]
    public async Task A_task_blocked_on_an_unknown_dependency_logs_the_rejection()
    {
        await using var h = new Harness(dependencies: ServerApi);
        h.Runner.AnswersInvestigation = false;
        var plan = BlockedPlan("nuget");
        h.Runner.Script(plan, plan, Ok);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        var investigations = await Investigations(h.Store, run.Id);
        Assert.Contains(("system", "investigation: task plan not valid: task 1 'Use API' is blocked on unknown external dependency nuget"),
            await OutputOf(h.Store, investigations[0]));
    }

    [Fact]
    public async Task Two_unreadable_results_fail_the_run()
    {
        await using var h = Investigating();
        h.Runner.Script(UnreadableInvestigation, UnreadableInvestigation, Ok);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.Equal("Step 'investigate' failed: investigation produced no result", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
        Assert.Null(await h.Store.GetSpecificationAsync(run.Id));
        Assert.Empty(await Implements(h.Store, run.Id));
        Assert.Equal(2, h.Runner.Calls.Count);
        var investigations = await Investigations(h.Store, run.Id);
        Assert.Equal([ExecutionState.Failed, ExecutionState.Failed], investigations.Select(e => e.State));
        // Only the first unreadable result promises another investigation.
        Assert.DoesNotContain(("system", "investigation: result unreadable, running the investigation once more"),
            await OutputOf(h.Store, investigations[1]));
        Assert.Empty(h.Workspaces.Removed);
        await AssertNoExecutionRunningAsync(h.Store, run.Id);
    }

    [Fact]
    public async Task An_investigator_error_fails_the_run_without_a_retry()
    {
        await using var h = Investigating();
        h.Runner.Script(new AgentResult(false, "usage limit", 2, 1), ClearInvestigation, Ok);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.Equal("Step 'investigate' failed: usage limit", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
        var investigate = Assert.Single(await Investigations(h.Store, run.Id));
        Assert.Equal(ExecutionState.Failed, investigate.State);
        Assert.Equal("usage limit", investigate.Error);
        Assert.Single(h.Runner.Calls);
        Assert.Null(await h.Store.GetSpecificationAsync(run.Id));
        Assert.Empty(await Implements(h.Store, run.Id));
    }

    [Fact]
    public async Task A_stop_during_investigation_stops_the_run()
    {
        await using var h = Investigating();
        h.Runner.Handler = async (_, _, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return ClearInvestigation;
        };

        var run = await h.SubmitRepoRunAsync();
        var call = await h.Runner.WaitForCallAsync(0);
        Assert.True(await h.Scheduler.StopAsync(run.Id));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Stopped);

        Assert.True(call.SawCancellation);
        Assert.Null((await h.Store.GetRunAsync(run.Id))!.FailureReason);
        Assert.Equal(ExecutionState.Stopped, Assert.Single(await Investigations(h.Store, run.Id)).State);
        Assert.Null(await h.Store.GetSpecificationAsync(run.Id));
        Assert.Empty(await Implements(h.Store, run.Id));
    }

    [Fact]
    public async Task A_stop_that_lands_with_a_needs_clarification_result_wins()
    {
        await using var h = Investigating();
        h.Runner.Script(BlockingInvestigation);
        h.Workspaces.Delays["remove"] = Timeout.InfiniteTimeSpan;

        var run = await h.SubmitRepoRunAsync();
        await h.Workspaces.WaitForCallAsync("remove");
        Assert.True(await h.Scheduler.StopAsync(run.Id));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Stopped);

        var stored = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Equal(RunState.Stopped, stored.State);
        Assert.Null(stored.FailureReason);
        Assert.DoesNotContain(RunState.NeedsClarification, h.Notifier.StatesOf(run.Id));
        Assert.Equal(ExecutionState.Stopped, Assert.Single(await Investigations(h.Store, run.Id)).State);
    }

    [Fact]
    public async Task Investigation_off_for_the_repository_means_no_investigate_step()
    {
        await using var h = Investigating(investigate: false);
        h.Runner.Script(Ok);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        Assert.Equal(["load-rules", "prepare-workspace", "implement", "commit"],
            (await h.Store.ListExecutionsAsync(run.Id)).Select(e => e.Stage));
        Assert.Null(await h.Store.GetSpecificationAsync(run.Id));
        var request = Assert.Single(h.Runner.Requests);
        Assert.Equal("implement", request.Role);
        var stored = (await h.Store.GetRunAsync(run.Id))!;
        var task = Assert.Single(await h.Store.ListTasksAsync(run.Id)) with { State = TaskState.Running };
        var context = new RunContext(stored, stored.WorktreePath!)
        {
            Scope = new TaskScope(task, 1, 1, [task], null, EvidenceOnly: true)
        };
        Assert.Equal(new ImplementStep([]).BuildPrompt(context, []), request.Prompt);
    }

    [Fact]
    public async Task A_run_without_a_repository_is_not_investigated()
    {
        await using var h = Investigating();
        h.Runner.Script(Ok);

        var run = await h.Scheduler.SubmitAsync("text", "t", "body");
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        Assert.Equal("summarise", Assert.Single(await h.Store.ListExecutionsAsync(run.Id)).Stage);
        Assert.Equal("summarise", Assert.Single(h.Runner.Requests).Role);
        Assert.Null(await h.Store.GetSpecificationAsync(run.Id));
    }

    [Fact]
    public async Task The_investigate_execution_records_its_model_and_tokens()
    {
        await using var h = Investigating();
        h.Config.Models["investigate"] = "opus";
        h.Runner.Script(ClearInvestigation, Ok);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var investigate = Assert.Single(await Investigations(h.Store, run.Id));
        Assert.Equal("investigate", investigate.Role);
        Assert.Equal("opus", investigate.Model);
        Assert.Equal(1, investigate.Attempt);
        Assert.Equal((5, 3), (investigate.InputTokens, investigate.OutputTokens));
        Assert.Equal("opus", h.Runner.Requests[0].Model);
    }

    [Fact]
    public async Task A_test_criterion_without_verify_commands_requires_clarification()
    {
        var testCriterion = new AgentResult(true, null, 5, 3,
            """{"summary":"S","criteria":[{"id":"AC1","text":"Logout works.","check":"test"}],"gaps":[]}""");

        await using (var h = Investigating())
        {
            h.Runner.Script(testCriterion, Ok);
            var run = await h.SubmitRepoRunAsync();
            await h.Notifier.WaitForRunStateAsync(run.Id, RunState.NeedsClarification);
            Assert.Equal(RunState.NeedsClarification, (await h.Store.GetRunAsync(run.Id))!.State);

            var specification = (await h.Store.GetSpecificationAsync(run.Id))!;
            Assert.Equal(CriterionCheck.Test, Assert.Single(specification.Criteria).Check);
            var gap = Assert.Single(specification.Gaps);
            Assert.Equal(GapSeverity.Blocking, gap.Severity);
            Assert.Equal("AC1", gap.Criterion);
            Assert.Contains("This repository has no verify commands", h.Runner.Requests[0].Prompt);
        }

        await using (var h = Investigating(verify: BuildAndTest))
        {
            h.Runner.Script(testCriterion, Ok);
            var run = await h.SubmitRepoRunAsync();
            await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
            Assert.Equal(RunState.Succeeded, (await h.Store.GetRunAsync(run.Id))!.State);

            Assert.Equal(CriterionCheck.Test, Assert.Single((await h.Store.GetSpecificationAsync(run.Id))!.Criteria).Check);
            Assert.Contains("<verify>", h.Runner.Requests[0].Prompt);
        }
    }

    private static readonly AgentResult TwoTaskInvestigation = new(true, null, 5, 3,
        """{"summary":"S","criteria":[{"id":"AC1","text":"Logout works.","check":"review"}]""" +
        ""","gaps":[{"severity":"note","criterion":null,"problem":"Colour not given.","assumption":"Grey."}]""" +
        ""","tasks":[{"title":"Add the logout button","description":"d","criteria":["AC1"],"areas":["src/ui"]},""" +
        """{"title":"Tidy the menu"}]}""");

    [Fact]
    public async Task The_tasks_of_the_result_are_stored_with_the_specification()
    {
        await using var h = Investigating();
        h.Runner.Script(TwoTaskInvestigation, Ok);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var tasks = await h.Store.ListTasksAsync(run.Id);
        Assert.Equal([1, 2], tasks.Select(t => t.Number));
        Assert.All(tasks, t => Assert.Equal(1, t.Plan));
        Assert.All(tasks, t => Assert.Contains(t.State, new[] { TaskState.Pending, TaskState.Running, TaskState.Done }));
        Assert.Equal(["Add the logout button", "Tidy the menu"], tasks.Select(t => t.Title));
        Assert.Equal("d", tasks[0].Description);
        Assert.Equal(["AC1"], tasks[0].Criteria);
        Assert.Equal(["src/ui"], tasks[0].Areas);
        Assert.Empty(tasks[1].Criteria);
        Assert.NotNull(await h.Store.GetSpecificationAsync(run.Id));
    }

    [Fact]
    public async Task Task_lines_follow_the_gap_lines()
    {
        await using var h = Investigating();
        h.Runner.Script(TwoTaskInvestigation, Ok);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var investigate = Assert.Single(await Investigations(h.Store, run.Id));
        Assert.Equal(
            [
                ("system", "investigate"),
                ("system", "criterion AC1 [review]: Logout works."),
                ("system", "gap [note]: Colour not given."),
                ("system", "task 1: Add the logout button (AC1)"),
                ("system", "task 2: Tidy the menu (no criteria)"),
                ("system", "investigation: clear (1 criterion, 1 note)"),
            ],
            (await OutputOf(h.Store, investigate)).Where(o => o.Kind == "system"));
    }

    [Fact]
    public async Task A_one_task_plan_writes_no_task_line()
    {
        await using var h = Investigating();
        h.Runner.Script(new AgentResult(true, null, 5, 3,
            """{"summary":"S","criteria":[{"id":"AC1","text":"Logout works.","check":"review"}],"gaps":[]""" +
            ""","tasks":[{"title":"Add the logout button","criteria":["AC1"]}]}"""), Ok);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        Assert.Equal("Add the logout button", Assert.Single(await h.Store.ListTasksAsync(run.Id)).Title);
        var investigate = Assert.Single(await Investigations(h.Store, run.Id));
        Assert.DoesNotContain(await OutputOf(h.Store, investigate), o => o.Text.StartsWith("task ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_run_that_needs_clarification_stores_its_tasks_too()
    {
        await using var h = Investigating();
        h.Runner.Script(BlockingInvestigation, Ok);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.NeedsClarification);

        // The result has no tasks: the factory makes the one task, with the run's title and every criterion.
        var task = Assert.Single(await h.Store.ListTasksAsync(run.Id));
        Assert.Equal((1, 1, "title", TaskState.Pending), (task.Number, task.Plan, task.Title, task.State));
        Assert.Equal(["AC1"], task.Criteria);
    }

    [Fact]
    public async Task An_over_limit_plan_runs_the_investigation_once_more()
    {
        await using var h = Investigating();
        var nine = string.Join(",", Enumerable.Range(1, 9).Select(i => $$"""{"title":"Task {{i}}","criteria":["AC1"]}"""));
        var overLimit = new AgentResult(true, null, 5, 3,
            """{"summary":"S","criteria":[{"id":"AC1","text":"Logout works.","check":"review"}],"gaps":[]""" +
            $$""","tasks":[{{nine}}]}""");
        h.Runner.Script(overLimit, TwoTaskInvestigation, Ok);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var investigations = await Investigations(h.Store, run.Id);
        Assert.Equal([ExecutionState.Failed, ExecutionState.Succeeded], investigations.Select(e => e.State));
        Assert.Equal(["Add the logout button", "Tidy the menu"], (await h.Store.ListTasksAsync(run.Id)).Select(t => t.Title));
        Assert.Equal([1, 2], (await Implements(h.Store, run.Id)).Select(e => e.Task));
    }

    private static async Task<Run> NeedingClarificationAsync(Harness h)
    {
        h.Runner.Script(BlockingInvestigation, Ok);
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.NeedsClarification);
        return run;
    }

    [Fact]
    public async Task Proceeding_queues_a_new_run_from_the_same_snapshot()
    {
        await using var h = Investigating();
        var original = await NeedingClarificationAsync(h);
        var before = (await h.Store.GetRunAsync(original.Id))!;

        var proceeded = await h.Scheduler.ProceedAsync(original.Id);

        Assert.NotNull(proceeded);
        Assert.NotEqual(original.Id, proceeded.Id);
        Assert.Equal(before.Source, proceeded.Source);
        Assert.Equal(before.Title, proceeded.Title);
        Assert.Equal(before.Repo, proceeded.Repo);
        Assert.Equal(before.RepoPath, proceeded.RepoPath);
        Assert.Equal(before.Snapshot.Text, proceeded.Snapshot.Text);
        Assert.Equal(before.Snapshot.Sha256, proceeded.Snapshot.Sha256);
        Assert.Equal(original.Id, proceeded.ProceedsFrom);
        Assert.Equal(RunState.Queued, proceeded.State);
        Assert.Equal(before, await h.Store.GetRunAsync(original.Id));
    }

    [Fact]
    public async Task Proceed_copies_task_evidence_into_plan_one()
    {
        await using var h = Investigating();
        var original = await NeedingClarificationAsync(h);
        var evidence = new TaskEvidence("AC1", "condition", "result");
        await h.Store.AddTasksAsync(original.Id, 2,
            [new TaskDraft("Evidence task", "description", ["AC1"], [], Evidence: evidence)]);

        var proceeded = (await h.Scheduler.ProceedAsync(original.Id))!;

        var tasks = await h.Store.ListTasksAsync(proceeded.Id);
        Assert.All(tasks, t => Assert.Equal(1, t.Plan));
        Assert.Equal(evidence, Assert.Single(tasks, t => t.Title == "Evidence task").Evidence);
        Assert.Null(Assert.Single(tasks, t => t.Title != "Evidence task").Evidence);
    }

    [Fact]
    public async Task The_new_run_gets_the_specification_with_its_blocking_gaps_accepted()
    {
        await using var h = Investigating();
        h.Runner.Script(new AgentResult(true, null, 5, 3,
            """{"summary":"S","criteria":[{"id":"AC1","text":"Logout works.","check":"review"}]""" +
            ""","gaps":[{"severity":"blocking","criterion":"AC1","problem":"Which button?"},""" +
            """{"severity":"note","criterion":null,"problem":"Colour not given.","assumption":"Grey."}]}"""), Ok);
        var original = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(original.Id, RunState.NeedsClarification);
        var stored = (await h.Store.GetSpecificationAsync(original.Id))!;

        var proceeded = (await h.Scheduler.ProceedAsync(original.Id))!;

        var copy = (await h.Store.GetSpecificationAsync(proceeded.Id))!;
        Assert.Equal(SpecificationOutcome.Proceeded, copy.Outcome);
        Assert.Equal(stored.ExecutionId, copy.ExecutionId);
        Assert.Equal(stored.Summary, copy.Summary);
        Assert.Equal(stored.Criteria, copy.Criteria);
        Assert.Equal([(GapSeverity.Blocking, true), (GapSeverity.Note, false)], copy.Gaps.Select(g => (g.Severity, g.Accepted)));
        Assert.Equal(stored.Gaps.Select(g => g.Problem), copy.Gaps.Select(g => g.Problem));
        Assert.Equal(SpecificationOutcome.NeedsClarification, (await h.Store.GetSpecificationAsync(original.Id))!.Outcome);
        Assert.All((await h.Store.GetSpecificationAsync(original.Id))!.Gaps, g => Assert.False(g.Accepted));
    }

    [Fact]
    public async Task A_proceed_run_is_not_investigated_and_implements_with_the_specification()
    {
        await using var h = Investigating();
        var original = await NeedingClarificationAsync(h);

        var proceeded = (await h.Scheduler.ProceedAsync(original.Id))!;
        await h.Notifier.WaitForRunStateAsync(proceeded.Id, RunState.Succeeded);

        Assert.Equal(["load-rules", "prepare-workspace", "implement", "commit"],
            (await h.Store.ListExecutionsAsync(proceeded.Id)).Select(e => e.Stage));
        var implement = h.Runner.Requests.Last(r => r.Role == "implement");
        Assert.Contains("<specification>", implement.Prompt);
        Assert.Contains("The developer authorized starting this run despite the gaps marked accepted", implement.Prompt);
        Assert.Contains("\"accepted\": true", implement.Prompt);
        Assert.Single(h.Runner.Requests, r => r.Role == "investigate");
    }

    [Fact]
    public async Task A_run_can_be_proceeded_from_more_than_once()
    {
        await using var h = Investigating();
        var original = await NeedingClarificationAsync(h);

        var first = (await h.Scheduler.ProceedAsync(original.Id))!;
        var second = (await h.Scheduler.ProceedAsync(original.Id))!;

        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal([original.Id, original.Id], [first.ProceedsFrom, second.ProceedsFrom]);
        Assert.NotNull(await h.Store.GetSpecificationAsync(first.Id));
        Assert.NotNull(await h.Store.GetSpecificationAsync(second.Id));
    }

    [Theory]
    [InlineData(RunState.Queued)]
    [InlineData(RunState.Running)]
    [InlineData(RunState.Succeeded)]
    [InlineData(RunState.Failed)]
    [InlineData(RunState.Stopped)]
    public async Task Only_a_needs_clarification_run_can_be_proceeded(RunState state)
    {
        await using var h = new Harness(startLoop: false);
        var run = await h.Store.AddRunAsync("text", "t", PbiSnapshot.Create("body"), "r", h.RepoPath);
        if (state != RunState.Queued) await h.Store.SetRunStateAsync(run.Id, RunState.Running);
        if (state is not (RunState.Queued or RunState.Running)) await h.Store.SetRunStateAsync(run.Id, state);

        var ex = await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.ProceedAsync(run.Id));

        Assert.Equal($"Run #{run.Id} is {state}. Only a run that needs clarification can be proceeded.", ex.Message);
        Assert.Single(await h.Store.ListRunsAsync());
    }

    [Fact]
    public async Task A_run_whose_repository_is_gone_is_refused()
    {
        await using var h = Investigating();
        var original = await NeedingClarificationAsync(h);
        h.Config.Repos.Clear();

        var ex = await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.ProceedAsync(original.Id));

        Assert.Equal("Repository 'r' is no longer configured.", ex.Message);
        Assert.Single(await h.Store.ListRunsAsync());
    }

    [Fact]
    public async Task A_run_without_a_specification_is_refused()
    {
        await using var h = new Harness(startLoop: false);
        var run = await h.Store.AddRunAsync("text", "t", PbiSnapshot.Create("body"), "r", h.RepoPath);
        await h.Store.SetRunStateAsync(run.Id, RunState.Running);
        await h.Store.SetRunStateAsync(run.Id, RunState.NeedsClarification);

        var ex = await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.ProceedAsync(run.Id));

        Assert.Equal($"Run #{run.Id} has no specification.", ex.Message);
    }

    [Fact]
    public async Task A_proceed_run_without_its_specification_fails_before_any_step()
    {
        await using var h = Investigating();
        h.Runner.Script(Ok);
        // As left behind by a proceed whose second write never happened: Queued, ProceedsFrom set, no specification.
        var run = await h.Store.AddRunAsync("pbi:42", "title", PbiSnapshot.Create("the PBI body"), "r", h.RepoPath, proceedsFrom: 4);

        await h.Scheduler.SubmitAsync("text", "wake", "body"); // wakes the loop; the stray run is started first
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.Equal("Run proceeds from run #4 but has no specification. Run cfactory proceed 4 again.",
            (await h.Store.GetRunAsync(run.Id))!.FailureReason);
        Assert.Empty(await h.Store.ListExecutionsAsync(run.Id));
        Assert.Null((await h.Store.GetRunAsync(run.Id))!.WorktreePath);
        Assert.DoesNotContain(h.Runner.Requests, r => r.Role is "investigate" or "implement");
        Assert.Empty(h.Workspaces.Calls);
    }

    [Fact]
    public async Task A_proceed_whose_specification_cannot_be_written_leaves_the_new_run_stopped()
    {
        FlakyRunStore flaky = null!;
        await using var h = new Harness(startLoop: false, wrapStore: inner => flaky = new FlakyRunStore(inner));
        var original = await h.Store.AddRunAsync("pbi:42", "title", PbiSnapshot.Create("the PBI body"), "r", h.RepoPath);
        await h.Store.SetRunStateAsync(original.Id, RunState.Running);
        await h.Store.SetRunStateAsync(original.Id, RunState.NeedsClarification);
        await h.Store.AddSpecificationAsync(original.Id, new Specification(1, SpecificationOutcome.NeedsClarification, "S",
            [new Criterion("AC1", "Logout works.", null, CriterionCheck.Review, null)],
            [new Gap(GapSeverity.Blocking, "AC1", "Which button?", null)], []));
        flaky.FailAddSpecification = true;

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => h.Scheduler.ProceedAsync(original.Id));
        Assert.Equal("cannot add specification", ex.Message);

        var stray = Assert.Single(await h.Store.ListRunsAsync(), r => r.Id != original.Id);
        Assert.Equal(RunState.Stopped, stray.State);
        Assert.Equal(original.Id, stray.ProceedsFrom);

        // Once the loop runs, the stopped run is never started.
        h.Runner.Script(Ok);
        h.AttachLoop(h.Scheduler.RunLoopAsync(h.LoopToken));
        var wake = await h.Scheduler.SubmitAsync("text", "wake", "body");
        await h.Notifier.WaitForRunStateAsync(wake.Id, RunState.Succeeded);
        Assert.Equal(RunState.Stopped, (await h.Store.GetRunAsync(stray.Id))!.State);
        Assert.Empty(await h.Store.ListExecutionsAsync(stray.Id));
        Assert.DoesNotContain(RunState.Running, h.Notifier.StatesOf(stray.Id));
    }

    [Fact]
    public async Task A_proceed_whose_stop_also_fails_rethrows_the_specification_error()
    {
        FlakyRunStore flaky = null!;
        await using var h = new Harness(startLoop: false, wrapStore: inner => flaky = new FlakyRunStore(inner));
        var original = await h.Store.AddRunAsync("pbi:42", "title", PbiSnapshot.Create("the PBI body"), "r", h.RepoPath);
        await h.Store.SetRunStateAsync(original.Id, RunState.Running);
        await h.Store.SetRunStateAsync(original.Id, RunState.NeedsClarification);
        await h.Store.AddSpecificationAsync(original.Id, new Specification(1, SpecificationOutcome.NeedsClarification, "S",
            [new Criterion("AC1", "Logout works.", null, CriterionCheck.Review, null)], [], []));
        flaky.FailAddSpecification = true;
        flaky.FailSetStateTo = RunState.Stopped;

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => h.Scheduler.ProceedAsync(original.Id));

        Assert.Equal("cannot add specification", ex.Message);
    }

    [Fact]
    public async Task An_unknown_run_gives_null()
    {
        await using var h = new Harness(startLoop: false);
        Assert.Null(await h.Scheduler.ProceedAsync(999));
    }
}
