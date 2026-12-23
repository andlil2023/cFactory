using System.Text.Json;
using System.Text.Json.Serialization;

namespace CFactory.Core;

public sealed record RepoConfig
{
    public string Path { get; init; } = "";
    public string BaseBranch { get; init; } = "main";
    /// <summary>Use the exact local branch tip without fetching. Factory push and PR actions are refused.</summary>
    public bool LocalOnly { get; init; }
    /// <summary>Maximum acceptance criteria in a new investigation.</summary>
    public int MaxAcceptanceCriteria { get; init; } = 6;
    /// <summary>MaxAcceptanceCriteria, at least 1.</summary>
    [JsonIgnore] public int EffectiveMaxAcceptanceCriteria => Math.Max(1, MaxAcceptanceCriteria);
    public string? HostingProvider { get; init; }
    [JsonPropertyName("githubRepository")] public string? GitHubRepository { get; init; }
    /// <summary>Operator-owned links, never evidence that a merge is present.</summary>
    [JsonPropertyName("githubDeliveries"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<GitHubDelivery>? GitHubDeliveries { get; init; }
    /// <summary>Commands run in the worktree after every attempt that changed something; all must succeed.</summary>
    public List<VerifyCommand> Verify { get; init; } = [];
    /// <summary>Enroll the original full suite for an independent committed-candidate gate.</summary>
    public bool FinalVerification { get; init; }
    /// <summary>Collect per-case TRX evidence on every ordinary configured task test pass, including new fixtures.</summary>
    public bool CaptureTaskTestResults { get; init; }
    /// <summary>Deterministic per-task test selection; implies full final verification enrollment.</summary>
    public CFactory.Core.TestImpact.TestImpactConfig? TestImpact { get; init; }
    /// <summary>Whether a review agent judges an attempt after verify accepted it.</summary>
    public bool Review { get; init; } = true;
    /// <summary>Whether a read-only investigator restates the PBI as a specification before the implement step.</summary>
    public bool Investigate { get; init; } = true;
    /// <summary>Whether the implement agent may run the verify commands itself.</summary>
    public bool SelfVerify { get; init; } = true;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ArtifactGenerationConfig? ArtifactGeneration { get; init; }
    /// <summary>Overrides for ordinary Pi repository runs only. Qualified IDs select an explicitly configured local model.</summary>
    public Dictionary<string, string> PiModels { get; init; } = [];
    public Dictionary<string, PiQuickCheck> PiQuickChecks { get; init; } = [];
    public const int DefaultPiQuickCheckMaxCalls = 10;
    /// <summary>Maximum Pi quick-check calls that may launch per implementation attempt.</summary>
    public int PiQuickCheckMaxCalls { get; init; } = DefaultPiQuickCheckMaxCalls;
    /// <summary>Names of the reviewers this repo runs; null runs every enabled reviewer.</summary>
    public List<string>? Reviewers { get; init; }
    /// <summary>Things outside the repository a task may wait for; null or missing means no task can be blocked.</summary>
    public List<ExternalDependency>? ExternalDependencies { get; init; }
}

/// <summary>Repository-local declaration of eligible artifact generation inputs.</summary>
public sealed record ArtifactGenerationConfig
{
    public bool Enabled { get; init; }
    public Dictionary<string, ArtifactProject>? Projects { get; init; }
    public List<string>? AllowedExtensions { get; init; }
    public List<string>? AllowedDestinations { get; init; }
    public List<string>? ProtectedPaths { get; init; }
    [JsonNumberHandling(JsonNumberHandling.Strict)] public int MaxCallsPerAttempt { get; init; } = 3;
    [JsonNumberHandling(JsonNumberHandling.Strict)] public int TimeoutSeconds { get; init; } = 120;
    [JsonNumberHandling(JsonNumberHandling.Strict)] public int MaxFiles { get; init; } = 32;
    [JsonNumberHandling(JsonNumberHandling.Strict)] public long MaxFileBytes { get; init; } = 2097152;
    [JsonNumberHandling(JsonNumberHandling.Strict)] public long MaxGenerationBytes { get; init; } = 8388608;
    [JsonNumberHandling(JsonNumberHandling.Strict)] public long MaxRunBytes { get; init; } = 67108864;
}

public sealed record ArtifactProject
{
    public string? Project { get; init; }
    public List<string>? BaselineInputs { get; init; }
}

/// <summary>Something outside the repository, for example a NuGet version another pipeline has not published yet.</summary>
public sealed record ExternalDependency
{
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
}

/// <summary>A build or test command the factory runs to judge an attempt. No shell: Command is started directly.</summary>
public sealed record VerifyCommand
{
    public string Name { get; init; } = "";
    public string Command { get; init; } = "";
    public List<string> Args { get; init; } = [];
    public int TimeoutMinutes { get; init; } = 30;
    /// <summary>Request a private, per-command TRX report during enrolled pilot final verification only.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool CaptureFinalTrx { get; init; }
    /// <summary>Environment variables set on the started process only; values may use %NAME% of the factory's environment.</summary>
    public Dictionary<string, string> Env { get; init; } = [];
}

public static class AgentBackends
{
    public const string ClaudeCode = "claude-code";
    public const string Pi = "pi";
    public const string OpenAi = "openai";
}

public sealed record LocalPiProvider(string Name, string BaseUrl, string Model, int ContextWindow, int MaxTokens)
{
    [JsonIgnore] public string QualifiedId => $"{Name}/{Model}";
}

public sealed record PiConfig
{
    public List<LocalPiProvider> LocalProviders { get; init; } = [];
    public string NodePath { get; init; } = "node";
    public const int DefaultHeartbeatIntervalSeconds = 15;
    public const int DefaultProviderSilenceWarningSeconds = 60;
    public const int DefaultInactivityTimeoutSeconds = 120;
    public int HeartbeatIntervalSeconds { get; init; } = DefaultHeartbeatIntervalSeconds;
    /// <summary>Reserved for request inactivity cancellation; 0 disables it. Not active until recovery is implemented.</summary>
    [JsonNumberHandling(JsonNumberHandling.Strict)]
    public int InactivityTimeoutSeconds { get; init; } = DefaultInactivityTimeoutSeconds;
    [System.Text.Json.Serialization.JsonNumberHandling(System.Text.Json.Serialization.JsonNumberHandling.Strict)]
    public int ProviderSilenceWarningSeconds { get; init; } = DefaultProviderSilenceWarningSeconds;
    public string DefaultModel { get; init; } = "";
    public Dictionary<string, string> Models { get; init; } = [];
}

public sealed record FactoryConfig
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    public int ApiPort { get; init; } = 5080;
    public int DashboardPort { get; init; } = 8088;
    public int MaxActiveRuns { get; init; } = 1;
    public string AgentBackend { get; init; } = AgentBackends.ClaudeCode;
    public string HostingProvider { get; init; } = GitHosting.AzureDevOps;
    public PiConfig? Pi { get; init; }
    public string ClaudePath { get; init; } = "claude";
    public Dictionary<string, string> Models { get; init; } = new() { ["summarise"] = "haiku" };

    public Dictionary<string, RepoConfig> Repos { get; init; } = [];
    public int MaxAttempts { get; init; } = 3;
    /// <summary>Verification repair passes within each implementation attempt; 0 disables repairs.</summary>
    public int MaxVerifyRepairs { get; init; } = 3;
    public const int DefaultMaxTasks = 8;
    /// <summary>The most tasks a plan may hold.</summary>
    public int MaxTasks { get; init; } = DefaultMaxTasks;
    /// <summary>Maximum new tasks in a single replacement proposal (not the initial plan).</summary>
    public int MaxNewTasksPerReplan { get; init; } = 3;
    /// <summary>Maximum task rows marked Replaced across all plans of one run.</summary>
    public int MaxReplacedTasksPerRun { get; init; } = 10;
    /// <summary>Lifetime recovery decisions per run ID, including failed/unreadable decisions; retry does not reset this limit.</summary>
    public int MaxReplans { get; init; } = 1;
    /// <summary>MaxTasks, at least 1.</summary>
    [JsonIgnore] public int EffectiveMaxTasks => Math.Max(1, MaxTasks);
    /// <summary>MaxReplans, at least 0.</summary>
    [JsonIgnore] public int EffectiveMaxReplans => Math.Max(0, MaxReplans);
    /// <summary>Minutes to wait after a usage limit without a reset time.</summary>
    public int UsageLimitWaitMinutes { get; init; } = 30;
    /// <summary>UsageLimitWaitMinutes, at least 1.</summary>
    [JsonIgnore] public int EffectiveUsageLimitWaitMinutes => Math.Max(1, UsageLimitWaitMinutes);
    /// <summary>Minutes between scheduled pull request syncs; 0 turns the scheduled sync off.</summary>
    public int PrSyncMinutes { get; init; } = 60;
    public string? WorktreeRoot { get; init; }
    public string? RulesPath { get; init; }
    /// <summary>The review panel's reviewers; null gives only "acceptance".</summary>
    public List<ReviewerConfig>? Reviewers { get; init; }
    public int MaxReviewRounds { get; init; } = 3;
    /// <summary>Opt in to one automatic repair of actionable final-panel findings per run.</summary>
    public bool AutoFinalReviewRepair { get; init; } = false;
    /// <summary>Allow one automatic repair per run for an eligible failed final command in a test-impact pilot.</summary>
    public bool AutoFinalSuiteRepair { get; init; } = true;
    /// <summary>Repeat the enrolled suite once per run and candidate after an identified test failure.</summary>
    public bool AutoFinalVerificationRetry { get; init; } = true;
    /// <summary>MaxReviewRounds, at least 1.</summary>
    [JsonIgnore] public int EffectiveMaxReviewRounds => Math.Max(1, MaxReviewRounds);
    public string? ReviewersPath { get; init; }
    /// <summary>The benchmark cases folder (absolute); null gives &lt;state&gt;\bench.</summary>
    public string? BenchPath { get; init; }

    public const string HomeVariable = "CFACTORY_HOME";

    /// <summary>The factory state directory: CFACTORY_HOME when set and non-empty, else %LOCALAPPDATA%\cFactory.</summary>
    public static string DefaultDirectory
    {
        get
        {
            var home = Environment.GetEnvironmentVariable(HomeVariable);
            return !string.IsNullOrEmpty(home)
                ? home
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "cFactory");
        }
    }

    public static FactoryConfig Load(string path)
    {
        if (!File.Exists(path)) return new FactoryConfig();
        return JsonSerializer.Deserialize<FactoryConfig>(File.ReadAllText(path), JsonOptions) ?? new FactoryConfig();
    }

    public void Save(string path)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
    }

    public static IReadOnlyList<string> AgentRoles { get; } = Array.AsReadOnly(
        new[] { "summarise", "implement", "review", "investigate" });

    public string ModelFor(string role)
    {
        if (AgentBackend == AgentBackends.Pi)
        {
            var pi = Pi ?? throw new InvalidOperationException("Pi is not configured.");
            if (!AgentRoles.Contains(role))
                throw new InvalidOperationException($"No model configured for role '{role}'.");
            return pi.Models.TryGetValue(role, out var piModel) ? piModel : pi.DefaultModel;
        }
        if (Models.TryGetValue(role, out var model)) return model;
        return role switch
        {
            "implement" => "sonnet",
            "summarise" => "haiku",
            "review" => "sonnet",
            "investigate" => "sonnet",
            _ => throw new InvalidOperationException($"No model configured for role '{role}'."),
        };
    }

    /// <summary>Key in models / pi.models for repeated verification failures or unfinished review obligations.</summary>
    public const string ImplementEscalationKey = "implement-escalation";

    internal bool IsImplementationModel(string model) => !string.IsNullOrWhiteSpace(model) &&
        (model == ModelFor("implement") || model == ImplementEscalationModel());

    /// <summary>
    /// The stronger implement model, or null when none is configured or it is the implement model itself.
    /// A model that failed a check twice with the same diagnostic rarely passes it on a third try (run 117).
    /// </summary>
    public string? ImplementEscalationModel()
    {
        var models = AgentBackend == AgentBackends.Pi ? Pi?.Models : Models;
        return models is not null && models.TryGetValue(ImplementEscalationKey, out var model) && !string.IsNullOrWhiteSpace(model)
            && !string.Equals(model, ModelFor("implement"), StringComparison.Ordinal) ? model : null;
    }

    /// <summary>ReviewersPath when non-empty, else &lt;stateDirectory&gt;\reviewers.</summary>
    public string ResolveReviewersPath(string stateDirectory) =>
        string.IsNullOrEmpty(ReviewersPath) ? Path.Combine(stateDirectory, "reviewers") : ReviewersPath;

    /// <summary>The reviewers the repo runs, in config order; none when the repo has review off.</summary>
    public IReadOnlyList<ReviewerConfig> ReviewersFor(RepoConfig repo)
    {
        if (!repo.Review) return [];
        IEnumerable<ReviewerConfig> all = Reviewers ?? [new ReviewerConfig { Name = CFactory.Core.Reviewers.Acceptance }];
        all = all.Where(r => r.Enabled);
        if (repo.Reviewers is { } names)
            all = all.Where(r => names.Any(n => string.Equals(n, r.Name, StringComparison.OrdinalIgnoreCase)));
        return all.ToList();
    }

    public string ModelFor(ReviewerConfig reviewer)
    {
        var model = AgentBackend == AgentBackends.Pi ? reviewer.PiModel : reviewer.Model;
        return string.IsNullOrWhiteSpace(model) ? ModelFor("review") : model;
    }

    public string HostingFor(RepoConfig? repo) => repo?.HostingProvider ?? HostingProvider;

    /// <summary>Build a run-scoped model map. Benchmarks use their recorded factory-wide setup.</summary>
    public FactoryConfig ForRun(Run run)
    {
        if (AgentBackend != AgentBackends.Pi || Pi is null || run.BenchId is not null ||
            run.Repo is null || !TryGetRepo(run.Repo, out _, out var repo) || repo.PiModels.Count == 0)
            return this;
        var models = new Dictionary<string, string>(Pi.Models, StringComparer.Ordinal);
        foreach (var (role, model) in repo.PiModels) models[role] = model;
        return this with { Pi = Pi with { Models = models } };
    }

    public IEnumerable<string> PiModelIds() =>
        AgentRoles.Select(ModelFor)
            .Concat((Reviewers ?? []).Where(r => r.Enabled).Select(ModelFor))
            .Concat(ImplementEscalationModel() is { } escalation ? [escalation] : [])
            .Concat(Repos.Values.SelectMany(repo => repo.PiModels.Values))
            .Distinct(StringComparer.Ordinal);

    /// <summary>Finds a configured repository by name, ignoring case; canonicalName is the name as configured.</summary>
    public bool TryGetRepo(string name, out string canonicalName, out RepoConfig repo)
    {
        foreach (var (key, value) in Repos)
        {
            if (!string.Equals(key, name, StringComparison.OrdinalIgnoreCase)) continue;
            canonicalName = key;
            repo = value;
            return true;
        }
        canonicalName = "";
        repo = new RepoConfig();
        return false;
    }

    /// <summary>WorktreeRoot when non-empty, else &lt;stateDirectory&gt;\worktrees.</summary>
    public string ResolveWorktreeRoot(string stateDirectory) =>
        string.IsNullOrEmpty(WorktreeRoot) ? Path.Combine(stateDirectory, "worktrees") : WorktreeRoot;

    /// <summary>BenchPath when non-empty, else &lt;stateDirectory&gt;\bench.</summary>
    public string ResolveBenchPath(string stateDirectory) =>
        string.IsNullOrEmpty(BenchPath) ? Path.Combine(stateDirectory, "bench") : BenchPath;

    /// <summary>RulesPath when non-empty (explicit), else &lt;stateDirectory&gt;\rules.</summary>
    public RulesLocation ResolveRules(string stateDirectory) =>
        string.IsNullOrEmpty(RulesPath)
            ? new RulesLocation(Path.Combine(stateDirectory, "rules"), false)
            : new RulesLocation(RulesPath, true);
}
