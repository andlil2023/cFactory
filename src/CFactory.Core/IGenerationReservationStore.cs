namespace CFactory.Core;

/// <summary>Admission only; a reservation does not imply that a process ran.</summary>
public interface IGenerationReservationStore
{
    Task<GenerationReservationResult> ReserveGenerationAsync(GenerationReservationRequest request);
}

public sealed record GenerationReservationRequest(long RunId, int TaskNumber, int Attempt, long ExecutionId,
    string PolicyRevision, string ProjectAlias, string Method, string Mode, string TaskParent);

public enum GenerationReservationDenial { InvalidRequest, Ineligible, BudgetExhausted }

public sealed record GenerationReservationResult(string? GenerationId, GenerationReservationDenial? Denial);
