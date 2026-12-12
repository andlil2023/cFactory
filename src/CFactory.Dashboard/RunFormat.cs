using System.Globalization;
using CFactory.Contracts;

namespace CFactory.Dashboard;

/// <summary>Text forms of run data shared by the pages.</summary>
public static class RunFormat
{
    public const string None = "—";

    public static string DecisionLimits(ReplanDto decision) => decision.Limits is { } limits
        ? $"Decision limits: {limits.MaxNewTasksPerReplan} new tasks per proposal; {limits.MaxReplacedTasksPerRun} replaced tasks per run"
        : "Decision limits: not recorded";

    private static readonly NumberFormatInfo Grouped = new()
    {
        NumberGroupSeparator = " ",
        NumberDecimalDigits = 0,
    };

    public static string Source(string source) => source switch
    {
        _ when source.StartsWith("pbi:", StringComparison.Ordinal) && source.Length > 4 => $"PBI {source[4..]}",
        _ when source.StartsWith("https://github.com/", StringComparison.Ordinal) => source,
        _ => "text",
    };

    public static string Hosting(string provider) => provider == "github" ? "GitHub" : "Azure DevOps";

    public static string Model(RunDto run) => string.IsNullOrEmpty(run.Model) ? None : run.Model;

    public static string Tokens(RunDto run) => $"{Number((long)run.InputTokens + run.OutputTokens)} tokens";

    /// <summary>A count with a no-break space between thousands: <c>1 204</c>.</summary>
    public static string Number(long value) => value.ToString("N", Grouped);

    public static string Model(ExecutionDto execution) => string.IsNullOrEmpty(execution.Model) ? None : execution.Model;

    /// <summary><c>2/3</c> for a running run with several tasks, otherwise empty.</summary>
    public static string Progress(RunDto run) =>
        run.State == "Running" && run.TaskCount > 1 ? $"{run.TasksDone}/{run.TaskCount}" : "";

    public static string StateClass(string state) =>
        "state-" + (state == "NeedsClarification" ? "needs-clarification"
            : state == "ReviewFailed" ? "review-failed" : state.ToLowerInvariant());

    public static string StateLabel(string state) =>
        state == "NeedsClarification" ? "Needs clarification" : state == "ReviewFailed" ? "Review failed" : state;

    public static bool IsHeld(RunDto run) => run.State == "Queued" && run.IsHeld;

    public static string StateLabel(RunDto run) => IsHeld(run) ? "Queued (held)" : StateLabel(run.State);

    /// <summary><c>Paused until 2025-11-26 14:05</c> (local time) for a paused run with a resume time, otherwise empty.</summary>
    public static string PausedUntil(RunDto run) =>
        run.State == "Paused" && run.ResumeAt is { } at
            ? $"Paused until {at.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}"
            : "";

    /// <summary><c>waits for serverAPI, other</c> for a Blocked run with dependencies, otherwise empty.</summary>
    public static string WaitsFor(RunDto run) =>
        run.State == "Blocked" && run.BlockedOn.Count > 0 ? $"waits for {string.Join(", ", run.BlockedOn)}" : "";

    /// <summary>The text of an execution state: <c>Limited</c> reads <c>limited</c>.</summary>
    public static string ExecutionStateLabel(string state) => state == "Limited" ? "limited" : state;

    public static string ExecutionStateClass(string state) => "exec-" + state.ToLowerInvariant();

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
