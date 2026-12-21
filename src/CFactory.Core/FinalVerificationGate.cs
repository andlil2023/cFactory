namespace CFactory.Core;

/// <summary>Durable enrollment, rather than current configuration, controls every candidate boundary.</summary>
internal static class FinalVerificationGate
{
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

    internal static async Task<bool> HasCaseReportAsync(IRunStore store, FinalVerificationInvocation pass) =>
        (await store.ListOutputAsync(pass.ExecutionId)).Any(e => e.Kind == FinalTestEvidence.Kind);

    internal static async Task<StepEnd?> ExecuteAsync(IRunStore store, IWorkspaceProvider workspaces,
        ICommandRunner commands, RunContext context, bool pilot, bool autoRepair, bool autoRetry,
        Func<Func<IRunNotifier, Task>, Task> notify, CancellationToken ct, bool captureConfiguredCases = false)
    {
        var suite = await CommandsAsync(store, context.Run.Id);
        if (suite is null) return null;
        var history = store as IFinalVerificationStore ?? throw new InvalidOperationException("Final verification history is unavailable.");
        var run = await store.GetRunAsync(context.Run.Id) ?? context.Run;
        var tasks = await store.ListTasksAsync(run.Id);
        var plan = TaskPlan.Current(tasks);
        if (plan.Count == 0 || plan.Any(t => t.State != TaskState.Done))
            return StepEnd.FailedWith("Final verification requires successful task-loop exhaustion.");
        // A green aggregate from before capture was enabled cannot establish individual cases.
        // Re-run the enrolled suite on the same validated commit, never reuse task rows as final proof.
        var collectCases = captureConfiguredCases && !pilot && suite.Any(VerifyCommandCheck.ObservesCases);
        try
        {
            await ValidateAsync(workspaces, run, context.Workspace, ct);
            if (await history.FindFinalVerificationPassAsync(run.Id, run.CommitSha!) is { } pass &&
                (!collectCases || await HasCaseReportAsync(store, pass))) return null;
        }
        catch (WorkspaceException ex) { return StepEnd.FailedWith(ex.Message); }
        // A manually requeued failure enters here with a source already recorded. For a new
        // failure finish the first execution before starting a separate, full-suite invocation.
        // Impact-selected requests can span producers outside the configured suite. Do not
        // reinterpret those as configured-only obligations or change the pilot TRX contract.
        // Repair tasks repeat the ordinary plan's requests. Validate those once, but also
        // capture newly introduced repair tests when the original plan named none.
        var requests = pilot ? [] : FinalTestEvidence.Requests([.. plan.Where(t => t.FixRound is null)], context.Specification);
        var capture = collectCases || requests.Length > 0 || !pilot && plan.Any(t => t.FixRound is not null) && suite.Any(VerifyCommandCheck.ObservesCases);
        var retryOf = autoRetry ? await FinalVerificationRetry.EligibleAsync(store, run, suite) : null;
        var end = await AttemptAsync(retryOf);
        if (end is null || !autoRetry || retryOf is not null) return end;
        retryOf = await FinalVerificationRetry.EligibleAsync(store, run, suite);
        if (retryOf is null) return end;
        return await AttemptAsync(retryOf);

        Task<StepEnd?> AttemptAsync(long? source) => RunSuiteAsync(store, history, workspaces, commands, context,
            run, suite, tasks.Max(t => t.Plan), source, pilot, autoRepair, requests, capture, notify, ct);
    }

    private static async Task<StepEnd?> RunSuiteAsync(IRunStore store, IFinalVerificationStore history,
        IWorkspaceProvider workspaces, ICommandRunner commands, RunContext context, Run run,
        IReadOnlyList<VerifyCommand> suite, int plan, long? retryOf, bool pilot, bool autoRepair, IReadOnlyList<TaskEvidence> requests, bool capture,
        Func<Func<IRunNotifier, Task>, Task> notify, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (retryOf is not null)
        {
            try { await ValidateAsync(workspaces, run, context.Workspace, ct); }
            catch (WorkspaceException ex) { return StepEnd.FailedWith(ex.Message); }
        }
        var execution = await store.AddExecutionAsync(run.Id, "final-verification", "factory", "");
        await notify(n => n.ExecutionChangedAsync(execution));
        FailedFinalCommand? failure = null;
        try
        {
            var invocation = await history.StartFinalVerificationAsync(run.Id, run.CommitSha!, execution.Id, retryOf);
            if (retryOf is not null)
            {
                var message = await store.AppendOutputAsync(execution.Id, "system",
                    $"Retrying the complete final suite on unchanged candidate {run.CommitSha} after failed invocation {retryOf}.");
                await notify(n => n.OutputAppendedAsync(run.Id, message));
            }
            var tests = capture ? new FinalTestEvidence() : null;
            for (var i = 0; i < suite.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var command = suite[i];
                using var trx = pilot && command.CaptureFinalTrx ? FinalCommandTrx.TryCreate(context.WorkingDirectory) : null;
                using var report = tests is not null && VerifyCommandCheck.ObservesCases(command) ? TaskCommandReport.Create() : null;
                var request = new CommandRequest(command.Command, report?.Arguments(command) ?? command.Args, context.WorkingDirectory,
                    TimeSpan.FromMinutes(command.TimeoutMinutes), command.Env.ToDictionary(p => p.Key,
                        p => Environment.ExpandEnvironmentVariables(p.Value))) { FinalTrxPath = trx?.Path };
                var started = System.Diagnostics.Stopwatch.StartNew();
                var lines = 0;
                int firstSeq = 0, lastSeq = 0;
                var captured = new List<string>();
                CommandResult result;
                try
                {
                    result = await commands.RunAsync(request, async line =>
                    {
                        captured.Add(line);
                        if (++lines > VerifyCommandCheck.MaxStoredLines) return;
                        var output = await store.AppendOutputAsync(execution.Id, "verify", line.Length > VerifyCommandCheck.MaxLineLength ? line[..VerifyCommandCheck.MaxLineLength] : line);
                        if (firstSeq == 0) firstSeq = output.Seq;
                        lastSeq = output.Seq;
                        await notify(n => n.OutputAppendedAsync(run.Id, output));
                    }, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    await history.AddFinalVerificationOutcomeAsync(invocation, new(i, command.Name,
                        FinalVerificationOutcome.Cancelled, null, started.Elapsed));
                    throw;
                }
                var outcome = result.TimedOut ? FinalVerificationOutcome.TimedOut : result.ExitCode == 0
                    ? FinalVerificationOutcome.Passed : FinalVerificationOutcome.Failed;
                var evidence = outcome == FinalVerificationOutcome.Failed && result.ExitCode is not null ? trx?.ReadFailure() : null;
                var trxMethod = evidence?.FailedTests.Single(); // Resolved from testId + definition, never a row display label.
                if (evidence is not null)
                    evidence = evidence with { FailedTests = [.. evidence.FailedTests.Concat(FinalRunMisses.FailedTests(captured)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)] };
                await history.AddFinalVerificationOutcomeAsync(invocation, new(i, command.Name, outcome,
                    result.TimedOut ? null : result.ExitCode, result.Duration), evidence,
                    pilot && outcome == FinalVerificationOutcome.Failed && result.ExitCode is not null and not 0 && evidence is null
                        ? new(firstSeq, lastSeq, Math.Min(lines, VerifyCommandCheck.MaxStoredLines)) : null);
                if (outcome != FinalVerificationOutcome.Passed)
                {
                    await TryRecordMissesAsync(store, run.Id, execution.Id, captured, notify);
                    if (autoRepair && pilot && outcome == FinalVerificationOutcome.Failed && result.ExitCode is not null and not 0)
                    {
                        var names = FinalRunMisses.FailedTests(captured);
                        // Raw console may exceed public row retention. Do not copy overflow into
                        // the worker task indirectly through its selection labels.
                        var retained = FinalRunMisses.FailedTests(captured.Take(VerifyCommandCheck.MaxStoredLines)
                            .Select(l => l.Length > VerifyCommandCheck.MaxLineLength ? l[..VerifyCommandCheck.MaxLineLength] : l));
                        failure = new(plan, run.CommitSha!, execution.Id, invocation, i, names, trxMethod, trx?.Producer,
                            names.SequenceEqual(retained, StringComparer.Ordinal));
                    }
                    throw new WorkspaceException($"Final verification '{command.Name}' {outcome}.");
                }
                if (report is not null) tests!.Add(i, report.ReadFinal(context, command.Name));
            }
            ct.ThrowIfCancellationRequested();
            if (tests is not null)
            {
                var snapshot = tests.ValidateAndSerialize(invocation, run.CommitSha!, requests, context.WorkingDirectory);
                await store.AppendOutputAsync(execution.Id, FinalTestEvidence.Kind, snapshot);
                ct.ThrowIfCancellationRequested();
            }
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
            return new StepEnd(RunState.Failed, "Final verification failed: " + ex.Message, failure);
        }
    }

    /// <summary>Miss tracking is diagnostic: a failure to record it must not replace the real final-verification failure.</summary>
    internal static async Task TryRecordMissesAsync(IRunStore store, long runId, long executionId, IReadOnlyList<string> lines,
        Func<Func<IRunNotifier, Task>, Task> notify)
    {
        try { await RecordMissesAsync(store, runId, executionId, lines, notify); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            try { await store.AppendOutputAsync(executionId, "system", "test-impact: miss tracking failed: " + e.Message); }
            catch (Exception) { /* Nothing more to report. */ }
        }
    }

    /// <summary>Records which failed final-run tests the task-time selection chose, trimmed or never listed.</summary>
    private static async Task RecordMissesAsync(IRunStore store, long runId, long executionId, IReadOnlyList<string> lines,
        Func<Func<IRunNotifier, Task>, Task> notify)
    {
        var selections = new List<string>();
        var evidence = new List<string>();
        foreach (var task in (await store.ListExecutionsAsync(runId)).Where(e => e.Task > 0).OrderBy(e => e.Id))
            foreach (var output in (await store.ListOutputAsync(task.Id)).OrderBy(o => o.Seq))
                if (output.Kind == "test-impact-selection") selections.Add(output.Text);
                else if (output.Kind == "test-impact-evidence") evidence.Add(output.Text);
        var report = FinalRunMisses.Classify(FinalRunMisses.FailedTests(lines), selections, evidence);
        var recorded = await store.AppendOutputAsync(executionId, "test-impact-misses",
            System.Text.Json.JsonSerializer.Serialize(report, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        await notify(n => n.OutputAppendedAsync(runId, recorded));
    }
}
