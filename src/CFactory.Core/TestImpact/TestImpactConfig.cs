namespace CFactory.Core.TestImpact;

/// <summary>Per-repository test-impact selection: which verify commands it replaces at task time,
/// where the built test assemblies are, and how long the selection step may take.
/// Legacy JSON properties (assignedProjects, projects, standaloneFinalGateEvidence) are ignored by the deserializer.</summary>
public sealed record TestImpactConfig
{
    /// <summary>Names of the configured dotnet test commands that task-level selection replaces.</summary>
    public List<string> Replaces { get; init; } = [];

    /// <summary>Worktree-relative glob patterns ('*' within one segment) naming built test assemblies.</summary>
    public List<string> TestAssemblies { get; init; } = [];

    public int BudgetSeconds { get; init; } = 120;

    public void Validate(IReadOnlyList<VerifyCommand> commands)
    {
        if (Replaces is not { Count: > 0 } || Replaces.Distinct().Count() != Replaces.Count ||
            Replaces.Any(n => commands.Count(c => c.Name == n &&
                Path.GetFileNameWithoutExtension(c.Command).Equals("dotnet", StringComparison.OrdinalIgnoreCase) &&
                c.Args.FirstOrDefault() == "test") != 1))
            throw new InvalidOperationException("replaces must name distinct configured dotnet test commands.");
        if (TestAssemblies is not { Count: > 0 } || TestAssemblies.Any(p => !ValidPattern(p)))
            throw new InvalidOperationException(
                "testAssemblies must list relative patterns that use '/', end in .dll and contain no '..' segment.");
        if (BudgetSeconds is < 1 or > 3600)
            throw new InvalidOperationException("budgetSeconds must be between 1 and 3600.");
    }

    static bool ValidPattern(string? pattern) =>
        !string.IsNullOrWhiteSpace(pattern) && !Path.IsPathRooted(pattern) && !pattern.Contains('\\') &&
        !pattern.Contains(':') && !pattern.StartsWith('/') &&
        pattern.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
        pattern.Split('/').All(s => s.Length > 0 && s != "..");
}
