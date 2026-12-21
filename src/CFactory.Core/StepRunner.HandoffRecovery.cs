namespace CFactory.Core;

internal sealed partial class StepRunner
{
    // Deliberately outside the writer/repair loop: one operator selection authorizes
    // one read-only response, never a correction, satisfaction probe or automatic edit.
    internal async Task<AgentStepEnd?> RunHandoffRecoveryAsync(ImplementStep step, RunContext context,
        TaskRecoveryHandoff selection, CancellationToken ct)
    {
        var run = context.Run;
        var checkpoint = selection.Checkpoint;
        if (context.TaskNumber is not { } task || context.Workspace is not { } workspace ||
            workspaces is not IWorkspaceCheckpointProvider provider || store is not ITaskRecoveryStore checkpoints ||
            store is not IHandoffRecoveryStore reservations ||
            checkpoint.HeadMismatch(run, workspace) || !step.Checks.Any(c => c is ReviewCheck))
            return new("Handoff-only recovery requires a retained candidate on the accepted HEAD and independent review.");
        if (TaskCompletionGoals.MissingAuthority(context) is { } problem) return new(problem);

        async Task<HandoffRecovery> ValidateAsync()
        {
            if (store is not ITaskRecoveryFinalizationStore selected ||
                await selected.GetTaskRecoveryHandoffAsync(run.Id, task) != selection ||
                await checkpoints.GetTaskCheckpointAsync(run.Id, checkpoint.Plan, checkpoint.TaskNumber, checkpoint.ExecutionId) != checkpoint)
                throw new WorkspaceException("The original handoff checkpoint is missing or changed.");
            var obligations = await HandoffRecovery.ResolveAsync(store, run, checkpoint, task);
            await provider.ValidateCheckpointAsync(workspace, checkpoint.Workspace, ct);
            return obligations;
        }

        try
        {
            var source = await ValidateAsync();
            var model = source.PinnedModel ?? config.ImplementEscalationModel() ?? config.ModelFor(step.Role);
            if (!config.IsImplementationModel(model)) return new("The original pinned model is no longer configured.");
            if (!await reservations.TryReserveHandoffAsync(run.Id, task, checkpoint.ExecutionId))
                return new("The handoff-only dispatch was already reserved or the selection is stale. No request was replayed.");
            var header = $"handoff-only recovery: task {checkpoint.TaskNumber}, execution {checkpoint.ExecutionId}, " +
                $"candidate {checkpoint.Workspace.Tree}; read-only response using {model}, fresh verification and independent review required.";
            return await RunExecutionAsync<AgentStepEnd?>(run.Id, task, step.Name, step.Role, model, 1, header, [], context.CapturedPolicy,
                async () =>
                {
                    source = await ValidateAsync();
                    var request = new AgentRequest(step.Role, model, source.Prompt(selection.Note), context.WorkingDirectory, ToolProfile.WorktreeRead);
                    return new PreparedAgentRequest(request, new PromptPolicy([]));
                },
                async (execution, agent, output) =>
                {
                    await ValidateAsync();
                    var services = new AttemptServices(this, context, execution.Id, 1, 1, 0);
                    context.VerifyResults.Clear();
                    context.TaskTestEvidence.Clear();
                    context.PassChangedFiles = null;
                    context.ReadyTaskCandidate = null;
                    var claims = source.Classify(agent.FinalText);
                    AttemptFeedback? rejection;
                    if (!claims.Reviewable)
                    {
                        var details = claims.Complete
                            ? string.Join("\n", claims.Dispositions.Where(d => d.Status is "blocked" or "unfinished").Select(d => $"{d.Id}: {d.Status}"))
                            : string.Join("\n", claims.Corrections);
                        rejection = AttemptFeedback.Create(1, ReviewCheck.HandoffSource, "handoff-recovery-rejected",
                            "The recovered handoff is incomplete or contains open work. No checks or review were dispatched.",
                            details, await workspaces.ChangedFilesAsync(workspace, ct));
                        await services.ObserveAsync("rejected", rejection);
                    }
                    else
                    {
                        var pass = new AttemptInfo(1, output, agent.FinalText) { RecoveredHandoff = source };
                        rejection = (await CheckAsync(step, context, pass, services, source.Panel, ct)).Feedback;
                    }
                    if (rejection is not null)
                    {
                        if (rejection.Routing is null) await store.AddFeedbackAsync(run.Id, step.Name, rejection, task);
                        return (new AgentStepEnd(rejection.Summary, rejection, 1, true), ExecutionState.Failed, rejection.Summary);
                    }
                    await ValidateAsync();
                    context.RejectedPassHistory = null;
                    return (null, ExecutionState.Succeeded, null);
                }, ct);
        }
        catch (Exception ex) when (ex is WorkspaceException or StepFailedException)
        {
            return new(ex.Message);
        }
    }
}
