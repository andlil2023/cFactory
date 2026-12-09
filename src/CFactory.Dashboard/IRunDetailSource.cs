using CFactory.Contracts;

namespace CFactory.Dashboard;

/// <summary>Where the run detail page gets a run's detail from; the store asks the connected factory.</summary>
public interface IRunDetailSource
{
    Task<RunDetailDto?> GetRunDetailAsync(long runId);

    /// <summary>Optional policy-only read, independent of the legacy detail's log transport.</summary>
    Task<RunPolicyDetailDto?> GetRunPolicyAsync(long runId, CancellationToken cancellationToken) =>
        Task.FromResult<RunPolicyDetailDto?>(null);
}

/// <summary>Where the run page and the Metrics page get scorecards and metrics from; the store asks the connected factory. Null when unavailable.</summary>
public interface IMetricsSource
{
    Task<ScorecardDto?> GetScorecardAsync(long runId);
    Task<MetricsDto?> GetMetricsAsync(MetricsQuery query);
}

/// <summary>Where the run page sends its actions; the store invokes them on the connected factory. Never throws: failures come back as unsuccessful results.</summary>
public interface IRunActionSource
{
    Task<RunActionResultDto> StopRunAsync(long runId);
    Task<RunActionResultDto> HoldRunAsync(long runId);
    Task<RunActionResultDto> UnholdRunAsync(long runId);
    Task<RunActionResultDto> ResumeRunAsync(long runId);
    Task<RunActionResultDto> FixRunAsync(long runId, FixRequest request);
    Task<RunActionResultDto> AcceptRunAsync(long runId, AcceptRequest request);
    Task<RunActionResultDto> RetryRunAsync(long runId, RetryRequest request);
    Task<RunActionResultDto> UnblockRunAsync(long runId, UnblockRequest request);
    Task<RunActionResultDto> ProceedRunAsync(long runId);
    Task<RunActionResultDto> CleanRunAsync(long runId);
    Task<RunActionResultDto> OpenPullRequestAsync(long runId);
}
