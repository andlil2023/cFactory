namespace CFactory.Core;

/// <summary>
/// Executes one step of a run and records its executions and output. Run state belongs to the scheduler:
/// a step returns null on success or the run's failure reason, and throws OperationCanceledException once stop was requested.
/// </summary>
internal sealed class StepRunner(IRunStore store, IAgentRunner runner, FactoryConfig config,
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
        await WriteAsync(runId, execution.Id, "system", step.Name);

        StepResult result;
        try
        {
            result = await step.ExecuteAsync(context, (kind, text) => WriteAsync(runId, execution.Id, kind, text), ct);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            await FinishExecutionAsync(execution.Id, ExecutionState.Stopped, 0, 0, null);
            ct.ThrowIfCancellationRequested();
            throw;
        }
        catch (Exception ex)
        {
            await FinishExecutionAsync(execution.Id, ExecutionState.Failed, 0, 0, ex.Message);
            return Failed(step, ex.Message);
        }

        if (ct.IsCancellationRequested)
        {
            await FinishExecutionAsync(execution.Id, ExecutionState.Stopped, 0, 0, null);
            ct.ThrowIfCancellationRequested();
        }

        if (!result.Success)
        {
            await FinishExecutionAsync(execution.Id, ExecutionState.Failed, 0, 0, result.Error);
            return Failed(step, result.Error);
        }

        await FinishExecutionAsync(execution.Id, ExecutionState.Succeeded, 0, 0, null);
        return null;
    }

    private async Task<string?> RunAgentStepAsync(IAgentStep step, RunContext context, CancellationToken ct)
    {
        var runId = context.Run.Id;
        var model = config.ModelFor(step.Role);
        var maxAttempts = Math.Max(1, config.MaxAttempts);

        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            var execution = await StartExecutionAsync(runId, step.Name, step.Role, model, attempt);
            await WriteAsync(runId, execution.Id, "system", $"{step.Name}, attempt {attempt} of {maxAttempts}");

            var previous = (await store.ListFeedbackAsync(runId, step.Name)).Select(f => f.Feedback).ToList();
            var request = new AgentRequest(step.Role, model, step.BuildPrompt(context.Run, previous),
                context.WorkingDirectory, step.Tools);
            AgentResult result;
            try
            {
                result = await runner.RunAsync(request, output => WriteAsync(runId, execution.Id, output.Kind, output.Text), ct);
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                // Once stop was requested the run ends Stopped, whatever the runner threw.
                await FinishExecutionAsync(execution.Id, ExecutionState.Stopped, 0, 0, null);
                ct.ThrowIfCancellationRequested();
                throw;
            }
            catch (Exception ex)
            {
                await FinishExecutionAsync(execution.Id, ExecutionState.Failed, 0, 0, ex.Message);
                return Failed(step, ex.Message);
            }

            if (ct.IsCancellationRequested)
            {
                // Stop landed while the runner was finishing (or it reported failure after being killed).
                await FinishExecutionAsync(execution.Id, ExecutionState.Stopped, result.InputTokens, result.OutputTokens, null);
                ct.ThrowIfCancellationRequested();
            }

            if (!result.Success)
            {
                // An agent error is not a rejected attempt: it is not retried.
                await FinishExecutionAsync(execution.Id, ExecutionState.Failed, result.InputTokens, result.OutputTokens, result.Error);
                return Failed(step, result.Error);
            }

            AttemptFeedback? feedback;
            try
            {
                feedback = await CheckAsync(step, context, attempt, ct);
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                await FinishExecutionAsync(execution.Id, ExecutionState.Stopped, result.InputTokens, result.OutputTokens, null);
                ct.ThrowIfCancellationRequested();
                throw;
            }
            catch (Exception ex)
            {
                await FinishExecutionAsync(execution.Id, ExecutionState.Failed, result.InputTokens, result.OutputTokens, ex.Message);
                return Failed(step, ex.Message);
            }

            if (ct.IsCancellationRequested)
            {
                await FinishExecutionAsync(execution.Id, ExecutionState.Stopped, result.InputTokens, result.OutputTokens, null);
                ct.ThrowIfCancellationRequested();
            }

            if (feedback is null)
            {
                await FinishExecutionAsync(execution.Id, ExecutionState.Succeeded, result.InputTokens, result.OutputTokens, null);
                return null;
            }

            await store.AddFeedbackAsync(runId, step.Name, feedback);
            await FinishExecutionAsync(execution.Id, ExecutionState.Failed, result.InputTokens, result.OutputTokens, feedback.Summary);
            if (attempt >= maxAttempts)
                return $"Step '{step.Name}' did not succeed after {attempt} attempts: {feedback.Summary}";
        }
    }

    /// <summary>The first rejection, or null when every check accepts the attempt.</summary>
    private static async Task<AttemptFeedback?> CheckAsync(IAgentStep step, RunContext context, int attempt, CancellationToken ct)
    {
        foreach (var check in step.Checks)
        {
            if (await check.CheckAsync(context, attempt, ct) is { } feedback) return feedback;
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
