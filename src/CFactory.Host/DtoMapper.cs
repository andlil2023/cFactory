using CFactory.Contracts;
using CFactory.Core;

namespace CFactory.Host;

public sealed class DtoMapper
{
    /// <summary>TaskCount is the size of the current plan, TasksDone the number of done tasks; both 0 without tasks.</summary>
    public RunDto ToDto(Run run, IReadOnlyList<AgentExecution> executions, IReadOnlyList<PlanTask>? tasks = null) => new(
        run.Id, run.Source, run.Title, run.State.ToString(), run.FailureReason, run.Snapshot.Sha256,
        run.CreatedAt, run.StartedAt, run.FinishedAt,
        executions.OrderBy(e => e.Id).LastOrDefault(e => !string.IsNullOrEmpty(e.Model))?.Model,
        executions.Sum(e => e.InputTokens), executions.Sum(e => e.OutputTokens),
        run.Repo, run.Branch, run.CommitSha, run.ProceedsFrom,
        executions.Count, executions.Count(e => e.FinishedAt is not null),
        tasks is null ? 0 : TaskPlan.Current(tasks).Count,
        tasks?.Count(t => t.State == TaskState.Done) ?? 0,
        run.PullRequestId, run.PullRequestUrl, run.ResumeAt,
        !string.IsNullOrEmpty(run.WorktreePath));

    public ExecutionDto ToDto(AgentExecution e) => new(
        e.Id, e.RunId, e.Stage, e.Role, e.Model, e.State.ToString(), e.StartedAt, e.FinishedAt,
        e.InputTokens, e.OutputTokens, e.Error, e.Attempt, e.Task);

    /// <summary>Attempts is the highest attempt among the task's implement executions, 0 when none.</summary>
    public TaskDto ToDto(PlanTask t, IReadOnlyList<AgentExecution> executions) => new(
        t.Number, t.Plan, t.Title, t.Description, t.Criteria, t.Areas, t.State.ToString(),
        executions.Where(e => e.Stage == "implement" && e.Task == t.Number).Select(e => e.Attempt).DefaultIfEmpty(0).Max(),
        t.CommitSha, t.ChangedFiles ?? []);

    public ReplanDto ToDto(Replan r) => new(r.Plan, r.FailedTask, r.Solvable, r.Reason, r.Met, r.At);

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

        var tasks = await store.ListTasksAsync(runId);
        var replans = await store.ListReplansAsync(runId);

        var feedback = (await store.ListStoredFeedbackAsync(runId))
            .Select(f => new AttemptFeedbackDto(f.Step, f.Feedback.Attempt, f.Feedback.Source, f.Feedback.Reason,
                f.Feedback.Summary, f.Feedback.Details, f.Feedback.ChangedFiles, f.Task))
            .ToList();

        var reviews = (await store.ListReviewsAsync(runId))
            .Select(r => new ReviewDto(r.Attempt, r.ExecutionId, r.Approved ? "approved" : "rejected", r.Summary, r.Rules,
                [.. r.Findings.Select(f => new ReviewFindingDto(f.Severity.ToString().ToLowerInvariant(),
                    f.Rule, f.File, f.Line, f.Problem, f.Fix, f.Criterion))],
                r.At, r.Task, [.. r.Criteria.Select(c => new ReviewCriterionDto(c.Id, c.Met, c.Reason))]))
            .ToList();

        var specification = await store.GetSpecificationAsync(runId);

        return new RunDetailDto(ToDto(run, executions, tasks), run.Snapshot.Text, [.. executions.Select(e => ToDto(e))], output,
            run.WorktreePath, run.ChangedFiles ?? [], feedback, reviews,
            specification is null ? null : ToDto(specification, Proposal.For(run, specification).Proposal is not null),
            [.. tasks.Select(t => ToDto(t, executions))], [.. replans.Select(r => ToDto(r))],
            specification is null ? null : await BuildEvidenceAsync(store, runId, specification));
    }

    private static async Task<EvidenceDto> BuildEvidenceAsync(IRunStore store, long runId, Specification specification)
    {
        var finalReview = (await store.ListReviewsAsync(runId))
            .Where(r => r.Task is null && r.Criteria.Count > 0)
            .OrderBy(r => r.At).ThenBy(r => r.ExecutionId)
            .LastOrDefault();
        var rows = specification.Criteria.Select(c =>
        {
            var result = finalReview?.Criteria.FirstOrDefault(x => x.Id == c.Id);
            IReadOnlyList<CriterionEvidence> evidence = result?.Evidence ?? [];
            var status = c.Check == CriterionCheck.Manual ? "manual"
                : result is null ? "not judged"
                : result.Met ? "met" : "not met";
            return new EvidenceCriterionDto(c.Id, c.Text, Word(c.Check), status, result?.Reason ?? "",
                [.. evidence.Select(e => new EvidenceEntryDto(e.File, e.Line, e.Note))]);
        }).ToList();
        var verify = (await store.ListVerifyResultsAsync(runId))
            .Select(v => new VerifyResultDto(v.Name, v.Passed, v.ExitCode, (long)v.Duration.TotalMilliseconds))
            .ToList();
        return new EvidenceDto(rows, verify);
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
