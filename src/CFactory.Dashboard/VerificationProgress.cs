using System.Text.RegularExpressions;
using CFactory.Contracts;

namespace CFactory.Dashboard;

/// <summary>Small presentation state, independent of the capped output log. No command output is retained.</summary>
public sealed class VerificationProgress
{
    private sealed record Boundary(int Seq, DateTimeOffset At, string Status);
    private sealed class Command
    {
        public Boundary? Start;
        public Boundary? Result;
    }
    private readonly Dictionary<(long Execution, string Name), Command> _commands = [];

    private readonly HashSet<(long Id, int Seq)> _observed = [];
    private readonly Dictionary<(long Id, string Kind), long> _elapsed = [];
    public long? Milliseconds(long execution, string kind) => _elapsed.TryGetValue((execution, kind), out var ms) ? ms : null;

    public void Observe(OutputEventDto line)
    {
        if (line.Kind is "agent-work-ms" or "task-check-ms" or "test-runner-ms" && long.TryParse(line.Text, out var ms) && ms >= 0 &&
            _observed.Add((line.ExecutionId, line.Seq)))
        {
            var keyMs = (line.ExecutionId, line.Kind);
            _elapsed[keyMs] = _elapsed.GetValueOrDefault(keyMs) + ms;
        }
        if (line.Kind != "system" || !line.Text.StartsWith("verify ", StringComparison.Ordinal)) return;
        var separator = line.Text.IndexOf(": ", StringComparison.Ordinal);
        if (separator <= 7 || line.Text.Contains("[truncated]", StringComparison.Ordinal)) return;
        var name = line.Text[7..separator];
        var message = line.Text[(separator + 2)..];
        if (string.IsNullOrWhiteSpace(message) || Regex.IsMatch(message, @"^\d+ more lines not shown$")) return;
        var status = Regex.IsMatch(message, @"^passed in \d+:\d{2}$") ? "pass"
            : Regex.IsMatch(message, @"^failed with exit code -?\d+ after \d+:\d{2}$") ? "fail"
            : Regex.IsMatch(message, @"^timed out after \d+ min$") ? "fail" : "running";
        var key = (line.ExecutionId, name);
        if (!_commands.TryGetValue(key, out var command)) _commands[key] = command = new();
        var boundary = new Boundary(line.Seq, line.At, status);
        if (status == "running")
        {
            if (command.Start is null || line.Seq > command.Start.Seq) command.Start = boundary;
        }
        else if (command.Result is null || line.Seq > command.Result.Seq) command.Result = boundary;
    }

    public IReadOnlyList<RunVerification> Project(RunDto run, RunDetailDto detail, DateTimeOffset now)
    {
        var latest = detail.Executions.Where(e => e.RunId == run.Id && e.Stage == "implement")
            .GroupBy(e => e.Task).Select(g => g.OrderBy(e => e.Attempt).ThenBy(e => e.StartedAt).ThenBy(e => e.Id).Last());
        return ProjectExecutions(run, latest, now);
    }

    public IReadOnlyDictionary<long, string?> ActiveByExecution(RunDto run, RunDetailDto detail, DateTimeOffset now) =>
        ProjectExecutions(run, detail.Executions.Where(e => e.RunId == run.Id && e.Stage == "implement" &&
            ExecutionActivityView.IsLive(e)), now).Where(v => v.Status == "running").ToDictionary(v => v.ExecutionId, v => v.Elapsed);

    private IReadOnlyList<RunVerification> ProjectExecutions(RunDto run, IEnumerable<ExecutionDto> executions, DateTimeOffset now)
    {
        var results = new List<RunVerification>();
        foreach (var execution in executions)
        foreach (var entry in _commands.Where(c => c.Key.Execution == execution.Id))
        {
            var start = entry.Value.Start;
            var end = entry.Value.Result;
            if (start is not null && end is not null && end.Seq < start.Seq) end = null;
            // VerifyCommandCheck commands run sequentially. A later boundary proves this command
            // is no longer current, but cannot supply its missing result or elapsed time.
            var latestBoundary = _commands.Where(c => c.Key.Execution == execution.Id)
                .Select(c => Math.Max(c.Value.Start?.Seq ?? -1, c.Value.Result?.Seq ?? -1)).Max();
            var active = end is null && start?.Seq == latestBoundary && run.State == "Running"
                && execution.State == "Running" && execution.FinishedAt is null;
            var status = end?.Status ?? (active ? "running" : execution.State == "Failed" ? "error" : "inactive");
            // An execution ending does not establish when its command ended.
            var until = end?.At ?? (active ? now : (DateTimeOffset?)null);
            var elapsed = start is not null && start.At != default && start.At >= execution.StartedAt
                && until is { } stop && stop >= start.At
                ? $"{(int)(stop - start.At).TotalMinutes}:{(stop - start.At).Seconds:00}" : null;
            results.Add(new(execution.Id, entry.Key.Name, status, elapsed,
                execution.StartedAt == default || execution.StartedAt > now
                    || (execution.FinishedAt is null && (run.State != "Running" || execution.State != "Running"))
                    ? null : RunFormat.Duration(execution, now)));
        }
        return results;
    }
}

public sealed record RunVerification(long ExecutionId, string Name, string Status, string? Elapsed, string? ExecutionElapsed);
