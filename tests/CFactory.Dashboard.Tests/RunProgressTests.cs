using CFactory.Contracts;
using CFactory.Dashboard;

namespace CFactory.Dashboard.Tests;

public class RunProgressTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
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
        Assert.Equal("running", badges.Single(b => b.Label == "security · Round 2").Status);
        Assert.Equal("running", badges.Single(b => b.Label == "quality · Round 2").Status);
        Assert.Equal("passed-by-decision", badges.Single(b => b.Label == "acceptance · Round 2").Status);
        Assert.DoesNotContain(badges, b => b.Label.Contains("Round 1"));
    }

    [Fact]
    public void Foreign_executions_and_malformed_panel_stages_do_not_create_reviewer_badges()
    {
        var detail = Detail(Exec(1, "review:security#9", null) with { RunId = 8 },
            Exec(2, "review:quality#old", null), Exec(3, "review:#1", null),
            Exec(4, "review:acceptance#1", null));
        var badge = Assert.Single(RunProgress.From(Run(), detail, T0).Badges);
        Assert.Equal("acceptance · Round 1", badge.Label);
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
        Assert.Equal(["completed", "unjudged", "unjudged"], badges.Select(b => b.Status));
        detail = detail with { Reviews = [new(2, 2, "rejected", "findings", [], [], T0, 4)] };
        Assert.Equal("fail", RunProgress.From(Run(), detail, T0).Badges[1].Status);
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
