using CFactory.Contracts;
using CFactory.Dashboard;

namespace CFactory.Dashboard.Tests;

public class RunProgressTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    [Fact]
    public void Verification_interval_is_separate_from_enclosing_attempt_and_overlapping_review()
    {
        var implement = Exec() with { State = "Succeeded", FinishedAt = T0.AddMinutes(4) };
        var review = Exec(2, "review") with { StartedAt = T0.AddMinutes(3), State = "Succeeded", FinishedAt = T0.AddMinutes(4) };
        var detail = Detail(implement, review) with
        {
            Output = [new(1, 1, T0.AddMinutes(2), "system", "verify host-tests: dotnet test tests.csproj"),
                new(1, 2, T0.AddMinutes(3), "system", "verify host-tests: passed in 1:00")]
        };
        var progress = RunProgress.From(Run(), detail, T0.AddMinutes(9));
        var verification = Assert.Single(progress.Verifications);
        Assert.Equal("1:00", verification.Elapsed);
        Assert.Equal("4:00", verification.ExecutionElapsed);
        Assert.Equal("pass", verification.Status);
        Assert.Contains(progress.Badges, b => b.Label == "Verification" && b.Status == "pass");
        Assert.Empty(progress.Activities);
    }

    [Theory]
    [InlineData("assistant", 1, "implement")]
    [InlineData("verify", 1, "implement")]
    [InlineData("system", 2, "implement")]
    [InlineData("system", 1, "review")]
    public void Only_system_messages_on_the_relevant_implement_execution_establish_verification(string kind, long id, string stage)
    {
        var detail = Detail(Exec(stage: stage)) with
        { Output = [new(id, 1, T0, kind, "verify host-tests: dotnet test")] };
        var progress = RunProgress.From(Run(), detail, T0.AddMinutes(1));
        Assert.Empty(progress.Verifications);
        Assert.DoesNotContain(progress.Activities, a => a.Activity.Contains("Verifying"));
    }

    [Fact]
    public void System_start_identifies_cFactory_and_ticks_only_verification_interval()
    {
        var detail = Detail(Exec()) with
        { Output = [new(1, 1, T0.AddMinutes(2), "system", "verify host-tests: dotnet test")] };
        var progress = RunProgress.From(Run(), detail, T0.AddMinutes(3));
        Assert.Equal("cFactory — Verifying: host-tests", Assert.Single(progress.Activities).Activity);
        var verification = Assert.Single(progress.Verifications);
        Assert.Equal("1:00", verification.Elapsed);
        Assert.Equal("3:00", verification.ExecutionElapsed);
        Assert.Equal("running", verification.Status);
    }

    [Theory]
    [InlineData("passed in 1:00", "pass")]
    [InlineData("failed with exit code 1 after 1:00", "fail")]
    [InlineData("timed out after 1 min", "fail")]
    public void Result_ends_activity_and_missing_start_does_not_invent_timing(string message, string status)
    {
        var detail = Detail(Exec()) with
        { Output = [new(1, 2, T0.AddMinutes(3), "system", $"verify host-tests: {message}")] };
        var progress = RunProgress.From(Run(), detail, T0.AddMinutes(5));
        Assert.DoesNotContain(progress.Activities, a => a.Activity.Contains("Verifying"));
        var verification = Assert.Single(progress.Verifications);
        Assert.Null(verification.Elapsed);
        Assert.Equal(status, verification.Status);
        detail = detail with { Output = [new(1, 1, T0.AddMinutes(2), "system", "verify host-tests: dotnet test"), .. detail.Output] };
        Assert.Equal("1:00", Assert.Single(RunProgress.From(Run(), detail, T0.AddMinutes(5)).Verifications).Elapsed);
    }

    [Theory]
    [InlineData("Paused", "Running", "inactive")]
    [InlineData("Succeeded", "Running", "inactive")]
    [InlineData("Running", "Failed", "error")]
    [InlineData("Running", "Succeeded", "inactive")]
    public void Run_or_execution_end_without_result_stops_verification_without_fabricating_end_boundary(string state, string executionState, string status)
    {
        var run = Run(state);
        var detail = Detail(Exec() with { State = executionState }) with
        { Run = run, Output = [new(1, 1, T0, "system", "verify host-tests: dotnet test")] };
        var first = Assert.Single(RunProgress.From(run, detail, T0.AddMinutes(2)).Verifications);
        var later = Assert.Single(RunProgress.From(run, detail, T0.AddMinutes(9)).Verifications);
        Assert.Equal(status, first.Status);
        Assert.Null(first.Elapsed);
        Assert.Null(first.ExecutionElapsed);
        Assert.Equal(first, later);
    }

    [Fact]
    public void Backfill_deduplication_and_log_truncation_do_not_lose_or_reactivate_verification()
    {
        var tracker = new VerificationProgress();
        var start = new OutputEventDto(1, 1, T0.AddMinutes(2), "system", "verify host-tests: dotnet test");
        var end = new OutputEventDto(1, 3002, T0.AddMinutes(3), "system", "verify host-tests: passed in 1:00");
        tracker.Observe(end);
        tracker.Observe(start); // reconnect backfill can arrive after live output
        tracker.Observe(start);
        tracker.Observe(new(1, 3001, T0.AddMinutes(3), "system", "verify host-tests: 500 more lines not shown"));
        var progress = RunProgress.From(Run(), Detail(Exec()), T0.AddMinutes(4), tracker);
        Assert.Equal("1:00", Assert.Single(progress.Verifications).Elapsed);
        Assert.Equal("pass", Assert.Single(progress.Verifications).Status);
        Assert.DoesNotContain(progress.Activities, a => a.Activity.Contains("Verifying"));
        Assert.Empty(RunProgress.From(Run(), Detail(Exec(2)), T0, tracker).Verifications);
    }

    [Fact]
    public void Truncated_or_invalid_boundaries_do_not_manufacture_elapsed_time()
    {
        var detail = Detail(Exec()) with { Output = [
            new(1, 1, T0, "system", "verify truncated: dotnet … [truncated]"),
            new(1, 2, T0.AddMinutes(4), "system", "verify host-tests: dotnet test"),
            new(1, 3, T0.AddMinutes(3), "system", "verify host-tests: passed in 1:00")] };
        Assert.Null(Assert.Single(RunProgress.From(Run(), detail, T0.AddMinutes(5)).Verifications).Elapsed);
    }

    [Fact]
    public void Next_command_does_not_turn_missing_previous_result_into_success_or_overlapping_verification()
    {
        var detail = Detail(Exec()) with { Output = [
            new(1, 1, T0.AddMinutes(1), "system", "verify build: dotnet build"),
            new(1, 2, T0.AddMinutes(2), "system", "verify host-tests: dotnet test")] };
        var progress = RunProgress.From(Run(), detail, T0.AddMinutes(3));
        var build = progress.Verifications.Single(v => v.Name == "build");
        Assert.Equal("inactive", build.Status);
        Assert.Null(build.Elapsed);
        Assert.Equal("1:00", progress.Verifications.Single(v => v.Name == "host-tests").Elapsed);
        Assert.Equal("cFactory — Verifying: host-tests", Assert.Single(progress.Activities).Activity);
    }

    [Fact]
    public void Concurrent_verification_is_attributed_by_execution_and_old_attempt_is_not_reused()
    {
        var detail = Detail(Exec(), Exec(2, task: 5), Exec(3, "review")) with { Output = [
            new(1, 1, T0.AddMinutes(2), "system", "verify host-tests: dotnet test"),
            new(2, 1, T0.AddMinutes(1), "system", "verify host-tests: dotnet test"),
            new(2, 2, T0.AddMinutes(2), "system", "verify host-tests: failed with exit code 1 after 1:00"),
            new(3, 1, T0.AddMinutes(2), "system", "verify reviewer-only: dotnet test")] };
        var progress = RunProgress.From(Run(), detail, T0.AddMinutes(3));
        Assert.Equal(2, progress.Verifications.Count);
        Assert.Equal("running", progress.Verifications.Single(v => v.ExecutionId == 1).Status);
        Assert.Equal("fail", progress.Verifications.Single(v => v.ExecutionId == 2).Status);
        Assert.Contains(progress.Activities, a => a.ExecutionId == 1 && a.Activity == "cFactory — Verifying: host-tests");
        detail = detail with { Executions = [.. detail.Executions, Exec(4) with { Attempt = 3 }] };
        Assert.DoesNotContain(RunProgress.From(Run(), detail, T0.AddMinutes(3)).Verifications, v => v.ExecutionId == 1);
    }

    [Fact]
    public void Task_badges_follow_only_the_latest_attempt_and_not_an_interrupted_review()
    {
        var old = Exec(1, task: 1) with { State = "Succeeded", FinishedAt = T0 };
        var previous = Exec(2) with { State = "Limited", Attempt = 2, FinishedAt = T0 };
        var previousReview = Exec(3, "review") with { State = "Limited", Attempt = 2, FinishedAt = T0 };
        var resumed = Exec(4) with { Attempt = 2, StartedAt = T0.AddMinutes(1) };
        var detail = Detail(old, previous, previousReview, resumed) with { Output = [
            new(1, 1, T0, "system", "verify old: passed in 1:00"),
            new(4, 1, T0.AddMinutes(2), "system", "verify host-tests: dotnet test") ] };
        var badges = RunProgress.From(Run(), detail, T0.AddMinutes(3)).Badges;
        Assert.Equal(["Implementation", "Verification"], badges.Select(b => b.Label));
        Assert.Equal(["running", "running"], badges.Select(b => b.Status));
        var currentReview = Exec(5, "review") with { StartedAt = T0.AddMinutes(3) };
        detail = detail with { Executions = [.. detail.Executions, currentReview],
            Reviews = [new(2, 5, "rejected", "findings", [], [], T0, 4)] };
        badges = RunProgress.From(Run(), detail, T0.AddMinutes(4)).Badges;
        Assert.Equal("fail", badges.Single(b => b.Label == "Review").Status);
    }

    [Fact]
    public void Failed_task_before_pending_work_retains_only_its_results()
    {
        var run = Run("Failed");
        var ended = Exec(2) with { State = "Failed", FinishedAt = T0 };
        var detail = Detail(Exec(1, task: 1) with { State = "Succeeded", FinishedAt = T0 }, ended) with
        { Run = run, Tasks = [Task(1, 1, "Done"), Task(4, 2, "Failed"), Task(5, 2, "Pending")],
          Output = [new(2, 1, T0, "system", "verify host-tests: failed with exit code 1 after 1:00")] };
        var badges = RunProgress.From(run, detail, T0).Badges;
        Assert.Equal(["Implementation", "Verification"], badges.Select(b => b.Label));
        Assert.Equal(["error", "fail"], badges.Select(b => b.Status));
    }

    [Fact]
    public void Later_task_supersedes_final_review_and_queued_runs_hide_history()
    {
        var run = Run("Failed");
        var detail = Detail(Exec(1, "review:security#1", null) with { State = "Succeeded", FinishedAt = T0 },
            Exec(2) with { State = "Failed", FinishedAt = T0 }) with
        { Run = run, Tasks = [Task(4, 2, "Failed")],
          Evidence = new([], [], [new("security", null, 1, "pass", "", 1, [], [])]) };
        Assert.Equal("Implementation", Assert.Single(RunProgress.From(run, detail, T0).Badges).Label);
        var queued = Run("Queued");
        Assert.Empty(RunProgress.From(queued, detail with { Run = queued }, T0).Badges);
    }

    private static RunDto Run(string state = "Running") =>
        new(7, "pbi:42", "run", state, null, "sha", T0, T0, null, null, 0, 0);
    private static TaskDto Task(int n, int plan, string state) =>
        new(n, plan, $"Title {n}", "", [], [], state, 2, null, []);
    private static ExecutionDto Exec(long id = 1, string stage = "implement", int? task = 4) =>
        new(id, 7, stage, stage, "model", "Running", T0, null, 0, 0, null, 2, task);
    private static RunDetailDto Detail(params ExecutionDto[] executions) =>
        new(Run(), "", executions, [], Tasks: [Task(1, 1, "Done"), Task(2, 1, "Replaced"),
            Task(4, 2, "Running"), Task(5, 2, "Pending")]);

    [Fact]
    public void Replanned_task_uses_current_plan_position_not_task_number_or_all_stored_tasks()
    {
        var activity = Assert.Single(RunProgress.From(Run(), Detail(Exec()), T0.AddSeconds(65)).Activities);
        Assert.Equal(2, activity.TaskPosition);
        Assert.Equal(3, activity.TaskTotal);
        Assert.Equal("Title 4", activity.TaskTitle);
        Assert.Equal("Implementation / checks", activity.Activity);
        Assert.Equal(2, activity.Attempt);
        Assert.Equal("1:05", activity.ExecutionElapsed);
    }

    [Theory]
    [InlineData("Queued", "Queued")]
    [InlineData("Paused", "Paused")]
    [InlineData("Blocked", "Blocked")]
    [InlineData("ReviewFailed", "Review failed")]
    [InlineData("NeedsClarification", "Needs clarification")]
    [InlineData("Succeeded", "Succeeded")]
    [InlineData("Failed", "Failed")]
    [InlineData("Stopped", "Stopped")]
    public void Non_running_run_never_claims_an_unfinished_execution_is_active(string state, string label)
    {
        var detail = Detail(Exec()) with { Output = [new(1, 1, T0, "system", "implement")] };
        var progress = RunProgress.From(Run(state), detail, T0.AddHours(1));
        Assert.Equal(label, progress.State);
        Assert.Empty(progress.Activities);
        var later = RunProgress.From(Run(state), detail, T0.AddHours(2));
        Assert.Equal(label, later.State);
        Assert.Empty(later.Activities);
    }

    [Theory]
    [InlineData("investigate", "Investigation")]
    [InlineData("final-review", "Final review")]
    [InlineData("review:acceptance#2", "Final review")]
    [InlineData("prepare-workspace", "prepare-workspace")]
    public void Non_task_execution_does_not_borrow_a_running_tasks_title(string stage, string label)
    {
        var activity = Assert.Single(RunProgress.From(Run(), Detail(Exec(stage: stage, task: null)), T0).Activities);
        Assert.Equal(label, activity.Activity);
        Assert.Null(activity.TaskTitle);
        Assert.Null(activity.TaskPosition);
        Assert.Null(activity.TaskTotal);
    }

    [Fact]
    public void Nested_review_is_the_activity_not_the_enclosing_implement_execution()
    {
        var review = Exec(2, "review") with { StartedAt = T0.AddSeconds(20) };
        var activity = Assert.Single(RunProgress.From(Run(), Detail(Exec(), review), T0.AddSeconds(65)).Activities);
        Assert.Equal(2L, activity.ExecutionId);
        Assert.Equal("Task review", activity.Activity);
        Assert.Equal("Title 4", activity.TaskTitle);
        Assert.Equal("0:45", activity.ExecutionElapsed);
    }

    [Fact]
    public void Concurrent_unrelated_executions_remain_separate_without_summing_their_elapsed_time()
    {
        var other = Exec(2, "review", 5) with { StartedAt = T0.AddSeconds(20) };
        var activities = RunProgress.From(Run(), Detail(Exec(), other), T0.AddSeconds(65)).Activities;
        Assert.Equal(2, activities.Count);
        Assert.Equal(["1:05", "0:45"], activities.Select(a => a.ExecutionElapsed));
        Assert.Equal(["Title 4", "Title 5"], activities.Select(a => a.TaskTitle));
    }

    [Fact]
    public void A_review_for_another_attempt_does_not_hide_implementation()
    {
        var other = Exec(2, "review") with { Attempt = 1 };
        Assert.Equal(2, RunProgress.From(Run(), Detail(Exec(), other), T0).Activities.Count);
    }

    [Fact]
    public void Missing_task_data_does_not_invent_task_position_or_title()
    {
        var detail = Detail(Exec()) with { Tasks = null };
        var activity = Assert.Single(RunProgress.From(Run(), detail, T0).Activities);
        Assert.Null(activity.TaskPosition);
        Assert.Null(activity.TaskTotal);
        Assert.Null(activity.TaskTitle);
        Assert.Equal(2, activity.Attempt);
    }

    [Fact]
    public void Historical_or_foreign_executions_and_output_do_not_establish_activity()
    {
        var detail = Detail(Exec() with { State = "Succeeded", FinishedAt = T0 },
            Exec(2) with { RunId = 8 }, Exec(3) with { State = "Failed" }) with
        { Output = [new(1, 1, T0, "system", "implement")] };
        var progress = RunProgress.From(Run(), detail, T0.AddMinutes(1));
        Assert.Empty(progress.Activities);
        Assert.Equal("Current activity unavailable", progress.State);
        Assert.Empty(RunProgress.From(Run(), null, T0).Activities);
        Assert.Empty(RunProgress.From(Run(), detail with { Run = Run() with { Id = 8 } }, T0).Activities);
    }

    [Fact]
    public void Stale_detail_does_not_claim_previous_activity_during_a_refresh_or_resume()
    {
        var detail = Detail(Exec());
        Assert.Empty(RunProgress.From(Run() with { ExecutionCount = 2 }, detail, T0).Activities);
        Assert.Empty(RunProgress.From(Run() with { FinishedExecutionCount = 1 }, detail, T0).Activities);
        Assert.Empty(RunProgress.From(Run(), detail with { Run = Run("Paused") }, T0).Activities);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Missing_or_future_execution_start_does_not_manufacture_elapsed_time(bool missing)
    {
        var execution = Exec() with { StartedAt = missing ? default : T0.AddMinutes(1) };
        Assert.Null(Assert.Single(RunProgress.From(Run(), Detail(execution), T0).Activities).ExecutionElapsed);
    }

    [Fact]
    public void Panel_uses_current_round_and_matching_execution_but_retains_carried_decisions()
    {
        var detail = Detail(Exec(1, "review:security#1", null),
            Exec(2, "review:security#2", null), Exec(3, "review:quality#2", null)) with
        {
            Evidence = new([], [], [
                new("security", null, 1, "pass", "old", 1, [], []),
                new("security", null, 2, "fail", "wrong execution", 99, [], []),
                new("acceptance", null, 2, "passed-by-decision", "carried", 10, [], [])])
        };
        var badges = RunProgress.From(Run(), detail, T0).Badges;
        Assert.Equal(3, badges.Count);
        Assert.Equal("running", badges.Single(b => b.Label == "security").Status);
        Assert.Equal("running", badges.Single(b => b.Label == "quality").Status);
        Assert.Equal("passed-by-decision", badges.Single(b => b.Label == "acceptance").Status);
        Assert.DoesNotContain(badges, b => b.Label.Contains("Round 1"));
    }

    [Fact]
    public void Foreign_executions_and_malformed_panel_stages_do_not_create_reviewer_badges()
    {
        var detail = Detail(Exec(1, "review:security#9", null) with { RunId = 8 },
            Exec(2, "review:quality#old", null), Exec(3, "review:#1", null),
            Exec(4, "review:acceptance#1", null));
        var badge = Assert.Single(RunProgress.From(Run(), detail, T0).Badges);
        Assert.Equal("acceptance", badge.Label);
        Assert.Equal("running", badge.Status);
        Assert.Empty(RunProgress.From(Run(), detail with { Run = Run() with { Id = 8 } }, T0).Badges);
    }

    [Fact]
    public void Completed_reviews_are_unjudged_without_a_verdict_and_task_verdicts_match_attempts()
    {
        var detail = Detail(Exec() with { State = "Succeeded", FinishedAt = T0 },
            Exec(2, "review") with { State = "Succeeded", FinishedAt = T0 },
            Exec(3, "review:security#1", null) with { State = "Succeeded", FinishedAt = T0 }) with
        {
            Reviews = [new(1, 2, "approved", "old attempt", [], [], T0, 4)]
        };
        var badges = RunProgress.From(Run(), detail, T0).Badges;
        Assert.Equal("unjudged", Assert.Single(badges).Status); // final panel replaces task badges
        detail = detail with { Executions = detail.Executions.Where(e => e.Stage != "review:security#1").ToList(),
            Reviews = [new(2, 2, "rejected", "findings", [], [], T0, 4)] };
        Assert.Equal("fail", RunProgress.From(Run(), detail, T0).Badges.Single(b => b.Label == "Review").Status);
    }

    [Theory]
    [InlineData("Paused")]
    [InlineData("ReviewFailed")]
    [InlineData("Succeeded")]
    public void Non_running_panel_never_labels_unfinished_reviewers_running(string state)
    {
        var run = Run(state);
        var detail = Detail(Exec(1, "review:security#1", null)) with { Run = run };
        Assert.Equal("inactive", Assert.Single(RunProgress.From(run, detail, T0).Badges).Status);
    }

    [Fact]
    public void A_task_outside_the_current_plan_can_have_a_title_but_no_invented_position()
    {
        var activity = Assert.Single(RunProgress.From(Run(), Detail(Exec(stage: "replan", task: 2)), T0).Activities);
        Assert.Equal("Title 2", activity.TaskTitle);
        Assert.Null(activity.TaskPosition);
        Assert.Null(activity.TaskTotal);
        Assert.Equal("replan", activity.Activity);
    }
}
