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
        run.Repo, run.Branch, run.CommitSha, run.ProceedsFrom,
        executions.Count, executions.Count(e => e.FinishedAt is not null));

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
                    f.Rule, f.File, f.Line, f.Problem, f.Fix, f.Criterion))],
                r.At))
            .ToList();

        var specification = await store.GetSpecificationAsync(runId);

        return new RunDetailDto(ToDto(run, executions), run.Snapshot.Text, [.. executions.Select(ToDto)], output,
            run.WorktreePath, run.ChangedFiles ?? [], feedback, reviews,
            specification is null ? null : ToDto(specification, Proposal.For(run, specification).Proposal is not null));
    }

    public ProposalDto ToDto(Proposal p) => new(p.PbiId, p.SnapshotText, p.Criteria, p.BlockingGaps);

    private static SpecificationDto ToDto(Specification s, bool hasProposal) => new(s.ExecutionId, Word(s.Outcome), s.Summary,
        [.. s.Criteria.Select(c => new CriterionDto(c.Id, c.Text, c.Source, Word(c.Check), c.How))],
        [.. s.Gaps.Select(g => new GapDto(Word(g.Severity), g.Criterion, g.Problem, g.Assumption, g.Accepted))],
        [.. s.Areas.Select(a => new AreaDto(a.Path, a.Why))],
        s.At, hasProposal);

    /// <summary>The word on the wire and in the database: lower case, a hyphen before each later capital (NeedsClarification becomes needs-clarification).</summary>
    private static string Word<T>(T value) where T : struct, Enum =>
        string.Concat(value.ToString().Select((ch, i) => i > 0 && char.IsUpper(ch) ? "-" + char.ToLowerInvariant(ch) : char.ToLowerInvariant(ch).ToString()));
}
