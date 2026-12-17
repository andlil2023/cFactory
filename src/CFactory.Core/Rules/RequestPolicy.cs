namespace CFactory.Core;

/// <summary>
/// Minimal identity of one captured rule occurrence. Position is a zero-based index in the
/// canonical inventory and must be interpreted with the aggregate policy revision.
/// Revision is the content revision of this definition, not the aggregate revision.
/// </summary>
public sealed record RuleDefinitionReference(int Position, string Id, string Revision);

/// <summary>Resolves to a definition occurrence in the receipt's snapshot. The ID lives in the inventory.</summary>
public sealed record RequestRuleReference(int Position, string Revision);

public enum RequestDispatchEvidence
{
    NotDispatched,
    IntentRecorded,
    RunnerReturned,
    Unknown, // A readable receipt with unavailable dispatch evidence.
}

/// <summary>
/// Local factory evidence only. Null Prepared means unreadable preparation evidence on read; writes
/// record a known preparation state. Null IncludedRules means unknown, not an empty selection. Stage,
/// role, task and attempt belong to the linked execution; panel attribution can be supplied before judging.
/// </summary>
public sealed record RequestPolicyReceipt(long ExecutionId, bool? Prepared, RequestDispatchEvidence Dispatch,
    string? PolicyRevision, IReadOnlyList<RequestRuleReference>? IncludedRules, string? Reviewer = null, int? Round = null);

/// <summary>Optional run-store capability. No receipt is inferred from execution state.</summary>
public interface IRequestPolicyStore
{
    /// <summary>Attempts an optional write. Return promptly with a task and check the budget before issuing the write.</summary>
    Task SaveRequestPolicyAsync(RequestPolicyReceipt receipt, CancellationToken ct = default);
    Task<IReadOnlyList<RequestPolicyReceipt>> ListRequestPoliciesAsync(long runId);
}

// In-memory only. A builder supplies the exact instances it rendered, or leaves Policy null for unknown.
internal sealed record PromptPolicy(IReadOnlyList<Rule> IncludedRules, string? Reviewer = null, int? Round = null);
internal sealed record PreparedPrompt(string Text, PromptPolicy? Policy = null);
internal sealed record PreparedAgentRequest(AgentRequest Request, PromptPolicy? Policy = null, DeliveryEvidence? Delivery = null);

internal interface IPreparedAttemptServices
{
    Task<CheckAgentRun> RunPreparedAgentAsync(string stepName, string role, ToolProfile tools, PreparedPrompt prompt,
        IReadOnlyList<string> notes, CancellationToken ct);
}

internal static class AttemptPolicyExtensions
{
    // Alternate attempt services still receive the same prompt and notes via their string-only contract.
    public static Task<CheckAgentRun> RunPreparedAgentAsync(this IAttemptServices services, string stepName, string role,
        ToolProfile tools, PreparedPrompt prompt, IReadOnlyList<string> notes, CancellationToken ct) =>
        services is IPreparedAttemptServices prepared
            ? prepared.RunPreparedAgentAsync(stepName, role, tools, prompt, notes, ct)
            : services.RunAgentAsync(stepName, role, tools, prompt.Text, notes, ct);
}
