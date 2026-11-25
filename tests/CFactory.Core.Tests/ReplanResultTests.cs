using CFactory.Core;

namespace CFactory.Core.Tests;

public class ReplanResultTests
{
    private static readonly IReadOnlyList<string> Ids = ["AC1", "AC2", "AC3"];

    private static ReplanResult? Parse(string text, IReadOnlySet<string>? coveredByDone = null, int limit = 3) =>
        ReplanResult.Parse(text, Ids, coveredByDone ?? new HashSet<string>(), limit);

    private static ReplanResult Read(string text, IReadOnlySet<string>? coveredByDone = null, int limit = 3) =>
        Parse(text, coveredByDone, limit) ?? throw new Xunit.Sdk.XunitException($"Unreadable: {text}");

    [Fact]
    public void Solvable_with_tasks_is_read()
    {
        var result = Read("""
            I read the code. Here is the new plan.
            {
              "solvable": true,
              "reason": "Too large; split in two.",
              "tasks": [
                { "title": "One", "description": "First.", "criteria": ["AC1", "AC2"], "areas": ["src/a"] },
                { "title": "Two", "criteria": ["AC3"] }
              ]
            }
            """);

        Assert.True(result.Solvable);
        Assert.Equal("Too large; split in two.", result.Reason);
        Assert.Equal(["One", "Two"], result.Tasks.Select(t => t.Title));
        Assert.Equal("First.", result.Tasks[0].Description);
        Assert.Equal("", result.Tasks[1].Description);
        Assert.Equal([["AC1", "AC2"], ["AC3"]], result.Tasks.Select(t => t.Criteria));
        Assert.Equal([["src/a"], []], result.Tasks.Select(t => t.Areas));
        Assert.Empty(result.Met);
    }

    [Fact]
    public void Not_solvable_needs_only_a_reason()
    {
        var result = Read("""{ "solvable": false, "reason": "The PBI needs a change in another repository." }""");

        Assert.False(result.Solvable);
        Assert.Equal("The PBI needs a change in another repository.", result.Reason);
        Assert.Empty(result.Tasks);
        Assert.Empty(result.Met);
    }

    [Theory]
    [InlineData("No JSON at all.")]
    [InlineData("""{ "solvable": "yes", "reason": "R", "tasks": [{ "title": "T", "criteria": ["AC1", "AC2", "AC3"] }] }""")]
    [InlineData("""{ "solvable": false, "reason": "  " }""")]
    [InlineData("""{ "solvable": true, "reason": "R", "tasks": [{ "description": "D", "criteria": ["AC1", "AC2", "AC3"] }] }""")]
    [InlineData("""{ "solvable": true, "reason": "R", "tasks": [{ "title": "T", "criteria": ["AC1", "AC2", "AC3", "AC9"] }] }""")]
    [InlineData("""{ "solvable": true, "reason": "R", "tasks": [{ "title": "T", "criteria": ["AC1", "AC2", "AC3"] }], "met": ["AC9"] }""")]
    [InlineData("""{ "solvable": true, "reason": "R", "tasks": [{ "title": "A", "criteria": ["AC1"] }, { "title": "B", "criteria": ["AC2"] }, { "title": "C", "criteria": ["AC3"] }, { "title": "D" }] }""")]
    [InlineData("""{ "solvable": true, "reason": "R", "tasks": [{ "title": "T", "criteria": ["AC1", "AC2"] }] }""")]
    public void Unreadable_cases_return_null(string text) => Assert.Null(Parse(text));

    [Fact]
    public void Coverage_counts_done_tasks_new_tasks_and_met()
    {
        var result = Read("""{ "solvable": true, "reason": "AC3 is met by the filter in src/orders/order_query.", "tasks": [{ "title": "T", "criteria": ["AC2"] }], "met": ["AC3"] }""",
            coveredByDone: new HashSet<string> { "AC1" });

        Assert.Equal(["AC2"], Assert.Single(result.Tasks).Criteria);
        Assert.Equal(["AC3"], result.Met);
    }

    [Fact]
    public void A_dropped_task_whose_criterion_is_nowhere_is_unreadable()
    {
        // AC3 belonged to a task the re-planner left out, and it is not in met.
        Assert.Null(Parse("""{ "solvable": true, "reason": "R", "tasks": [{ "title": "T", "criteria": ["AC2"] }] }""",
            coveredByDone: new HashSet<string> { "AC1" }));
    }

    [Fact]
    public void An_empty_task_list_is_readable_when_everything_is_covered()
    {
        var result = Read("""{ "solvable": true, "reason": "Already there.", "tasks": [], "met": ["AC2", "AC3"] }""",
            coveredByDone: new HashSet<string> { "AC1" });
        Assert.Empty(result.Tasks);
        Assert.Equal(["AC2", "AC3"], result.Met);

        // The coverage rule holds for an empty task list too.
        Assert.Null(Parse("""{ "solvable": true, "reason": "Already there.", "tasks": [], "met": ["AC2"] }""",
            coveredByDone: new HashSet<string> { "AC1" }));
    }

    [Fact]
    public void A_missing_met_is_empty()
    {
        var result = Read("""{ "solvable": true, "reason": "R", "tasks": [{ "title": "T", "criteria": ["AC1", "AC2", "AC3"] }] }""");

        Assert.Empty(result.Met);
    }

    [Fact]
    public void Met_ids_are_matched_trimmed_and_case_insensitively()
    {
        var result = Read("""{ "solvable": true, "reason": "R", "tasks": [{ "title": "T", "criteria": ["AC1"] }], "met": [" ac2 ", "Ac3"] }""");

        Assert.Equal(["AC2", "AC3"], result.Met);
    }
}
