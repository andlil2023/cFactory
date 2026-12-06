using Bunit;
using CFactory.Contracts;
using CFactory.Dashboard.Components;

namespace CFactory.Dashboard.Tests;

public class ExecutionsBlockTests : BunitContext
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static ExecutionDto Execution(long id, string stage, string role, string model, string state = "Succeeded",
        int input = 0, int output = 0, string? error = null, int attempt = 1) =>
        new(id, 7, stage, role, model, state, T0, T0.AddMinutes(1), input, output, error, attempt);

    private IRenderedComponent<ExecutionsBlock> RenderBlock(params ExecutionDto[] executions) =>
        Render<ExecutionsBlock>(p => p.Add(c => c.Executions, executions));

    [Fact]
    public void Separates_measured_agent_and_verification_time_without_double_counting_replayed_events()
    {
        var timing = new VerificationProgress();
        var check = new OutputEventDto(1, 2, T0, "task-check-ms", "3500");
        timing.Observe(new(1, 1, T0, "agent-work-ms", "20200"));
        timing.Observe(check); timing.Observe(check);
        timing.Observe(new(1, 4, T0, "test-runner-ms", "2700"));
        timing.Observe(new(1, 3, T0, "task-check-ms", "1500"));
        var cut = Render<ExecutionsBlock>(p => p.Add(c => c.Executions, [Execution(1, "implement", "implement", "model")]).Add(c => c.Timing, timing));
        Assert.Contains("0:20.2", Rows(cut)[0]);
        Assert.Contains("0:05.0", Rows(cut)[0]);
        Assert.Contains("0:02.7", Rows(cut)[0]);
    }

    private static string[][] Rows(IRenderedComponent<ExecutionsBlock> cut) =>
        [.. cut.FindAll("table.exec-table tbody tr").Select(r => r.QuerySelectorAll("td").Select(c => c.TextContent.Trim()).ToArray())];

    [Fact]
    public void The_block_lists_executions_in_order_with_stage_model_and_tokens()
    {
        var cut = RenderBlock(
            Execution(12, "implement", "implement", "opus", input: 25000, output: 3100),
            Execution(11, "investigate", "investigate", "sonnet", input: 1200, output: 340));

        Assert.Equal("Executions", cut.Find("section.executions[data-section=\"executions\"] h2").TextContent);
        Assert.Equal(["Stage", "Attempt", "Role", "Model", "State", "Duration", "Input tokens", "Output tokens"],
            cut.FindAll("table.exec-table th").Select(h => h.TextContent));
        var rows = Rows(cut);
        Assert.Equal(2, rows.Length);
        // counts group thousands with a no-break space, as the run's token total does
        Assert.Equal(["investigate", "1", "investigate", "sonnet", "Succeeded", "1:00", "1 200", "340"], rows[0]);
        Assert.Equal(["implement", "1", "implement", "opus", "Succeeded", "1:00", "25 000", "3 100"], rows[1]);
    }

    [Fact]
    public void A_retry_factory_execution_is_listed_like_other_factory_executions()
    {
        var cut = RenderBlock(Execution(5, "retry", "factory", ""));

        var rows = Rows(cut);
        Assert.Single(rows);
        Assert.Equal("retry", rows[0][0]);
        Assert.Equal("factory", rows[0][2]);
    }

    [Fact]
    public void A_running_execution_counts_up_with_the_page_clock()
    {
        var running = Execution(1, "implement", "implement", "opus", "Running") with { FinishedAt = null };
        var cut = Render<ExecutionsBlock>(p => p
            .Add(c => c.Executions, new[] { running })
            .Add(c => c.Now, T0.AddSeconds(5))
            .Add(c => c.RunState, "Running"));
        Assert.Equal("0:05", Rows(cut)[0][5]);

        cut.Render(p => p
            .Add(c => c.Executions, new[] { running })
            .Add(c => c.Now, T0.AddSeconds(3725))
            .Add(c => c.RunState, "Running"));
        Assert.Equal("1:02:05", Rows(cut)[0][5]);
    }

    [Fact]
    public void An_unfinished_execution_in_a_stopped_run_shows_a_dash()
    {
        var open = Execution(1, "implement", "implement", "opus", "Failed") with { FinishedAt = null };
        var cut = Render<ExecutionsBlock>(p => p
            .Add(c => c.Executions, new[] { open })
            .Add(c => c.RunState, "Failed"));
        Assert.Equal("—", Rows(cut)[0][5]);
    }

    [Theory]
    [InlineData(5, "0:05")]
    [InlineData(3599, "59:59")]
    [InlineData(3600, "1:00:00")]
    [InlineData(43384, "12:03:04")]
    [InlineData(-10, "0:00")]
    public void Execution_duration_uses_the_run_format(int seconds, string expected)
    {
        var e = Execution(1, "s", "r", "m") with { FinishedAt = T0.AddSeconds(seconds) };
        Assert.Equal(expected, RunFormat.Duration(e, T0));
    }

    [Fact]
    public void A_factory_step_shows_a_dash_for_the_model()
    {
        var cut = RenderBlock(Execution(3, "verify", "factory", ""));

        Assert.Equal("—", Rows(cut)[0][3]);
    }

    [Fact]
    public void The_error_column_is_shown_only_when_an_execution_failed()
    {
        var clean = RenderBlock(Execution(1, "implement", "implement", "opus"));
        Assert.DoesNotContain("Error", clean.FindAll("table.exec-table th").Select(h => h.TextContent));

        var failed = RenderBlock(
            Execution(1, "investigate", "investigate", "sonnet"),
            Execution(2, "implement", "implement", "opus", "Failed", error: "agent exploded", attempt: 2));
        Assert.Equal("Error", failed.FindAll("table.exec-table th").Last().TextContent);
        var rows = Rows(failed);
        Assert.Equal("", rows[0][^1]);
        Assert.Equal(["implement", "2", "implement", "opus", "Failed", "1:00", "0", "0", "agent exploded"], rows[1]);
    }

    [Fact]
    public void The_task_column_is_shown_only_when_asked()
    {
        var execution = Execution(1, "implement", "implement", "opus") with { Task = 2 };

        var without = RenderBlock(execution);
        Assert.DoesNotContain("Task", without.FindAll("table.exec-table th").Select(h => h.TextContent));

        var with = Render<ExecutionsBlock>(p => p.Add(c => c.Executions, new[] { execution }).Add(c => c.ShowTask, true));
        Assert.Equal(["Stage", "Task", "Attempt"], with.FindAll("table.exec-table th").Select(h => h.TextContent).Take(3));
        Assert.Equal(["implement", "2", "1"], Rows(with)[0].Take(3));
    }

    [Fact]
    public void An_execution_without_a_task_shows_a_dash()
    {
        var cut = Render<ExecutionsBlock>(p => p
            .Add(c => c.Executions, new[] { Execution(1, "investigate", "investigate", "sonnet") })
            .Add(c => c.ShowTask, true));

        Assert.Equal("—", Rows(cut)[0][1]);
    }

    [Fact]
    public void The_block_has_no_buttons()
    {
        var cut = RenderBlock(Execution(1, "implement", "implement", "opus"));

        Assert.Empty(cut.FindAll("button, form, input"));
    }
}
