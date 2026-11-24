using CFactory.Contracts;

namespace CFactory.Dashboard;

/// <summary>Where the run detail page gets a run's detail from; the store asks the connected factory.</summary>
public interface IRunDetailSource
{
    Task<RunDetailDto?> GetRunDetailAsync(long runId);
}
