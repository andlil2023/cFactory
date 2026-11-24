using CFactory.Contracts;
using CFactory.Core;

namespace CFactory.Host;

public sealed class DtoMapper
{
    public RunDto ToDto(Run run, IReadOnlyList<AgentExecution> executions) => new(
        run.Id, run.Source, run.Title, run.State.ToString(), run.FailureReason, run.Snapshot.Sha256,
        run.CreatedAt, run.StartedAt, run.FinishedAt,
        executions.OrderBy(e => e.Id).LastOrDefault()?.Model,
        executions.Sum(e => e.InputTokens), executions.Sum(e => e.OutputTokens));

    public ExecutionDto ToDto(AgentExecution e) => new(
        e.Id, e.RunId, e.Stage, e.Role, e.Model, e.State.ToString(), e.StartedAt, e.FinishedAt,
        e.InputTokens, e.OutputTokens, e.Error);

    public OutputEventDto ToDto(OutputEvent o) => new(o.ExecutionId, o.Seq, o.At, o.Kind, o.Text);
}
