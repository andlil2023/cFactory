namespace CFactory.Core;

/// <summary>What the steps of one run share while the run executes.</summary>
public sealed class RunContext(Run run, string workingDirectory)
{
    /// <summary>Refreshed from the store by the scheduler after every step.</summary>
    public Run Run { get; set; } = run;

    /// <summary>&lt;workRoot&gt;\run-&lt;id&gt; until PrepareWorkspaceStep points it at the worktree.</summary>
    public string WorkingDirectory { get; set; } = workingDirectory;

    public Workspace? Workspace { get; set; }
}

public sealed record StepResult(bool Success, string? Error)
{
    public static StepResult Ok { get; } = new(true, null);
    public static StepResult Fail(string error) => new(false, error);
}

public interface IStep
{
    string Name { get; }
}

/// <summary>Code the factory runs itself.</summary>
public interface IFactoryStep : IStep
{
    /// <param name="write">Appends an output line: (kind, text).</param>
    Task<StepResult> ExecuteAsync(RunContext context, Func<string, string, Task> write, CancellationToken ct);
}

/// <summary>One finished attempt of an agent step: its number and every output line the runner produced, in order.</summary>
public sealed record AttemptInfo(int Number, IReadOnlyList<AgentOutput> Output);

public interface IAttemptCheck
{
    /// <summary>Null when the attempt is accepted.</summary>
    /// <param name="write">Appends an output line (kind, text) to this attempt's execution.</param>
    Task<AttemptFeedback?> CheckAsync(RunContext context, AttemptInfo attempt,
        Func<string, string, Task> write, CancellationToken ct);
}

/// <summary>An agent run, retried while a check rejects the attempt.</summary>
public interface IAgentStep : IStep
{
    string Role { get; }
    ToolProfile Tools { get; }
    IReadOnlyList<IAttemptCheck> Checks { get; }
    string BuildPrompt(Run run, IReadOnlyList<AttemptFeedback> previousAttempts);
}

public interface IPipelineSelector
{
    IReadOnlyList<IStep> For(Run run);
}
