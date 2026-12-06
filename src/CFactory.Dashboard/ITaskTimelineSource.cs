using CFactory.Contracts;

namespace CFactory.Dashboard;

public interface ITaskTimelineSource
{
    /// <summary>Null is a missing task; connection or dispatch errors fail the query.</summary>
    Task<TaskTimelineDto?> GetTaskTimelineAsync(TaskTimelineQuery query, long connectionGeneration, CancellationToken cancellationToken);
}
