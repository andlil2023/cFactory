using System.Globalization;
using CFactory.Contracts;
using CFactory.Core;

namespace CFactory.Host;

/// <summary>Maps the Core benchmark results to the API DTOs.</summary>
public static class BenchMapper
{
    public static BenchSummaryDto ToDto(BenchSummary s) =>
        new(s.Bench.Id, s.Bench.Label, s.Bench.K, s.Bench.CreatedAt, s.Bench.FinishedAt, s.ItemsDone, s.ItemsTotal);

    public static BenchConfigDto ToDto(BenchConfigSnapshot c) =>
        new(new Dictionary<string, string>(c.Models), c.Reviewers.Select(r => new BenchReviewerDto(r.Name, r.Model, r.PromptFile)).ToList(),
            c.MaxAttempts, c.MaxTasks, c.MaxReplans, c.RulesHash, c.Version, c.AgentBackend, c.Provider, c.MaxVerifyRepairs,
            c.MaxNewTasksPerReplan, c.MaxReplacedTasksPerRun);

    public static BenchReportDto ToDto(BenchReport r) =>
        new(r.Bench.Id, r.Bench.Label, r.Bench.K, r.Bench.CreatedAt, r.Bench.FinishedAt, ToDto(r.Config),
            r.Items.OrderBy(i => i.CaseName, StringComparer.Ordinal).ThenBy(i => i.Iteration)
                .Select(i => new BenchItemDto(i.CaseName, i.Iteration, i.RunId, i.RunState?.ToString(), i.Result)).ToList(),
            r.Cases.Select(c => new BenchCaseDto(c.Name, c.Items, c.Done, c.Passed, c.Errors, c.Pending, c.PassAtK, c.PassPowK,
                c.MeanFirstPassYield, c.MeanCost, c.MeanActive?.TotalSeconds)).ToList(),
            new BenchTotalsDto(r.Totals.Cases, r.Totals.FinishedCases, r.Totals.PendingCases, r.Totals.PassAtKCases,
                r.Totals.PassPowKCases, r.Totals.PassAtKShare, r.Totals.PassPowKShare, r.Totals.ErrorItems, r.Totals.TotalCost));

    public static BenchCompareDto ToDto(BenchComparison c) =>
        new(ToDto(c.Report), ToDto(c.Other),
            c.Differences.Select(d => new BenchConfigDifferenceDto(d.Field, d.Value, d.Other)).ToList(),
            c.Cases.Select(x => new BenchCaseChangeDto(x.Name, x.Passed, x.OtherPassed, x.Items, x.OtherItems, x.PassAtK,
                x.OtherPassAtK, x.PassPowK, x.OtherPassPowK, x.CostChange, x.TimeChange?.TotalSeconds)).ToList(),
            c.OnlyInReport, c.OnlyInOther,
            new BenchTotalChangeDto(c.Total.Cases, c.Total.PassAtKShare, c.Total.OtherPassAtKShare, c.Total.PassPowKShare,
                c.Total.OtherPassPowKShare, c.Total.Cost, c.Total.OtherCost, c.Total.Time.TotalSeconds, c.Total.OtherTime.TotalSeconds));
}

/// <summary>Text output of `cfactory bench status` and `cfactory bench report`. An unknown value is "-".</summary>
public static class BenchFormatter
{
    private static string Inv(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    private static string Percent(double? v) => v is { } x ? (x * 100).ToString("0.#", CultureInfo.InvariantCulture) + "%" : "-";
    private static string Cost(decimal? v) => v is { } x ? "$" + x.ToString("0.00", CultureInfo.InvariantCulture) : "-";
    private static string Time(double? seconds) => seconds is { } s ? MetricsFormatter.Duration(s) : "-";
    private static string Flag(bool? v) => v is { } x ? (x ? "yes" : "no") : "pending";
    private static string Date(DateTimeOffset? d) => d is { } x ? x.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "-";

    private static string Signed(string text, bool positive) => positive ? "+" + text : text;

    private static string PointChange(double? now, double? before) =>
        now is { } a && before is { } b
            ? Signed(((a - b) * 100).ToString("0.#", CultureInfo.InvariantCulture), a - b > 0) + " pts"
            : "-";

    private static string CostChange(decimal? change) =>
        change is { } c ? (c < 0 ? "-$" : c > 0 ? "+$" : "$") + Math.Abs(c).ToString("0.00", CultureInfo.InvariantCulture) : "-";

    private static string TimeChange(double? seconds) =>
        seconds is { } s ? (s < 0 ? "-" : s > 0 ? "+" : "") + MetricsFormatter.Duration(Math.Abs(s)) : "-";

    private static string Change(bool? now, bool? before) =>
        now is null || before is null ? "-" : now == before ? "same" : now.Value ? "gained" : "lost";

    public static void WriteList(TextWriter output, IReadOnlyList<BenchSummaryDto> benches)
    {
        if (benches.Count == 0)
        {
            output.WriteLine("No benchmarks.");
            return;
        }
        string[] headers = ["Id", "Label", "k", "Created", "Finished", "Items"];
        var rows = benches.Select(b => new[]
        {
            Inv($"#{b.Id}"), b.Label ?? "-", Inv($"{b.K}"), Date(b.CreatedAt), Date(b.FinishedAt), Inv($"{b.ItemsDone}/{b.ItemsTotal}"),
        }).ToList();
        WriteTable(output, headers, rows);
    }

    public static void WriteStatus(TextWriter output, BenchReportDto b)
    {
        output.WriteLine(Inv($"Benchmark #{b.Id}{(b.Label is null ? "" : " " + b.Label)}: k {b.K}, created {Date(b.CreatedAt)}, finished {Date(b.FinishedAt)}, items {b.Items.Count(i => i.Result is not null)}/{b.Items.Count}"));
        string[] headers = ["Case", "Iteration", "Run", "State", "Result"];
        var rows = b.Items.Select(i => new[]
        {
            i.Case, Inv($"{i.Iteration}"), Inv($"#{i.RunId}"), i.RunState ?? "-", i.Result ?? "-",
        }).ToList();
        WriteTable(output, headers, rows);
    }

    public static void WriteReport(TextWriter output, BenchReportDto b)
    {
        output.WriteLine(Inv($"Benchmark #{b.Id}{(b.Label is null ? "" : " " + b.Label)}: k {b.K}, created {Date(b.CreatedAt)}, finished {Date(b.FinishedAt)}"));
        WriteConfig(output, b.Config);

        output.WriteLine();
        output.WriteLine("Per case (mean over the runs of the case; notional cost):");
        string[] headers = ["Case", "Passed", "pass@k", "pass^k", "Errors", "1st pass", "Cost", "Active"];
        var rows = b.Cases.Select(c => new[]
        {
            c.Name, Inv($"{c.Passed}/{c.Items}"), Flag(c.PassAtK), Flag(c.PassPowK), Inv($"{c.Errors}"),
            Percent(c.MeanFirstPassYield), Cost(c.MeanCost), Time(c.MeanActiveSeconds),
        }).ToList();
        WriteTable(output, headers, rows);

        var t = b.Totals;
        output.WriteLine();
        output.WriteLine(Inv($"Total: {t.Cases} cases ({t.FinishedCases} finished, {t.PendingCases} pending)"));
        output.WriteLine(Inv($"Cases with pass@k: {Percent(t.PassAtKShare)} ({t.PassAtKCases}/{t.FinishedCases})"));
        output.WriteLine(Inv($"Cases with pass^k: {Percent(t.PassPowKShare)} ({t.PassPowKCases}/{t.FinishedCases})"));
        output.WriteLine(Inv($"Items with error: {t.ErrorItems}"));
        output.WriteLine($"Total notional cost: {Cost(t.TotalCost)}");
    }

    public static void WriteCompare(TextWriter output, BenchCompareDto c)
    {
        WriteReport(output, c.Report);

        output.WriteLine();
        output.WriteLine(Inv($"Compared with benchmark #{c.Other.Id}{(c.Other.Label is null ? "" : " " + c.Other.Label)}:"));
        if (c.Differences.Count == 0)
            output.WriteLine("The configurations do not differ.");
        else
        {
            output.WriteLine("The configurations differ:");
            foreach (var d in c.Differences)
            {
                var missing = d.Field is "maxNewTasksPerReplan" or "maxReplacedTasksPerRun" ? "-" : "(none)";
                output.WriteLine($"  {d.Field}: {d.Value ?? missing} (was {d.Other ?? missing})");
            }
        }

        output.WriteLine();
        output.WriteLine("Per case in both (change against the other benchmark):");
        string[] headers = ["Case", "Passed", "pass@k", "pass^k", "Cost", "Active"];
        var rows = c.Cases.Select(x => new[]
        {
            x.Name, Inv($"{x.Passed}/{x.Items} (was {x.OtherPassed}/{x.OtherItems})"), Change(x.PassAtK, x.OtherPassAtK),
            Change(x.PassPowK, x.OtherPassPowK), CostChange(x.CostChange), TimeChange(x.TimeChangeSeconds),
        }).ToList();
        WriteTable(output, headers, rows);

        var t = c.Total;
        output.WriteLine();
        output.WriteLine(Inv($"Total over {t.Cases} cases that finished in both:"));
        output.WriteLine($"  pass@k: {Percent(t.PassAtKShare)} (was {Percent(t.OtherPassAtKShare)}, {PointChange(t.PassAtKShare, t.OtherPassAtKShare)})");
        output.WriteLine($"  pass^k: {Percent(t.PassPowKShare)} (was {Percent(t.OtherPassPowKShare)}, {PointChange(t.PassPowKShare, t.OtherPassPowKShare)})");
        output.WriteLine($"  cost per run, summed: {Cost(t.Cost)} (was {Cost(t.OtherCost)}, {CostChange(t.Cost - t.OtherCost)})");
        output.WriteLine($"  active time per run, summed: {Time(t.TimeSeconds)} (was {Time(t.OtherTimeSeconds)}, {TimeChange(t.TimeSeconds - t.OtherTimeSeconds)})");

        if (c.OnlyInReport.Count > 0)
            output.WriteLine($"Only in #{c.Report.Id}, not compared: {string.Join(", ", c.OnlyInReport)}");
        if (c.OnlyInOther.Count > 0)
            output.WriteLine($"Only in #{c.Other.Id}, not compared: {string.Join(", ", c.OnlyInOther)}");
    }

    private static void WriteConfig(TextWriter output, BenchConfigDto c)
    {
        output.WriteLine("Configuration:");
        output.WriteLine($"  backend: {c.AgentBackend}" + (c.Provider is { } provider ? $" ({provider})" : ""));
        output.WriteLine("  models: " + (c.Models.Count == 0 ? "-" : string.Join(", ", c.Models.Select(m => $"{m.Key} {m.Value}"))));
        output.WriteLine("  reviewers: " + (c.Reviewers.Count == 0 ? "-"
            : string.Join(", ", c.Reviewers.Select(r => $"{r.Name} ({r.Model}, prompt {r.PromptFile ?? "built-in"})"))));
        output.WriteLine(Inv($"  maxAttempts {c.MaxAttempts}, maxVerifyRepairs {c.MaxVerifyRepairs}, maxTasks {c.MaxTasks}, maxReplans {c.MaxReplans}"));
        output.WriteLine($"  maxNewTasksPerReplan {c.MaxNewTasksPerReplan?.ToString(CultureInfo.InvariantCulture) ?? "-"}, maxReplacedTasksPerRun {c.MaxReplacedTasksPerRun?.ToString(CultureInfo.InvariantCulture) ?? "-"}");
        output.WriteLine($"  rules and prompts hash: {c.RulesHash}");
        output.WriteLine($"  factory version: {c.Version}");
    }

    private static void WriteTable(TextWriter output, string[] headers, List<string[]> rows)
    {
        var widths = headers.Select((h, i) => Math.Max(h.Length, rows.Count == 0 ? 0 : rows.Max(r => r[i].Length))).ToArray();
        output.WriteLine(string.Join("  ", headers.Select((h, i) => h.PadRight(widths[i]))).TrimEnd());
        foreach (var row in rows)
            output.WriteLine(string.Join("  ", row.Select((cell, i) => cell.PadRight(widths[i]))).TrimEnd());
    }
}
