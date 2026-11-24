using CFactory.Contracts;
using CFactory.Core;

namespace CFactory.Host;

public sealed class DtoMapper
{
    public RunDto ToDto(Run run, IReadOnlyList<AgentExecution> executions) => new(
        run.Id, run.Source, run.Title, run.State.ToString(), run.FailureReason, run.Snapshot.Sha256,
        run.CreatedAt, run.StartedAt, run.FinishedAt,
        executions.OrderBy(e => e.Id).LastOrDefault(e => !string.IsNullOrEmpty(e.Model))?.Model,
        executions.Sum(e => e.InputTokens), executions.Sum(e => e.OutputTokens),
        run.Repo, run.Branch, run.CommitSha);

    public ExecutionDto ToDto(AgentExecution e) => new(
        e.Id, e.RunId, e.Stage, e.Role, e.Model, e.State.ToString(), e.StartedAt, e.FinishedAt,
        e.InputTokens, e.OutputTokens, e.Error, e.Attempt);

    public OutputEventDto ToDto(OutputEvent o) => new(o.ExecutionId, o.Seq, o.At, o.Kind, o.Text);

    /// <summary>Run, snapshot text, executions and all their output; null when the run does not exist.</summary>
    public async Task<RunDetailDto?> BuildDetailAsync(IRunStore store, long runId)
    {
        var run = await store.GetRunAsync(runId);
        if (run is null) return null;

        var executions = await store.ListExecutionsAsync(runId);
        var output = new List<OutputEventDto>();
        foreach (var execution in executions.OrderBy(e => e.Id))
            output.AddRange((await store.ListOutputAsync(execution.Id)).OrderBy(o => o.Seq).Select(ToDto));

        var feedback = (await store.ListFeedbackAsync(runId))
            .Select(f => new AttemptFeedbackDto(f.Step, f.Feedback.Attempt, f.Feedback.Source, f.Feedback.Reason,
                f.Feedback.Summary, f.Feedback.Details, f.Feedback.ChangedFiles))
            .ToList();

        var reviews = (await store.ListReviewsAsync(runId))
            .Select(r => new ReviewDto(r.Attempt, r.ExecutionId, r.Approved ? "approved" : "rejected", r.Summary, r.Rules,
                [.. r.Findings.Select(f => new ReviewFindingDto(f.Severity.ToString().ToLowerInvariant(),
                    f.Rule, f.File, f.Line, f.Problem, f.Fix))],
                r.At))
            .ToList();

        return new RunDetailDto(ToDto(run, executions), run.Snapshot.Text, [.. executions.Select(ToDto)], output,
            run.WorktreePath, run.ChangedFiles ?? [], feedback, reviews);
    }
}
