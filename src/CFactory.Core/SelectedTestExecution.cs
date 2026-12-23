namespace CFactory.Core;

/// <summary>A project key and qualified method, optionally narrowed to an exact TRX test name.</summary>
public sealed record SelectedTest(string Project, string Method, string? CaseName = null);

public enum SelectedTestOutcome
{
    Passed,
    Failed,
    Skipped,
    NotFound,
    VerificationError
}

/// <summary>One actual result, joined to its TRX test definition.</summary>
public sealed record SelectedTestActual(string Method, string TestName, SelectedTestOutcome Outcome)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Project { get; init; }

    // A display shared by distinct executions cannot identify an exact requested case.
    public bool CaseAmbiguous { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    internal string? CodeBase { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    internal Guid TestId { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    internal Guid? ExecutionId { get; init; }

    // Pass-local identity: a later command can rebuild a different image at the same path.
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? FixtureImage { get; init; }

    // Worktree-relative path of the DLL passed to the runner, never a path claimed by a result row.
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? SelectedDllPath { get; init; }
}

public sealed record SelectedTestEvidence(
    SelectedTest Request,
    SelectedTestOutcome Outcome,
    IReadOnlyList<SelectedTestActual> Actual)
{
    public string? ExecutedGroup { get; init; }
    public string? FallbackReason { get; init; }
    public IReadOnlyList<SelectedTestActual> GroupActual { get; init; } = [];
}

public sealed record SelectedTestProjectEvidence(
    string Project,
    IReadOnlyList<SelectedTestEvidence> Tests,
    IReadOnlyList<SelectedTestActual> Actual,
    string? Error)
{
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; init; }
    public bool Satisfied => Error is null && Tests.Count > 0 && Tests.All(t => t.Outcome == SelectedTestOutcome.Passed);
}

public sealed record SelectedTestSelectionEvidence(IReadOnlyList<SelectedTestProjectEvidence> Projects)
{
    public bool Satisfied => Projects.Count > 0 && Projects.All(p => p.Satisfied);
}
