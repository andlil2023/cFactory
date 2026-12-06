namespace CFactory.Core.Metrics;

public sealed record ScorecardPanelReview(long Id, string Reviewer, int Round, ReviewStatus? Status)
{
    public static IReadOnlyList<ScorecardPanelReview> FromReviews(IEnumerable<Review> reviews) =>
        [.. reviews.Where(r => r.Reviewer is not null && r.Round.HasValue)
            .Select(r => new ScorecardPanelReview(r.Id, r.Reviewer!, r.Round!.Value, r.Status))];
}

public interface IScorecardPanelReader
{
    Task<IReadOnlyList<ScorecardPanelReview>> ListScorecardPanelAsync(long runId);
}

/// <summary>The stored data of one run that the scorecard is computed from.</summary>
public sealed record RunMetricsData(
    Run Run,
    IReadOnlyList<AgentExecution> Executions,
    IReadOnlyList<PlanTask> Tasks,
    IReadOnlyList<Replan> Replans,
    IReadOnlyList<StoredFeedback> Feedback,
    IReadOnlyList<ScorecardPanelReview> PanelReviews,
    IReadOnlyList<VerifyResult> VerifyResults,
    Specification? Specification,
    IReadOnlyList<RunPause> Pauses,
    IReadOnlyList<Intervention> Interventions,
    PrOutcome? PrOutcome = null)
{
    /// <summary>The model of the latest implement execution; null when the run has none.</summary>
    public string? ImplementModel =>
        Executions.Where(e => e.Role == "implement").OrderByDescending(e => e.Id).Select(e => e.Model).FirstOrDefault();

    public static async Task<RunMetricsData?> LoadAsync(IRunStore store, long runId)
    {
        var run = await store.GetRunAsync(runId);
        return run is null ? null : await LoadAsync(store, run);
    }

    public static async Task<RunMetricsData> LoadAsync(IRunStore store, Run run) => new(
        run,
        await store.ListExecutionsAsync(run.Id),
        await store.ListTasksAsync(run.Id),
        await store.ListReplansAsync(run.Id),
        await store.ListStoredFeedbackAsync(run.Id),
        store is IScorecardPanelReader panel ? await panel.ListScorecardPanelAsync(run.Id)
            : ScorecardPanelReview.FromReviews(await store.ListReviewsAsync(run.Id)),
        await store.ListVerifyResultsAsync(run.Id),
        await store.GetSpecificationAsync(run.Id),
        await store.ListPausesAsync(run.Id),
        await store.ListInterventionsAsync(run.Id),
        await store.GetPrOutcomeAsync(run.Id));

    /// <summary>The data of every finished repository run, oldest first.</summary>
    public static async Task<IReadOnlyList<RunMetricsData>> LoadFinishedRepositoryRunsAsync(IRunStore store)
    {
        var result = new List<RunMetricsData>();
        foreach (var run in await store.ListRunsAsync())
            if (FactoryMetrics.IsFinishedRepositoryRun(run)) result.Add(await LoadAsync(store, run));
        return result;
    }
}
