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

            var execution = await StartExecutionAsync(runId, step.Name, step.Role, model, attempt);
            var (inputTokens, outputTokens) = (0, 0);

            // Every failure after the execution row exists finishes it: it is never left Running.
            try
            {
                await WriteAsync(runId, execution.Id, "system",
                    retried ? $"{step.Name}, attempt {attempt} of {maxAttempts}" : step.Name);

                // An earlier attempt may have tampered with the worktree in a way its check did not judge (a check
                // that found no changes, say): the agent never starts in a worktree that fails the checks. Not a
                // rejected attempt: a WorkspaceException here fails the run.
                if (context.Workspace is { } workspace) await workspaces.VerifyAsync(workspace, ct);

                var previous = (await store.ListFeedbackAsync(runId, step.Name)).Select(f => f.Feedback).ToList();
                var request = new AgentRequest(step.Role, model, step.BuildPrompt(context.Run, previous),
                    context.WorkingDirectory, step.Tools);
                var output = new List<AgentOutput>();
                AgentResult result;
                try
                {
                    result = await runner.RunAsync(request, async line =>
                    {
                        await WriteAsync(runId, execution.Id, line.Kind, line.Text);
                        output.Add(line);
                    }, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    await FinishExecutionAsync(execution.Id, ExecutionState.Failed, 0, 0, ex.Message);
                    return Failed(step, ex.Message);
                }
                (inputTokens, outputTokens) = (result.InputTokens, result.OutputTokens);

                // Stop landed while the runner was finishing (or it reported failure after being killed).
                ct.ThrowIfCancellationRequested();

                if (!result.Success)
                {
                    // An agent error is not a rejected attempt: it is not retried.
                    await FinishExecutionAsync(execution.Id, ExecutionState.Failed, inputTokens, outputTokens, result.Error);
                    return Failed(step, result.Error);
                }

                var feedback = await CheckAsync(step, context, new AttemptInfo(attempt, output),
                    (kind, text) => WriteAsync(runId, execution.Id, kind, text), ct);
                ct.ThrowIfCancellationRequested();

                if (feedback is null)
                {
                    await FinishExecutionAsync(execution.Id, ExecutionState.Succeeded, inputTokens, outputTokens, null);
                    return null;
                }

                await store.AddFeedbackAsync(runId, step.Name, feedback);
                await FinishExecutionAsync(execution.Id, ExecutionState.Failed, inputTokens, outputTokens, feedback.Summary);
                if (attempt >= maxAttempts)
                    return $"Step '{step.Name}' did not succeed after {attempt} attempts: {feedback.Summary}";
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                // Once stop was requested the run ends Stopped, whatever the runner or a check threw.
                await FinishExecutionAsync(execution.Id, ExecutionState.Stopped, inputTokens, outputTokens, null);
                ct.ThrowIfCancellationRequested();
                throw;
            }
            catch (Exception ex)
            {
                await FinishExecutionAsync(execution.Id, ExecutionState.Failed, inputTokens, outputTokens, ex.Message);
                return Failed(step, ex.Message);
            }
        }
    }

    /// <summary>The first rejection, or null when every check accepts the attempt.</summary>
    private static async Task<AttemptFeedback?> CheckAsync(IAgentStep step, RunContext context, AttemptInfo attempt,
        Func<string, string, Task> write, CancellationToken ct)
    {
        foreach (var check in step.Checks)
        {
            if (await check.CheckAsync(context, attempt, write, ct) is { } feedback) return feedback;
        }
        return null;
    }

    private static string Failed(IStep step, string? error) => $"Step '{step.Name}' failed: {error}";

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
