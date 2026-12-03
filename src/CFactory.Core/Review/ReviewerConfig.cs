namespace CFactory.Core;

/// <summary>One reviewer of the review panel, as configured in config.json.</summary>
public sealed record ReviewerConfig
{
    public string Name { get; init; } = "";
    /// <summary>Model of this reviewer; null falls back to the model of the "review" role.</summary>
    public string? Model { get; init; }
    public string? PiModel { get; init; }
    /// <summary>Focus file, relative to the reviewers folder; null uses the built-in focus.</summary>
    public string? PromptFile { get; init; }
    public bool Enabled { get; init; } = true;
    /// <summary>Optional root-anchored path globs; null uses the reviewer defaults.</summary>
    public List<string>? Paths { get; init; }
    /// <summary>Only "manual" is supported.</summary>
    public string Mode { get; init; } = "manual";
}

public static class Reviewers
{
    public const string Acceptance = "acceptance";

    public static readonly IReadOnlyList<string> BuiltIn =
        [Acceptance, "code-quality", "test-coverage", "edge-cases", "ui", "security"];

    public static bool IsBuiltIn(string name) =>
        BuiltIn.Any(b => string.Equals(b, name, StringComparison.OrdinalIgnoreCase));
}
