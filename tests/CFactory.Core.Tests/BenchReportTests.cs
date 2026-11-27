using CFactory.Core.Metrics;

namespace CFactory.Core.Tests;

public sealed class BenchReportTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 10, 0, 0, TimeSpan.Zero);

    private static RunScorecard Card(long runId, decimal? cost, int activeSeconds, int committed = 2, int firstPass = 1) =>
        new(runId, ScorecardOutcome.Succeeded, committed, committed, 0, committed, firstPass, committed + (committed - firstPass),
            new Dictionary<string, int>(), 0, [], new Dictionary<string, int>(), false, null, 0, null, null, [],
            new RoleUsage("total", null, null, null, null, cost), null, null, TimeSpan.FromSeconds(activeSeconds), TimeSpan.Zero);

    private static BenchItemData Item(string name, int iteration, string? result, decimal? cost = 1m, int seconds = 60,
        int firstPass = 1) =>
        new(name, iteration, iteration * 100 + name.Length, RunState.Succeeded, result, Card(iteration, cost, seconds, 2, firstPass));

    private static BenchConfigSnapshot Config(string model = "m1", string hash = "aaa", int attempts = 3) =>
        new(new Dictionary<string, string> { ["implement"] = model, ["review"] = "r1" },
            [new BenchReviewerSnapshot("acceptance", "r1", null)], attempts, 8, 2, hash, "abc123");

    private static BenchReport Build(long id, int k, BenchConfigSnapshot config, params BenchItemData[] items) =>
        BenchReport.Build(new BenchRun(id, null, k, config.ToJson(), Now, null), config, items);

    [Fact]
    public void K_1_gives_pass_at_k_and_pass_pow_k_per_case_and_in_total()
    {
        var report = Build(1, 1, Config(),
            Item("alpha", 1, BenchResults.Passed, 1m, 60),
            Item("beta", 1, BenchResults.Failed, 3m, 120));

        var alpha = report.Cases.Single(c => c.Name == "alpha");
        Assert.Equal((1, 1, true, true), (alpha.Passed, alpha.Items, alpha.PassAtK, alpha.PassPowK));
        var beta = report.Cases.Single(c => c.Name == "beta");
        Assert.Equal((0, 1, false, false), (beta.Passed, beta.Items, beta.PassAtK, beta.PassPowK));
        Assert.Equal(0.5, report.Totals.PassAtKShare);
        Assert.Equal(0.5, report.Totals.PassPowKShare);
        Assert.Equal(4m, report.Totals.TotalCost);
        Assert.Equal(0, report.Totals.ErrorItems);
        Assert.Equal(0, report.Totals.PendingCases);
    }

    [Fact]
    public void K_3_with_mixed_results_and_an_error_item()
    {
        var report = Build(2, 3, Config(),
            Item("all", 1, BenchResults.Passed, 1m, 60, 2), Item("all", 2, BenchResults.Passed, 2m, 120, 1),
            Item("all", 3, BenchResults.Passed, 3m, 180, 0),
            Item("some", 1, BenchResults.Failed), Item("some", 2, BenchResults.Passed), Item("some", 3, BenchResults.Failed),
            Item("none", 1, BenchResults.Failed), Item("none", 2, BenchResults.Error), Item("none", 3, BenchResults.Failed));

        var all = report.Cases.Single(c => c.Name == "all");
        Assert.Equal((3, 3, true, true), (all.Passed, all.Items, all.PassAtK, all.PassPowK));
        Assert.Equal(2m, all.MeanCost);
        Assert.Equal(TimeSpan.FromSeconds(120), all.MeanActive);
        Assert.Equal(0.5, all.MeanFirstPassYield);

        var some = report.Cases.Single(c => c.Name == "some");
        Assert.Equal((1, 3, true, false), (some.Passed, some.Items, some.PassAtK, some.PassPowK));

        var none = report.Cases.Single(c => c.Name == "none");
        Assert.Equal((0, 1, false, false), (none.Passed, none.Errors, none.PassAtK, none.PassPowK));

        Assert.Equal(["all", "none", "some"], report.Cases.Select(c => c.Name));
        Assert.Equal(2.0 / 3, report.Totals.PassAtKShare);
        Assert.Equal(1.0 / 3, report.Totals.PassPowKShare);
        Assert.Equal(1, report.Totals.ErrorItems);
        Assert.Equal(12m, report.Totals.TotalCost);
    }

    [Fact]
    public void A_case_with_an_item_still_open_is_pending_and_left_out_of_the_shares()
    {
        var report = Build(3, 2, Config(),
            Item("done", 1, BenchResults.Passed), Item("done", 2, BenchResults.Passed),
            Item("open", 1, BenchResults.Passed), Item("open", 2, null));

        var open = report.Cases.Single(c => c.Name == "open");
        Assert.True(open.Pending);
        Assert.Null(open.PassAtK);
        Assert.Null(open.PassPowK);
        Assert.Equal(1, report.Totals.PendingCases);
        Assert.Equal(1, report.Totals.FinishedCases);
        Assert.Equal(1.0, report.Totals.PassAtKShare);
    }

    [Fact]
    public void Unknown_cost_is_left_out_of_the_mean_and_null_when_nothing_is_known()
    {
        var report = Build(4, 2, Config(),
            Item("a", 1, BenchResults.Passed, null), Item("a", 2, BenchResults.Passed, 2m),
            Item("b", 1, BenchResults.Passed, null), Item("b", 2, BenchResults.Passed, null));

        Assert.Equal(2m, report.Cases.Single(c => c.Name == "a").MeanCost);
        Assert.Null(report.Cases.Single(c => c.Name == "b").MeanCost);
    }

    [Fact]
    public void Compare_shows_config_differences_case_changes_and_cases_in_only_one_benchmark()
    {
        var before = Build(1, 2, Config("m1", "aaa"),
            Item("both-up", 1, BenchResults.Failed, 2m, 100), Item("both-up", 2, BenchResults.Failed, 2m, 100),
            Item("both-down", 1, BenchResults.Passed, 1m, 60), Item("both-down", 2, BenchResults.Passed, 1m, 60),
            Item("old-only", 1, BenchResults.Passed), Item("old-only", 2, BenchResults.Passed));
        var after = Build(2, 2, Config("m2", "bbb"),
            Item("both-up", 1, BenchResults.Passed, 1m, 50), Item("both-up", 2, BenchResults.Failed, 1m, 50),
            Item("both-down", 1, BenchResults.Failed, 3m, 90), Item("both-down", 2, BenchResults.Failed, 3m, 90),
            Item("new-only", 1, BenchResults.Passed), Item("new-only", 2, BenchResults.Passed));

        var comparison = after.Compare(before);

        Assert.Equal(["model.implement", "rulesHash"], comparison.Differences.Select(d => d.Field));
        var model = comparison.Differences[0];
        Assert.Equal(("m2", "m1"), (model.Value, model.Other));

        Assert.Equal(["both-down", "both-up"], comparison.Cases.Select(c => c.Name));
        var up = comparison.Cases.Single(c => c.Name == "both-up");
        Assert.Equal((false, true, false, false), (up.OtherPassAtK, up.PassAtK, up.OtherPassPowK, up.PassPowK));
        Assert.Equal(-1m, up.CostChange);
        Assert.Equal(TimeSpan.FromSeconds(-50), up.TimeChange);
        var down = comparison.Cases.Single(c => c.Name == "both-down");
        Assert.Equal((true, false), (down.OtherPassAtK, down.PassAtK));
        Assert.Equal(2m, down.CostChange);

        Assert.Equal(["new-only"], comparison.OnlyInReport);
        Assert.Equal(["old-only"], comparison.OnlyInOther);

        Assert.Equal(2, comparison.Total.Cases);
        Assert.Equal(0.5, comparison.Total.PassAtKShare);
        Assert.Equal(0.5, comparison.Total.OtherPassAtKShare);
        Assert.Equal(0.0, comparison.Total.PassPowKShare);
        Assert.Equal(0.5, comparison.Total.OtherPassPowKShare);
        Assert.Equal(4m, comparison.Total.Cost);
        Assert.Equal(3m, comparison.Total.OtherCost);
    }

    [Fact]
    public void Identical_configurations_have_no_differences()
    {
        Assert.Empty(BenchReport.ConfigDifferences(Config(), Config()));
        Assert.Equal(["maxAttempts"], BenchReport.ConfigDifferences(Config(), Config(attempts: 5)).Select(d => d.Field));
    }
}
