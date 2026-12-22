using System.Globalization;

namespace CFactory.Core.Metrics;

public sealed record ReliabilityPanelReview(long Id, long? ExecutionId, int? Round, string? Reviewer,
    DateTimeOffset? At, ReviewStatus? Status, bool? Approved, IReadOnlyList<ReviewFinding>? Findings,
    bool TaskIsNull = true, bool HasConflictingExecutionRows = false);

public sealed record ReliabilityPanelAssignment(int RowIndex, int? TaskNumber, int? Round, IReadOnlyList<string>? Findings);

public sealed record ReliabilityPanelFindingCase(long RunId, int? Round, long ReviewId, int? FindingIndex,
    int? TaskNumber, long? GroupReviewId, int? GroupFindingIndex, string Disposition);

public sealed record ReliabilityPanelAssignmentIssue(long RunId, int RowIndex, int? TaskNumber,
    int? ReferenceIndex, string Reason);

public sealed record ReliabilityPanelConsolidationProjection(IReadOnlyList<ReliabilityPanelFindingCase> Cases,
    IReadOnlyList<ReliabilityPanelAssignmentIssue> AssignmentIssues, int AssignmentRows, int DistinctAssignedGroups,
    int RepeatedAssignmentRows, int ContextOnlyAssignments, int InvalidAssignments, int UnavailablePanelRuns,
    int UnavailableAssignmentRuns);

/// <summary>Historical recorded co-assignment and strict cross-reviewer evidence, not defect resolution or execution savings.</summary>
public static class ReliabilityPanelConsolidation
{
    private sealed record Source(ReliabilityPanelReview Review, int Index, ReviewFinding Finding)
    {
        public (long ReviewId, int Index) Identity => (Review.Id, Index);
    }

    private sealed record Assignment(ReliabilityPanelAssignment Row, IReadOnlyList<Source> Sources);

    public static ReliabilityPanelConsolidationProjection Project(ReliabilityRunEvidence evidence)
    {
        var run = evidence.Legacy.Run.Id;
        var reviews = evidence.PanelReviews ?? [];
        var assignments = evidence.PanelAssignments ?? [];
        var cases = new List<ReliabilityPanelFindingCase>();
        var issues = new List<ReliabilityPanelAssignmentIssue>();
        var executions = evidence.Legacy.Executions.ToLookup(e => e.Id);
        var reviewsById = reviews.ToLookup(r => r.Id);
        var reviewsByExecution = reviews.ToLookup(r => r.ExecutionId);
        var duplicateReviewerRounds = reviews.Where(r => r.Round is > 0 && !string.IsNullOrWhiteSpace(r.Reviewer))
            .GroupBy(r => r.Round).SelectMany(round => round.GroupBy(r => r.Reviewer, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() > 1).SelectMany(group => group)).ToHashSet();
        var tasks = evidence.ExactlyNumberedTasks.ToLookup(t => t.Number);
        var sources = new Dictionary<(long ReviewId, int Index), Source>();

        foreach (var review in reviews.OrderBy(r => r.Round).ThenBy(r => r.Id))
        {
            if (!ValidReview(review))
            {
                cases.Add(new(run, review.Round is > 0 ? review.Round : null, review.Id, null, null, null, null, "unavailable-panel-review"));
                continue;
            }
            for (var index = 0; index < review.Findings!.Count; index++)
                if (review.Findings[index].Severity == RuleSeverity.Must)
                    sources.Add((review.Id, index), new(review, index, review.Findings[index]));
        }

        bool ValidReview(ReliabilityPanelReview review)
        {
            if (review is not { Id: > 0, ExecutionId: > 0, Round: > 0, At: not null, Approved: not null, Findings: not null } ||
                string.IsNullOrWhiteSpace(review.Reviewer) || !review.TaskIsNull || review.HasConflictingExecutionRows ||
                reviewsById[review.Id].Count() != 1 || reviewsByExecution[review.ExecutionId].Count() != 1 ||
                duplicateReviewerRounds.Contains(review) ||
                review.Findings.Any(f => f is null || !Enum.IsDefined(f.Severity))) return false;
            if (review.Status == ReviewStatus.Pass)
            {
                if (review.Approved != true || review.Findings.Any(f => f.Severity == RuleSeverity.Must)) return false;
            }
            else if (review.Status != ReviewStatus.Fail || review.Approved != false) return false;
            var matches = executions[review.ExecutionId.Value].Take(2).ToArray();
            return matches is [var execution] && execution is
                { Role: "review", Task: null, State: ExecutionState.Succeeded, FinishedAt: not null } &&
                execution.Stage == $"review:{review.Reviewer}#{review.Round.Value.ToString(CultureInfo.InvariantCulture)}" &&
                execution.RunId == run && !evidence.ExecutionsWithInvalidTaskNumbers.Contains(execution.Id) &&
                execution.FinishedAt >= execution.StartedAt && review.At >= execution.StartedAt && review.At <= execution.FinishedAt;
        }

        var validAssignments = new List<Assignment>();
        int invalid = 0, contextOnly = 0;
        foreach (var assignment in assignments)
        {
            var issueStart = issues.Count;
            void Issue(string reason, int? index = null) =>
                issues.Add(new(run, assignment.RowIndex, assignment.TaskNumber, index, reason));
            var matchingTasks = assignment.TaskNumber is > 0 ? tasks[assignment.TaskNumber.Value].Take(2).ToArray() : [];
            if (matchingTasks is not [var task]) Issue("invalid-task");
            else if (assignment.Round is not > 0 || task.FixRound is not > 0 || task.FixRound != assignment.Round)
                Issue("invalid-round");
            else if (assignment.Findings is null || assignment.Findings.Any(text => text is null)) Issue("unavailable-findings");
            else
            {
                var selected = new List<Source>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                for (var index = 0; index < assignment.Findings.Count; index++)
                {
                    var text = assignment.Findings[index];
                    var reference = text is null ? null : ReviewItemRef.Parse(text);
                    if (reference is not { Kind: ReviewItemKind.Finding, ReviewId: > 0, Index: >= 0 } || reference.ToString() != text)
                    {
                        Issue("invalid-reference", index);
                        break;
                    }
                    if (!seen.Add(text!))
                    {
                        Issue("duplicate-reference", index);
                        break;
                    }
                    var sourceReviews = reviewsById[reference.ReviewId].Take(2).ToArray();
                    if (sourceReviews is [var sourceReview] && sourceReview.Round is > 0 && sourceReview.Round != assignment.Round)
                        Issue("wrong-round", index);
                    else if (!sources.TryGetValue((reference.ReviewId, reference.Index.Value), out var source))
                        Issue("unavailable-source", index);
                    else selected.Add(source);
                    if (issues.Count != issueStart) break;
                }
                if (issues.Count == issueStart)
                {
                    if (selected.Count == 0) contextOnly++;
                    else validAssignments.Add(new(assignment, selected.OrderBy(s => s.Review.Id).ThenBy(s => s.Index).ToArray()));
                }
            }
            if (issues.Count != issueStart) invalid++;
        }

        // A canonical set includes its round. Exact historical copies do not multiply source groups.
        var canonical = validAssignments.GroupBy(a => (a.Row.Round, References: string.Join(",", a.Sources.Select(s =>
                new ReviewItemRef(s.Review.Id, ReviewItemKind.Finding, s.Index, null).ToString()))))
            .Select(group => group.OrderBy(a => a.Row.TaskNumber).ThenBy(a => a.Row.RowIndex).ToArray()).ToArray();
        var repeated = canonical.Sum(group => group.Length - 1);
        var owners = canonical.SelectMany((group, index) => group[0].Sources.Select(s => (s.Identity, Group: index)))
            .ToLookup(x => x.Identity, x => x.Group);
        var overlapping = owners.Where(group => group.Count() > 1).SelectMany(group => group).ToHashSet();
        var ambiguousSources = new HashSet<(long ReviewId, int Index)>();
        var mapped = new Dictionary<(long ReviewId, int Index), ReliabilityPanelFindingCase>();
        for (var index = 0; index < canonical.Length; index++)
        {
            var copies = canonical[index];
            var assignment = copies[0];
            if (overlapping.Contains(index))
            {
                foreach (var copy in copies)
                    issues.Add(new(run, copy.Row.RowIndex, copy.Row.TaskNumber, null, "ambiguous-assignment"));
                foreach (var source in assignment.Sources) ambiguousSources.Add(source.Identity);
                continue;
            }
            var supported = new Dictionary<string, List<Source>>(StringComparer.Ordinal);
            foreach (var source in assignment.Sources)
            {
                var item = new FinalReviewRepairChecklist.Item(
                    new ReviewItemRef(source.Review.Id, ReviewItemKind.Finding, source.Index, null).ToString(),
                    source.Finding.Problem, source.Finding.Fix);
                var key = FinalReviewRepairChecklist.GroupSelected([item])[0].DecisionRule is not null
                    ? AutomaticFinalReviewRepair.EvidenceKey(source.Finding.Fix) : null;
                if (key is null) mapped.Add(source.Identity, Case(source, assignment, null, "unstructured-group"));
                else
                {
                    if (!supported.TryGetValue(key, out var group)) supported.Add(key, group = []);
                    group.Add(source);
                }
            }
            foreach (var group in supported.Values)
            {
                var crossReviewer = group.Select(s => s.Review.Reviewer).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).Count() > 1;
                foreach (var source in group)
                    mapped.Add(source.Identity, Case(source, assignment, crossReviewer ? group[0] : source,
                        crossReviewer ? "consolidated" : "supported-singleton"));
            }
        }

        ReliabilityPanelFindingCase Case(Source source, Assignment assignment, Source? group, string disposition) =>
            new(run, source.Review.Round, source.Review.Id, source.Index, assignment.Row.TaskNumber,
                group?.Review.Id, group?.Index, disposition);

        foreach (var source in sources.Values.OrderBy(s => s.Review.Round).ThenBy(s => s.Review.Id).ThenBy(s => s.Index))
        {
            if (mapped.TryGetValue(source.Identity, out var mappedCase)) cases.Add(mappedCase);
            else cases.Add(new(run, source.Review.Round, source.Review.Id, source.Index, null, null, null,
                evidence.PanelAssignments is null ? "assignment-evidence-unavailable" :
                ambiguousSources.Contains(source.Identity) ? "ambiguous-assignment" : "unassigned"));
        }
        return new(cases.OrderBy(c => c.Round).ThenBy(c => c.ReviewId).ThenBy(c => c.FindingIndex).ToArray(),
            issues.OrderBy(i => i.RowIndex).ThenBy(i => i.ReferenceIndex).ToArray(), assignments.Count,
            canonical.Length - overlapping.Count, repeated, contextOnly, invalid,
            evidence.PanelReviews is null ? 1 : 0, evidence.PanelAssignments is null ? 1 : 0);
    }
}
