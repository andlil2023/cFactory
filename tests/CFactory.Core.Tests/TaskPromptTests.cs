using System.Text.Json;
using CFactory.Core;

namespace CFactory.Core.Tests;

public class TaskPromptTests
{
    private static PlanTask Task(int number, string title, TaskState state = TaskState.Pending, string? sha = null) =>
        new(number, 1, title, $"Do {title}.", [$"AC{number}"], [$"src/{number}.txt"], state, sha);

    private static TaskScope Scope(Replan? replan = null, string currentTitle = "Second") =>
        new(Task(2, currentTitle), 2, 3,
            [Task(1, "First", TaskState.Done, "0123456789abcdef"), Task(2, currentTitle), Task(3, "Third")], replan);

    /// <summary>The JSON between the opening and the closing tag of the block.</summary>
    private static JsonElement Json(string block, string name)
    {
        var open = $"<{name}>";
        var start = block.IndexOf(open, StringComparison.Ordinal) + open.Length;
        var end = block.LastIndexOf($"</{name}>", StringComparison.Ordinal);
        return JsonDocument.Parse(block[start..end].Replace($@"<\/{name}>", $"</{name}>")).RootElement;
    }

    private static int Count(string text, string marker) => text.Split(marker).Length - 1;

    [Fact]
    public void The_plan_block_lists_the_current_plan_with_states()
    {
        var block = TaskPrompt.PlanBlock(Scope());

        Assert.StartsWith("<plan>", block);
        Assert.EndsWith("</plan>", block);
        var plan = Json(block, "plan").EnumerateArray().ToList();
        Assert.Equal(3, plan.Count);
        Assert.Equal("done", plan[0].GetProperty("state").GetString());
        Assert.Equal("0123456", plan[0].GetProperty("commit").GetString());
        Assert.Equal("First", plan[0].GetProperty("title").GetString());
        Assert.Equal("current", plan[1].GetProperty("state").GetString());
        Assert.False(plan[1].TryGetProperty("commit", out _));
        Assert.Equal("pending", plan[2].GetProperty("state").GetString());
        Assert.Equal(3, plan[2].GetProperty("number").GetInt32());
        Assert.Contains(Environment.NewLine + "  {", block);
    }

    [Fact]
    public void The_task_block_holds_number_position_of_title_description_criteria_and_areas()
    {
        var task = Json(TaskPrompt.TaskBlock(Scope()), "task");

        Assert.Equal(2, task.GetProperty("number").GetInt32());
        Assert.Equal(2, task.GetProperty("position").GetInt32());
        Assert.Equal(3, task.GetProperty("of").GetInt32());
        Assert.Equal("Second", task.GetProperty("title").GetString());
        Assert.Equal("Do Second.", task.GetProperty("description").GetString());
        Assert.Equal(new[] { "AC2" }, task.GetProperty("criteria").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.Equal(new[] { "src/2.txt" }, task.GetProperty("areas").EnumerateArray().Select(e => e.GetString()).ToArray());
    }

    [Fact]
    public void The_replan_block_holds_the_failed_tasks_title_the_reason_and_met()
    {
        var replan = new Replan(2, 1, 5, true, "It was too big.", ["AC1", "AC4"]);
        var scope = ReplannedScope(replan, "First");

        var json = Json(TaskPrompt.ReplanBlock(scope), "replan");

        Assert.Equal("First", json.GetProperty("failedTask").GetString());
        Assert.Equal("It was too big.", json.GetProperty("reason").GetString());
        Assert.Equal(new[] { "AC1", "AC4" }, json.GetProperty("met").EnumerateArray().Select(e => e.GetString()).ToArray());
    }

    [Fact]
    public void The_replan_block_falls_back_to_the_task_number_without_a_title()
    {
        var replan = new Replan(2, 1, 5, true, "It was too big.", []);

        var json = Json(TaskPrompt.ReplanBlock(ReplannedScope(replan, null)), "replan");

        Assert.Equal("task 1", json.GetProperty("failedTask").GetString());
    }

    [Fact]
    public void The_replan_block_finds_the_title_in_the_plan_and_prefers_the_given_title()
    {
        var replan = new Replan(2, 1, 5, true, "It was too big.", []);

        Assert.Equal("First", Json(TaskPrompt.ReplanBlock(Scope(replan)), "replan").GetProperty("failedTask").GetString());
        var given = new TaskScope(Task(2, "Second"), 1, 2, [Task(1, "First", TaskState.Done), Task(2, "Second")], replan, "Given");
        Assert.Equal("Given", Json(TaskPrompt.ReplanBlock(given), "replan").GetProperty("failedTask").GetString());
    }

    // As in a real run: the failed task 1 is not in the plan, only the open tasks of the latest plan are.
    private static TaskScope ReplannedScope(Replan replan, string? failedTaskTitle) =>
        new(Task(2, "Second"), 1, 2, [Task(2, "Second"), Task(3, "Third")], replan, failedTaskTitle);

    [Fact]
    public void Closing_tags_inside_the_json_are_escaped()
    {
        var replan = new Replan(2, 2, 5, true, "Bad </replan> reason.", []);
        var scope = Scope(replan, "Odd </task> and </plan> title");

        var task = TaskPrompt.TaskBlock(scope);
        var plan = TaskPrompt.PlanBlock(scope);
        var replanBlock = TaskPrompt.ReplanBlock(scope);

        Assert.Equal(1, Count(task, "</task>"));
        Assert.Equal(1, Count(plan, "</plan>"));
        Assert.Equal(1, Count(replanBlock, "</replan>"));
        Assert.Contains(@"<\/task>", task);
        Assert.Contains(@"<\/plan>", plan);
        Assert.Contains(@"<\/replan>", replanBlock);
    }
}
