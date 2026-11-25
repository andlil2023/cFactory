using System.Globalization;
using CFactory.Contracts;

namespace CFactory.Dashboard;

/// <summary>Text forms of run data shared by the pages.</summary>
public static class RunFormat
{
    public const string None = "—";

    private static readonly NumberFormatInfo Grouped = new()
    {
        NumberGroupSeparator = " ",
        NumberDecimalDigits = 0,
    };

    /// <summary><c>PBI 123</c> for a source of the form <c>pbi:123</c>, otherwise <c>text</c>.</summary>
    public static string Source(string source) =>
        source.StartsWith("pbi:", StringComparison.Ordinal) && source.Length > 4 ? $"PBI {source[4..]}" : "text";

    public static string Model(RunDto run) => string.IsNullOrEmpty(run.Model) ? None : run.Model;

    public static string Tokens(RunDto run) => $"{Number((long)run.InputTokens + run.OutputTokens)} tokens";

    /// <summary>A count with a no-break space between thousands: <c>1 204</c>.</summary>
    public static string Number(long value) => value.ToString("N", Grouped);

    public static string Model(ExecutionDto execution) => string.IsNullOrEmpty(execution.Model) ? None : execution.Model;

    /// <summary><c>2/3</c> for a running run with several tasks, otherwise empty.</summary>
    public static string Progress(RunDto run) =>
        run.State == "Running" && run.TaskCount > 1 ? $"{run.TasksDone}/{run.TaskCount}" : "";

    public static string StateClass(string state) =>
        "state-" + (state == "NeedsClarification" ? "needs-clarification" : state.ToLowerInvariant());

    public static string StateLabel(string state) => state == "NeedsClarification" ? "Needs clarification" : state;

    /// <summary>m:ss (h:mm:ss from an hour up). Running runs count up to <paramref name="now"/>; queued runs show nothing.</summary>
    public static string Duration(RunDto run, DateTimeOffset now)
    {
        if (run.State == "Queued") return "";
        if (run.StartedAt is not { } started) return None;
        var end = run.FinishedAt ?? (run.State == "Running" ? now : (DateTimeOffset?)null);
        if (end is null) return None;
        return Span(started, end.Value);
    }

    /// <summary>Same format as the run's. An execution without an end counts up to <paramref name="now"/> while <paramref name="running"/>, else shows nothing.</summary>
    public static string Duration(ExecutionDto execution, DateTimeOffset now, bool running = true)
    {
        var end = execution.FinishedAt ?? (running ? now : (DateTimeOffset?)null);
        return end is null ? None : Span(execution.StartedAt, end.Value);
    }

    private static string Span(DateTimeOffset started, DateTimeOffset end)
    {
        var span = end - started;
        if (span < TimeSpan.Zero) span = TimeSpan.Zero;
        return span.TotalHours >= 1
            ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}"
            : $"{span.Minutes}:{span.Seconds:00}";
    }
}
