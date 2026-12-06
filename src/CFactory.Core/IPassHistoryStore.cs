namespace CFactory.Core;

/// <summary>Factory-owned bounded implementation handoffs, scoped to a run and task.</summary>
public interface IPassHistoryStore
{
    Task<string?> GetPassHistoryAsync(long runId, int? task);
    Task SetPassHistoryAsync(long runId, int? task, string? history);
}
