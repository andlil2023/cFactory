namespace CFactory.Core;

public enum GenerationOutcome { Failed, Canceled, Sealed }
public enum GenerationDiagnostic { None, GenerationFailed, Canceled, Sealed }
public enum GenerationMethodEvidence { NotAvailable, Invoked, Completed }

/// <summary>Terminal metadata only. Digests are lowercase SHA-256 hex; manifest references are content digests, not paths.</summary>
public sealed record GenerationCompletion(string GenerationId, GenerationOutcome Outcome,
    GenerationDiagnostic Diagnostic, string InputFingerprint, string InputHash,
    GenerationMethodEvidence MethodEvidence, string? ManifestHash);

/// <summary>Commits the first terminal result. Diagnostic summaries are factory-owned ASCII,
/// limited to 256 UTF-8 bytes; caller-authored process text is never accepted.</summary>
public interface IGenerationResultStore
{
    Task<bool> CompleteGenerationAsync(GenerationCompletion completion);
    Task<IReadOnlyList<GenerationHistoryRecord>> GetGenerationHistoryAsync(long runId);
}

/// <summary>A reservation and, only when completed, its immutable terminal metadata.</summary>
public sealed record GenerationHistoryRecord(long ReservationOrder, string GenerationId, long RunId,
    int TaskNumber, int Attempt, long ExecutionId, string PolicyRevision, string ProjectAlias,
    string Method, string Mode, string TaskParent, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt,
    GenerationHistoryResult? Result);

public sealed record GenerationHistoryResult(GenerationOutcome Outcome, string DiagnosticSummary,
    string InputFingerprint, string InputHash, GenerationMethodEvidence MethodEvidence, string? ManifestHash);
