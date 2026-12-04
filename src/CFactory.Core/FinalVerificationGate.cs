namespace CFactory.Core;

/// <summary>Durable enrollment, rather than current configuration, controls every candidate boundary.</summary>
internal static class FinalVerificationGate
{
    internal static List<string> WithResultCapture(IReadOnlyList<string> original, string directory)
    {
        var args = new List<string>();
        var i = 0;
        for (; i < original.Count && original[i] != "--"; i++)
        {
            var arg = original[i];
            if (arg is "--results-directory" or "-r") { i++; continue; }
            if (arg.StartsWith("--results-directory=", StringComparison.Ordinal)) continue;
            if (arg is "--logger" or "-l" && i + 1 < original.Count &&
                original[i + 1].Split(';')[0].Equals("trx", StringComparison.OrdinalIgnoreCase)) { i++; continue; }
            if (arg.StartsWith("--logger=", StringComparison.Ordinal) &&
                arg[9..].Split(';')[0].Equals("trx", StringComparison.OrdinalIgnoreCase)) continue;
            args.Add(arg);
        }
        args.AddRange(["--logger", "trx;LogFilePrefix=final", "--results-directory", directory]);
        args.AddRange(original.Skip(i)); // preserve runsettings after the CLI separator verbatim
        return args;
    }

    internal static async Task<IReadOnlyList<VerifyCommand>?> CommandsAsync(IRunStore store, long id)
    {
        var suite = store is IFinalVerificationEnrollmentStore enrollment
            ? await enrollment.GetFinalVerificationEnrollmentAsync(id) : null;
        if ((await store.GetRunAsync(id)) is { FinalVerificationEnrolled: true } && (suite is null || suite.Count == 0))
            throw new WorkspaceException("Enrolled final-verification commands are unavailable.");
        return suite;
    }

    internal static async Task<FinalVerificationInvocation?> RequirePassAsync(IRunStore store,
        IWorkspaceProvider workspaces, Run run, Workspace? workspace, CancellationToken ct)
    {
        if (await CommandsAsync(store, run.Id) is null) return null;
        await ValidateAsync(workspaces, run, workspace, ct);
        var history = store as IFinalVerificationStore ?? throw new WorkspaceException("Final-verification history is unavailable.");
        return await history.FindFinalVerificationPassAsync(run.Id, run.CommitSha!)
            ?? throw new WorkspaceException("The current candidate has no completed independent final-verification pass.");
    }

    internal static async Task ValidateAsync(IWorkspaceProvider workspaces, Run run, Workspace? workspace, CancellationToken ct)
    {
        if (workspace is null || string.IsNullOrWhiteSpace(run.CommitSha) || workspaces is not IWorkspaceCandidateValidator validator)
            throw new WorkspaceException("Final verification requires a recorded candidate and a candidate-capable workspace.");
        await validator.ValidateCandidateAsync(workspace, run.CommitSha, ct);
    }

    internal static async Task<StepEnd?> ExecuteAsync(IRunStore store, IWorkspaceProvider workspaces,
        ICommandRunner commands, RunContext context, Func<Func<IRunNotifier, Task>, Task> notify, CancellationToken ct,
        TestImpactPilot? testImpact = null)
    {
        var suite = await CommandsAsync(store, context.Run.Id);
        if (suite is null) return null;
        var history = store as IFinalVerificationStore ?? throw new InvalidOperationException("Final verification history is unavailable.");
        var run = await store.GetRunAsync(context.Run.Id) ?? context.Run;
        var plan = TaskPlan.Current(await store.ListTasksAsync(run.Id));
        if (plan.Count == 0 || plan.Any(t => t.State != TaskState.Done))
            return StepEnd.FailedWith("Final verification requires successful task-loop exhaustion.");
        try
        {
            await ValidateAsync(workspaces, run, context.Workspace, ct);
            if (await history.FindFinalVerificationPassAsync(run.Id, run.CommitSha!) is not null) return null;
        }
        catch (WorkspaceException ex) { return StepEnd.FailedWith(ex.Message); }
        var execution = await store.AddExecutionAsync(run.Id, "final-verification", "factory", "");
        await notify(n => n.ExecutionChangedAsync(execution));
        try
        {
            var invocation = await history.StartFinalVerificationAsync(run.Id, run.CommitSha!, execution.Id);
            for (var i = 0; i < suite.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var command = suite[i];
                // Pilot full-suite outcomes also supply identities for later miss attribution. No extra suite runs.
                var pilot = testImpact is not null;
                string? resultDirectory = null;
                var args = command.Args.ToList();
                if (pilot && Path.GetFileNameWithoutExtension(command.Command).Equals("dotnet", StringComparison.OrdinalIgnoreCase) && args.FirstOrDefault() == "test")
                {
                    resultDirectory = Path.Combine(Path.GetTempPath(), "cfactory-final-tests", Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(resultDirectory);
                    args = WithResultCapture(args, resultDirectory);
                }
                var request = new CommandRequest(command.Command, args, context.WorkingDirectory,
                    TimeSpan.FromMinutes(command.TimeoutMinutes), command.Env.ToDictionary(p => p.Key,
                        p => Environment.ExpandEnvironmentVariables(p.Value)));
                var started = System.Diagnostics.Stopwatch.StartNew();
                var lines = 0;
                CommandResult result;
                try
                {
                    result = await commands.RunAsync(request, async line =>
                    {
                        if (++lines > VerifyCommandCheck.MaxStoredLines) return;
                        var output = await store.AppendOutputAsync(execution.Id, "verify", line.Length > VerifyCommandCheck.MaxLineLength ? line[..VerifyCommandCheck.MaxLineLength] : line);
                        await notify(n => n.OutputAppendedAsync(run.Id, output));
                    }, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    await history.AddFinalVerificationOutcomeAsync(invocation, new(i, command.Name,
                        FinalVerificationOutcome.Cancelled, null, started.Elapsed));
                    throw;
                }
                if (resultDirectory is not null && testImpact is { } impact)
                    foreach (var failure in TestImpactMisses.ReadFailures(run.CommitSha!, resultDirectory, impact.Projects))
                    {
                        var output = await store.AppendOutputAsync(execution.Id, "test-impact-final-failure",
                            System.Text.Json.JsonSerializer.Serialize(failure, TestImpactEvidence.Json));
                        await notify(n => n.OutputAppendedAsync(run.Id, output));
                    }
                var outcome = result.TimedOut ? FinalVerificationOutcome.TimedOut : result.ExitCode == 0
                    ? FinalVerificationOutcome.Passed : FinalVerificationOutcome.Failed;
                await history.AddFinalVerificationOutcomeAsync(invocation, new(i, command.Name, outcome,
                    result.TimedOut ? null : result.ExitCode, result.Duration));
                if (outcome != FinalVerificationOutcome.Passed)
                    throw new WorkspaceException($"Final verification '{command.Name}' {outcome}.");
            }
            ct.ThrowIfCancellationRequested();
            await ValidateAsync(workspaces, run, context.Workspace, ct);
            await history.CompleteFinalVerificationAsync(invocation);
            execution = await store.FinishExecutionAsync(execution.Id, ExecutionState.Succeeded, 0, 0, null);
            await notify(n => n.ExecutionChangedAsync(execution));
            return null;
        }
        catch (Exception ex)
        {
            execution = await store.FinishExecutionAsync(execution.Id, ct.IsCancellationRequested ? ExecutionState.Stopped : ExecutionState.Failed, 0, 0,
                ct.IsCancellationRequested ? null : ex.Message);
            await notify(n => n.ExecutionChangedAsync(execution));
            ct.ThrowIfCancellationRequested();
            return StepEnd.FailedWith("Final verification failed: " + ex.Message);
        }
    }
}
