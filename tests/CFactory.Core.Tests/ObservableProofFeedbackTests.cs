using System.Text.Json;
using CFactory.Core;

namespace CFactory.Core.Tests;

/// <summary>Offline counterexamples for the observable-proof guidance. These examples test evidence targets, not reviewer quality.</summary>
public sealed class ObservableProofFeedbackTests
{
    private static void Invoke(Action callback, Action operation)
    {
        callback();
        operation();
    }

    [Fact]
    public void Expected_exception_can_be_thrown_before_the_required_operation()
    {
        var reachedOperation = false;
        Assert.Throws<InvalidOperationException>(() => Invoke(
            () => throw new InvalidOperationException("early callback failure"),
            () => reachedOperation = true));
        Assert.False(reachedOperation);
    }

    [Fact]
    public void Positive_exception_control_observes_the_later_operation_failure()
    {
        var callbackCompleted = false;
        var operationObserved = false;
        var expected = new InvalidOperationException("operation failed");
        var exception = Assert.Throws<InvalidOperationException>(() => Invoke(
            () => { callbackCompleted = true; },
            () =>
            {
                operationObserved = callbackCompleted;
                throw expected;
            }));
        Assert.True(operationObserved);
        Assert.Same(expected, exception);
        Assert.Equal("operation failed", exception.Message);
    }

    [Fact]
    public void Matching_a_helper_value_does_not_observe_the_production_boundary()
    {
        var deliveries = new List<(string Operation, string Payload)>();
        Assert.Equal("expected", BuildPayload());
        Assert.Empty(deliveries);
    }

    [Fact]
    public void Positive_boundary_control_records_the_delivered_operation_and_value()
    {
        var deliveries = new List<(string Operation, string Payload)>();
        Publish((operation, payload) => deliveries.Add((operation, payload)));
        Assert.Equal(("publish", "expected"), Assert.Single(deliveries));
    }

    private static string BuildPayload() => "expected";
    private static void Publish(Action<string, string> sink) => sink("publish", BuildPayload());

    private const string CriterionId = "AC1";
    private const string Command = "fixture-tests";
    private const string FileName = "tests/BoundaryTests.cs";
    private static readonly SelectedTestActual Passed = new("Demo.BoundaryTests.RequiredBehavior",
        "Demo.BoundaryTests.RequiredBehavior", SelectedTestOutcome.Passed);
    private static readonly TaskTestVerificationEvidence Evidence = new(Command, "configured test command", [], [Passed]);
    private static readonly AgentResult Approve = Reply(new { summary = "Scripted approval", findings = Array.Empty<object>() });

    // Both variants keep the criterion, method identity and passing command fixed. The diff is
    // synthetic review input; a scripted reply tests delivery and routing, not reviewer judgment.
    private sealed record Example(string Criterion, string Production, string Weak, string Control,
        string Problem, string Fix, string Trigger);

    private static readonly Example Callback = new(
        "After the callback completes, propagate the failure from the later operation.",
        """
        static void Invoke(Action callback, Action operation)
        {
            callback();
            operation();
        }
        """,
        """
        Assert.Throws<InvalidOperationException>(() => Invoke(
            () => throw new InvalidOperationException("early callback failure"),
            () => throw new InvalidOperationException("later operation failure")));
        """,
        """
        var callbackCompleted = false;
        var operationObserved = false;
        var expected = new InvalidOperationException("later operation failure");
        var actual = Assert.Throws<InvalidOperationException>(() => Invoke(
            () => { callbackCompleted = true; },
            () => { operationObserved = callbackCompleted; throw expected; }));
        Assert.True(operationObserved);
        Assert.Same(expected, actual);
        """,
        "The callback throws first, so the throws assertion never observes the later operation failing.",
        "Let the callback complete, record entry to the later operation, and assert that its specific exception is propagated.",
        "Invoke with a callback and a later operation that throw the same exception type.");

    private static readonly Example Delivery = new(
        "Publishing sends the publish operation and its expected payload to the sink.",
        """
        static string BuildPayload() => "expected";
        static void Publish(Action<string, string> sink) => sink("publish", BuildPayload());
        """,
        """
        Assert.Equal("expected", BuildPayload());
        """,
        """
        var deliveries = new List<(string Operation, string Payload)>();
        Publish((operation, payload) => deliveries.Add((operation, payload)));
        Assert.Equal(("publish", "expected"), Assert.Single(deliveries));
        """,
        "The helper equality never observes a publish operation or payload at the sink.",
        "Invoke Publish with a recording sink and assert exactly one publish operation with the expected payload.",
        "Keep BuildPayload returning expected while omitting delivery to the sink.");

    [Theory]
    [InlineData("callback", false)]
    [InlineData("callback", true)]
    [InlineData("delivery", false)]
    [InlineData("delivery", true)]
    public async Task Observable_proof_examples_reach_both_reviewers_and_weak_findings_reach_repair(
        string exampleName, bool control)
    {
        var example = exampleName == "callback" ? Callback : Delivery;
        await ExerciseTaskReviewAsync(example, control);
        await ExerciseAcceptanceAsync(example, control);
    }

    private static async Task ExerciseTaskReviewAsync(Example example, bool control)
    {
        var fixture = new ReviewFixture(example, control);
        var context = await fixture.NewRunAsync();
        context.TaskNumber = 1;
        fixture.Runner.Handler = async (call, index, _) =>
        {
            var request = call.Request;
            if (index == 0)
            {
                Assert.Equal("implement", request.Role);
                return new(true, null, 0, 0, "Synthetic candidate ready.");
            }
            if (!control && index == 2)
            {
                Assert.Equal("implement", request.Role);
                var saved = Assert.Single(await fixture.Store.ListReviewsAsync(context.Run.Id));
                var id = $"R{saved.ExecutionId}-B1";
                using var checklist = JsonDocument.Parse(Block(request.Prompt, "task_review_checklist"));
                var entry = Assert.Single(checklist.RootElement.EnumerateArray());
                Assert.Equal(id, entry.GetProperty("id").GetString());
                AssertFindingText(example, entry.GetProperty("finding"));
                fixture.Workspace.Diff = CandidateDiff(example, control: true);
                return Addressed(id, example);
            }

            Assert.Equal("review", request.Role);
            Assert.True(index == 1 || (!control && index == 3), "Unexpected task review request");
            AssertCandidate(request, example, control || index == 3);
            using var evidence = JsonDocument.Parse(Block(request.Prompt, "test_impact_evidence"));
            var command = Assert.Single(evidence.RootElement.EnumerateArray());
            Assert.Equal(Command, command.GetProperty("command").GetString());
            AssertPassedRow(Assert.Single(command.GetProperty("results").EnumerateArray()));
            return control || index == 3 ? Approve : Verdict(example, control: false, acceptance: false);
        };

        Assert.Null(await fixture.Steps.RunAsync(new ImplementStep([new SupplyEvidence(), fixture.TaskReview]), context, default));
        var reviews = await fixture.Store.ListReviewsAsync(context.Run.Id);
        var feedback = await fixture.Store.ListFeedbackAsync(context.Run.Id, "implement", 1);
        if (control)
        {
            Assert.True(Assert.Single(reviews).Approved);
            Assert.Empty(feedback);
            Assert.Equal(2, fixture.Runner.Requests.Count);
            return;
        }

        Assert.Equal(new[] { false, true }, reviews.Select(r => r.Approved));
        var rejected = reviews[0];
        var finding = AssertRejectedFinding(example, rejected);
        Assert.Equal("criterion", finding.Grounding);
        var attempt = Assert.Single(feedback).Feedback;
        Assert.Equal(("review-rejected", (long?)rejected.ExecutionId), (attempt.Reason, attempt.ReviewExecutionId));
        Assert.Contains(example.Problem, attempt.Details);
        Assert.Contains(example.Fix, attempt.Details);
        Assert.Equal(4, fixture.Runner.Requests.Count);
    }

    private static async Task ExerciseAcceptanceAsync(Example example, bool control)
    {
        var fixture = new ReviewFixture(example, control);
        var context = await fixture.NewRunAsync();
        var run = await fixture.Store.SetRunStateAsync(context.Run.Id, RunState.Running);
        context.Run = run;
        await fixture.Store.AddTasksAsync(run.Id, 1, [new TaskDraft("Synthetic candidate", "Exercise the boundary.", [CriterionId], [])]);
        await fixture.Store.SetTaskDoneAsync(run.Id, 1, fixture.Workspace.CommitSha, [FileName]);
        var task = await fixture.Store.AddExecutionAsync(run.Id, "implement", "implement", "fixture/model", 1, 1);
        await fixture.Store.AppendOutputAsync(task.Id, "task-test-evidence", JsonSerializer.Serialize(Evidence, TaskTestVerificationEvidence.Json));
        await fixture.Store.FinishExecutionAsync(task.Id, ExecutionState.Succeeded, 0, 0, null);
        fixture.Runner.Handler = async (call, _, ct) =>
        {
            var request = call.Request;
            Assert.Contains("You are the acceptance reviewer.", request.Prompt);
            AssertCandidate(request, example, control);
            var lookup = Assert.IsType<Func<string, int, CancellationToken, Task<string>>>(request.ReadTestResults);
            using var evidence = JsonDocument.Parse(await lookup(Passed.Method, 0, ct));
            Assert.Equal("observed", evidence.RootElement.GetProperty("status").GetString());
            var row = Assert.Single(evidence.RootElement.GetProperty("results").EnumerateArray());
            Assert.Equal(task.Id, row.GetProperty("executionId").GetInt64());
            Assert.Equal(Command, row.GetProperty("command").GetString());
            AssertPassedRow(row);
            return Verdict(example, control, acceptance: true);
        };

        var end = await fixture.Steps.RunAsync(new ReviewPanelStep(fixture.Store, fixture.Workspace, fixture.Config,
            fixture.Config.Repos["fixture"], ""), context, default);
        Assert.Single(fixture.Runner.Requests);
        var review = Assert.Single(await fixture.Store.ListReviewsAsync(run.Id));
        Assert.Equal(("acceptance", 1), (review.Reviewer, review.Round.GetValueOrDefault()));
        var criterion = Assert.Single(review.Criteria);
        Assert.Equal((CriterionId, control), (criterion.Id, criterion.Met));
        if (control)
        {
            Assert.Null(end);
            Assert.Equal(ReviewStatus.Pass, review.Status);
            Assert.Empty(review.Findings);
            return;
        }

        Assert.Equal(RunState.ReviewFailed, end!.State);
        Assert.Equal(ReviewStatus.Fail, review.Status);
        AssertRejectedFinding(example, review);
        Assert.Equal(example.Problem, criterion.Reason);

        // The panel step returns the terminal state; normally the scheduler records it before an operator sends back.
        await fixture.Store.SetRunStateAsync(run.Id, end.State);
        var id = $"{review.Id}:0";
        var scheduler = new RunScheduler(fixture.Store, fixture.Runner, new UnusedPipeline(), fixture.Workspace,
            fixture.Config, new RecordingNotifier(), context.WorkingDirectory);
        Assert.Equal(RunState.Queued, (await scheduler.FixAsync(run.Id, [id], false, null))!.State);
        Assert.Equal(new[] { id }, Assert.Single(await fixture.Store.ListReviewDecisionsAsync(run.Id)).Selected);
        var tasks = await fixture.Store.ListTasksAsync(run.Id);
        var fix = Assert.Single(tasks, t => t.FixRound == 1);
        Assert.Contains(example.Problem, fix.Description);
        Assert.Contains(example.Fix, fix.Description);

        context.Run = await fixture.Store.SetRunStateAsync(run.Id, RunState.Running);
        context.TaskNumber = fix.Number;
        context.FixRound = fix.FixRound;
        context.Scope = new(fix, 2, tasks.Count, tasks, null);
        fixture.Runner.Handler = (call, _, _) =>
        {
            if (call.Request.Role == "review") return Task.FromResult(Approve);
            Assert.Equal("implement", call.Request.Role);
            const string source = "Panel repair source evidence (JSON).";
            var json = call.Request.Prompt.Split(source, StringSplitOptions.None)[1].Split('\n')[1];
            using var material = JsonDocument.Parse(json);
            var item = Assert.Single(material.RootElement.GetProperty("AssignedFindings").EnumerateArray());
            Assert.Equal(id, item.GetProperty("Reference").GetString());
            AssertFindingText(example, item.GetProperty("Finding"), "Problem", "Fix");
            fixture.Workspace.Diff = CandidateDiff(example, control: true);
            return Task.FromResult(Addressed(id, example));
        };
        Assert.Null(await fixture.Steps.RunAsync(new ImplementStep([fixture.TaskReview]), context, default));
        Assert.Single(fixture.Runner.Requests, r => r.Role == "implement");
    }

    private static string CandidateDiff(Example example, bool control)
    {
        var test = control ? example.Control : example.Weak;
        var lines = $"using System;\nusing System.Collections.Generic;\nusing Xunit;\nnamespace Demo;\npublic class BoundaryTests\n{{\n{example.Production}\n[Fact]\npublic void RequiredBehavior()\n{{\n{test}\n}}\n}}".Split('\n');
        return $"diff --git a/{FileName} b/{FileName}\nnew file mode 100644\n--- /dev/null\n+++ b/{FileName}\n@@ -0,0 +1,{lines.Length} @@\n"
            + string.Join("\n", lines.Select(line => "+" + line)) + "\n";
    }

    private static void AssertCandidate(AgentRequest request, Example example, bool control)
    {
        using var spec = JsonDocument.Parse(Block(request.Prompt, "specification"));
        var root = spec.RootElement;
        var criteria = root.ValueKind == JsonValueKind.Array ? root : root.GetProperty("criteria");
        var criterion = Assert.Single(criteria.EnumerateArray());
        Assert.Equal(CriterionId, criterion.GetProperty("id").GetString());
        Assert.Equal(example.Criterion, criterion.GetProperty("text").GetString());
        Assert.Equal("test", criterion.GetProperty("check").GetString());
        var diff = Block(request.Prompt, "diff");
        Assert.Contains("+++ b/" + FileName, diff);
        Assert.Contains("+public void RequiredBehavior()", diff);
        if (example == Callback)
        {
            Assert.Contains("+    callback();\n+    operation();", diff);
            if (control)
            {
                Assert.Contains("+    () => { callbackCompleted = true; },", diff);
                Assert.Contains("+    () => { operationObserved = callbackCompleted; throw expected; }));", diff);
                Assert.Contains("+var actual = Assert.Throws<InvalidOperationException>(() => Invoke(\n+    () => { callbackCompleted = true; },\n+    () => { operationObserved = callbackCompleted; throw expected; }));", diff);
                Assert.Contains("+Assert.True(operationObserved);\n+Assert.Same(expected, actual);", diff);
                Assert.DoesNotContain("early callback failure", diff);
            }
            else
            {
                Assert.Contains("+Assert.Throws<InvalidOperationException>(() => Invoke(", diff);
                Assert.Contains("+    () => throw new InvalidOperationException(\"early callback failure\"),", diff);
                Assert.Contains("+    () => throw new InvalidOperationException(\"later operation failure\")));", diff);
                Assert.DoesNotContain("Assert.Same", diff);
            }
        }
        else if (control)
        {
            Assert.Contains("+Publish((operation, payload) => deliveries.Add((operation, payload)));", diff);
            Assert.Contains("+Assert.Equal((\"publish\", \"expected\"), Assert.Single(deliveries));", diff);
            Assert.DoesNotContain("+Assert.Equal(\"expected\", BuildPayload());", diff);
        }
        else
        {
            Assert.Contains("+Assert.Equal(\"expected\", BuildPayload());", diff);
            var requiredBehavior = diff.Split("+public void RequiredBehavior()", StringSplitOptions.None)[1]
                .Split("\n+}", StringSplitOptions.None)[0];
            Assert.Equal("\n+{\n+Assert.Equal(\"expected\", BuildPayload());", requiredBehavior);
            Assert.DoesNotContain("Publish(", requiredBehavior);
        }
    }

    private static void AssertPassedRow(JsonElement row)
    {
        Assert.Equal(Passed.Method, row.GetProperty("method").GetString());
        Assert.Equal(Passed.TestName, row.GetProperty("testName").GetString());
        Assert.Equal("Passed", row.GetProperty("outcome").GetString());
    }

    private static ReviewFinding AssertRejectedFinding(Example example, Review review)
    {
        Assert.False(review.Approved);
        var finding = Assert.Single(review.Findings);
        Assert.Equal((RuleSeverity.Must, CriterionId, FileName, example.Problem, example.Fix),
            (finding.Severity, finding.Criterion, finding.File, finding.Problem, finding.Fix));
        return finding;
    }

    private static void AssertFindingText(Example example, JsonElement finding, string problem = "problem", string fix = "fix")
    {
        Assert.Equal(example.Problem, finding.GetProperty(problem).GetString());
        Assert.Equal(example.Fix, finding.GetProperty(fix).GetString());
    }

    private static string Block(string prompt, string name) => prompt.Split($"<{name}>", StringSplitOptions.None)[1]
        .Split($"</{name}>", StringSplitOptions.None)[0].ReplaceLineEndings("\n");

    private static AgentResult Verdict(Example example, bool control, bool acceptance) => Reply(new
    {
        summary = control ? "Scripted approval" : "Scripted rejection for missing assertion evidence",
        criteria = acceptance ? new[] { new { id = CriterionId, met = control,
            reason = control ? "The assertion observes the required boundary." : example.Problem } } : null,
        findings = control ? [] : new[] { new
        {
            severity = "must", criterion = CriterionId, file = FileName, problem = example.Problem, fix = example.Fix,
            criterionEvidence = new { kind = "test-gap", trigger = example.Trigger, failure = example.Problem,
                inspection = new { result = "gap-found", inspectedTests = new[] { Passed.Method }, missing = example.Problem } },
        } },
    });

    private static AgentResult Addressed(string id, Example example) => Reply(new
    {
        dispositions = new[] { new { id, status = "addressed", change = example.Fix, reference = FileName } },
    });

    private static AgentResult Reply(object body) => new(true, null, 0, 0, JsonSerializer.Serialize(body));

    private sealed class SupplyEvidence : IAttemptCheck
    {
        public Task<AttemptFeedback?> CheckAsync(RunContext context, AttemptInfo attempt, IAttemptServices services, CancellationToken ct)
        {
            context.VerifyResults.Add(new(Command, true, 0, TimeSpan.Zero));
            context.TaskTestEvidence.Add(Evidence);
            return Task.FromResult<AttemptFeedback?>(null);
        }
    }

    private sealed class UnusedPipeline : IPipelineSelector
    {
        public IReadOnlyList<IStep> For(Run run) => throw new InvalidOperationException("Only the operator send-back API is used.");
    }

    private sealed class ReviewFixture(Example example, bool control)
    {
        internal InMemoryRunStore Store { get; } = new();
        internal FakeAgentRunner Runner { get; } = new();
        internal FakeWorkspaceProvider Workspace { get; } = new()
        {
            ChangedFiles = [[FileName]], Diff = CandidateDiff(example, control), BaseDiff = CandidateDiff(example, control),
        };
        internal FactoryConfig Config { get; } = new()
        {
            AgentBackend = AgentBackends.Pi,
            Pi = new PiConfig { DefaultModel = "fixture/model" },
            Reviewers = [new ReviewerConfig { Name = "acceptance" }],
            Repos = new() { ["fixture"] = new RepoConfig { Review = true, Path = Path.GetTempPath() } },
            MaxAttempts = 2,
        };
        internal StepRunner Steps => new(Store, Runner, Workspace, Config, _ => Task.CompletedTask);
        internal ReviewCheck TaskReview => new(Store, Workspace, []);

        internal async Task<RunContext> NewRunAsync()
        {
            var directory = Path.GetTempPath();
            var run = await Store.AddRunAsync("text", "fixture", PbiSnapshot.Create("Synthetic review fixture"),
                "fixture", directory, agentBackend: AgentBackends.Pi);
            var specification = new Specification(1, SpecificationOutcome.Clear, "scope",
                [new(CriterionId, example.Criterion, null, CriterionCheck.Test, null)], [], []);
            await Store.AddSpecificationAsync(run.Id, specification);
            return new(run, directory)
            {
                Workspace = new(directory, directory, "branch", directory, "gitdir: fake"),
                Specification = specification,
            };
        }
    }
}
