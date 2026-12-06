namespace CFactory.Core;

/// <summary>A benchmark: k runs per case, and the configuration it started with (JSON).</summary>
public sealed record BenchRun(long Id, string? Label, int K, string ConfigJson, DateTimeOffset CreatedAt,
    DateTimeOffset? FinishedAt);

/// <summary>One run of a case. Result is passed, failed or error; null until known. GradeJson holds the grader commands' results.</summary>
public sealed record BenchItem(long BenchId, string CaseName, int Iteration, long RunId, string? Result, string? GradeJson);

/// <summary>A run to queue for a benchmark.</summary>
public sealed record BenchRunSpec(string CaseName, int Iteration, string Title, PbiSnapshot Snapshot,
    string Repo, string RepoPath, string BaseCommit, string AgentBackend = AgentBackends.ClaudeCode,
    string HostingProvider = GitHosting.AzureDevOps, string? GitHubRepository = null,
    IReadOnlyList<VerifyCommand>? FinalVerification = null);

public static class BenchResults
{
    public const string Passed = "passed";
    public const string Failed = "failed";
    public const string Error = "error";
}

public interface IBenchStore
{
    /// <summary>Creates the benchmark, its Queued runs (source bench:&lt;case&gt;#&lt;n&gt;) and its items in one transaction.</summary>
    Task<BenchRun> CreateBenchAsync(string? label, int k, string configJson, IReadOnlyList<BenchRunSpec> runs);

    Task<BenchRun?> GetBenchAsync(long id);

    Task<IReadOnlyList<BenchRun>> ListBenchesAsync();

    Task<IReadOnlyList<BenchItem>> ListBenchItemsAsync(long benchId);

    Task SetBenchItemResultAsync(long benchId, string caseName, int iteration, string result, string? gradeJson);

    Task SetBenchFinishedAsync(long benchId);
}
