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

    private static string[][] Rows(IRenderedComponent<ExecutionsBlock> cut) =>
        [.. cut.FindAll("table.exec-table tbody tr").Select(r => r.QuerySelectorAll("td").Select(c => c.TextContent.Trim()).ToArray())];

    [Fact]
    public void The_block_lists_executions_in_order_with_stage_model_and_tokens()
    {
        var cut = RenderBlock(
            Execution(12, "implement", "implement", "opus", input: 25000, output: 3100),
            Execution(11, "investigate", "investigate", "sonnet", input: 1200, output: 340));

        Assert.Equal("Executions", cut.Find("section.executions[data-section=\"executions\"] h2").TextContent);
        Assert.Equal(["Stage", "Attempt", "Role", "Model", "State", "Input tokens", "Output tokens"],
            cut.FindAll("table.exec-table th").Select(h => h.TextContent));
        var rows = Rows(cut);
        Assert.Equal(2, rows.Length);
        // counts group thousands with a no-break space, as the run's token total does
        Assert.Equal(["investigate", "1", "investigate", "sonnet", "Succeeded", "1 200", "340"], rows[0]);
        Assert.Equal(["implement", "1", "implement", "opus", "Succeeded", "25 000", "3 100"], rows[1]);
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
        Assert.Equal(["implement", "2", "implement", "opus", "Failed", "0", "0", "agent exploded"], rows[1]);
    }

    [Fact]
    public void The_block_has_no_buttons()
    {
        var cut = RenderBlock(Execution(1, "implement", "implement", "opus"));

        Assert.Empty(cut.FindAll("button, form, input"));
    }
}
