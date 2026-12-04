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
