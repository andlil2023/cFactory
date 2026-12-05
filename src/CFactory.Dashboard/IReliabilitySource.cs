using CFactory.Contracts;

namespace CFactory.Dashboard;

public interface IReliabilitySource
{
    /// <summary>Null means the history is unavailable, not that no completion was reported.</summary>
    Task<ExternalCompletionHistoryDto?> GetExternalCompletionAsync(long runId, long connectionGeneration,
        CancellationToken cancellationToken);

    Task<RunActionResultDto> SetExternalCompletionAsync(long runId, long connectionGeneration,
        ExternalCompletionRequest request);
}
