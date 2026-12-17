using Bunit;
using CFactory.Contracts;
using CFactory.Dashboard.Components;

namespace CFactory.Dashboard.Tests;

public class TasksBlockTests : BunitContext
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static TaskDto Task(int number, string state, int plan = 1, string title = "a task", string[]? criteria = null,
        int attempts = 1, string? sha = null) =>
        new(number, plan, title, "description", criteria ?? [], [], state, attempts, sha, []);

    private static ReplanDto Replan(int failed, bool solvable = true, string reason = "too big", string[]? met = null, int plan = 2) =>
        new(plan, failed, solvable, reason, met ?? [], T0);

    private IRenderedComponent<TasksBlock> RenderBlock(IReadOnlyList<TaskDto> tasks, IReadOnlyList<ReplanDto>? replans = null) =>
        Render<TasksBlock>(p => p.Add(c => c.Tasks, tasks).Add(c => c.Replans, replans));

    private static string[][] Rows(IRenderedComponent<TasksBlock> cut) =>
        [.. cut.FindAll("table tbody tr").Select(r => r.QuerySelectorAll("td").Select(c => c.TextContent.Trim()).ToArray())];

    [Fact]
    public void The_block_lists_every_task_in_number_order()
    {
        var cut = RenderBlock([
            Task(3, "Pending", attempts: 0),
            Task(1, "Done", criteria: ["AC1", "AC2"], attempts: 2, sha: "0123456789abcdef"),
            Task(2, "Running", title: "second")]);

        Assert.NotNull(cut.Find("section.tasks[data-section=tasks]"));
        Assert.Equal(["#", "Task", "Criteria", "State", "Attempts", "Commit"], cut.FindAll("table th").Select(h => h.TextContent));
        var rows = Rows(cut);
        Assert.Equal(["1", "a task", "AC1 AC2", "Done", "2", "0123456"], rows[0]);
        Assert.Equal(["2", "second", "—", "Running", "1", "—"], rows[1]);
        Assert.Equal(["3", "a task", "—", "Pending", "0", "—"], rows[2]);
    }

    [Fact]
    public void Assigned_goals_are_obligations_and_unknown_authority_is_not_a_pass()
    {
        var task = Task(1, "Running", criteria: ["AC1", "AC2"]) with
        {
            Goals = new(12, [new("AC1", "Handle input", "Test", "unit test"), new("AC2", null, null, null)])
        };
        var cut = RenderBlock([task]);
        var goals = cut.Find(".task-goals").TextContent;
        Assert.Contains("Handle input", goals);
        Assert.Contains("Unknown", goals);
        Assert.Contains("not evidence", goals);
        cut.Render(p => p.Add(c => c.Tasks, new[] { Task(2, "Pending") }));
        Assert.Empty(cut.FindAll(".task-goals"));
        Assert.DoesNotContain("Handle input", cut.Markup);
    }

    [Fact]
    public void An_already_satisfied_task_is_distinct_from_a_committed_task()
    {
        var evidence = new SatisfactionEvidenceDto("AC1", "src/a.cs", 1, "behavior", "suite", "tests/a.cs", 2, "test");
        var task = Task(1, "Done") with { AlreadySatisfied = new SatisfactionDto(12, "abcdef", [evidence], [evidence]) };
        var row = Assert.Single(Rows(RenderBlock([task])));
        Assert.Equal("Already satisfied (verified)", row[3]);
        Assert.Equal("No commit", row[5]);
    }

    [Fact]
    public void A_blocked_task_shows_its_badge_dependency_and_reason_and_counts_in_the_size()
    {
        var blocked = Task(2, "Blocked", attempts: 0) with { BlockedOn = "serverAPI", BlockedReason = "needs the new version" };
        var cut = RenderBlock([Task(1, "Done"), blocked]);

        Assert.Equal("Blocked", cut.Find("td .task-blocked").TextContent);
        Assert.Equal("serverAPI", cut.Find(".task-dependency").TextContent);
        Assert.Contains("needs the new version", cut.Find(".task-blocked-reason").TextContent);
        Assert.Equal("1 of 2 done", cut.Find(".output-count").TextContent);
    }

    [Fact]
    public void Failed_and_replaced_tasks_are_muted()
    {
        var cut = RenderBlock([Task(1, "Failed"), Task(2, "Replaced"), Task(3, "Done"), Task(4, "Pending")]);

        var rows = cut.FindAll("table tbody tr");
        Assert.True(rows[0].ClassList.Contains("task-muted"));
        Assert.True(rows[1].ClassList.Contains("task-muted"));
        Assert.False(rows[2].ClassList.Contains("task-muted"));
        Assert.False(rows[3].ClassList.Contains("task-muted"));
    }

    [Fact]
    public void The_header_counts_done_of_the_current_plan()
    {
        var cut = RenderBlock([
            Task(1, "Done"), Task(2, "Failed"), Task(3, "Replaced"),
            Task(4, "Running", plan: 2), Task(5, "Pending", plan: 2)]);

        Assert.Contains("1 of 3 done", cut.Find(".output-header").TextContent);
    }

    [Fact]
    public void A_re_plan_line_names_the_failed_task_and_the_reason()
    {
        var cut = RenderBlock([Task(1, "Failed")], [Replan(2, reason: "needs a split")]);

        Assert.Equal(["Re-planned after task 2 failed: needs a split"], cut.FindAll(".task-replan").Select(l => l.TextContent));
    }

    [Fact]
    public void A_re_plan_that_cannot_be_solved_says_so()
    {
        var cut = RenderBlock([Task(1, "Failed")], [Replan(1, solvable: false, reason: "no way")]);

        Assert.Equal("Decision limits: not recorded", cut.Find(".task-replan-limits").TextContent);
        Assert.Equal(["Re-plan after task 1 failed: cannot be solved: no way"], cut.FindAll(".task-replan").Select(l => l.TextContent));
    }

    [Fact]
    public void Met_criteria_get_their_own_line()
    {
        var cut = RenderBlock([Task(1, "Failed")], [Replan(1, met: ["AC1", "AC3"])]);

        var lines = cut.FindAll(".task-replan").Select(l => l.TextContent).ToArray();
        Assert.Equal(2, lines.Length);
        Assert.Equal("Already met: AC1 AC3", lines[1]);
    }

    [Fact]
    public void The_block_starts_open_and_can_be_collapsed()
    {
        var cut = RenderBlock([Task(1, "Done"), Task(2, "Pending")]);
        Assert.Equal("true", cut.Find(".output-toggle").GetAttribute("aria-expanded"));
        Assert.NotEmpty(cut.FindAll("table"));

        cut.Find(".output-toggle").Click();
        Assert.Equal("false", cut.Find(".output-toggle").GetAttribute("aria-expanded"));
        Assert.Empty(cut.FindAll("table"));

        cut.Find(".output-toggle").Click();
        Assert.Equal("true", cut.Find(".output-toggle").GetAttribute("aria-expanded"));
        Assert.NotEmpty(cut.FindAll("table"));
    }

    [Fact]
    public void Collapsed_opt_in_is_initialized_once_and_preserves_user_choice_on_replan()
    {
        var cut = Render<TasksBlock>(p => p.Add(c => c.Tasks, new[] { Task(1, "Failed") })
            .Add(c => c.InitiallyCollapsed, true));
        Assert.Equal("false", cut.Find("button").GetAttribute("aria-expanded"));
        Assert.Empty(cut.FindAll("table"));
        cut.Find("button").Click();
        cut.Render(p => p.Add(c => c.Tasks, new[] { Task(1, "Failed"), Task(3, "Pending", plan: 2) })
            .Add(c => c.Replans, new[] { Replan(1, reason: "split") }).Add(c => c.InitiallyCollapsed, true));
        Assert.Equal("true", cut.Find("button").GetAttribute("aria-expanded"));
        Assert.Equal(2, Rows(cut).Length);
        Assert.Contains("split", cut.Find(".task-replan").TextContent);
        cut.Find("button").Click();
        Assert.Empty(cut.FindAll("table"));
    }

    [Fact]
    public void Text_from_the_agents_is_shown_as_text()
    {
        var long500 = new string('x', 500);
        var cut = RenderBlock([Task(1, "Failed", title: "<b>x</b>"), Task(2, "Pending", title: long500)],
            [Replan(1, reason: "<b>x</b>")]);

        Assert.Empty(cut.FindAll("b"));
        Assert.Equal("<b>x</b>", Rows(cut)[0][1]);
        Assert.Equal(long500, Rows(cut)[1][1]);
        Assert.Contains("failed: <b>x</b>", cut.Find(".task-replan").TextContent);
    }
}
