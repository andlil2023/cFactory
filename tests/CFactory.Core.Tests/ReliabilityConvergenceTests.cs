using System.Text.Json;
using CFactory.Core;
using CFactory.Core.Metrics;

namespace CFactory.Core.Tests;

public class ReliabilityConvergenceTests
{
    private static readonly DateTimeOffset Epoch = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
    private static readonly ReviewFinding Must = new(RuleSeverity.Must, "rule", "a.cs", 1, "private finding", "private fix");
    private static readonly PlanTask Task = new(1, 1, "task", "description", [], []);

    private static AgentExecution Execution(long id, int attempt, string stage = "implement", int? task = 1) =>
        new(id, 1, stage, stage == "review" ? "review" : "implement", "model",
            stage == "review" ? ExecutionState.Succeeded : ExecutionState.Failed,
            Epoch.AddMinutes(id), Epoch.AddMinutes(id).AddSeconds(10), 0, 0, null, attempt, task);

    private static ReliabilityOrdinaryReview Review(long id, int attempt, params ReviewFinding[] findings) =>
        new(id + 100, id, 1, Epoch.AddMinutes(id).AddSeconds(9), !findings.Any(f => f.Severity == RuleSeverity.Must), findings)
        { Attempt = attempt, HasMatchingExecution = true };

    private static ReviewFinding Linked(long prior, int ordinal = 1) => Must with
    { Origin = "unresolved", Recheck = new($"R{prior}-B{ordinal}", "current trigger", "current failure") };

    private static ReliabilityRunEvidence Evidence(IReadOnlyList<ReliabilityOrdinaryReview>? reviews = null,
        IReadOnlyList<AgentExecution>? passes = null, IReadOnlyList<ReliabilityFeedbackRow>? feedback = null,
        IReadOnlyList<AgentExecution>? additional = null)
    {
        reviews ??= [];
        passes ??= [];
        feedback ??= [];
        var executions = reviews.GroupBy(r => r.ExecutionId).Select(g => Execution(g.Key, g.First().Attempt ?? 1, "review"))
            .Concat(passes).Concat(additional ?? []).ToArray();
        var run = new Run(1, "text", "run", PbiSnapshot.Create("pbi"), RunState.Failed, null, Epoch, Epoch, Epoch.AddDays(1));
        var legacy = new RunMetricsData(run, executions, [Task], [], feedback.Select(f => f.Stored).ToArray(), [], [], null, [], []);
        return new(legacy, [], passes.Select(p => new ReliabilityOuterExecution(p.Task, p.Attempt, p.Id)).ToArray(), feedback, [Task], [])
        { OrdinaryReviews = reviews };
    }

    // These are the persisted shapes from ReviewCheck.BlockedFeedback: blocked rows do not carry mixed unfinished IDs.
    private static ReliabilityFeedbackRow Feedback(long id, int attempt, string? tree, bool unfinished = false,
        string? comparison = null, string? delta = null, params string[] ids)
    {
        if (ids.Length == 0) ids = ["R10-B1", "R10-B2"];
        var value = AttemptFeedback.Create(attempt, ReviewCheck.HandoffSource,
            unfinished ? ReviewCheck.UnfinishedHandoffReason : ReviewCheck.BlockedHandoffReason,
            "private summary", "private impediment / remaining work", ["private-file.cs"]) with
        {
            ReviewExecutionId = 10, BlockedCandidateTree = tree,
            BlockedIds = unfinished ? null : ids, UnfinishedIds = unfinished ? ids : null,
            BlockedComparison = comparison, BlockedRepairDelta = delta,
        };
        // Round-trip the persisted schema rather than assigning unsupported mixed structured arrays.
        return new(id, new("implement", 1, AttemptFeedback.FromJson(value.ToJson())));
    }

    private static ReliabilityRunEvidence Pair(bool unfinished = false, string? currentTree = "tree-A",
        string? previousTree = "tree-A", string? comparison = "unchanged", string? delta = null) =>
        Evidence([Review(10, 1, Must, Must)], [Execution(20, 2), Execution(30, 3)],
            [Feedback(200, 2, previousTree, unfinished), Feedback(300, 3, currentTree, unfinished, unfinished ? null : comparison, delta)]);

    private static ReliabilityRepairComparisonCase Last(ReliabilityRunEvidence evidence) =>
        ReliabilityConvergence.Project(evidence).RepairCases.Last();

    [Fact]
    public void Six_to_five_to_five_to_five_counts_fifteen_linked_observations_not_distinct_defects()
    {
        var reviews = new[]
        {
            Review(10, 1, Enumerable.Repeat(Must, 6).ToArray()),
            Review(20, 2, Enumerable.Range(1, 5).Select(i => Linked(10, i)).ToArray()),
            Review(30, 3, Enumerable.Range(1, 5).Select(i => Linked(20, i)).ToArray()),
            Review(40, 4, Enumerable.Range(1, 5).Select(i => Linked(30, i)).ToArray()),
        };
        var projected = ReliabilityConvergence.Project(Evidence(reviews));
        Assert.Equal(15, projected.RecurrenceCases.Count);
        Assert.All(projected.RecurrenceCases, c => Assert.Equal("linked-recurrence", c.Disposition));
        Assert.Equal(0, projected.RecurrenceCases[0].PriorFindingIndex);
        Assert.Empty(projected.RepairCases);
    }

    [Fact]
    public void Five_to_approval_has_zero_recurrence_observations_not_five_resolutions()
    {
        var projected = ReliabilityConvergence.Project(Evidence([Review(10, 1, Enumerable.Repeat(Must, 5).ToArray()), Review(20, 2)]));
        Assert.Empty(projected.RecurrenceCases);
    }

    [Fact]
    public void Equal_counts_repeated_prose_and_partial_edit_without_links_do_not_establish_recurrence_or_no_progress()
    {
        var evidence = Evidence([Review(10, 1, Must), Review(20, 2, Must), Review(30, 3, Must with { Problem = "different finding" })]);
        var cases = ReliabilityConvergence.Project(evidence).RecurrenceCases;
        Assert.Equal(2, cases.Count);
        Assert.All(cases, c => Assert.Equal("no-linked-disposition", c.Disposition));
        Assert.Empty(ReliabilityConvergence.Project(evidence).RepairCases);
    }

    [Fact]
    public void Links_use_must_only_ordinals_but_safe_finding_refs_use_stored_array_indices()
    {
        var should = Must with { Severity = RuleSeverity.Should };
        var evidence = Evidence([Review(10, 1, should, Must, should, Must), Review(20, 2, should, Linked(10, 2))]);
        var row = Assert.Single(ReliabilityConvergence.Project(evidence).RecurrenceCases);
        Assert.Equal("linked-recurrence", row.Disposition);
        Assert.Equal(1, row.FindingIndex);
        Assert.Equal(3, row.PriorFindingIndex);
        Assert.Equal(110, row.PriorReviewId);
        Assert.Equal(10, row.PriorReviewExecutionId);
    }

    [Theory]
    [InlineData("origin")]
    [InlineData("trigger")]
    [InlineData("failure")]
    [InlineData("wrong-target")]
    [InlineData("blank-target")]
    public void Link_requires_unresolved_origin_nonblank_current_case_and_exact_predecessor_target(string missing)
    {
        var linked = Linked(10);
        linked = missing switch
        {
            "origin" => linked with { Origin = "regression" },
            "trigger" => linked with { Recheck = linked.Recheck! with { Trigger = " " } },
            "failure" => linked with { Recheck = linked.Recheck! with { Failure = "" } },
            "wrong-target" => linked with { Recheck = linked.Recheck! with { PriorBlockerId = "R9-B1" } },
            _ => linked with { Recheck = linked.Recheck! with { PriorBlockerId = " " } },
        };
        var row = Assert.Single(ReliabilityConvergence.Project(Evidence([Review(10, 1, Must), Review(20, 2, linked)])).RecurrenceCases);
        Assert.Equal("no-linked-disposition", row.Disposition);
        Assert.Null(row.PriorFindingIndex);
    }

    [Fact]
    public void Two_current_musts_targeting_one_prior_are_ambiguous_even_if_one_has_invalid_origin()
    {
        var cases = ReliabilityConvergence.Project(Evidence([Review(10, 1, Must),
            Review(20, 2, Linked(10), Linked(10) with { Origin = "new" })])).RecurrenceCases;
        Assert.Equal(2, cases.Count);
        Assert.All(cases, c => Assert.Equal("ambiguous-link", c.Disposition));
    }

    [Theory]
    [InlineData("unreadable")]
    [InlineData("missing-approval")]
    [InlineData("inconsistent-approval")]
    [InlineData("unmatched")]
    [InlineData("duplicate-unnumbered")]
    [InlineData("missing-date")]
    [InlineData("missing-attempt")]
    public void Invalid_predecessor_is_a_barrier_not_an_unlinked_current_finding(string invalid)
    {
        var prior = Review(20, 2, Linked(10));
        prior = invalid switch
        {
            "unreadable" => prior with { Findings = null },
            "missing-approval" => prior with { Approved = null },
            "inconsistent-approval" => prior with { Approved = true },
            "unmatched" => prior with { HasMatchingExecution = false },
            "duplicate-unnumbered" => prior with { HasConflictingExecutionRows = true },
            "missing-date" => prior with { At = null },
            _ => prior with { Attempt = null },
        };
        var cases = ReliabilityConvergence.Project(Evidence([Review(10, 1, Must), prior, Review(30, 3, Linked(10))])).RecurrenceCases;
        Assert.Equal(2, cases.Count);
        Assert.Equal("unavailable-review", cases[0].Disposition);
        Assert.Null(cases[0].FindingIndex);
        Assert.Equal("unavailable-predecessor", cases[1].Disposition);
        Assert.Equal(20, cases[1].PriorReviewExecutionId);
    }

    [Fact]
    public void Missing_review_verdict_dispatch_blocks_link_to_older_review_without_fabricated_review_case()
    {
        var evidence = Evidence([Review(10, 1, Must), Review(30, 3, Linked(10))], additional: [Execution(20, 2, "review")]);
        var row = Assert.Single(ReliabilityConvergence.Project(evidence).RecurrenceCases);
        Assert.Equal("unavailable-predecessor", row.Disposition);
        Assert.Null(row.PriorReviewId);
        Assert.Equal(20, row.PriorReviewExecutionId);
    }

    [Fact]
    public void Duplicate_review_rows_exclude_each_current_row_and_block_the_next_review()
    {
        var duplicate = Review(20, 2, Linked(10));
        var cases = ReliabilityConvergence.Project(Evidence([Review(10, 1, Must), duplicate,
            duplicate with { Id = 121 }, Review(30, 3, Linked(20))])).RecurrenceCases;
        Assert.Equal(3, cases.Count);
        Assert.All(cases.Take(2), row => { Assert.Equal("unavailable-review", row.Disposition); Assert.Null(row.FindingIndex); });
        Assert.Equal("unavailable-predecessor", cases[2].Disposition);
    }

    [Theory]
    [InlineData("timestamp")]
    [InlineData("timestamp-after-end")]
    [InlineData("attempt")]
    [InlineData("execution-run")]
    [InlineData("execution-state")]
    [InlineData("execution-task")]
    [InlineData("execution-attempt")]
    [InlineData("execution-interval")]
    public void Review_execution_order_timestamp_attempt_and_identity_must_agree(string invalid)
    {
        var evidence = Evidence([Review(10, 1, Must), Review(20, 2, Linked(10))]);
        if (invalid is "timestamp" or "timestamp-after-end")
            evidence = evidence with { OrdinaryReviews = [evidence.OrdinaryReviews[0], evidence.OrdinaryReviews[1] with
            {
                At = invalid == "timestamp" ? Epoch : evidence.Legacy.Executions[1].FinishedAt!.Value.AddSeconds(1),
            }] };
        else if (invalid == "attempt")
            evidence = Evidence([Review(10, 1, Must), Review(20, 1, Linked(10))]);
        else
        {
            var current = evidence.Legacy.Executions[1];
            current = invalid switch
            {
                "execution-run" => current with { RunId = 2 },
                "execution-state" => current with { State = ExecutionState.Failed },
                "execution-task" => current with { Task = 2 },
                "execution-attempt" => current with { Attempt = 3 },
                _ => current with { FinishedAt = current.StartedAt.AddSeconds(-1) },
            };
            evidence = evidence with { Legacy = evidence.Legacy with { Executions = [evidence.Legacy.Executions[0], current] } };
        }
        var row = Assert.Single(ReliabilityConvergence.Project(evidence).RecurrenceCases);
        Assert.NotEqual("linked-recurrence", row.Disposition);
    }

    [Fact]
    public void Initial_approval_with_must_is_excluded_and_unattributed_review_keeps_only_known_refs()
    {
        var evidence = Evidence([Review(10, 1, Must) with { Approved = true }]) with { UnattributedOrdinaryReviewIds = [900] };
        var cases = ReliabilityConvergence.Project(evidence).RecurrenceCases;
        Assert.Equal(2, cases.Count);
        var unattributed = cases.Single(c => c.ReviewId == 900);
        Assert.Null(unattributed.TaskNumber);
        Assert.Null(unattributed.ReviewExecutionId);
        Assert.Equal("unattributed-review", unattributed.Disposition);
        Assert.Equal("unavailable-review", cases.Single(c => c.ReviewId == 110).Disposition);
    }

    [Theory]
    [InlineData("tree-A", "unchanged", null, "unchanged-candidate")]
    [InlineData("tree-B", "changed", "private bounded diff", "changed-candidate")]
    [InlineData("tree-B", "unavailable", null, "changed-candidate")]
    public void Complete_blocked_source_ids_contrast_identical_and_changed_tracked_candidates(
        string tree, string comparison, string? delta, string expected)
    {
        var projection = ReliabilityConvergence.Project(Pair(currentTree: tree, comparison: comparison, delta: delta));
        Assert.Equal(2, projection.RepairCases.Count);
        Assert.Equal("missing-prior-repair", projection.RepairCases[0].Disposition);
        var row = projection.RepairCases[1];
        Assert.Equal(expected, row.Disposition);
        Assert.Equal(20, row.PriorExecutionId);
        Assert.Equal(10, row.SourceReviewExecutionId);
        Assert.Equal(200, row.PriorFeedbackId);
        Assert.Equal(300, row.FeedbackId);
    }

    [Theory]
    [InlineData("tree-A", "unchanged-candidate")]
    [InlineData("tree-B", "changed-candidate")]
    public void Pure_unfinished_complete_ids_and_null_comparison_are_valid_producer_evidence(string tree, string expected)
    {
        var evidence = Pair(unfinished: true, currentTree: tree);
        Assert.All(evidence.FeedbackRows, f => { Assert.Null(f.Stored.Feedback.BlockedIds); Assert.Null(f.Stored.Feedback.BlockedComparison); });
        Assert.Equal(expected, Last(evidence).Disposition);
    }

    [Fact]
    public void Repeated_complete_blocked_pair_requires_the_producers_comparison_field()
    {
        Assert.Equal("contradictory-comparison", Last(Pair(comparison: null)).Disposition);
    }

    [Fact]
    public void Unfinished_to_first_blocked_transition_can_legitimately_have_null_comparison()
    {
        var evidence = Pair() with
        {
            FeedbackRows = [Feedback(200, 2, "tree-A", unfinished: true), Feedback(300, 3, "tree-A")],
        };
        Assert.Equal("unchanged-candidate", Last(evidence).Disposition);
    }

    [Theory]
    [InlineData(null, "tree-A")]
    [InlineData("tree-A", null)]
    [InlineData(" ", "tree-A")]
    public void Missing_tree_remains_unknown_despite_unchanged_label(string? current, string? previous)
    {
        Assert.Equal("missing-snapshot", Last(Pair(currentTree: current, previousTree: previous, comparison: "unchanged")).Disposition);
    }

    [Fact]
    public void Review_stall_and_unchanged_label_alone_cannot_replace_candidate_snapshots()
    {
        var evidence = Pair(currentTree: null, previousTree: null, comparison: "unchanged");
        evidence = evidence with { FeedbackRows = evidence.FeedbackRows.Select(row => row with
        {
            Stored = row.Stored with { Feedback = row.Stored.Feedback with
            {
                Stall = new(1, 2, 3, ["R10-B1", "R10-B2"], "private strategy", null),
            } },
        }).ToArray() };
        Assert.Equal("missing-snapshot", Last(evidence).Disposition);
    }

    [Fact]
    public void Mixed_blocked_unfinished_producer_omits_structured_unfinished_ids_so_subset_is_unknown()
    {
        var evidence = Pair();
        evidence = evidence with
        {
            FeedbackRows = [Feedback(200, 2, "tree-A", ids: ["R10-B1"]),
                Feedback(300, 3, "tree-A", comparison: "unchanged", ids: ["R10-B1"])],
        };
        Assert.All(evidence.FeedbackRows, row => Assert.Null(row.Stored.Feedback.UnfinishedIds));
        Assert.Equal("incomplete-open-set", Last(evidence).Disposition);
    }

    [Theory]
    [InlineData("R10-B1", "R10-B1")]
    [InlineData("R10-B1", " ")]
    [InlineData("R10-B1", "R9-B2")]
    public void Duplicate_blank_or_foreign_open_ids_do_not_establish_completeness(string first, string second)
    {
        var evidence = Pair() with { FeedbackRows = [Feedback(200, 2, "tree-A"), Feedback(300, 3, "tree-A", ids: [first, second])] };
        Assert.Equal("incomplete-open-set", Last(evidence).Disposition);
    }

    [Fact]
    public void Unfinished_subset_even_with_claimed_remaining_ids_is_not_complete()
    {
        var evidence = Pair(unfinished: true);
        var subset = Feedback(300, 3, "tree-A", unfinished: true, ids: ["R10-B1"]);
        subset = subset with { Stored = subset.Stored with { Feedback = subset.Stored.Feedback with { Details = "R10-B2 is also unfinished" } } };
        evidence = evidence with { FeedbackRows = [evidence.FeedbackRows[0], subset] };
        Assert.Equal("incomplete-open-set", Last(evidence).Disposition);
    }

    [Theory]
    [InlineData("changed", null, "tree-A")]
    [InlineData("unavailable", null, "tree-A")]
    [InlineData("unchanged", null, "tree-B")]
    [InlineData("unchanged", "private delta", "tree-A")]
    [InlineData("changed", null, "tree-B")]
    [InlineData(null, "private delta", "tree-B")]
    [InlineData("invented", null, "tree-A")]
    public void Contradictory_comparison_or_delta_is_unknown(string? comparison, string? delta, string tree)
    {
        Assert.Equal("contradictory-comparison", Last(Pair(currentTree: tree, comparison: comparison, delta: delta)).Disposition);
    }

    [Theory]
    [InlineData(true, "unchanged-candidate")]
    [InlineData(false, "intervening-rejection")]
    public void Correction_reservation_is_ignored_but_an_intervening_implementation_rejection_is_a_barrier(bool reservation, string expected)
    {
        var evidence = Pair();
        var extra = new ReliabilityFeedbackRow(250, new("implement", 1, AttemptFeedback.Create(3,
            reservation ? ReviewCheck.HandoffSource : "test", reservation ? "handoff-correction-requested" : "exit-code", "", "", [])));
        evidence = evidence with { FeedbackRows = [evidence.FeedbackRows[0], extra, evidence.FeedbackRows[1]] };
        Assert.Equal(expected, Last(evidence).Disposition);
        Assert.Equal(2, ReliabilityConvergence.Project(evidence).RepairCases.Count);
    }

    [Theory]
    [InlineData(false, 4)]
    [InlineData(false, null)]
    [InlineData(true, 4)]
    [InlineData(true, null)]
    public void Terminal_feedback_requires_matching_exact_persisted_and_json_attempts(bool previous, int? persistedAttempt)
    {
        var evidence = Pair();
        var rows = evidence.FeedbackRows.ToArray();
        var index = previous ? 0 : 1;
        rows[index] = rows[index] with { PersistedAttempt = persistedAttempt };
        Assert.Equal("unmatched-feedback", Last(evidence with { FeedbackRows = rows }).Disposition);
    }

    [Theory]
    [InlineData(true, "intervening-rejection")]
    [InlineData(false, "unchanged-candidate")]
    public void Mismatched_reservation_is_a_barrier_only_with_exact_task_attribution(bool exactTask, string expected)
    {
        var evidence = Pair();
        var reservation = new ReliabilityFeedbackRow(250, new("implement", 1, AttemptFeedback.Create(3,
            "task-review-handoff", "handoff-correction-requested", "", "", [])), exactTask) { PersistedAttempt = 4 };
        evidence = evidence with { FeedbackRows = [evidence.FeedbackRows[0], reservation, evidence.FeedbackRows[1]] };
        Assert.Equal(expected, Last(evidence).Disposition);
    }

    [Fact]
    public void Terminal_handoff_must_be_last_nonreservation_rejection_for_attempt()
    {
        var evidence = Pair();
        var extra = new ReliabilityFeedbackRow(301, new("implement", 1, AttemptFeedback.Create(3, "test", "exit-code", "", "", [])));
        evidence = evidence with { FeedbackRows = [.. evidence.FeedbackRows, extra] };
        Assert.Equal("intervening-rejection", Last(evidence).Disposition);
    }

    [Theory]
    [InlineData("source")]
    [InlineData("task")]
    [InlineData("attempt")]
    [InlineData("step")]
    [InlineData("exact-task")]
    [InlineData("source-name")]
    [InlineData("duplicate-terminal")]
    public void Terminal_feedback_requires_unique_exact_source_task_attempt_and_step(string invalid)
    {
        var evidence = Pair();
        var current = evidence.FeedbackRows[1];
        current = invalid switch
        {
            "source" => current with { Stored = current.Stored with { Feedback = current.Stored.Feedback with { ReviewExecutionId = 9 } } },
            "task" => current with { Stored = current.Stored with { Task = 2 } },
            "attempt" => current with { Stored = current.Stored with { Feedback = current.Stored.Feedback with { Attempt = 4 } } },
            "step" => current with { Stored = current.Stored with { Step = "verify-fix" } },
            "exact-task" => current with { HasExactTaskNumber = false },
            "source-name" => current with { Stored = current.Stored with { Feedback = current.Stored.Feedback with { Source = "other" } } },
            _ => current,
        };
        evidence = evidence with { FeedbackRows = invalid == "duplicate-terminal"
            ? [evidence.FeedbackRows[0], current, current with { Id = 301 }] : [evidence.FeedbackRows[0], current] };
        Assert.Equal("unmatched-feedback", Last(evidence).Disposition);
    }

    [Theory]
    [InlineData("current")]
    [InlineData("prior")]
    public void Reused_attempt_identity_cannot_bind_feedback_to_an_outer_execution(string duplicate)
    {
        var evidence = Pair();
        var attempt = duplicate == "current" ? 3 : 2;
        var reused = Execution(25, attempt);
        evidence = evidence with
        {
            Legacy = evidence.Legacy with { Executions = [.. evidence.Legacy.Executions, reused] },
            OuterExecutions = [.. evidence.OuterExecutions, new(1, attempt, 25)],
        };
        Assert.Equal("ambiguous-attempt", Last(evidence).Disposition);
    }

    [Theory]
    [InlineData("restart")]
    [InlineData("running")]
    [InlineData("stopped")]
    [InlineData("limited")]
    [InlineData("succeeded")]
    [InlineData("unfinished-interval")]
    [InlineData("backward-interval")]
    [InlineData("overlap")]
    [InlineData("wrong-run")]
    [InlineData("wrong-task")]
    [InlineData("wrong-attempt")]
    public void Interrupted_or_invalid_outer_pass_prevents_comparison(string invalid)
    {
        var evidence = Pair();
        var current = evidence.Legacy.Executions.Last();
        current = invalid switch
        {
            "restart" => current with { Error = "factory restarted" },
            "running" => current with { State = ExecutionState.Running },
            "stopped" => current with { State = ExecutionState.Stopped },
            "limited" => current with { State = ExecutionState.Limited },
            "succeeded" => current with { State = ExecutionState.Succeeded },
            "unfinished-interval" => current with { FinishedAt = null },
            "backward-interval" => current with { FinishedAt = current.StartedAt.AddSeconds(-1) },
            "overlap" => current with { StartedAt = Epoch.AddMinutes(20) },
            "wrong-run" => current with { RunId = 2 },
            "wrong-task" => current with { Task = 2 },
            _ => current with { Attempt = 4 },
        };
        evidence = evidence with { Legacy = evidence.Legacy with { Executions = [.. evidence.Legacy.Executions.Take(2), current] } };
        Assert.Equal("interrupted-repair", Last(evidence).Disposition);
    }

    [Fact]
    public void Restarted_prior_pass_is_also_unknown_and_never_skipped_for_an_older_snapshot()
    {
        var evidence = Pair();
        evidence = evidence with { Legacy = evidence.Legacy with { Executions = evidence.Legacy.Executions.Select(e =>
            e.Id == 20 ? e with { Error = "factory restarted" } : e).ToArray() } };
        Assert.Equal("interrupted-repair", Last(evidence).Disposition);
    }

    [Fact]
    public void Different_latest_source_review_cannot_compare_across_sources()
    {
        var evidence = Evidence([Review(10, 1, Must, Must), Review(25, 2, Must, Must)],
            [Execution(20, 2), Execution(30, 3)], [Feedback(200, 2, "tree-A"),
                Feedback(300, 3, "tree-A") with { Stored = new("implement", 1,
                    Feedback(300, 3, "tree-A", ids: ["R25-B1", "R25-B2"]).Stored.Feedback with { ReviewExecutionId = 25 }) }]);
        var row = Last(evidence);
        Assert.Equal("missing-prior-repair", row.Disposition);
        Assert.Equal(25, row.SourceReviewExecutionId);
    }

    [Theory]
    [InlineData("unreadable")]
    [InlineData("duplicate")]
    [InlineData("unnumbered-duplicate")]
    [InlineData("missing-verdict")]
    [InlineData("approval")]
    public void Invalid_latest_source_is_a_barrier_to_older_source_snapshots(string invalid)
    {
        var evidence = Pair();
        var source = Review(25, 2, Must, Must);
        var rows = invalid switch
        {
            "unreadable" => new[] { evidence.OrdinaryReviews[0], source with { Findings = null } },
            "duplicate" => [evidence.OrdinaryReviews[0], source, source with { Id = 126 }],
            "unnumbered-duplicate" => [evidence.OrdinaryReviews[0], source with { HasConflictingExecutionRows = true }],
            "approval" => [evidence.OrdinaryReviews[0], Review(25, 2)],
            _ => [evidence.OrdinaryReviews[0]],
        };
        evidence = Evidence(rows, [Execution(20, 2), Execution(30, 3)], evidence.FeedbackRows,
            invalid == "missing-verdict" ? [Execution(25, 2, "review")] : []);
        Assert.Equal("unavailable-source-review", Last(evidence).Disposition);
        Assert.Equal(25, Last(evidence).SourceReviewExecutionId);
    }

    [Fact]
    public void Missing_prefix_and_legacy_attempt_two_are_unknown_but_initial_attempt_one_is_not_a_repair()
    {
        Assert.Equal("missing-prior-repair", Last(Evidence([Review(10, 1, Must, Must)], [Execution(30, 3)],
            [Feedback(300, 3, "tree-A")])).Disposition);
        var legacy = ReliabilityConvergence.Project(Evidence(passes: [Execution(10, 1), Execution(20, 2)]));
        Assert.Equal("missing-source-review", Assert.Single(legacy.RepairCases).Disposition);
        Assert.Empty(legacy.RecurrenceCases);
        Assert.Empty(ReliabilityConvergence.Project(Evidence()).RepairCases);
        Assert.Empty(ReliabilityConvergence.Project(Evidence()).RecurrenceCases);
    }

    [Fact]
    public void Nonconsecutive_adjacent_attempts_do_not_compare()
    {
        var evidence = Evidence([Review(10, 1, Must, Must)], [Execution(20, 2), Execution(30, 4)],
            [Feedback(200, 2, "tree-A"), Feedback(300, 4, "tree-A")]);
        Assert.Equal("ambiguous-attempt", Last(evidence).Disposition);
    }

    [Fact]
    public void Known_panel_tasks_are_excluded_but_ordinary_final_suite_repair_tasks_remain_eligible()
    {
        var evidence = Pair();
        var panel = Task with { FixRound = 1 };
        var panelEvidence = evidence with { ExactlyNumberedTasks = [panel], Legacy = evidence.Legacy with { Tasks = [panel] } };
        Assert.Empty(ReliabilityConvergence.Project(panelEvidence).RecurrenceCases);
        Assert.Empty(ReliabilityConvergence.Project(panelEvidence).RepairCases);
        var ordinary = Task with { Evidence = new("", "condition", "expected") };
        Assert.Equal("unchanged-candidate", Last(evidence with { ExactlyNumberedTasks = [ordinary] }).Disposition);
    }

    [Fact]
    public void Projection_is_read_only_and_exports_only_safe_ids_indices_and_constant_dispositions()
    {
        var evidence = Pair(currentTree: "tree-B", comparison: "changed", delta: "private diff");
        var before = JsonSerializer.Serialize(evidence);
        var projection = ReliabilityConvergence.Project(evidence);
        Assert.Equal(before, JsonSerializer.Serialize(evidence));
        var exported = JsonSerializer.Serialize(projection);
        foreach (var secret in new[] { "private", "tree-A", "tree-B", "a.cs", "impediment", "description", "model" })
            Assert.DoesNotContain(secret, exported);
        Assert.Equal(JsonSerializer.Serialize(projection), JsonSerializer.Serialize(ReliabilityConvergence.Project(evidence)));
    }
}
