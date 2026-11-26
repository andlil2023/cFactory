using CFactory.Contracts;

namespace CFactory.Host;

public static class StatusFormatter
{
    private const int FinishedShown = 10;

    public static void Write(TextWriter output, IReadOnlyList<RunDto> runs, DateTimeOffset now)
    {
        var queued = runs.Where(r => r.State == "Queued").OrderBy(r => r.Id).ToList();
        var active = runs.Where(r => r.State is "Running" or "Paused").OrderBy(r => r.Id).ToList();
        var finished = runs.Where(r => r.State is "Succeeded" or "Failed" or "Stopped" or "NeedsClarification")
            .OrderByDescending(r => r.FinishedAt ?? r.CreatedAt).ThenByDescending(r => r.Id)
            .Take(FinishedShown).ToList();

        Section(output, "Queue", queued, now);
        Section(output, "Active", active, now);
        Section(output, "Finished", finished, now);
    }

    /// <summary>m:ss from StartedAt to FinishedAt (or now while running); blank for a run that has not started.</summary>
    public static string Duration(RunDto run, DateTimeOffset now)
    {
        if (run.StartedAt is not { } started) return "";
        var span = (run.FinishedAt ?? now) - started;
        if (span < TimeSpan.Zero) span = TimeSpan.Zero;
        return $"{(int)span.TotalMinutes}:{span.Seconds:00}";
    }

    private static void Section(TextWriter output, string title, IReadOnlyList<RunDto> runs, DateTimeOffset now)
    {
        output.WriteLine(title);
        if (runs.Count == 0) output.WriteLine("  (none)");
        foreach (var run in runs)
        {
            var repo = run.Repo is null ? "" : $" [{run.Repo}]";
            var state = run.State == "Running" && run.TaskCount > 1 ? $"{run.State} {run.TasksDone}/{run.TaskCount}" : run.State;
            if (run.State == "Paused" && run.ResumeAt is { } resumeAt)
                state = $"Paused until {resumeAt.ToLocalTime():yyyy-MM-dd HH:mm}";
            output.WriteLine($"  #{run.Id}{repo}  {run.Title}  {run.Model ?? "-"}  {state}  {Duration(run, now)}".TrimEnd());
        }
    }
}
