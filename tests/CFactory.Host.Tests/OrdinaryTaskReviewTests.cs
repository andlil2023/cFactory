using CFactory.Core.Tests;

namespace CFactory.Host.Tests;

// The factory runs this assembly; the focused Core contract tests also run independently there.
public sealed class OrdinaryTaskReviewTests
{
    [Theory]
    [InlineData("split", "AC1", true)]
    [InlineData("split", "AC2", false)]
    [InlineData("split", "AC99", false)]
    [InlineData("whole", "AC2", true)]
    [InlineData("singleton", "AC2", true)]
    [InlineData("no-spec", "AC1", false)]
    [InlineData("final-fix", "AC99", true)]
    public Task Stored_review_respects_task_scope(string scope, string criterion, bool blocks) =>
        new ReviewCheckTests().Only_applicable_specification_criteria_ground_first_task_review_blockers(scope, criterion, blocks);

    [Theory]
    [InlineData(false, "must", "NAMING", "naming", true)]
    [InlineData(false, "should", "SERVER/grpc", "server/grpc", false)]
    [InlineData(true, "must", "NAMING", "naming", true)]
    [InlineData(true, "should", "SERVER/grpc", "server/grpc", false)]
    public void Supplied_rule_severity_and_canonical_id_win(bool repair, string severity, string cited, string canonical, bool approves) =>
        new ReviewVerdictTests().A_supplied_rule_wins_even_with_a_scoped_criterion_or_late_label(repair, severity, cited, canonical, approves);

    [Fact]
    public void An_ungrounded_must_parses_as_advice() => new ReviewVerdictTests().A_bare_object_parses();

    [Fact]
    public void An_unknown_rule_cannot_block_on_its_own() =>
        new ReviewVerdictTests().An_unknown_rule_id_does_not_ground_a_must_but_is_kept_as_written();

    [Theory]
    [InlineData("regression", """{"trigger":"Save an edited order","failure":"Reload shows the old total"}""", false)]
    [InlineData("regression", "null", true)]
    [InlineData("regression", """{"trigger":"Save an edited order","failure":" "}""", true)]
    [InlineData("late", """{"trigger":"Save an edited order","failure":"Reload shows the old total"}""", true)]
    public void A_regression_label_needs_concrete_evidence(string origin, string scenario, bool approves) =>
        new ReviewVerdictTests().A_first_review_regression_requires_a_trigger_and_a_failure(origin, scenario, approves);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task Malformed_regression_evidence_preserves_the_supplied_rule_decision(bool supplied) =>
        new ReviewCheckTests().Malformed_optional_regression_evidence_does_not_override_rule_grounding(supplied);

    [Fact]
    public Task Advisory_only_approves_without_retry() =>
        new RunSchedulerTests().An_ungrounded_must_is_saved_as_advice_without_a_retry();

    [Fact]
    public Task A_mixed_review_saves_both_but_passes_only_blockers_to_repair() =>
        new RunSchedulerTests().A_mixed_review_saves_advice_but_only_blockers_enter_the_repair_checklist();

    [Fact]
    public Task An_unreadable_verdict_gets_a_read_only_rerun_with_linked_metadata() =>
        new RunSchedulerTests().An_unreadable_verdict_is_reviewed_once_more();

    [Fact]
    public Task A_cross_task_repeat_label_does_not_turn_advice_into_a_blocker() =>
        new ReviewCheckTests().Task_history_labels_do_not_change_the_decision(true, "should", true, "repeat");
}
