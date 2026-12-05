using CFactory.Core;

namespace CFactory.Core.Tests;

public class ReplanResultTests
{
    private static readonly IReadOnlyList<string> Ids = ["AC1", "AC2", "AC3"];

    private static ReplanResult? Parse(string text, IReadOnlySet<string>? coveredByDone = null, int limit = 3) =>
        ReplanResult.Parse(text, Ids, coveredByDone ?? new HashSet<string>(), limit);

    // AC3 is manual: known, but not required to be covered.
    private static readonly IReadOnlyList<string> MustCover = ["AC1", "AC2"];

    private static ReplanResult? ParseManual(string text, out string? rejection,
        IReadOnlySet<string>? coveredByDone = null, IReadOnlyList<string>? replacedBlockedOn = null) =>
        ReplanResult.Parse(text, Ids, MustCover, coveredByDone ?? new HashSet<string>(), 3, null, replacedBlockedOn, out rejection);

    [Theory]
    [InlineData("[]", "[]", "unassigned blockers")]
    [InlineData("[\"R10-B1\",\"R11-B1\"]", "[]", "unknown or multiply assigned")]
    [InlineData("[\"R10-B1\",\"R10-B1\"]", "[]", "unknown or multiply assigned")]
    [InlineData("[\"R10-B1\"]", "[\"AC1\"]", "cannot be marked met")]
    [InlineData("[\"R10-B1\"]", "[\"AC3\"]", "cannot be marked met")]
    public void A_recovery_decision_cannot_waive_blockers_or_manual_obligations(string ids, string met, string error)
    {
        var decision = new TaskRecoveryDecision("ordinary review rejection", RecoveryTrigger.ReviewExhaustion, [],
            [new AssignedBlocker("R10-B1", new ReviewFinding(RuleSeverity.Must, null, null, null, "Incorrect result", null, "AC1"))]);
        var json = $$"""{"solvable":true,"reason":"Move the fix into the query task.","planChange":"ownership","met":{{met}},"tasks":[{"title":"Query","criteria":["AC1","AC2"],"blockerIds":{{ids}}}]}""";
        Assert.Null(ReplanResult.Parse(json, Ids, MustCover, new HashSet<string>(), 3, [], [], decision, out var rejection));
        Assert.Contains(error, rejection);
    }

    [Fact]
    public void A_manual_criterion_need_not_be_covered()
    {
        var result = ParseManual("""{ "solvable": true, "reason": "R", "tasks": [{ "title": "T", "criteria": ["AC1", "AC2"] }] }""",
            out var rejection);
        Assert.NotNull(result);
        Assert.Null(rejection);
    }

    [Fact]
    public void Uncovered_non_manual_criteria_are_named()
    {
        var result = ParseManual("""{ "solvable": true, "reason": "R", "tasks": [] }""", out var rejection);
        Assert.Null(result);
        Assert.Equal("criteria not covered: AC1, AC2", rejection);
    }

    [Fact]
    public void A_task_or_met_may_name_a_manual_criterion()
    {
        Assert.NotNull(ParseManual("""{ "solvable": true, "reason": "R", "tasks": [{ "title": "T", "criteria": ["AC1", "AC2", "AC3"] }] }""", out _));
        Assert.NotNull(ParseManual("""{ "solvable": true, "reason": "R", "tasks": [{ "title": "T", "criteria": ["AC1", "AC2"] }], "met": ["AC3"] }""", out _));
    }

    [Fact]
    public void An_unknown_criterion_is_still_rejected()
    {
        Assert.Null(ParseManual("""{ "solvable": true, "reason": "R", "tasks": [{ "title": "T", "criteria": ["AC1", "AC2", "AC9"] }] }""", out var r1));
        Assert.StartsWith("task plan not valid:", r1);
        Assert.Null(ParseManual("""{ "solvable": true, "reason": "R", "tasks": [], "met": ["AC9"] }""", out var r2));
        Assert.Contains("AC9", r2);
    }

    [Theory]
    [InlineData("no json here", "no JSON object found")]
    [InlineData("""{ "reason": "R" }""", "solvable is missing or not a boolean")]
    [InlineData("""{ "solvable": "yes", "reason": "R" }""", "solvable is missing or not a boolean")]
    [InlineData("""{ "solvable": true }""", "reason is missing or empty")]
    [InlineData("""{ "solvable": true, "reason": "  " }""", "reason is missing or empty")]
    [InlineData("""{ "solvable": true, "reason": "R", "met": "AC1" }""", "met is not a list of strings")]
    [InlineData("""{ "solvable": true, "reason": "R", "met": [1] }""", "met is not a list of strings")]
    [InlineData("""{ "solvable": true, "reason": "R", "met": ["AC9"] }""", "met names an unknown criterion: AC9")]
    [InlineData("""{ "solvable": true, "reason": "R", "tasks": [{ "criteria": ["AC1"] }] }""", "task plan not valid:")]
    [InlineData("""{ "solvable": true, "reason": "R", "tasks": [{ "title": "T", "criteria": ["AC1"] }] }""", "criteria not covered: AC2")]
    public void Each_rejection_has_its_reason(string text, string expected)
    {
        Assert.Null(ParseManual(text, out var rejection));
        Assert.Contains(expected, rejection);
    }

    [Fact]
    public void A_dropped_blocked_dependency_has_a_reason()
    {
        var result = ParseManual("""{ "solvable": true, "reason": "R", "tasks": [{ "title": "T", "criteria": ["AC1", "AC2"] }] }""",
            out var rejection, null, ["db"]);
        Assert.Null(result);
        Assert.Contains("db", rejection);
    }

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
