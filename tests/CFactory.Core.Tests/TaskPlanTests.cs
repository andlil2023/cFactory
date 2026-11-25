using System.Text.Json;
using CFactory.Core;

namespace CFactory.Core.Tests;

public class TaskPlanTests
{
    private static readonly IReadOnlyList<string> Ids = ["AC1", "AC2"];

    private static IReadOnlyList<TaskDraft>? Read(string json, int limit = 8, IReadOnlyList<string>? ids = null,
        IReadOnlySet<string>? mustCover = null)
    {
        using var document = JsonDocument.Parse(json);
        ids ??= Ids;
        return TaskPlan.Read(document.RootElement, ids, mustCover ?? new HashSet<string>(ids), limit);
    }

    private static IReadOnlyList<TaskDraft> ReadValid(string json, int limit = 8) =>
        Read(json, limit) ?? throw new Xunit.Sdk.XunitException($"No tasks from: {json}");

    [Fact]
    public void Single_covers_every_criterion()
    {
        var task = TaskPlan.Single("T", ["AC1", "AC2"]);

        Assert.Equal("T", task.Title);
        Assert.Equal("", task.Description);
        Assert.Equal(["AC1", "AC2"], task.Criteria);
        Assert.Empty(task.Areas);
    }

    [Fact]
    public void Read_accepts_tasks_that_cover_everything()
    {
        var tasks = ReadValid("""
            [
              { "title": "One", "description": "First.", "criteria": ["AC1"], "areas": ["src/a"] },
              { "title": "Two", "description": "Second.", "criteria": ["AC2", "AC1"], "areas": ["src/b", "src/c"] }
            ]
            """);

        Assert.Equal(2, tasks.Count);
        Assert.Equal("One", tasks[0].Title);
        Assert.Equal("First.", tasks[0].Description);
        Assert.Equal(["AC1"], tasks[0].Criteria);
        Assert.Equal(["src/a"], tasks[0].Areas);
        Assert.Equal("Two", tasks[1].Title);
        Assert.Equal("Second.", tasks[1].Description);
        Assert.Equal(["AC2", "AC1"], tasks[1].Criteria);
        Assert.Equal(["src/b", "src/c"], tasks[1].Areas);
    }

    [Theory]
    [InlineData("""[{ "criteria": ["AC1", "AC2"] }]""")]
    [InlineData("""[{ "title": "  ", "criteria": ["AC1", "AC2"] }]""")]
    public void Read_returns_null_for_an_item_without_a_title(string json)
    {
        Assert.Null(Read(json));
    }

    [Fact]
    public void Read_returns_null_for_an_unknown_criterion_id()
    {
        Assert.Null(Read("""[{ "title": "One", "criteria": ["AC1", "AC2", "AC3"] }]"""));
    }

    [Fact]
    public void Read_returns_null_for_more_tasks_than_the_limit()
    {
        const string json = """
            [
              { "title": "One", "criteria": ["AC1"] },
              { "title": "Two", "criteria": ["AC2"] },
              { "title": "Three" }
            ]
            """;

        Assert.Null(Read(json, limit: 2));
        Assert.Equal(3, ReadValid(json, limit: 3).Count);
    }

    [Fact]
    public void Read_returns_null_when_a_criterion_is_covered_by_no_task()
    {
        Assert.Null(Read("""[{ "title": "One", "criteria": ["AC1"] }]"""));
        // Only the criteria in mustCover need a task.
        Assert.NotNull(Read("""[{ "title": "One", "criteria": ["AC1"] }]""", mustCover: new HashSet<string> { "AC1" }));
    }

    [Fact]
    public void Read_allows_a_task_without_criteria()
    {
        var tasks = ReadValid("""
            [
              { "title": "Prepare" },
              { "title": "Do it", "criteria": ["AC1", "AC2"] }
            ]
            """);

        Assert.Empty(tasks[0].Criteria);
        Assert.Equal(["AC1", "AC2"], tasks[1].Criteria);
    }

    [Fact]
    public void Read_matches_ids_trimmed_and_case_insensitively()
    {
        var task = Assert.Single(ReadValid("""[{ "title": "One", "criteria": ["ac1", " AC2 "] }]"""));

        Assert.Equal(["AC1", "AC2"], task.Criteria);
    }

    [Fact]
    public void Read_drops_blank_and_non_string_areas()
    {
        var task = Assert.Single(ReadValid("""[{ "title": "One", "criteria": ["AC1", "AC2"], "areas": ["src/a", "  ", 3, null, {}, "src/b"] }]"""));

        Assert.Equal(["src/a", "src/b"], task.Areas);
    }

    [Fact]
    public void Read_defaults_a_missing_description_to_empty()
    {
        var task = Assert.Single(ReadValid("""[{ "title": "One", "criteria": ["AC1", "AC2"] }]"""));

        Assert.Equal("", task.Description);
        Assert.Empty(task.Areas);
    }

    [Theory]
    [InlineData("""["One"]""")]
    [InlineData("""[{ "title": "One", "criteria": ["AC1", "AC2"] }, 5]""")]
    [InlineData("""[{ "title": "One", "criteria": ["AC1", "AC2", 3] }]""")]
    [InlineData("""[{ "title": "One", "criteria": ["AC1", "AC2", null] }]""")]
    public void Read_returns_null_when_an_item_is_not_an_object_or_a_criterion_id_is_not_a_string(string json)
    {
        Assert.Null(Read(json));
    }

    private static string? Reason(string json, int limit = 8, IReadOnlySet<string>? mustCover = null)
    {
        using var document = JsonDocument.Parse(json);
        var result = TaskPlan.Read(document.RootElement, Ids, mustCover ?? new HashSet<string>(Ids), limit, id => id, out var reason);
        Assert.Null(result);
        return reason;
    }

    [Fact]
    public void Read_says_why_the_tasks_are_not_valid()
    {
        Assert.Equal("task 1 has no title", Reason("""[{ "criteria": ["AC1", "AC2"] }]"""));
        Assert.Equal("task 2 names unknown criterion AC9",
            Reason("""[{ "title": "A", "criteria": ["AC1"] }, { "title": "B", "criteria": ["AC9"] }]"""));
        Assert.Equal("plan has 2 tasks, more than maxTasks 1",
            Reason("""[{ "title": "A", "criteria": ["AC1"] }, { "title": "B", "criteria": ["AC2"] }]""", limit: 1));
        Assert.Equal("criterion AC2 is not covered by any task", Reason("""[{ "title": "A", "criteria": ["AC1"] }]"""));
    }

    [Fact]
    public void An_uncovered_criterion_outside_mustCover_is_accepted_and_a_named_one_is_kept()
    {
        var json = """[{ "title": "A", "criteria": ["AC1", "AC2"] }]""";
        using var document = JsonDocument.Parse(json);

        var drafts = TaskPlan.Read(document.RootElement, Ids, new HashSet<string> { "AC1" }, 8);

        Assert.Equal(["AC1", "AC2"], Assert.Single(drafts!).Criteria);
        Assert.NotNull(Read("""[{ "title": "A", "criteria": ["AC1"] }]""", mustCover: new HashSet<string> { "AC1" }));
    }

    [Fact]
    public void Read_gives_an_empty_list_for_an_empty_array()
    {
        Assert.Empty(ReadValid("[]"));
    }

    private static PlanTask Stored(int number, TaskState state, int plan = 1) =>
        new(number, plan, number == 2 ? "Title" : $"Task {number}", "", [], [], state);

    [Fact]
    public void Current_is_the_done_tasks_plus_the_open_tasks_of_the_latest_plan()
    {
        IReadOnlyList<PlanTask> tasks =
        [
            Stored(1, TaskState.Done),
            Stored(2, TaskState.Failed),
            Stored(3, TaskState.Replaced),
            Stored(4, TaskState.Pending, plan: 2),
            Stored(5, TaskState.Pending, plan: 2),
        ];

        Assert.Equal([1, 4, 5], TaskPlan.Current(tasks).Select(t => t.Number));
    }

    [Fact]
    public void Current_keeps_the_running_task_and_the_number_order()
    {
        IReadOnlyList<PlanTask> tasks = [Stored(3, TaskState.Pending), Stored(1, TaskState.Done), Stored(2, TaskState.Running)];

        Assert.Equal([1, 2, 3], TaskPlan.Current(tasks).Select(t => t.Number));
    }

    [Fact]
    public void Label_counts_position_and_size_in_the_current_plan()
    {
        IReadOnlyList<PlanTask> tasks = [Stored(1, TaskState.Done), Stored(2, TaskState.Failed), Stored(3, TaskState.Pending)];

        Assert.Equal("Task 2 of 3 'Title'", TaskPlan.Label(tasks, tasks[1]));
        // The failed task is not in the current plan: the tasks after it move up.
        Assert.Equal("Task 2 of 2 'Task 3'", TaskPlan.Label(tasks, tasks[2]));
    }
}
