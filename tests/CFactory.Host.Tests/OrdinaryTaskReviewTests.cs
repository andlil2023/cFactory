using CFactory.Core.Tests;
using CFactory.Workspaces;
using CFactory.Workspaces.Tests;

namespace CFactory.Host.Tests;

// The factory runs this assembly; the focused Core contract tests also run independently there.
public sealed class OrdinaryTaskReviewTests
{
    [Theory]
    [InlineData("split", "criterion must be a specification ID assigned to the current task")]
    [InlineData("whole", "criterion may be any applicable specification ID")]
    [InlineData("singleton", "criterion may be any applicable specification ID")]
    [InlineData("no-spec", "no criterion ID can ground a blocker")]
    [InlineData("unscoped-no-spec", "no criterion ID can ground a blocker")]
    public void First_review_prompt_requests_only_grounded_blockers(string scopeKind, string expectedScope) =>
        new ReviewPromptTests().First_ordinary_review_asks_for_grounded_findings(scopeKind, expectedScope);

    [Fact]
    public void Repair_prompt_distinguishes_empty_delta_from_missing_baseline() =>
        new ReviewPromptTests().Repair_review_gets_the_delta_as_data_and_distinguishes_missing_from_empty();

    [Fact]
    public Task Final_fix_dispatch_keeps_legacy_prompt_instead_of_ordinary_repair_guidance() =>
        new ReviewCheckTests().Repair_claims_never_attest_to_unrun_checks_and_fix_rounds_keep_their_existing_contract(true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Panel_roles_keep_their_round_guidance(bool acceptance) =>
        new ReviewRoundGuidanceTests().Panel_roles_keep_frame_focus_and_decisions_on_both_rounds(acceptance);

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
    [InlineData("must", "NAMING", "naming", true)]
    [InlineData("should", "SERVER/grpc", "server/grpc", false)]
    public void Supplied_rule_severity_and_canonical_id_win(string severity, string cited, string canonical, bool approves) =>
        new ReviewVerdictTests().A_supplied_rule_wins_even_with_a_scoped_criterion_or_late_label(severity, cited, canonical, approves);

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
        new ReviewCheckTests().Task_history_labels_do_not_change_the_decision(true, "must", true, "repeat");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Repair_uses_the_unclipped_delta_on_initial_review_and_rerun(bool rerun) =>
        new ReviewCheckTests().Repair_uses_only_changed_post_image_lines_even_on_verdict_rerun(rerun);

    [Theory]
    [InlineData("empty", "late", false)]
    [InlineData("null", "unknown", false)]
    [InlineData("stale", "unknown", false)]
    [InlineData("other-task", "unknown", false)]
    [InlineData("no-path", "unknown", false)]
    [InlineData("invalid-path", "unknown", false)]
    [InlineData("bad-line", "unknown", false)]
    [InlineData("binary", "unknown", false)]
    [InlineData("truncated", "unknown", false)]
    [InlineData("bare-label", "unknown", false)]
    [InlineData("scoped-criterion", "unknown", true)]
    [InlineData("criterion-out-of-scope", "unknown", false)]
    public Task Missing_evidence_is_not_an_empty_delta(string kind, string origin, bool blocks) =>
        new ReviewCheckTests().Repair_evidence_distinguishes_empty_delta_from_unknown_mapping(kind, origin, blocks);

    [Theory]
    [InlineData("partial", true)]
    [InlineData("no-baseline", true)]
    [InlineData("no-current-case", false)]
    [InlineData("older-review", false)]
    [InlineData("not-a-blocker", false)]
    [InlineData("resolved", false)]
    public Task Prior_blockers_need_current_evidence_and_an_actual_reference(string kind, bool blocks) =>
        new ReviewCheckTests().Only_a_currently_verified_prior_blocker_survives_on_untouched_lines(kind, blocks);

    [Fact]
    public Task Repair_tracks_post_image_line_numbers_after_deletion() =>
        new ReviewCheckTests().Repair_line_numbers_are_from_the_post_image_after_a_deletion();

    [Theory]
    [InlineData(true, "late")]
    [InlineData(false, "unknown")]
    public Task Unmappable_sections_preserve_positive_text_coordinates(bool isolatable, string contextOrigin) =>
        new ReviewCheckTests().Unmappable_sections_preserve_positive_text_coordinates(isolatable, contextOrigin);

    [Fact]
    public async Task Repair_git_diff_keeps_standard_prefixes_and_maps_text_next_to_a_binary_edit()
    {
        using var repo = new TempRepo("a.cs");
        repo.Git("config", "diff.noprefix", "true");
        repo.Git("config", "diff.mnemonicPrefix", "false");
        repo.Git("config", "diff.context", "3");
        var provider = new GitWorkspaceProvider();
        var workspace = await provider.CreateAsync(repo.Path, "main", repo.WorktreePath("repair"), "repair", default);
        var file = Path.Combine(workspace.Path, "a.cs");
        var binary = Path.Combine(workspace.Path, "assets b", "logo.png");
        Directory.CreateDirectory(Path.GetDirectoryName(binary)!);
        File.WriteAllBytes(binary, new byte[] { 0, 1 });
        var lines = Enumerable.Range(1, 24).Select(n => $"line {n}").ToArray();
        File.WriteAllText(file, string.Join('\n', lines) + "\n");
        var first = await provider.ReviewDiffAsync(workspace, null, default);
        Assert.NotNull(first.Tree);

        lines[19] = "line 20 edited";
        File.WriteAllText(file, string.Join('\n', lines) + "\n");
        File.WriteAllBytes(binary, new byte[] { 0, 2 });
        var next = await provider.ReviewDiffAsync(workspace, first.Tree, default);

        Assert.Contains("diff --git a.cs a.cs", next.Full);
        Assert.NotNull(next.Repair);
        Assert.Contains("diff --git a/a.cs b/a.cs", next.Repair);
        Assert.Contains("diff --git a/assets b/logo.png b/assets b/logo.png", next.Repair);
        await ReviewCheckTests.RepairAssertions.AssertTextRepairCoordinatesAsync(next.Repair, "late");
    }

    [Theory]
    [InlineData(1, null, "regression", true)]
    [InlineData(20, null, "unknown", false)]
    [InlineData(20, "AC1", "unknown", true)]
    public Task Added_file_bounds_distinguish_a_causal_edit_from_an_unusable_location(int line, string? criterion, string origin, bool blocks) =>
        new ReviewCheckTests().Added_file_bounds_distinguish_a_causal_edit_from_an_unusable_location(line, criterion, origin, blocks);

    [Theory]
    [InlineData(false, 1, null, "unknown", false)]
    [InlineData(false, 1, "AC1", "unknown", true)]
    [InlineData(true, 1, null, "regression", true)]
    [InlineData(true, 2, null, "unknown", false)]
    public Task Deleted_old_eof_bounds_the_post_image_after_counting_replacements(
        bool replace, int line, string? criterion, string origin, bool blocks) =>
        new ReviewCheckTests().Deleted_old_eof_bounds_the_post_image_after_counting_replacements(replace, line, criterion, origin, blocks);

    [Fact]
    public Task Supplied_rules_still_win_on_repair() =>
        new ReviewCheckTests().Supplied_rules_override_repair_classification_in_both_directions();

    [Fact]
    public Task Latest_repair_rejection_supersedes_the_prior_checklist() =>
        new RunSchedulerTests().Latest_rejection_supersedes_earlier_review_but_keeps_history();
}
