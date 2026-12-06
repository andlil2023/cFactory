using System.Text.Json;

namespace CFactory.Core;

/// <summary>A routing decision, distinct from a review verdict.</summary>
public sealed record ReviewerRoutingDecision(string Name, bool Selected, string Reason);

/// <summary>One final-panel round's routing snapshot, stored as JSON in factory execution output.</summary>
public sealed record ReviewerRoutingRound(int Round, IReadOnlyList<ReviewerRoutingDecision> Decisions)
{
    public const string Stage = "review-routing";
    public const string OutputKind = "review-routing";

    public static bool IsRoutingExecution(AgentExecution execution) =>
        execution.Stage == Stage && execution.Role == "factory";

    /// <summary>Only a succeeded factory execution commits a snapshot. Ignore drafts from failed or interrupted writes.</summary>
    public static ReviewerRoutingRound? ReadCommitted(AgentExecution execution, IReadOnlyList<OutputEvent> output)
    {
        if (!IsRoutingExecution(execution) || execution.State != ExecutionState.Succeeded) return null;
        var payload = output.Single(o => o.Kind == OutputKind);
        return JsonSerializer.Deserialize<ReviewerRoutingRound>(payload.Text)
            ?? throw new InvalidOperationException($"Missing routing snapshot for execution {execution.Id}.");
    }

    public static async Task<IReadOnlyList<ReviewerRoutingRound>> ListCommittedAsync(IRunStore store, long runId) =>
        await ListCommittedAsync(store, await store.ListExecutionsAsync(runId));

    internal static async Task<IReadOnlyList<ReviewerRoutingRound>> ListCommittedAsync(IRunStore store, IReadOnlyList<AgentExecution> executions)
    {
        var rounds = new List<ReviewerRoutingRound>();
        foreach (var execution in executions.Where(e => IsRoutingExecution(e) && e.State == ExecutionState.Succeeded))
            rounds.Add(ReadCommitted(execution, await store.ListOutputAsync(execution.Id))!);
        return rounds;
    }
}
