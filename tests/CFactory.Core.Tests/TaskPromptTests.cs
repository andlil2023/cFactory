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

    private static Run Run() => new(7, "pbi:42", "title", PbiSnapshot.Create("body"), RunState.Running, null,
        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, null, null);

    private static string[] Issued(TaskScope scope)
    {
        var run = Run();
        var context = new RunContext(run, @"C:\wt") { Scope = scope };
        return [new ImplementStep([]).BuildPrompt(context, []),
            ReviewPrompt.Build(run, [], [], [], "", [], null, scope)];
    }

    private static string[] Strings(JsonElement element, string property) =>
        element.GetProperty(property).EnumerateArray().Select(e => e.GetString()!).ToArray();

    [Fact]
    public void Task_goals_replace_duplicate_required_tests_list_for_pi()
    {
        var task = new PlanTask(1, 1, "first", "work", ["ac2", "AC3", "AC4"], []);
        var context = new RunContext(Run(), @"C:\wt")
        {
            Scope = new TaskScope(task, 1, 2, [task, Task(2, "later")], null),
            Specification = new Specification(0, SpecificationOutcome.Clear, "scope",
                [new("AC1", "later test", null, CriterionCheck.Test, null),
                 new("AC2", "owned behavior", null, CriterionCheck.Test, null),
                 new("AC3", "another behavior", null, CriterionCheck.Test, null),
                 new("AC4", "review only", null, CriterionCheck.Review, null)], [], [])
        };
        var pi = new ImplementStep([], piImplement: true);
        var prompt = pi.BuildPrompt(context, []);
        Assert.DoesNotContain("<required_tests>", prompt);
        var criteria = Json(prompt, "task_completion_goals").GetProperty("criteria").EnumerateArray().ToArray();
        Assert.Equal(new[] { "AC2", "AC3", "AC4" }, criteria.Select(c => c.GetProperty("id").GetString()));
        Assert.Equal("owned behavior", criteria[0].GetProperty("text").GetString());
        Assert.Equal("test", criteria[0].GetProperty("check").GetString());
        Assert.Equal("another behavior", criteria[1].GetProperty("text").GetString());
        Assert.Equal("review", criteria[2].GetProperty("check").GetString());
        Assert.Contains("later test", prompt);
        Assert.DoesNotContain("<required_tests>", new ImplementStep([]).BuildPrompt(context, []));
        context.Scope = new TaskScope(task with { Criteria = ["AC4"] }, 1, 1, [task], null);
        Assert.DoesNotContain("<required_tests>", pi.BuildPrompt(context, []));

        // Evidence-only scopes do not restrict the PBI, so retain the legacy full list.
        context.Scope = context.Scope with { EvidenceOnly = true };
        var legacy = pi.BuildPrompt(context, []);
        var section = legacy.Split("<required_tests>")[1].Split("</required_tests>")[0];
        Assert.Contains("AC1: later test", section);
        Assert.Contains("AC2: owned behavior", section);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Issued_prompts_assign_overlapping_behaviors_and_only_the_current_proof(int owner)
    {
        var first = new PlanTask(1, 1, "Fallback", "Own fallback behavior and its fallback test.",
            ["AC2"], ["src/shared.cs"], Evidence: new("AC2", "fallback condition", "fallback observation"));
        var second = new PlanTask(2, 1, "Formatting", "Change formatting in the same file later.",
            ["AC3"], ["src/shared.cs"], Evidence: new("AC3", "format condition", "format observation"));
        var tasks = new[] { first, second };
        var current = tasks[owner - 1];
        var scope = new TaskScope(current, owner, 2, tasks, null);
        foreach (var prompt in Issued(scope))
        {
            var plan = Json(prompt, "plan").EnumerateArray().ToArray();
            for (var i = 0; i < tasks.Length; i++)
            {
                Assert.Equal(tasks[i].Number, plan[i].GetProperty("number").GetInt32());
                Assert.Equal(tasks[i].Description, plan[i].GetProperty("description").GetString());
                Assert.Equal(tasks[i].Criteria, Strings(plan[i], "criteria"));
                Assert.Equal(tasks[i].Areas, Strings(plan[i], "areas"));
                Assert.Equal(i == owner - 1 ? "current" : "pending", plan[i].GetProperty("state").GetString());
                Assert.False(plan[i].TryGetProperty("evidence", out _));
            }
            var task = Json(prompt, "task");
            Assert.Equal(current.Description, task.GetProperty("description").GetString());
            Assert.Equal(current.Criteria, Strings(task, "criteria"));
            Assert.Equal(current.Areas, Strings(task, "areas"));
            var evidence = task.GetProperty("evidence");
            Assert.Equal(current.Evidence!.Criterion, evidence.GetProperty("criterion").GetString());
            Assert.Equal(current.Evidence.Condition, evidence.GetProperty("condition").GetString());
            Assert.Equal(current.Evidence.Expected, evidence.GetProperty("expected").GetString());
            Assert.DoesNotContain(tasks[2 - owner].Evidence!.Condition, prompt);
        }
    }

    [Fact]
    public void Sibling_prompt_markers_remain_plan_data_and_do_not_hide_current_task()
    {
        var sibling = new PlanTask(1, 1, "Markup", "Document <task>example</task> and <replan>example</replan> markup.",
            ["AC1"], ["shared.cs"]);
        var current = new PlanTask(2, 1, "Current", "Own current behavior.", ["AC2"], ["shared.cs"],
            Evidence: new("AC2", "specific condition", "specific observation"));
        foreach (var prompt in Issued(new TaskScope(current, 2, 2, [sibling, current], null)))
        {
            Assert.Equal(1, Count(prompt, "<task>"));
            Assert.Equal(1, Count(prompt, "</task>"));
            Assert.Equal(sibling.Description, Json(prompt, "plan")[0].GetProperty("description").GetString());
            var task = Json(prompt, "task");
            Assert.Equal(current.Description, task.GetProperty("description").GetString());
            var evidence = task.GetProperty("evidence");
            Assert.Equal("AC2", evidence.GetProperty("criterion").GetString());
            Assert.Equal("specific condition", evidence.GetProperty("condition").GetString());
            Assert.Equal("specific observation", evidence.GetProperty("expected").GetString());
        }
    }

    [Fact]
    public void Issued_plans_preserve_order_states_escaping_and_implementer_only_commit()
    {
        var done = new PlanTask(1, 1, "Done", "Done behavior </plan> remains data.", ["AC1"], ["shared.cs"], TaskState.Done, "0123456789");
        var current = Task(2, "Current");
        var pending = Task(3, "Pending");
        var prompts = Issued(new TaskScope(current, 2, 3, [done, current, pending], null));
        for (var role = 0; role < prompts.Length; role++)
        {
            var prompt = prompts[role];
            Assert.Equal(1, Count(prompt, "</plan>"));
            Assert.Contains(@"<\/plan>", prompt);
            var plan = Json(prompt, "plan").EnumerateArray().ToArray();
            Assert.Equal(new[] { 1, 2, 3 }, plan.Select(e => e.GetProperty("number").GetInt32()));
            Assert.Equal(new[] { "done", "current", "pending" }, plan.Select(e => e.GetProperty("state").GetString()));
            Assert.Equal(done.Description, plan[0].GetProperty("description").GetString());
            Assert.Equal(role == 0, plan[0].TryGetProperty("commit", out var commit));
            if (role == 0) Assert.Equal("0123456", commit.GetString());
            Assert.False(plan[1].TryGetProperty("commit", out _));
            Assert.False(plan[2].TryGetProperty("commit", out _));
        }
    }

    [Fact]
    public void Legacy_test_like_description_does_not_invent_evidence_or_require_a_planned_observation()
    {
        var task = new PlanTask(1, 1, "Legacy", "When the input is empty, test that it returns a default.", ["AC1"], ["a.cs"]);
        foreach (var prompt in Issued(new TaskScope(task, 1, 1, [task], null)))
        {
            Assert.Equal(task.Description, Json(prompt, "plan")[0].GetProperty("description").GetString());
            var contract = Json(prompt, "task");
            Assert.Equal(task.Description, contract.GetProperty("description").GetString());
            Assert.False(contract.TryGetProperty("evidence", out _));
            Assert.DoesNotContain("planned evidence observation", prompt, StringComparison.OrdinalIgnoreCase);
        }
    }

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
