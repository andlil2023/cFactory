using System.Text.Json;
using CFactory.Core.Metrics;

namespace CFactory.Core.Tests;

public class ReliabilityPanelConsolidationTests
{
    private static readonly DateTimeOffset Epoch = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
    private const string Complete = "Decision rule: Repair\nCase: input\nExpected: output\nProof target: test\nProof boundary: unit";
    private static ReviewFinding Finding(string? fix = Complete, RuleSeverity severity = RuleSeverity.Must) =>
        new(severity, "private-rule", "private-path.cs", 7, "private-problem", fix);

    // Shape emitted by ReviewerStep, including acceptance failure without any Must findings.
    private static Review Stored(long id, string reviewer, int round = 1, params ReviewFinding[] findings) =>
        new(1, id + 1000, false, "private-summary", [], findings, Epoch.AddMinutes(id).AddSeconds(9))
        { Id = id, Reviewer = reviewer, Round = round, Status = ReviewStatus.Fail };

    private static ReliabilityPanelReview Panel(Review review) =>
        new(review.Id, review.ExecutionId, review.Round, review.Reviewer, review.At, review.Status,
            review.Approved, review.Findings, review.Task is null);

    private static ReliabilityPanelReview Source(long id, string reviewer, int round = 1, params ReviewFinding[] findings) =>
        Panel(Stored(id, reviewer, round, findings.Length == 0 ? [Finding()] : findings));

    private static AgentExecution Execution(ReliabilityPanelReview review) =>
        new(review.ExecutionId!.Value, 1, $"review:{review.Reviewer}#{review.Round}", "review", "model",
            ExecutionState.Succeeded, Epoch.AddMinutes(review.Id), Epoch.AddMinutes(review.Id).AddSeconds(10), 0, 0, null);

    private static PlanTask Task(int number, int? round = 1, TaskState state = TaskState.Pending) =>
        new(number, 1, "private-title", "private-description containing invented 999:0", [], [], state, FixRound: round);

    private static ReliabilityPanelAssignment Assignment(int row, int task, params string[] findings) => new(row, task, 1, findings);

    private static ReliabilityRunEvidence Evidence(IReadOnlyList<ReliabilityPanelReview>? reviews,
        IReadOnlyList<ReliabilityPanelAssignment>? assignments, IReadOnlyList<PlanTask>? tasks = null,
        IReadOnlyList<AgentExecution>? executions = null)
    {
        tasks ??= (assignments ?? []).Where(a => a.TaskNumber is > 0).Select(a => a.TaskNumber!.Value)
            .Distinct().Select(n => Task(n)).ToArray();
        executions ??= (reviews ?? []).Where(r => r.ExecutionId is > 0).GroupBy(r => r.ExecutionId)
            .Select(g => Execution(g.First())).ToArray();
        var run = new Run(1, "text", "private-run", PbiSnapshot.Create("private-pbi"), RunState.Failed,
            null, Epoch, Epoch, Epoch.AddDays(1));
        var legacy = new RunMetricsData(run, executions, tasks, [], [], [], [], null, [], []);
        return new(legacy, [], [], [], tasks, []) { PanelReviews = reviews, PanelAssignments = assignments };
    }

    private static ReliabilityPanelConsolidationProjection Project(IReadOnlyList<ReliabilityPanelReview>? reviews,
        IReadOnlyList<ReliabilityPanelAssignment>? assignments) => ReliabilityPanelConsolidation.Project(Evidence(reviews, assignments));

    [Fact]
    public void Producer_assignments_consolidate_full_evidence_across_reviewers_and_ignore_copied_criterion_context()
    {
        var reviews = new[] { Stored(10, "security", 1, Finding("advice", RuleSeverity.Should), Finding()),
            Stored(20, "acceptance", 1, Finding()) };
        var selected = new[] { new FinalReviewRepairChecklist.Item("10:1", reviews[0].Findings[1].Problem, Complete),
            new FinalReviewRepairChecklist.Item("20:0", reviews[1].Findings[0].Problem, Complete),
            new FinalReviewRepairChecklist.Item("10:criterion:AC9", "private-context", "unmet") };
        var drafts = AutomaticFinalReviewRepair.BuildTasks(1, selected, reviews, null, []);
        var draft = Assert.Single(drafts);
        Assert.Equal(new[] { "10:criterion:AC9" }, draft.PanelAssignment!.CriterionContext);
        var projection = Project(reviews.Select(Panel).ToArray(), [new(0, 7, draft.FixRound, draft.PanelAssignment.Findings)]);
        Assert.Equal(1, projection.DistinctAssignedGroups);
        Assert.Equal(2, projection.Cases.Count);
        Assert.All(projection.Cases, c =>
        {
            Assert.Equal("consolidated", c.Disposition);
            Assert.Equal(7, c.TaskNumber);
            Assert.Equal(10, c.GroupReviewId);
            Assert.Equal(1, c.GroupFindingIndex);
        });
        Assert.Empty(projection.AssignmentIssues);
    }

    [Fact]
    public void Matching_evidence_assigned_to_separate_tasks_never_consolidates()
    {
        var projection = Project([Source(10, "a"), Source(20, "b")],
            [Assignment(0, 7, "10:0"), Assignment(1, 8, "20:0")]);
        Assert.Equal(2, projection.DistinctAssignedGroups);
        Assert.All(projection.Cases, c =>
        {
            Assert.Equal("supported-singleton", c.Disposition);
            Assert.Equal(c.ReviewId, c.GroupReviewId);
            Assert.Equal(c.FindingIndex, c.GroupFindingIndex);
        });
    }

    [Fact]
    public void Producer_shared_test_batch_coassigns_distinct_cases_without_consolidating()
    {
        var first = Finding() with { File = "tests/SharedTests.cs", Criterion = "AC1", RepairTest = "SharedTest" };
        var second = first with { Fix = Complete.Replace("Case: input", "Case: other", StringComparison.Ordinal) };
        var reviews = new[] { Stored(10, "a", 1, first), Stored(20, "b", 1, second) };
        var selected = reviews.Select(r => new FinalReviewRepairChecklist.Item($"{r.Id}:0", r.Findings[0].Problem, r.Findings[0].Fix)).ToArray();
        var specification = new Specification(1, SpecificationOutcome.Clear, "private-summary",
            [new("AC1", "private-text", null, CriterionCheck.Test, "SharedTest")], [], []);
        var draft = Assert.Single(AutomaticFinalReviewRepair.BuildTasks(1, selected, reviews, specification, []));
        Assert.Equal(2, draft.PanelAssignment!.Findings.Count);
        var projection = Project(reviews.Select(Panel).ToArray(), [new(0, 7, 1, draft.PanelAssignment.Findings)]);
        Assert.Equal(1, projection.DistinctAssignedGroups);
        Assert.All(projection.Cases, c => Assert.Equal("supported-singleton", c.Disposition));
        Assert.Equal(2, projection.Cases.Select(c => (c.GroupReviewId, c.GroupFindingIndex)).Distinct().Count());
    }

    [Theory]
    [InlineData("plain fix")]
    [InlineData("Decision rule: Repair\nCase: input\nExpected: output")]
    [InlineData("Case: input\nExpected: output\nProof target: test\nProof boundary: unit")]
    [InlineData("Decision rule: Repair\nDecision rule: Repair\nCase: input\nExpected: output\nProof target: test\nProof boundary: unit")]
    [InlineData(null)]
    public void Loose_partial_and_missing_rule_findings_are_mapped_but_grouping_unknown(string? fix)
    {
        var projection = Project([Source(10, "a", 1, Finding(fix)), Source(20, "b", 1, Finding(fix))],
            [Assignment(0, 7, "10:0", "20:0")]);
        Assert.Equal(1, projection.DistinctAssignedGroups);
        Assert.All(projection.Cases, c =>
        {
            Assert.Equal("unstructured-group", c.Disposition);
            Assert.Equal(7, c.TaskNumber);
            Assert.Null(c.GroupReviewId);
            Assert.Null(c.GroupFindingIndex);
        });
    }

    [Fact]
    public void Same_reviewer_identical_items_remain_separate_supported_singletons()
    {
        var projection = Project([Source(10, "a", 1, Finding(), Finding())], [Assignment(0, 7, "10:0", "10:1")]);
        Assert.All(projection.Cases, c => Assert.Equal("supported-singleton", c.Disposition));
        Assert.Equal(new int?[] { 0, 1 }, projection.Cases.Select(c => c.GroupFindingIndex));
    }

    [Fact]
    public void Corroboration_by_another_reviewer_supports_all_same_key_members_without_arbitrary_pairing()
    {
        var projection = Project([Source(10, "a", 1, Finding(), Finding()), Source(20, "b")],
            [Assignment(0, 7, "20:0", "10:1", "10:0")]);
        Assert.Equal(3, projection.Cases.Count);
        Assert.All(projection.Cases, c =>
        {
            Assert.Equal("consolidated", c.Disposition);
            Assert.Equal(10, c.GroupReviewId);
            Assert.Equal(0, c.GroupFindingIndex);
        });
    }

    [Fact]
    public void Exact_copies_and_replacement_tasks_count_once_and_use_lowest_task_number()
    {
        var evidence = Evidence([Source(10, "a"), Source(20, "b")],
            [Assignment(0, 19, "20:0", "10:0"), Assignment(1, 7, "10:0", "20:0"), Assignment(2, 20, "10:0", "20:0")],
            [Task(19), Task(7, state: TaskState.Replaced), Task(20)]);
        var projection = ReliabilityPanelConsolidation.Project(evidence);
        Assert.Equal(3, projection.AssignmentRows);
        Assert.Equal(1, projection.DistinctAssignedGroups);
        Assert.Equal(2, projection.RepeatedAssignmentRows);
        Assert.Equal(0, projection.InvalidAssignments);
        Assert.All(projection.Cases, c => Assert.Equal(7, c.TaskNumber));
    }

    [Fact]
    public void Partial_overlaps_make_entire_sets_ambiguous_without_unioning_or_subset_mapping()
    {
        var projection = Project([Source(10, "a"), Source(20, "b"), Source(30, "c"), Source(40, "d")],
            [Assignment(0, 7, "10:0", "20:0"), Assignment(1, 8, "20:0", "30:0"),
             Assignment(2, 9, "20:0", "10:0"), Assignment(3, 10, "40:0")]);
        Assert.Equal(4, projection.AssignmentRows);
        Assert.Equal(1, projection.DistinctAssignedGroups);
        Assert.Equal(1, projection.RepeatedAssignmentRows);
        Assert.Equal(0, projection.InvalidAssignments);
        Assert.Equal(3, projection.AssignmentIssues.Count);
        Assert.All(projection.AssignmentIssues, i => Assert.Equal("ambiguous-assignment", i.Reason));
        Assert.All(projection.Cases.Take(3), c =>
        {
            Assert.Equal("ambiguous-assignment", c.Disposition);
            Assert.Null(c.TaskNumber);
            Assert.Null(c.GroupReviewId);
        });
        Assert.Equal("supported-singleton", projection.Cases[3].Disposition);
    }

    [Theory]
    [InlineData(" 10:0", "invalid-reference")]
    [InlineData("010:0", "invalid-reference")]
    [InlineData("10:00", "invalid-reference")]
    [InlineData("0:0", "invalid-reference")]
    [InlineData("10:criterion:AC1", "invalid-reference")]
    [InlineData("10:error", "invalid-reference")]
    [InlineData("10:-1", "invalid-reference")]
    [InlineData("private-raw-invalid-ref", "invalid-reference")]
    [InlineData("10:0", "duplicate-reference")]
    [InlineData("999:0", "unavailable-source")]
    [InlineData("10:99", "unavailable-source")]
    [InlineData("20:0", "unavailable-source")]
    public void Any_bad_reference_invalidates_whole_row_without_mapping_valid_subset(string? text, string reason)
    {
        var projection = Project([Source(10, "a"), Source(20, "b", 1, Finding("advice", RuleSeverity.Should))],
            [Assignment(0, 7, "10:0", text!)]);
        Assert.Equal(1, projection.InvalidAssignments);
        Assert.Equal(0, projection.DistinctAssignedGroups);
        var issue = Assert.Single(projection.AssignmentIssues);
        Assert.Equal(reason, issue.Reason);
        Assert.Equal(1, issue.ReferenceIndex);
        var row = Assert.Single(projection.Cases);
        Assert.Equal("unassigned", row.Disposition);
        Assert.Null(row.TaskNumber);
    }

    [Fact]
    public void Invalid_assignment_reports_first_bad_reference_and_does_not_read_valid_looking_subsets()
    {
        var projection = Project([Source(10, "a")], [Assignment(0, 7, "10:0", "private-bad", "999:0", "10:0")]);
        var issue = Assert.Single(projection.AssignmentIssues);
        Assert.Equal(1, issue.ReferenceIndex);
        Assert.Equal("invalid-reference", issue.Reason);
        Assert.Equal(1, projection.InvalidAssignments);
        Assert.Equal("unassigned", Assert.Single(projection.Cases).Disposition);
    }

    [Fact]
    public void Invalid_rows_do_not_poison_a_separate_valid_binding()
    {
        var projection = Project([Source(10, "a")], [Assignment(0, 7, "10:0", "private-bad"), Assignment(1, 8, "10:0")]);
        Assert.Equal(1, projection.InvalidAssignments);
        Assert.Equal(1, projection.DistinctAssignedGroups);
        var row = Assert.Single(projection.Cases);
        Assert.Equal("supported-singleton", row.Disposition);
        Assert.Equal(8, row.TaskNumber);
    }

    [Theory]
    [InlineData("missing-task", "invalid-task")]
    [InlineData("nonexact-task", "invalid-task")]
    [InlineData("duplicate-task", "invalid-task")]
    [InlineData("null-round", "invalid-round")]
    [InlineData("zero-round", "invalid-round")]
    [InlineData("wrong-task-round", "invalid-round")]
    [InlineData("null-findings", "unavailable-findings")]
    [InlineData("null-finding-reference", "unavailable-findings")]
    public void Assignment_requires_exact_task_positive_matching_fixround_and_readable_findings(string invalid, string reason)
    {
        var assignment = Assignment(0, 7, "10:0");
        IReadOnlyList<PlanTask> tasks = [Task(7)];
        switch (invalid)
        {
            case "missing-task": assignment = assignment with { TaskNumber = null }; break;
            case "nonexact-task": tasks = []; break;
            case "duplicate-task": tasks = [Task(7), Task(7)]; break;
            case "null-round": tasks = [Task(7, null)]; break;
            case "zero-round": assignment = assignment with { Round = 0 }; break;
            case "wrong-task-round": tasks = [Task(7, 2)]; break;
            case "null-finding-reference": assignment = assignment with { Findings = ["10:0", null!] }; break;
            default: assignment = assignment with { Findings = null }; break;
        }
        var projection = ReliabilityPanelConsolidation.Project(Evidence([Source(10, "a")], [assignment], tasks));
        Assert.Equal(1, projection.InvalidAssignments);
        Assert.Equal(reason, Assert.Single(projection.AssignmentIssues).Reason);
        Assert.Equal("unassigned", Assert.Single(projection.Cases).Disposition);
    }

    [Fact]
    public void Wrong_round_ref_invalidates_assignment_and_equal_keys_across_rounds_stay_separate()
    {
        var evidence = Evidence([Source(10, "a"), Source(20, "b", 2)],
            [Assignment(0, 7, "10:0"), new(1, 8, 2, ["20:0"]), Assignment(2, 9, "10:0", "20:0")],
            [Task(7), Task(8, 2), Task(9)]);
        var projection = ReliabilityPanelConsolidation.Project(evidence);
        Assert.Equal(2, projection.DistinctAssignedGroups);
        Assert.Equal(1, projection.InvalidAssignments);
        Assert.Equal("wrong-round", Assert.Single(projection.AssignmentIssues).Reason);
        Assert.All(projection.Cases, c => Assert.Equal("supported-singleton", c.Disposition));
    }

    [Theory]
    [InlineData("round")]
    [InlineData("reviewer")]
    [InlineData("date")]
    [InlineData("status")]
    [InlineData("undefined-status")]
    [InlineData("approval")]
    [InlineData("pass-must")]
    [InlineData("fail-approved")]
    [InlineData("error")]
    [InlineData("findings")]
    [InlineData("null-finding")]
    [InlineData("task")]
    [InlineData("conflicting-execution")]
    [InlineData("execution-id")]
    [InlineData("missing-execution")]
    [InlineData("duplicate-execution")]
    [InlineData("execution-run")]
    [InlineData("execution-stage")]
    [InlineData("execution-role")]
    [InlineData("execution-task")]
    [InlineData("execution-state")]
    [InlineData("execution-unfinished")]
    [InlineData("execution-interval")]
    [InlineData("review-after-execution")]
    [InlineData("review-before-execution")]
    public void Invalid_panel_documents_are_excluded_with_unknowable_finding_count(string invalid)
    {
        var review = Source(10, "a");
        var execution = Execution(review);
        review = invalid switch
        {
            "round" => review with { Round = 0 },
            "reviewer" => review with { Reviewer = " " },
            "date" => review with { At = null },
            "status" => review with { Status = null },
            "undefined-status" => review with { Status = (ReviewStatus)99 },
            "approval" => review with { Approved = null },
            "pass-must" => review with { Status = ReviewStatus.Pass, Approved = true },
            "fail-approved" => review with { Approved = true },
            "error" => review with { Status = ReviewStatus.Error },
            "findings" => review with { Findings = null },
            "null-finding" => review with { Findings = [null!] },
            "task" => review with { TaskIsNull = false },
            "conflicting-execution" => review with { HasConflictingExecutionRows = true },
            "execution-id" => review with { ExecutionId = null },
            _ => review,
        };
        execution = invalid switch
        {
            "execution-run" => execution with { RunId = 2 },
            "execution-stage" => execution with { Stage = "review:b#1" },
            "execution-role" => execution with { Role = "implement" },
            "execution-task" => execution with { Task = 7 },
            "execution-state" => execution with { State = ExecutionState.Failed },
            "execution-unfinished" => execution with { FinishedAt = null },
            "execution-interval" => execution with { FinishedAt = execution.StartedAt.AddSeconds(-1) },
            "review-after-execution" => execution with { FinishedAt = review.At!.Value.AddSeconds(-1) },
            "review-before-execution" => execution with { StartedAt = review.At!.Value.AddSeconds(1) },
            _ => execution,
        };
        var executions = invalid == "missing-execution" ? Array.Empty<AgentExecution>() :
            invalid == "duplicate-execution" ? new[] { execution, execution } : [execution];
        var projection = ReliabilityPanelConsolidation.Project(Evidence([review], [Assignment(0, 7, "10:0")], executions: executions));
        var row = Assert.Single(projection.Cases);
        Assert.Equal("unavailable-panel-review", row.Disposition);
        Assert.Null(row.FindingIndex);
        Assert.Null(row.GroupReviewId);
        if (invalid == "round") Assert.Null(row.Round);
        Assert.Equal("unavailable-source", Assert.Single(projection.AssignmentIssues).Reason);
    }

    [Theory]
    [InlineData("reviewer-round")]
    [InlineData("review-execution")]
    [InlineData("review-id")]
    public void Duplicate_review_identities_exclude_each_row_instead_of_guessing_latest(string identity)
    {
        var first = Source(10, "a");
        var second = Source(20, "b");
        second = identity switch
        {
            "reviewer-round" => second with { Reviewer = "A" },
            "review-execution" => second with { ExecutionId = first.ExecutionId },
            _ => second with { Id = first.Id },
        };
        var projection = Project([first, second], []);
        Assert.Equal(2, projection.Cases.Count);
        Assert.All(projection.Cases, c =>
        {
            Assert.Equal("unavailable-panel-review", c.Disposition);
            Assert.Null(c.FindingIndex);
        });
    }

    [Fact]
    public void Unreferenced_execution_retry_does_not_make_referenced_execution_ambiguous()
    {
        var review = Source(10, "a");
        var execution = Execution(review);
        var projection = ReliabilityPanelConsolidation.Project(Evidence([review], [Assignment(0, 7, "10:0")],
            executions: [execution with { Id = 999, State = ExecutionState.Failed }, execution]));
        Assert.Equal("supported-singleton", Assert.Single(projection.Cases).Disposition);
    }

    [Fact]
    public void Pass_without_must_and_fail_for_unmet_criterion_without_must_are_known_empty_sources()
    {
        var pass = Panel(Stored(10, "a", 1, Finding("advice", RuleSeverity.Should)) with { Status = ReviewStatus.Pass, Approved = true });
        var fail = Panel(Stored(20, "acceptance"));
        var projection = Project([pass, fail], []);
        Assert.Empty(projection.Cases);
        Assert.Equal(0, projection.UnavailablePanelRuns);
    }

    [Fact]
    public void Empty_findings_is_context_only_and_never_uses_task_description_as_source_evidence()
    {
        var projection = Project([Source(10, "a")], [Assignment(0, 7)]);
        Assert.Equal(1, projection.ContextOnlyAssignments);
        Assert.Equal(0, projection.DistinctAssignedGroups);
        Assert.Equal(0, projection.InvalidAssignments);
        Assert.Equal("unassigned", Assert.Single(projection.Cases).Disposition);
    }

    [Fact]
    public void Unavailable_and_available_empty_evidence_are_distinct_without_invented_source_rows()
    {
        var unavailable = Project(null, null);
        Assert.Equal(1, unavailable.UnavailablePanelRuns);
        Assert.Equal(1, unavailable.UnavailableAssignmentRuns);
        Assert.Empty(unavailable.Cases);
        var empty = Project([], []);
        Assert.Equal(0, empty.UnavailablePanelRuns);
        Assert.Equal(0, empty.UnavailableAssignmentRuns);
        Assert.Empty(empty.Cases);
        var unknown = Project([Source(10, "a")], null);
        Assert.Equal("assignment-evidence-unavailable", Assert.Single(unknown.Cases).Disposition);
        var unassigned = Project([Source(10, "a")], []);
        Assert.Equal("unassigned", Assert.Single(unassigned.Cases).Disposition);
    }

    [Fact]
    public void Large_cohort_keeps_exact_source_ids_and_outputs_only_safe_references_and_finite_reasons()
    {
        const long id = 9_007_199_254_741_000;
        var reviews = new[] { Source(10, "private-reviewer", 1, Enumerable.Repeat(Finding(), 250).ToArray()),
            Source(20, "other-private-reviewer") };
        var projection = Project(reviews, [Assignment(0, 7, "private-invalid-raw")]);
        Assert.Equal(251, projection.Cases.Count);
        Assert.Equal(249, projection.Cases[249].FindingIndex);
        var json = JsonSerializer.Serialize(projection);
        Assert.DoesNotContain("private-", json, StringComparison.Ordinal);
        Assert.DoesNotContain("Proof target", json, StringComparison.Ordinal);
        Assert.DoesNotContain("Case:", json, StringComparison.Ordinal);
        // Large persisted IDs must remain long values, not narrowed task numbers or floating point IDs.
        var large = Source(10, "a") with { Id = id };
        var row = Assert.Single(ReliabilityPanelConsolidation.Project(Evidence([large],
            [Assignment(0, 7, $"{id}:0")], executions: [Execution(Source(10, "a"))])).Cases);
        Assert.Equal(id, row.ReviewId);
        Assert.Equal(id, row.GroupReviewId);
    }
}
