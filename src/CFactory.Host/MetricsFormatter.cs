using System.Globalization;
using CFactory.Contracts;

namespace CFactory.Host;

/// <summary>Text output of `cfactory metrics`. An unknown value is "-"; each figure says how many runs it is based on and how many were left out.</summary>
public static class MetricsFormatter
{
    public static string Percent(FigureDto f) => f.Value is { } v ? (v * 100).ToString("0.#", CultureInfo.InvariantCulture) + "%" : "-";
    public static string Number(FigureDto f) => f.Value is { } v ? v.ToString("0.##", CultureInfo.InvariantCulture) : "-";
    public static string Cost(FigureDto f) => f.Value is { } v ? "$" + v.ToString("0.00", CultureInfo.InvariantCulture) : "-";
    public static string Tokens(FigureDto f) => f.Value is { } v ? Math.Round(v).ToString("N0", CultureInfo.InvariantCulture) : "-";
    public static string Duration(FigureDto f) => f.Value is { } v ? Duration(v) : "-";

    public static string Duration(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Round(seconds));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes:00}m" : $"{t.Minutes}m {t.Seconds:00}s";
    }

    public static string Basis(FigureDto f) => $"based on {f.BasedOn} runs, {f.LeftOut} left out";

    public static void Write(TextWriter output, MetricsDto metrics)
    {
        var q = metrics.Query;
        var filter = new List<string>();
        if (q.Repo is not null) filter.Add($"repo {q.Repo}");
        if (q.Model is not null) filter.Add($"model {q.Model}");
        if (q.Since is not null) filter.Add($"since {q.Since:yyyy-MM-dd}");
        if (q.Until is not null) filter.Add($"until {q.Until:yyyy-MM-dd}");
        output.WriteLine("Factory metrics" + (filter.Count == 0 ? "" : " (" + string.Join(", ", filter) + ")"));

        var t = metrics.Total;
        if (t.Runs == 0)
        {
            output.WriteLine("No finished repository runs match.");
            return;
        }
        output.WriteLine($"Runs: {t.Runs} (succeeded {t.Succeeded}, failed {t.Failed}, stopped {t.Stopped}, needs clarification {t.NeedsClarification})");
        Line(output, "Success rate", Percent(t.SuccessRate), t.SuccessRate);
        Line(output, "First-pass yield", Percent(t.FirstPassYield), t.FirstPassYield);
        Line(output, "Attempts per committed task", Number(t.AttemptsPerCommittedTask), t.AttemptsPerCommittedTask);
        Line(output, "Interventions per run", Number(t.InterventionsPerRun), t.InterventionsPerRun);
        Line(output, "Runs without intervention", Percent(t.RunsWithoutIntervention), t.RunsWithoutIntervention);
        Line(output, "Notional cost per succeeded run", Cost(t.CostPerSucceededRun), t.CostPerSucceededRun);
        Line(output, "Tokens per succeeded run", Tokens(t.TokensPerSucceededRun), t.TokensPerSucceededRun);
        Line(output, "Notional cost per 100 changed lines", Cost(t.CostPer100ChangedLines), t.CostPer100ChangedLines);
        Line(output, "Active time median", Duration(t.ActiveTimeMedianSeconds), t.ActiveTimeMedianSeconds);
        Line(output, "Active time p90", Duration(t.ActiveTimeP90Seconds), t.ActiveTimeP90Seconds);
        output.WriteLine($"Pull requests: completed {t.PrCompleted}, abandoned {t.PrAbandoned}, active {t.PrActive}");
        PrLine(output, "Pull request yield", Percent, t.PrYield);
        PrLine(output, "Merged-as-is rate", Percent, t.MergedAsIsRate);
        PrLine(output, "Human lines share", Percent, t.HumanLinesShare);
        PrLine(output, "Time to merge median", Duration, t.TimeToMergeMedianSeconds);
        PrLine(output, "Time to merge p90", Duration, t.TimeToMergeP90Seconds);
        PrLine(output, "Possible revert rate", Percent, t.PossibleRevertRate);
        output.WriteLine("Top rejection causes: " + (t.TopRejectionCauses.Count == 0
            ? "-" : string.Join(", ", t.TopRejectionCauses.Select(c => $"{c.Cause} {c.Count}"))));

        output.WriteLine();
        output.WriteLine("Per ISO week (a value shown as - is unknown; notional cost):");
        string[] headers = ["Week", "Runs", "OK", "Fail", "Stop", "Clar", "Success", "1st pass", "Att/task", "Int/run", "No int", "Notional cost/OK", "Tokens/OK", "Active p50", "PR yield", "As-is", "Merge p50", "Revert"];
        var rows = metrics.Weeks.Select(w => new[]
        {
            w.Label, w.Figures.Runs.ToString(CultureInfo.InvariantCulture), w.Figures.Succeeded.ToString(CultureInfo.InvariantCulture),
            w.Figures.Failed.ToString(CultureInfo.InvariantCulture), w.Figures.Stopped.ToString(CultureInfo.InvariantCulture),
            w.Figures.NeedsClarification.ToString(CultureInfo.InvariantCulture),
            Cell(Percent(w.Figures.SuccessRate), w.Figures.SuccessRate), Cell(Percent(w.Figures.FirstPassYield), w.Figures.FirstPassYield),
            Cell(Number(w.Figures.AttemptsPerCommittedTask), w.Figures.AttemptsPerCommittedTask),
            Cell(Number(w.Figures.InterventionsPerRun), w.Figures.InterventionsPerRun),
            Cell(Percent(w.Figures.RunsWithoutIntervention), w.Figures.RunsWithoutIntervention),
            Cell(Cost(w.Figures.CostPerSucceededRun), w.Figures.CostPerSucceededRun),
            Cell(Tokens(w.Figures.TokensPerSucceededRun), w.Figures.TokensPerSucceededRun),
            Cell(Duration(w.Figures.ActiveTimeMedianSeconds), w.Figures.ActiveTimeMedianSeconds),
            PrCell(Percent, w.Figures.PrYield), PrCell(Percent, w.Figures.MergedAsIsRate),
            PrCell(Duration, w.Figures.TimeToMergeMedianSeconds), PrCell(Percent, w.Figures.PossibleRevertRate),
        }).ToList();
        var widths = headers.Select((h, i) => Math.Max(h.Length, rows.Count == 0 ? 0 : rows.Max(r => r[i].Length))).ToArray();
        output.WriteLine(string.Join("  ", headers.Select((h, i) => h.PadRight(widths[i]))).TrimEnd());
        foreach (var row in rows)
            output.WriteLine(string.Join("  ", row.Select((c, i) => c.PadRight(widths[i]))).TrimEnd());
    }

    // In the table a figure with left-out runs carries the count: "12.5 (-2)".
    private static string Cell(string text, FigureDto f) => f.LeftOut > 0 ? $"{text} (-{f.LeftOut})" : text;

    private static string PrCell(Func<FigureDto, string> format, FigureDto? f)
    {
        f ??= new FigureDto(null, 0, 0);
        return Cell(format(f), f);
    }

    private static void PrLine(TextWriter output, string label, Func<FigureDto, string> format, FigureDto? f)
    {
        f ??= new FigureDto(null, 0, 0);
        Line(output, label, format(f), f);
    }

    private static void Line(TextWriter output, string label, string text, FigureDto f) =>
        output.WriteLine($"{label}: {text} ({Basis(f)})");
}
