namespace CFactory.Core;

/// <summary>Private, original command specifications enrolled at run creation, before environment expansion.</summary>
public interface IFinalVerificationEnrollmentStore
{
    Task<Run> AddEnrolledRunAsync(string source, string title, PbiSnapshot snapshot, string repo, string repoPath,
        IReadOnlyList<VerifyCommand> commands, long? proceedsFrom = null,
        string agentBackend = AgentBackends.ClaudeCode, string hostingProvider = GitHosting.AzureDevOps,
        string? githubRepository = null);

    Task<IReadOnlyList<VerifyCommand>?> GetFinalVerificationEnrollmentAsync(long runId);
}

/// <summary>Independent candidate verification; command positions are zero-based and belong to one invocation only.</summary>
public enum FinalVerificationOutcome { Passed, Failed, TimedOut, Cancelled }
public sealed record FinalVerificationCommandOutcome(int Position, string Name, FinalVerificationOutcome Outcome, int? ExitCode, TimeSpan Duration);
public sealed record FinalVerificationInvocation(long Id, long RunId, string CandidateSha, long ExecutionId, bool Completed, IReadOnlyList<FinalVerificationCommandOutcome> Outcomes)
{
    /// <summary>The failed invocation that spent this candidate's automatic retry allowance.</summary>
    public long? RetryOf { get; init; }
}

/// <summary>Private input for a repair, separate from the public command outcome and output history.</summary>
public sealed record FinalCommandEvidence(IReadOnlyList<string> Diagnostic, bool IsExcerpt, IReadOnlyList<string> FailedTests)
{
    public const int MaxLines = 100;
}

/// <summary>Inclusive sequence numbers of the retained verify events for one command; (0,0,0) records silence.</summary>
public sealed record FinalConsoleSpan(int FirstSeq, int LastSeq, int Count);

public interface IFinalVerificationStore
{
    Task<long> StartFinalVerificationAsync(long runId, string candidateSha, long executionId, long? retryOf = null);
    Task AddFinalVerificationOutcomeAsync(long invocationId, FinalVerificationCommandOutcome outcome,
        FinalCommandEvidence? evidence = null, FinalConsoleSpan? console = null);
    Task<FinalConsoleSpan?> ReadFinalConsoleSpanAsync(long invocationId, int position);
    /// <summary>Null means not recorded; an empty Diagnostic list means a recorded silent failure.</summary>
    Task<FinalCommandEvidence?> ReadFinalCommandEvidenceAsync(long invocationId, int position);
    Task CompleteFinalVerificationAsync(long invocationId);
    Task<IReadOnlyList<FinalVerificationInvocation>> ListFinalVerificationsAsync(long runId);
    Task<FinalVerificationInvocation?> FindFinalVerificationPassAsync(long runId, string candidateSha);
}
