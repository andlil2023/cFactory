namespace CFactory.Core;

/// <summary>
/// Executes one step of a run and records its executions and output. Run state belongs to the scheduler:
/// a step returns null on success or the run's failure reason, and throws OperationCanceledException once stop was requested.
/// </summary>
internal sealed class StepRunner(IRunStore store, IAgentRunner runner, IWorkspaceProvider workspaces, FactoryConfig config,
    Func<Func<IRunNotifier, Task>, Task> notify)
{
    private const string FactoryRole = "factory";

    public Task<string?> RunAsync(IStep step, RunContext context, CancellationToken ct) => step switch
    {
        IFactoryStep factory => RunFactoryStepAsync(factory, context, ct),
        IAgentStep agent => RunAgentStepAsync(agent, context, ct),
        _ => throw new InvalidOperationException($"Step '{step.Name}' is neither a factory step nor an agent step."),
    };

    private async Task<string?> RunFactoryStepAsync(IFactoryStep step, RunContext context, CancellationToken ct)
    {
        var runId = context.Run.Id;
        var execution = await StartExecutionAsync(runId, step.Name, FactoryRole, "", 1);

        // Every failure after the execution row exists finishes it: it is never left Running.
        try
        {
            await WriteAsync(runId, execution.Id, "system", step.Name);
            var result = await step.ExecuteAsync(context, (kind, text) => WriteAsync(runId, execution.Id, kind, text), ct);
            ct.ThrowIfCancellationRequested();

            if (!result.Success)
            {
                await FinishExecutionAsync(execution.Id, ExecutionState.Failed, 0, 0, result.Error);
                return Failed(step, result.Error);
            }

            await FinishExecutionAsync(execution.Id, ExecutionState.Succeeded, 0, 0, null);
            return null;
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // Once stop was requested the run ends Stopped, whatever the step threw or returned.
            await FinishExecutionAsync(execution.Id, ExecutionState.Stopped, 0, 0, null);
            ct.ThrowIfCancellationRequested();
            throw;
        }
        catch (Exception ex)
        {
            await FinishExecutionAsync(execution.Id, ExecutionState.Failed, 0, 0, ex.Message);
            return Failed(step, ex.Message);
        }
    }

    private async Task<string?> RunAgentStepAsync(IAgentStep step, RunContext context, CancellationToken ct)
    {
        var runId = context.Run.Id;
        var model = config.ModelFor(step.Role);
        // Without checks nothing can reject an attempt, so there is exactly one.
        var retried = step.Checks.Count > 0;
        var maxAttempts = retried ? Math.Max(1, config.MaxAttempts) : 1;

        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            var header = retried ? $"{step.Name}, attempt {attempt} of {maxAttempts}" : step.Name;
            var current = attempt;
            AttemptFeedback? feedback;
            try
            {
                feedback = await RunExecutionAsync<AttemptFeedback?>(runId, step.Name, step.Role, model, attempt, header, step.Notes(context),
                    async () =>
                    {
                        // An earlier attempt may have tampered with the worktree in a way its check did not judge (a
                        // check that found no changes, say): the agent never starts in a worktree that fails the
                        // checks. Not a rejected attempt: a WorkspaceException here fails the run.
                        if (context.Workspace is { } workspace) await workspaces.VerifyAsync(workspace, ct);

                        var previous = (await store.ListFeedbackAsync(runId, step.Name)).Select(f => f.Feedback).ToList();
                        return new AgentRequest(step.Role, model, step.BuildPrompt(context, previous),
                            context.WorkingDirectory, step.Tools);
                    },
                    async (execution, _, output) =>
                    {
                        var services = new AttemptServices(this, context, execution.Id, current, maxAttempts);
                        var rejection = await CheckAsync(step, context, new AttemptInfo(current, output), services, ct);
                        ct.ThrowIfCancellationRequested();

                        if (rejection is null) return (null, ExecutionState.Succeeded, null);
                        await store.AddFeedbackAsync(runId, step.Name, rejection);
                        return (rejection, ExecutionState.Failed, rejection.Summary);
                    },
                    ct);
            }
            catch (StepFailedException ex)
            {
                // The agent of this step or of a check failed. An agent error is not a rejected attempt: it is not
                // retried. The message already names the step that failed.
                return ex.Message;
            }

            if (feedback is null) return null;
            if (attempt >= maxAttempts)
                return $"Step '{step.Name}' did not succeed after {attempt} attempts: {feedback.Summary}";
        }
    }

    /// <summary>
    /// Runs one agent as its own execution: starts the row, writes the header and the notes, builds the request with
    /// <paramref name="prepare"/> and runs the agent, streaming its output to the row. On success <paramref name="judge"/>
    /// decides, while the row is still Running, the state the row finishes with (with the agent's tokens).
    /// Any failure (the agent's error, or anything thrown) finishes the row Failed and throws StepFailedException naming
    /// <paramref name="stage"/>; a StepFailedException thrown by another execution fails this row too and is rethrown.
    /// Once stop was requested the row finishes Stopped and OperationCanceledException is thrown.
    /// </summary>
    private async Task<T> RunExecutionAsync<T>(long runId, string stage, string role, string model, int attempt,
        string header, IReadOnlyList<string> notes, Func<Task<AgentRequest>> prepare,
        Func<AgentExecution, AgentResult, IReadOnlyList<AgentOutput>, Task<(T Value, ExecutionState State, string? Error)>> judge,
        CancellationToken ct)
    {
        var execution = await StartExecutionAsync(runId, stage, role, model, attempt);
        var (inputTokens, outputTokens) = (0, 0);
        string? error;

        // Every failure after the execution row exists finishes it: it is never left Running.
        try
        {
            await WriteAsync(runId, execution.Id, "system", header);
            foreach (var note in notes) await WriteAsync(runId, execution.Id, "system", note);

            var request = await prepare();
            var output = new List<AgentOutput>();
            var result = await runner.RunAsync(request, async line =>
            {
                await WriteAsync(runId, execution.Id, line.Kind, line.Text);
                output.Add(line);
            }, ct);
            (inputTokens, outputTokens) = (result.InputTokens, result.OutputTokens);

            // Stop landed while the runner was finishing (or it reported failure after being killed).
            ct.ThrowIfCancellationRequested();

            if (result.Success)
            {
                var (value, state, judged) = await judge(execution, result, output);
                await FinishExecutionAsync(execution.Id, state, inputTokens, outputTokens, judged);
                return value;
            }
            error = result.Error;
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // Once stop was requested the run ends Stopped, whatever the runner, a check or the store threw.
            try
            {
                await FinishOrRetryAsync(execution.Id, ExecutionState.Stopped, inputTokens, outputTokens, null);
            }
            finally
            {
                ct.ThrowIfCancellationRequested();
            }
            throw;
        }
        catch (StepFailedException ex)
        {
            // Another execution (the agent a check ran) failed the run: the execution it judged fails with it.
            await FinishOrRetryAsync(execution.Id, ExecutionState.Failed, inputTokens, outputTokens, ex.Message);
            throw;
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }

        await FinishOrRetryAsync(execution.Id, ExecutionState.Failed, inputTokens, outputTokens, error);
        throw new StepFailedException(stage, error ?? "");
    }

    /// <summary>
    /// Finishes a row on a path that leaves <see cref="RunExecutionAsync{T}"/>: a failed write is tried once more, so a
    /// passing store hiccup never leaves the row Running. A second failure is thrown.
    /// </summary>
    private async Task FinishOrRetryAsync(long executionId, ExecutionState state, int inputTokens, int outputTokens, string? error)
    {
        try
        {
            await FinishExecutionAsync(executionId, state, inputTokens, outputTokens, error);
        }
        catch (Exception)
        {
            await FinishExecutionAsync(executionId, state, inputTokens, outputTokens, error);
        }
    }

    /// <summary>The first rejection, or null when every check accepts the attempt.</summary>
    private static async Task<AttemptFeedback?> CheckAsync(IAgentStep step, RunContext context, AttemptInfo attempt,
        IAttemptServices services, CancellationToken ct)
    {
        foreach (var check in step.Checks)
        {
            if (await check.CheckAsync(context, attempt, services, ct) is { } feedback) return feedback;
        }
        return null;
    }

    /// <summary>What the checks of one attempt can do: write to its execution, run an agent as an execution of its own.</summary>
    private sealed class AttemptServices(StepRunner owner, RunContext context, long executionId, int attempt, int maxAttempts)
        : IAttemptServices
    {
        public Task WriteAsync(string kind, string text) => owner.WriteAsync(context.Run.Id, executionId, kind, text);

        public Task<CheckAgentRun> RunAgentAsync(string stepName, string role, ToolProfile tools, string prompt,
            IReadOnlyList<string> notes, CancellationToken ct)
        {
            var model = owner.ModelFor(role);
            var request = new AgentRequest(role, model, prompt, context.WorkingDirectory, tools);
            return owner.RunExecutionAsync(context.Run.Id, stepName, role, model, attempt,
                $"{stepName}, attempt {attempt} of {maxAttempts}", notes, () => Task.FromResult(request),
                (execution, result, output) => Task.FromResult(
                    (new CheckAgentRun(execution.Id, result.FinalText, output), ExecutionState.Succeeded, (string?)null)),
                ct);
        }
    }

    private static string Failed(IStep step, string? error) => $"Step '{step.Name}' failed: {error}";

    private string ModelFor(string role) => config.ModelFor(role);

    private async Task<AgentExecution> StartExecutionAsync(long runId, string name, string role, string model, int attempt)
    {
        var execution = await store.AddExecutionAsync(runId, name, role, model, attempt);
        await notify(n => n.ExecutionChangedAsync(execution));
        return execution;
    }

    private async Task WriteAsync(long runId, long executionId, string kind, string text)
    {
        var stored = await store.AppendOutputAsync(executionId, kind, text);
        await notify(n => n.OutputAppendedAsync(runId, stored));
    }

    private async Task FinishExecutionAsync(long executionId, ExecutionState state, int inputTokens, int outputTokens, string? error)
    {
        var finished = await store.FinishExecutionAsync(executionId, state, inputTokens, outputTokens, error);
        await notify(n => n.ExecutionChangedAsync(finished));
    }
}
