using System.Text.Json;
using CFactory.Core;

namespace CFactory.Core.Tests;

/// <summary>Blocked tasks in the plan check, the investigator and re-planner prompts and the re-plan result.</summary>
public class BlockedPlanTests
{
    private static readonly IReadOnlyList<string> Ids = ["AC1", "AC2"];
    private static readonly IReadOnlyList<string> Deps = ["serverAPI", "Docs"];

    private static IReadOnlyList<ExternalDependency> Declared =>
    [
        new ExternalDependency { Name = "serverAPI", Description = "The next serverAPI NuGet version." },
        new ExternalDependency { Name = "Docs", Description = "The published documentation." },
    ];

    private static IReadOnlyList<TaskDraft>? Read(string json, IReadOnlyList<string>? dependencies, out string? reason)
    {
        using var document = JsonDocument.Parse(json);
        return TaskPlan.Read(document.RootElement, Ids, new HashSet<string>(), 8, id => id, dependencies, out reason);
    }

    private static string Task(string title, string? blockedOn = null, string? blockedReason = null) =>
        "{\"title\":\"" + title + "\",\"criteria\":[\"AC1\"]"
        + (blockedOn is null ? "" : ",\"blockedOn\":\"" + blockedOn + "\"")
        + (blockedReason is null ? "" : ",\"blockedReason\":\"" + blockedReason + "\"") + "}";

    [Fact]
    public void A_valid_blocked_plan_keeps_the_configured_name_and_the_reason()
    {
        var drafts = Read("[" + Task("One") + "," + Task("Two", "SERVERAPI", "Not published.") + "," + Task("Three", "docs", "  ") + "]",
            Deps, out var reason);

        Assert.Null(reason);
        Assert.NotNull(drafts);
        Assert.Equal([null, "serverAPI", "Docs"], drafts.Select(d => d.BlockedOn));
        Assert.Equal([null, "Not published.", null], drafts.Select(d => d.BlockedReason));
    }

    [Fact]
    public void A_plan_where_every_task_is_blocked_is_valid()
    {
        var drafts = Read("[" + Task("One", "serverAPI") + "," + Task("Two", "serverAPI") + "]", Deps, out _);

        Assert.Equal(2, drafts!.Count);
    }

    [Fact]
    public void A_reason_without_blockedOn_is_ignored()
    {
        var drafts = Read("[" + Task("One", null, "Because.") + "]", Deps, out _);

        var draft = Assert.Single(drafts!);
        Assert.Null(draft.BlockedOn);
        Assert.Null(draft.BlockedReason);
    }

    [Fact]
    public void An_unknown_dependency_is_rejected_with_the_task_and_the_name()
    {
        Assert.Null(Read("[" + Task("One") + "," + Task("Two", "nugetX") + "]", Deps, out var reason));
        Assert.Equal("task 2 'Two' is blocked on unknown external dependency nugetX", reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_blockedOn_is_rejected_when_the_repository_has_no_dependencies(bool emptyList)
    {
        Assert.Null(Read("[" + Task("One", "serverAPI") + "]", emptyList ? Array.Empty<string>() : null, out var reason));
        Assert.Equal("task 1 'One' is blocked on serverAPI, but the repository has no external dependencies", reason);
    }

    [Fact]
    public void An_unblocked_task_after_a_blocked_one_is_rejected()
    {
        Assert.Null(Read("[" + Task("One", "serverAPI") + "," + Task("Two") + "]", Deps, out var reason));
        Assert.Equal("task 2 'Two' is not blocked but comes after task 1 'One', which is blocked; blocked tasks must come last", reason);
    }

    [Fact]
    public void Current_counts_Blocked_tasks_of_the_latest_plan()
    {
        IReadOnlyList<PlanTask> tasks =
        [
            new(1, 1, "Done", "", [], [], TaskState.Done),
            new(2, 1, "Old blocked", "", [], [], TaskState.Replaced),
            new(3, 2, "Pending", "", [], [], TaskState.Pending),
            new(4, 2, "Blocked", "", [], [], TaskState.Blocked, BlockedOn: "serverAPI"),
        ];

        Assert.Equal([1, 3, 4], TaskPlan.Current(tasks).Select(t => t.Number));
    }

    // --- InvestigationResult ---

    private const string Criteria = "[{\"id\":\"AC1\",\"text\":\"t\",\"check\":\"test\"},{\"id\":\"AC2\",\"text\":\"u\",\"check\":\"manual\"}]";

    private static string Doc(string tasks) => $"{{\"criteria\":{Criteria},\"gaps\":[],\"tasks\":{tasks}}}";

    [Fact]
    public void InvestigationResult_reads_blocked_tasks()
    {
        var result = InvestigationResult.Parse(Doc("[" + Task("One") + "," + Task("Two", "serverAPI", "Wait.") + "]"),
            true, 8, "T", Deps, out var rejection);

        Assert.Null(rejection);
        Assert.NotNull(result);
        Assert.Equal("serverAPI", result.Tasks[1].BlockedOn);
        Assert.Equal("Wait.", result.Tasks[1].BlockedReason);
    }

    [Theory]
    [InlineData("[{\"title\":\"One\",\"criteria\":[\"AC1\",\"AC2\"],\"blockedOn\":\"nope\"}]", true,
        "task 1 'One' is blocked on unknown external dependency nope")]
    [InlineData("[{\"title\":\"One\",\"criteria\":[\"AC1\",\"AC2\"],\"blockedOn\":\"serverAPI\"}]", false,
        "task 1 'One' is blocked on serverAPI, but the repository has no external dependencies")]
    [InlineData("[{\"title\":\"One\",\"criteria\":[\"AC1\"],\"blockedOn\":\"serverAPI\"},{\"title\":\"Two\",\"criteria\":[\"AC2\"]}]", true,
        "task 2 'Two' is not blocked but comes after task 1 'One', which is blocked; blocked tasks must come last")]
    public void InvestigationResult_rejects_a_bad_blocked_plan_with_a_reason(string tasks, bool withDependencies, string expected)
    {
        var result = InvestigationResult.Parse(Doc(tasks), true, 8, "T", withDependencies ? Deps : null, out var rejection);

        Assert.Null(result);
        Assert.Equal(expected, rejection);
    }

    // --- InvestigationPrompt ---

    private static Run NewRun() =>
        new(7, "pbi:42", "title", PbiSnapshot.Create("the PBI body"), RunState.Running, null,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, "myrepo", @"C:\repos\myrepo");

    [Fact]
    public void The_investigation_prompt_lists_the_dependencies_and_the_blockedOn_rule()
    {
        var prompt = InvestigationPrompt.Build(NewRun(), [], 8, Declared);

        Assert.Contains("- serverAPI: The next serverAPI NuGet version.", prompt);
        Assert.Contains("- Docs: The published documentation.", prompt);
        Assert.Contains("blockedOn", prompt);
        Assert.Contains("blockedReason", prompt);
        Assert.Contains("cannot be done until that thing exists outside the repository", prompt);
        Assert.Contains("Blocked tasks must come last", prompt);
        Assert.EndsWith("End your answer with that JSON object and write nothing after it.", prompt.TrimEnd());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Without_dependencies_the_investigation_prompt_is_as_before(bool emptyList)
    {
        var plain = InvestigationPrompt.Build(NewRun(), [], 8);
        var prompt = InvestigationPrompt.Build(NewRun(), [], 8, emptyList ? Array.Empty<ExternalDependency>() : null);

        Assert.Equal(plain, prompt);
        Assert.DoesNotContain("blockedOn", prompt);
        Assert.DoesNotContain("external_dependencies", prompt);
    }

    // --- ReplanPrompt ---

    private static readonly IReadOnlyList<PlanTask> Plan =
    [
        new(1, 1, "Add logout", "Add the endpoint.", ["AC1"], [], TaskState.Done, "abc1234567"),
        new(2, 1, "Show logout", "Add the menu item.", ["AC2"], [], TaskState.Failed),
        new(3, 1, "Use the API", "Bump the package.", [], [], TaskState.Blocked, BlockedOn: "serverAPI", BlockedReason: "Not published."),
    ];

    [Fact]
    public void The_replan_prompt_shows_blocked_tasks_and_the_allowed_dependencies()
    {
        var feedback = AttemptFeedback.Create(1, "build", "exit 1", "build failed.", "error", []);

        var prompt = ReplanPrompt.Build(NewRun(), null, Plan, Plan[1], [feedback], 3, Declared);

        Assert.Contains("\"state\": \"blocked\"", prompt);
        Assert.Contains("\"blockedOn\": \"serverAPI\"", prompt);
        Assert.Contains("\"blockedReason\": \"Not published.\"", prompt);
        Assert.Contains("Blocked now: task 3 on serverAPI", prompt);
        Assert.Contains("Allowed dependencies:", prompt);
        Assert.Contains("- Docs: The published documentation.", prompt);
        Assert.Contains("cannot unblock", prompt);
    }

    [Fact]
    public void The_replan_prompt_is_as_before_without_blocked_tasks_and_dependencies()
    {
        IReadOnlyList<PlanTask> plain = [Plan[0], Plan[1]];
        var feedback = AttemptFeedback.Create(1, "build", "exit 1", "build failed.", "error", []);

        var prompt = ReplanPrompt.Build(NewRun(), null, plain, plain[1], [feedback], 3, null);

        Assert.Equal(ReplanPrompt.Build(NewRun(), null, plain, plain[1], [feedback], 3), prompt);
        Assert.DoesNotContain("blockedOn", prompt);
        Assert.DoesNotContain("Allowed dependencies", prompt);
    }

    // --- ReplanResult ---

    private static readonly IReadOnlyList<string> ReplanIds = ["AC1", "AC2"];

    private static ReplanResult? Replan(string tasks, IReadOnlyList<string>? dependencies, IReadOnlyList<string>? replaced) =>
        ReplanResult.Parse("{\"solvable\":true,\"reason\":\"r\",\"tasks\":" + tasks + ",\"met\":[\"AC2\"]}",
            ReplanIds, new HashSet<string>(), 3, dependencies, replaced);

    [Fact]
    public void A_replan_with_a_known_dependency_in_order_is_read()
    {
        var result = Replan("[" + Task("One") + "," + Task("Two", "serverapi", "Wait.") + "]", Deps, ["serverAPI"]);

        Assert.NotNull(result);
        Assert.Equal("serverAPI", result.Tasks[1].BlockedOn);
    }

    [Fact]
    public void A_replan_with_an_unknown_dependency_is_unreadable()
    {
        Assert.Null(Replan("[" + Task("One", "nope") + "]", Deps, null));
        Assert.Null(Replan("[" + Task("One", "serverAPI") + "]", null, null));
    }

    [Fact]
    public void A_replan_with_an_unblocked_task_after_a_blocked_one_is_unreadable()
    {
        Assert.Null(Replan("[" + Task("One", "serverAPI") + "," + Task("Two") + "]", Deps, null));
    }

    [Fact]
    public void A_replan_cannot_drop_the_dependency_of_a_replaced_blocked_task()
    {
        Assert.Null(Replan("[" + Task("One") + "]", Deps, ["serverAPI"]));
        Assert.Null(Replan("[" + Task("One", "Docs") + "]", Deps, ["serverAPI"]));
        Assert.NotNull(Replan("[" + Task("One") + "," + Task("Two", "serverAPI") + "," + Task("Three", "Docs") + "]", Deps, ["serverAPI"]));
    }
}
