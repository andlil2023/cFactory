namespace CFactory.Core;

/// <summary>Only a failed command on the latest, unchanged candidate can authorize a repeat.</summary>
public static class FinalVerificationRetry
{
    internal static async Task<long?> EligibleAsync(IRunStore store, Run run, IReadOnlyList<VerifyCommand> suite)
    {
        if (store is not IFinalVerificationStore history || string.IsNullOrWhiteSpace(run.CommitSha)) return null;
        var attempts = await history.ListFinalVerificationsAsync(run.Id);
        if (attempts.LastOrDefault() is not { Completed: false } source || source.CandidateSha != run.CommitSha ||
            attempts.Any(i => i.CandidateSha == run.CommitSha && i.RetryOf is not null)) return null;
        var latest = (await store.ListExecutionsAsync(run.Id)).LastOrDefault(e => e.Stage == "final-verification");
        if (latest?.Id != source.ExecutionId || latest.State != ExecutionState.Failed) return null;
        if (source.Outcomes.Count == 0 || source.Outcomes.Count > suite.Count ||
            source.Outcomes.Where((o, i) => o.Position != i || o.Name != suite[i].Name ||
                (i < source.Outcomes.Count - 1 && (o.Outcome != FinalVerificationOutcome.Passed || o.ExitCode != 0))).Any())
            return null;
        return (await FailedTestsAsync(store, source)).Count > 0 ? source.Id : null;
    }

    /// <summary>Never scan the combined log: it includes output from earlier successful commands.</summary>
    public static async Task<IReadOnlyList<string>> FailedTestsAsync(IRunStore store, FinalVerificationInvocation attempt)
    {
        if (store is not IFinalVerificationStore history || attempt.Outcomes.LastOrDefault() is not
            { Outcome: FinalVerificationOutcome.Failed, ExitCode: not null and not 0 } failed) return [];
        if (await history.ReadFinalCommandEvidenceAsync(attempt.Id, failed.Position) is { } evidence)
            return evidence.FailedTests;

        // The gate classifies just the failed command, including names outside the retained log.
        // Pre-upgrade runs without test-impact enrollment also have this event.
        var events = await store.ListOutputAsync(attempt.ExecutionId);
        var report = events.LastOrDefault(o => o.Kind == "test-impact-misses");
        if (report is not null && FinalRunMisses.Read(report.Text) is { } misses)
            return [.. misses.Selected.Concat(misses.Trimmed).Concat(misses.Unselected).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        if (await history.ReadFinalConsoleSpanAsync(attempt.Id, failed.Position) is not { } span) return [];
        var lines = events.Where(o => o.Kind == "verify" && o.Seq >= span.FirstSeq && o.Seq <= span.LastSeq).ToList();
        return lines.Count == span.Count ? FinalRunMisses.FailedTests(lines.Select(o => o.Text)) : [];
    }
}
