namespace CFactory.Core;

/// <summary>
/// Optional durable capability. Stores without this capability must leave final-review repair to a human.
/// Selection of actionable findings and construction of the repair payload belong to the caller.
/// </summary>
public interface IAutomaticFinalReviewRepairStore
{
    /// <summary>
    /// Atomically consumes the run's single automatic opportunity, records a SendBack with no new
    /// dismissals, and appends the Pending FixRound tasks in order. Returns false if already allocated, the run
    /// is not Running, the round is stale, or the maximum round has been reached. Does not queue
    /// the run or record a human intervention. Exceptions leave no partial allocation.
    /// </summary>
    Task<bool> TryAllocateAutomaticFinalReviewRepairAsync(long runId, int round, int maxReviewRounds,
        IReadOnlyList<string> selected, IReadOnlyList<TaskDraft> repairs, string note);

    Task<AutomaticFinalReviewRepairAllocation?> GetAutomaticFinalReviewRepairAsync(long runId);
}

/// <summary>Durable link to the originating panel, ordinary send-back decision and first repair task.</summary>
public sealed record AutomaticFinalReviewRepairAllocation(long RunId, int Round, int TaskNumber,
    long DecisionId, DateTimeOffset CreatedAt);

internal static class AutomaticFinalReviewRepair
{
    /// <summary>
    /// Rule-bearing findings share an owner only when their complete structured case, expected result,
    /// proof target and boundary agree. Incomplete evidence stays separate; findings without a usable
    /// rule retain the legacy loose bucket. Verdicts are context for every task.
    /// </summary>
    internal sealed record TaskGroups(
        IReadOnlyList<IReadOnlyList<FinalReviewRepairChecklist.Item>> Parts,
        IReadOnlyList<FinalReviewRepairChecklist.Item> Verdicts);

    private static bool IsVerdict(FinalReviewRepairChecklist.Item item) =>
        ReviewItemRef.Parse(item.Reference)?.Kind == ReviewItemKind.Criterion;

    internal static TaskGroups GroupTasks(IReadOnlyList<FinalReviewRepairChecklist.Item> items)
    {
        var parts = new List<IReadOnlyList<FinalReviewRepairChecklist.Item>>();
        var loose = new List<FinalReviewRepairChecklist.Item>();
        var verdicts = new List<FinalReviewRepairChecklist.Item>();
        var keys = new Dictionary<string, List<FinalReviewRepairChecklist.Item>>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (IsVerdict(item)) { verdicts.Add(item); continue; }
            var rule = FinalReviewRepairChecklist.GroupSelected([item])[0].DecisionRule;
            if (rule is null) { loose.Add(item); continue; }
            var key = EvidenceKey(item.FixOrReason);
            if (key is not null && keys.TryGetValue(key, out var existing)) existing.Add(item);
            else
            {
                var members = new List<FinalReviewRepairChecklist.Item> { item };
                parts.Add(members);
                if (key is not null) keys.Add(key, members);
            }
        }
        if (loose.Count > 0) parts.Add(loose);
        if (parts.Count == 0)
        {
            parts.Add(verdicts);
            verdicts = [];
        }

        return new TaskGroups(parts, verdicts);
    }

    // A shared edit location is not proof of equivalent findings. Batch compatible singleton
    // checklists for one test, keeping every reference, case, disposition and reviewer recheck.
    private static TaskGroups BatchTestEdits(TaskGroups groups, IReadOnlyList<Review> reviews, Specification? specification)
    {
        if (groups.Parts.Count < 2 || specification is null) return groups;
        var targets = new Dictionary<(string File, string Test, string Criterion), List<int>>();
        for (var i = 0; i < groups.Parts.Count; i++)
        {
            if (groups.Parts[i] is not [var item] || !HasTestEditAnchors(item.FixOrReason) ||
                ReviewItemRef.Parse(item.Reference) is not { Index: int index } reference ||
                reviews.FirstOrDefault(r => r.Id == reference.ReviewId) is not { Reviewer: not null } review ||
                index < 0 || index >= review.Findings.Count ||
                review.Findings[index] is not { Severity: RuleSeverity.Must, File: { } file, RepairTest: { } test,
                    Criterion: { } criterion, MissingExecutionEvidence: false } ||
                string.IsNullOrWhiteSpace(file) || file.Contains('\\') || file.Contains(':') ||
                file.Split('/').Any(s => s is "" or "." or "..") ||
                !specification.Criteria.Any(c => c.Id == criterion && c.Check == CriterionCheck.Test)) continue;
            var key = (file, test, criterion);
            if (!targets.TryGetValue(key, out var matches)) targets[key] = matches = [];
            matches.Add(i);
        }
        var parts = groups.Parts.ToArray();
        foreach (var matches in targets.Values.Where(m => m.Count > 1))
        {
            parts[matches[0]] = matches.SelectMany(index => parts[index]).ToArray();
            foreach (var index in matches.Skip(1)) parts[index] = [];
        }
        return groups with { Parts = parts.Where(p => p.Count > 0).ToArray() };
    }

    internal static IReadOnlyList<PanelRepairAssignment> BuildAssignments(TaskGroups groups) =>
        groups.Parts.Select(part =>
        {
            var members = part.Concat(groups.Verdicts).ToArray();
            return new PanelRepairAssignment(
                members.Where(item => ReviewItemRef.Parse(item.Reference)?.Kind == ReviewItemKind.Finding)
                    .Select(item => item.Reference).ToArray(),
                members.Where(IsVerdict).Select(item => item.Reference).ToArray());
        }).ToArray();

    internal static IReadOnlyList<TaskDraft> BuildTasks(int round, IReadOnlyList<FinalReviewRepairChecklist.Item> items,
        IReadOnlyList<Review> reviews, Specification? specification, IReadOnlyList<string> operatorDecisions, TaskEvidence? executionRequests = null)
    {
        var groups = BatchTestEdits(GroupTasks(items), reviews, specification);
        var assignments = BuildAssignments(groups);
        var parts = groups.Parts;
        var verdicts = groups.Verdicts;
        // Include full criterion details, not just IDs: an implementation must know what check proves the repair.
        var criteria = specification?.Criteria ?? [];
        var details = criteria.Select(c => $"- {c.Id}: {c.Text}\n  Check: {c.Check.ToString().ToLowerInvariant()}\n  How: {c.How}");
        var drafts = new List<TaskDraft>();
        for (var i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            var split = parts.Count > 1;
            var owners = part.Concat(verdicts).Select(item => ReviewItemRef.Parse(item.Reference)).Where(r => r is not null)
                .Select(r => r!.ReviewId).ToHashSet();
            var feedback = reviews.Where(r => owners.Contains(r.Id)).Select(r => $"- [{r.Reviewer}] {r.Summary}");
            var description = $"Automatic final-review repair from round {round}{(split ? $", part {i + 1} of {parts.Count}" : "")}.\n" +
                "Repair the selected blocking items, then run normal verification and task review. " +
                "The final panel must judge the result; do not accept or dismiss findings yourself.\n" +
                (split ? "This task covers only the items below. The other items of the round have their own tasks; leave them alone here.\n" : "") +
                "\nSelected references: " + string.Join(", ", part.Select(item => item.Reference)) +
                "\n\n## Repair checklist\n" + FinalReviewRepairChecklist.Render(part) +
                (verdicts.Count == 0 ? "" :
                    "\n\n## Unmet criteria\nThe panel reported these criteria as unmet. They are context for the checklist above; " +
                    "the panel judges them again after all repairs.\n" + FinalReviewRepairChecklist.Render(verdicts)) +
                "\n\nReviewer feedback:\n" + string.Join("\n", feedback) +
                OperatorDecisions.TaskSection(operatorDecisions) +
                "\n\nAcceptance criteria:\n" + string.Join("\n", details);
            drafts.Add(new TaskDraft(
                $"Automatic repair of review findings (round {round}{(split ? $", part {i + 1} of {parts.Count}" : "")})",
                description, [.. criteria.Select(c => c.Id)], [], FixRound: round, Evidence: executionRequests) { PanelAssignment = assignments[i] });
        }
        return drafts;
    }

    // Each case must carry explicit anchors; arbitrary prose and test names are not semantic IDs.
    internal static string? EvidenceKey(string? text) => ParseEvidence(text, forTestEdit: false);

    private static bool HasTestEditAnchors(string? text) => ParseEvidence(text, forTestEdit: true) is not null;

    private static string? ParseEvidence(string? text, bool forTestEdit)
    {
        if (text is null) return null;
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var cases = new List<string>();
        var triggers = new HashSet<string>(StringComparer.Ordinal);
        string? trigger = null, expected = null, target = null, boundary = null;
        bool Finish()
        {
            if (trigger is null || expected is null || target is null || boundary is null) return false;
            static string Encode(params string[] values) => string.Concat(values.Select(v => $"{v.Length}:{v}"));
            if (!triggers.Add(Encode(trigger, target, boundary))) return false;
            cases.Add(Encode(trigger, expected, target, boundary));
            trigger = expected = target = boundary = null;
            return true;
        }
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            var proofDetail = trimmed.StartsWith("Proof:", StringComparison.OrdinalIgnoreCase);
            if (proofDetail)
            {
                trimmed = trimmed[6..].Trim();
                if (trimmed.Length == 0) return null;
            }
            var fields = trimmed.Split(';').Select(s => s.Trim()).ToArray();
            // Only for shared edit ownership, keep a standalone value like "Expected: 42; input
            // unchanged" intact. Never absorb another label, an empty value or a proof wrapper.
            if (forTestEdit && !proofDetail && fields.Length > 1 &&
                (fields[0].StartsWith("Case:", StringComparison.OrdinalIgnoreCase) ||
                 fields[0].StartsWith("Expected:", StringComparison.OrdinalIgnoreCase)) &&
                fields[0][(fields[0].IndexOf(':') + 1)..].Trim().Length > 0 &&
                fields.Skip(1).All(s => s.Length > 0 && !s.Contains(':')))
                fields = [trimmed];
            foreach (var rawField in fields)
            {
                var field = rawField;
                if (field.StartsWith("Proof:", StringComparison.OrdinalIgnoreCase))
                {
                    // A second wrapper is ambiguous, not an anchor-bearing proof value.
                    if (trigger is null || proofDetail) return null;
                    field = field[6..].Trim();
                    if (field.Length == 0) return null;
                    proofDetail = true;
                }
                string? Value(string label) => field.StartsWith(label, StringComparison.OrdinalIgnoreCase)
                    ? field[label.Length..].Trim() : null;
                // Proof text may carry proof anchors, but a labeled case or outcome in it is
                // ambiguous, not ordinary detail and not evidence for a new case or outcome.
                if (proofDetail && (Value("Case:") is not null || Value("Expected:") is not null)) return null;
                var value = proofDetail ? null : Value("Case:");
                if (value is not null)
                {
                    if (trigger is not null && !Finish()) return null;
                    if (value.Length == 0) return null;
                    trigger = value;
                }
                else if (!proofDetail && (value = Value("Expected:")) is not null)
                {
                    if (trigger is null || expected is not null || value.Length == 0) return null;
                    expected = value;
                }
                else if ((value = Value("Proof target:")) is not null)
                {
                    if (trigger is null || target is not null || value.Length == 0) return null;
                    target = value;
                }
                else if ((value = Value("Proof boundary:")) is not null)
                {
                    if (trigger is null || boundary is not null || value.Length == 0) return null;
                    boundary = value;
                }
                else if (field.StartsWith("Proof:", StringComparison.OrdinalIgnoreCase)) return null;
                else if (fields.Length > 1 && trigger is not null && !proofDetail) return null;
            }
        }
        if (trigger is not null && !Finish()) return null;
        if (cases.Count == 0) return null;
        cases.Sort(StringComparer.Ordinal);
        return string.Concat(cases.Select(c => $"{c.Length}:{c}"));
    }
}
