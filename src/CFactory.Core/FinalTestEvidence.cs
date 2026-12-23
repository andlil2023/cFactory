using System.Text.Json;
using System.Text.Json.Serialization;

namespace CFactory.Core;

/// <summary>Observations from a single final suite. Never promote historical task results to final proof.</summary>
internal sealed class FinalTestEvidence
{
    internal const string Kind = "final-test-evidence";
    private readonly List<(int Position, TaskTestVerificationEvidence Report)> reports = [];
    private sealed record Row([property: JsonRequired] int Position, string Command, string Project, string Image, string Method,
        string TestName, [property: JsonRequired] SelectedTestOutcome Outcome, [property: JsonRequired] bool CaseAmbiguous);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter<SelectedTestOutcome>(allowIntegerValues: false) },
        AllowDuplicateProperties = false
    };
    private sealed record Snapshot(long Invocation, string Candidate, Row[] Results);

    internal static TaskEvidence[] Requests(IReadOnlyList<PlanTask> tasks, Specification? specification) =>
        [.. tasks.Select(t => t.Evidence).OfType<TaskEvidence>().Where(e => !e.IsFinalCommandRepair &&
            (e.RequiredTests?.Count > 0 || e.RequiredCases?.Count > 0 || e.FixtureFiles?.Count > 0) &&
            specification?.Criteria.Any(c => c.Id.Equals(e.Criterion, StringComparison.OrdinalIgnoreCase) &&
                c.Check == CriterionCheck.Manual) != true)];

    // A panel repair works against the integrated candidate. Inherit requests, never outcomes,
    // and don't recursively copy earlier rounds' aggregate obligations.
    internal static TaskEvidence? RepairRequests(IReadOnlyList<PlanTask> tasks, Specification? specification)
    {
        var sources = Requests([.. tasks.Where(t => t.State == TaskState.Done && t.FixRound is null)], specification);
        if (sources.Length == 0) return null;
        var criteria = string.Join(", ", sources.Select(e => e.Criterion).Distinct(StringComparer.OrdinalIgnoreCase));
        return new TaskEvidence(criteria, "After panel repair, recheck completed task execution requirements",
            "All inherited fixtures, methods and cases pass on the current candidate")
        {
            FixtureFiles = [.. sources.SelectMany(e => e.FixtureFiles ?? []).Distinct(StringComparer.Ordinal)],
            RequiredTests = [.. sources.SelectMany(e => e.RequiredTests ?? []).Distinct(StringComparer.Ordinal)],
            RequiredCases = [.. sources.SelectMany(e => e.RequiredCases ?? []).Distinct()]
        };
    }

    internal void Add(int position, TaskTestVerificationEvidence report) => reports.Add((position, report));

    internal string ValidateAndSerialize(long invocation, string candidate, IReadOnlyList<TaskEvidence> requests, string root)
    {
        var rows = reports.SelectMany(p => p.Report.Results).ToArray();
        if (!rows.Any(r => r.Outcome == SelectedTestOutcome.Passed) || rows.Any(r => r.Project is null || r.CodeBase is null || r.FixtureImage is null ||
            r.Outcome is not (SelectedTestOutcome.Passed or SelectedTestOutcome.Skipped)))
            throw new WorkspaceException("Final test evidence is missing, ambiguous or non-passing. Check the configured test report and producer.");
        foreach (var group in rows.GroupBy(r => r.CodeBase!))
        {
            var image = TaskExecutionProof.ImageHash(group.Key);
            if (group.Any(r => r.FixtureImage != image))
                throw new WorkspaceException("Final test producer changed during verification.");
        }
        foreach (var request in requests)
            if (TaskExecutionProof.Missing(request, rows, root) is { } gap)
                throw new WorkspaceException($"Final verification did not establish required test execution: {gap.Obligation}.");
        // Never persist absolute DLL paths or arbitrary console output in the lookup.
        var results = reports.SelectMany(p => p.Report.Results.Select(r => new Row(p.Position, p.Report.Command,
            r.Project!, r.FixtureImage!, r.Method, r.TestName, r.Outcome, r.CaseAmbiguous))).ToArray();
        return JsonSerializer.Serialize(new Snapshot(invocation, candidate, results), Json);
    }

    internal static async Task<Func<string, int, CancellationToken, Task<string>>> BindAsync(IRunStore store,
        long run, FinalVerificationInvocation pass, Func<string, int, CancellationToken, Task<string>> historical,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!pass.Completed || pass.RunId != run || pass.Outcomes.Count == 0 || string.IsNullOrWhiteSpace(pass.CandidateSha) ||
            pass.Outcomes.Any(o => o.Outcome != FinalVerificationOutcome.Passed || o.ExitCode != 0)) return historical;
        var events = (await store.ListOutputAsync(pass.ExecutionId)).Where(e => e.Kind == Kind).ToArray();
        if (events.Length != 1) return historical;
        Snapshot? snapshot;
        try { snapshot = JsonSerializer.Deserialize<Snapshot>(events[0].Text, Json); }
        catch (JsonException) { return historical; }
        if (snapshot?.Invocation != pass.Id || snapshot.Candidate != pass.CandidateSha || snapshot.Results is not { Length: > 0 } rows ||
            rows.Any(r => r is null || r.Position < 0 || r.Position >= pass.Outcomes.Count ||
                pass.Outcomes[r.Position].Position != r.Position || pass.Outcomes[r.Position].Name != r.Command ||
                string.IsNullOrWhiteSpace(r.Method) || string.IsNullOrWhiteSpace(r.TestName) || string.IsNullOrWhiteSpace(r.Project) ||
                r.Image is not { Length: 64 } || !r.Image.All(char.IsAsciiHexDigit) ||
                r.Outcome is not (SelectedTestOutcome.Passed or SelectedTestOutcome.Skipped))) return historical;
        ct.ThrowIfCancellationRequested();
        var final = TestResultLookup.BindPages(id => rows.Where(r => r.Method == id || r.TestName == id),
            $"final verification on candidate {pass.CandidateSha}, invocation {pass.Id}, execution {pass.ExecutionId}; not criterion proof", true, true);
        return (id, offset, token) => rows.Any(r => r.Method == id || r.TestName == id)
            ? final(id, offset, token) : historical(id, offset, token);
    }
}
