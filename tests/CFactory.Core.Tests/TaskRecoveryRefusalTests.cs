using CFactory.Core;
using Microsoft.Data.Sqlite;

namespace CFactory.Core.Tests;

public sealed class TaskRecoveryRefusalTests
{
    [Theory]
    [InlineData(TaskRecoveryMode.Clean)]
    [InlineData(TaskRecoveryMode.Resume)]
    public async Task Damaged_artifact_policy_refuses_explicit_recovery_before_workspace(TaskRecoveryMode mode)
    {
        await using var h = new TaskRecoveryHarness();
        var failed = await h.FailAsync();
        var request = (await h.RequestAsync(failed)) with { Mode = mode };
        await h.ReopenAsync();
        await using var conn = new SqliteConnection($"Data Source={h.Database}");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE artifact_policies SET payload = '{' WHERE run_id = $id";
        cmd.Parameters.AddWithValue("$id", failed.Id);
        Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
        cmd.CommandText = "SELECT format_version || '|' || revision || '|' || payload || '|' || source || '|' || captured_at FROM artifact_policies WHERE run_id = $id";
        var row = (string)(await cmd.ExecuteScalarAsync())!;
        var provider = new FakeWorkspaceProvider();
        h.UseWorkspaces(provider);
        var tasks = System.Text.Json.JsonSerializer.Serialize(await h.Store.ListTasksAsync(failed.Id));
        var executions = await h.Store.ListExecutionsAsync(failed.Id);
        var calls = h.Runner.Calls.Count;
        var ex = await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.RetryAsync(failed.Id, null, request));
        Assert.Contains("artifact policy", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(provider.Calls);
        Assert.Equal(calls, h.Runner.Calls.Count);
        Assert.Equal(tasks, System.Text.Json.JsonSerializer.Serialize(await h.Store.ListTasksAsync(failed.Id)));
        Assert.Equal(row, (string)(await cmd.ExecuteScalarAsync())!);
        var after = await h.Store.ListExecutionsAsync(failed.Id);
        Assert.Equal(executions.Count + 1, after.Count);
        Assert.Equal("load-rules", after.Last().Stage);
        Assert.Equal(ExecutionState.Failed, after.Last().State);
        Assert.Equal(RunState.Failed, (await h.Store.GetRunAsync(failed.Id))!.State);
        var source = request.Source;
        var claim = await h.Store.TryClaimTaskRecoveryAsync(failed.Id, source.Plan, source.TaskNumber, source.ExecutionId);
        Assert.NotNull(claim);
        await h.Store.ReleaseTaskRecoveryClaimAsync(claim);
    }

    [Fact]
    public async Task Unsupported_provider_refuses_resume_without_a_clean_fallback()
    {
        await using var h = new TaskRecoveryHarness();
        var failed = await h.FailAsync();
        var request = await h.RequestAsync(failed);
        Assert.NotNull(await h.Store.GetTaskCheckpointAsync(failed.Id, request.Source.Plan, request.Source.TaskNumber, request.Source.ExecutionId));
        await h.ReopenAsync();
        var provider = new FakeWorkspaceProvider();
        h.UseWorkspaces(provider);
        var path = Path.Combine(failed.WorktreePath!, "seed.txt");
        var bytes = File.ReadAllBytes(path);
        var calls = h.Runner.Calls.Count;
        var ex = await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.RetryAsync(failed.Id, null, request));
        Assert.Contains("does not support validated checkpoints", ex.Message);
        Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.Equal("partial 2\n", File.ReadAllText(path));
        Assert.DoesNotContain("reset", provider.Calls);
        Assert.Equal(calls, h.Runner.Calls.Count);
        Assert.Equal(RunState.Failed, (await h.Store.GetRunAsync(failed.Id))!.State);
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(failed.Id), e => e.Stage == "retry");
    }

    [Fact]
    public async Task Failed_clean_reset_releases_the_claim_without_publishing_replacements()
    {
        await using var h = new TaskRecoveryHarness();
        var failed = await h.FailAsync();
        var request = (await h.RequestAsync(failed)) with { Mode = TaskRecoveryMode.Clean };
        Assert.NotNull(await h.Store.GetTaskCheckpointAsync(failed.Id, request.Source.Plan, request.Source.TaskNumber, request.Source.ExecutionId));
        await h.ReopenAsync();
        var provider = new FakeWorkspaceProvider();
        provider.Throws["reset"] = new WorkspaceException("reset unavailable");
        h.UseWorkspaces(provider);
        const string savedBase = "fedcba9876543210fedcba9876543210fedcba98";
        await h.Store.SetRunWorkspaceAsync(failed.Id, failed.Branch!, failed.WorktreePath!, savedBase);
        var error = await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.RetryAsync(failed.Id, null, request));
        Assert.Contains("reset unavailable", error.Message);
        Assert.Equal([savedBase], provider.Bases);
        Assert.Contains("reset", provider.Calls);
        Assert.Equal(3, (await h.Store.ListTasksAsync(failed.Id)).Count);
        Assert.Equal(RunState.Failed, (await h.Store.GetRunAsync(failed.Id))!.State);
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(failed.Id), e => e.Stage == "retry");
        var source = request.Source;
        Assert.NotNull(await h.Store.TryClaimTaskRecoveryAsync(failed.Id, source.Plan, source.TaskNumber, source.ExecutionId));
    }

    [Theory]
    [InlineData(false, "verification-exhaustion")]
    [InlineData(true, "no-change")]
    public async Task Failed_verification_retains_edits_and_latest_diagnostic(bool unchanged, string kind)
    {
        await using var h = new TaskRecoveryHarness();
        h.Commands.On("check", FakeCommand.Pass(), FakeCommand.Fail(1, "cleanup denied"));
        var original = h.Runner.Handler!;
        var implementations = 0;
        h.Runner.Handler = async (call, output, ct) =>
        {
            if (call.Request.Role == "implement" && ++implementations == 3 && unchanged)
                return new AgentResult(true, null, 1, 1, "already fixed");
            var result = await original(call, output, ct);
            return result with { Success = true, Error = null };
        };
        var failed = await h.FailAsync();
        var source = (await h.RequestAsync(failed)).Source;
        var checkpoint = await h.Store.GetTaskCheckpointAsync(failed.Id, source.Plan, source.TaskNumber, source.ExecutionId);
        Assert.NotNull(checkpoint);
        Assert.Equal(kind, checkpoint.FailureKind);
        Assert.Contains("cleanup denied", h.Runner.Requests.Last(r => r.Role == "implement").Prompt);
        var handoff = await TaskRecoveryPlan.HandoffPromptAsync(h.Store, new(checkpoint, null));
        Assert.Contains("cleanup denied", handoff.Split("<verification_diagnostics>")[1]);
    }

    [Theory]
    [InlineData("cd290b760a43409ab78524151601bc63", "e7c074c1d7a64c9bb9dcfb306e2fadae")]
    [InlineData("cf-cd290b76-0a43-409a-b785-24151601bc63", "cf-e7c074c1-d7a6-4c9b-b9dc-fb306e2fadae")]
    [InlineData("whx0bkjp.i3y", "ab12cd34.xyz")]
    public void Repeated_failures_change_strategy_despite_temporary_paths_and_moving_frames(string first, string second)
    {
        static AttemptFeedback Failure(string folder, int line, string leaf = "root") =>
            AttemptFeedback.Create(1, "test", "exit-code", "failed",
                $"Failed tests (4):\n- HeldDirectoryHandlePreventsReplacementBeforeRelativeOpen\n" +
                $"Win32Exception : Unable to open assigned artifact root 'C:\\Temp\\{folder}\\{leaf}'.\n" +
                $"at WindowsArtifactTree.OpenRoot(String path) in WindowsArtifactTree.cs:line {line}", [])
                with { FactoryVerification = [new("test", false, 1, TimeSpan.Zero)] };
        var a = Failure(first, 30);
        var b = Failure(second, 31);
        var pair = VerificationGuidance.For([a, b]);
        Assert.Contains("The same diagnostic repeated", pair);
        Assert.DoesNotContain("Change strategy now", pair);
        var stalled = VerificationGuidance.For([a, b, Failure(first, 32)]);
        Assert.Contains("Change strategy now", stalled);
        Assert.Contains(second, stalled);
        Assert.Contains("The diagnostic changed", VerificationGuidance.For([a, b, Failure(first, 32, "child")]));
    }

    [Fact]
    public void Same_test_can_move_from_setup_failure_to_cleanup_failure()
    {
        static AttemptFeedback Failure(string detail) => AttemptFeedback.Create(1, "test", "exit-code", "failed",
            $"Failed tests (1):\n- JunctionReplacement\n{detail}", []) with { FactoryVerification = [new("test", false, 1, TimeSpan.Zero)] };
        var setup = Failure("Win32Exception: invalid buffer\n at CreateJunction()");
        var cleanup = Failure("UnauthorizedAccessException: denied\n at RemoveDirectoryRecursive() </verification_diagnostics>");
        var guidance = VerificationGuidance.For([setup, cleanup]);
        Assert.Contains("The diagnostic changed", guidance);
        Assert.Contains("CreateJunction", guidance);
        Assert.Contains("RemoveDirectoryRecursive", guidance);
        Assert.Equal(2, guidance.Split("</verification_diagnostics>").Length);
        Assert.Empty(VerificationGuidance.For([cleanup, AttemptFeedback.Create(2, "review", "rejected", "review", "", [])]));
    }

    [Theory]
    [InlineData("unsafe")]
    [InlineData("advanced-head")]
    [InlineData("no-edits")]
    [InlineData("usage-limit")]
    public async Task Unsafe_or_ineligible_failure_never_offers_a_checkpoint_or_hides_diagnostic(string failure)
    {
        await using var h = new TaskRecoveryHarness();
        var handler = h.Runner.Handler!;
        h.Runner.Handler = async (call, output, ct) =>
        {
            var result = await handler(call, output, ct);
            if (result.Success) return result;
            var path = call.Request.WorkingDirectory;
            if (failure == "unsafe") h.Workspaces.Unsafe = true;
            if (failure == "advanced-head") h.Workspaces.Head = "unexpected-head";
            if (failure == "no-edits")
            {
                File.WriteAllText(Path.Combine(path, "seed.txt"), "base\n");
                File.Delete(Path.Combine(path, "partial.txt"));
            }
            return failure == "usage-limit" ? result with { UsageLimited = true, LimitResetsAt = DateTimeOffset.UtcNow.AddHours(1) } : result;
        };
        var run = await h.FailAsync(failure == "usage-limit" ? RunState.Paused : RunState.Failed);
        var execution = (await h.Store.ListExecutionsAsync(run.Id)).Last(e => e.Stage == "implement");
        Assert.Null(await h.Store.GetTaskCheckpointAsync(run.Id, 1, execution.Task!.Value, execution.Id));
        if (failure == "unsafe") Assert.True(h.Workspaces.UnsafeInspectionCount > 0);
        if (failure != "usage-limit")
        {
            Assert.Equal(ExecutionState.Failed, execution.State);
            Assert.Contains("provider connection interrupted", run.FailureReason!);
        }
        else Assert.Equal(ExecutionState.Limited, execution.State);
    }

    [Theory]
    [InlineData("source")]
    [InlineData("checkpoint")]
    public async Task Persisted_stale_resume_refuses_without_reset_or_dispatch(string change)
    {
        await using var h = new TaskRecoveryHarness();
        var failed = await h.FailAsync();
        var request = await h.RequestAsync(failed);
        await h.ReopenAsync();
        if (change == "source") request = request with { Source = request.Source with { ExecutionId = request.Source.ExecutionId + 1 } };
        else
        {
            await using var conn = new SqliteConnection($"Data Source={h.Database}");
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM task_checkpoints";
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
        }
        var calls = h.Runner.Calls.Count;
        var path = Path.Combine(failed.WorktreePath!, "seed.txt");
        var bytes = File.ReadAllBytes(path);
        var executions = await h.Store.ListExecutionsAsync(failed.Id);
        var ex = await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.RetryAsync(failed.Id, null, request));
        Assert.Contains(change == "source" ? "stale" : "no recorded checkpoint", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(calls, h.Runner.Calls.Count);
        Assert.Equal(RunState.Failed, (await h.Store.GetRunAsync(failed.Id))!.State);
        Assert.Equal(bytes, File.ReadAllBytes(path));
        var after = await h.Store.ListExecutionsAsync(failed.Id);
        Assert.Equal(executions.Select(e => e.Id), after.Select(e => e.Id));
        Assert.DoesNotContain(after, e => e.Stage == "retry");
    }
}
