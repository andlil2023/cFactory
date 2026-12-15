namespace CFactory.Core;

// Source positions are one-based, before withdrawals; they are not the eventual R...-B... checklist IDs.
public sealed record VerdictDecision(string Id, string Original, string OriginalSeverity, string? EffectiveSeverity,
    string Reason, string Action, string? Justification = null);

public sealed record VerdictAudit(int? TaskNumber, int Attempt, long ReviewExecutionId, string Status,
    IReadOnlyList<VerdictDecision> Decisions, long? CorrectionExecutionId = null, string? Error = null,
    string? OriginalResponse = null, string? CorrectionResponse = null);

public interface IReviewVerdictStore
{
    // A pending audit is the durable, exclusive reservation. It is never deleted on interruption.
    Task<bool> HasVerdictAuditAsync(long runId, int? taskNumber, int attempt);
    Task<bool> TryRecordVerdictAsync(long runId, VerdictAudit audit);
    Task BindCorrectionAsync(AgentExecution execution);
    Task CompleteCorrectionAsync(long runId, VerdictAudit audit);
    Task<IReadOnlyList<VerdictAudit>> ListVerdictAuditsAsync(long runId);
}
