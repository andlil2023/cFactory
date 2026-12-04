namespace CFactory.Core;

/// <summary>
/// Runs the stored tasks of a run one by one: the implement step with its checks, then the commit step. StepRunner
/// runs the loop; the loop has no execution of its own, its steps' executions carry the task's number.
/// </summary>
public sealed class TaskLoopStep(ImplementStep implement, CommitStep commit) : IStep
{
    public ICommandRunner? FinalVerificationCommands { get; init; }
    public string Name => "tasks";
    public ImplementStep Implement { get; } = implement;
    public CommitStep Commit { get; } = commit;
}
