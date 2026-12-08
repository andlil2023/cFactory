using System.Diagnostics;
using System.Text.Json;
using CFactory.Contracts;
using CFactory.Core;
using CFactory.Core.Tests;
using CFactory.Storage;
using CFactory.Workspaces;
using Microsoft.Data.Sqlite;

namespace CFactory.Host.Tests;

public sealed class TaskRecoveryStaleResumeTests : TaskRecoveryTestBase
{
    [Theory]
    [InlineData("source")]
    [InlineData("bytes")]
    [InlineData("head")]
    [InlineData("registration")]
    [InlineData("gitfile")]
    [InlineData("checkpoint")]
    public async Task Unsafe_or_stale_resume_refuses_without_reset_or_dispatch(string change)
    {
        await using var h = new Harness(true);
        var failed = await h.FailAsync();
        var request = await h.RequestAsync(failed);
        await h.ReopenAsync(start: false);
        var path = failed.WorktreePath!;
        if (change == "source") request = request with { Source = request.Source with { ExecutionId = request.Source.ExecutionId + 1 } };
        if (change == "bytes") File.AppendAllText(Path.Combine(path, "seed.txt"), "changed");
        if (change == "head") Harness.Git(path, "commit", "--allow-empty", "--quiet", "-m", "advanced");
        if (change == "gitfile")
        {
            File.SetAttributes(Path.Combine(path, ".git"), FileAttributes.Normal);
            File.WriteAllText(Path.Combine(path, ".git"), "gitdir: invalid");
        }
        if (change == "registration") Harness.Git(h.Repo, "worktree", "unlock", path);
        if (change == "registration") Harness.Git(h.Repo, "worktree", "remove", "--force", path);
        if (change == "checkpoint")
        {
            await using var conn = new SqliteConnection($"Data Source={Path.Combine(h.Root, "factory.db")}");
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM task_checkpoints";
            await cmd.ExecuteNonQueryAsync();
        }
        var calls = h.Runner.Calls.Count;
        var bytes = Directory.Exists(path) ? File.ReadAllBytes(Path.Combine(path, "seed.txt")) : null;
        var ex = await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.RetryAsync(failed.Id, null, request));
        Assert.Contains(change switch
        {
            "source" or "bytes" or "head" => "stale",
            "checkpoint" => "no recorded checkpoint",
            "gitfile" => ".git",
            _ => "worktree",
        }, ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(calls, h.Runner.Calls.Count);
        Assert.Equal(RunState.Failed, (await h.Store.GetRunAsync(failed.Id))!.State);
        if (bytes is not null) Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(path, "seed.txt")));
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(failed.Id), e => e.Stage == "retry");
    }

    [Theory]
    [InlineData("verify")]
    [InlineData("review")]
    public async Task Continuation_must_pass_fresh_verification_and_review_before_commit(string gate)
    {
        await using var h = new Harness(true);
        var failed = await h.FailAsync();
        var request = await h.RequestAsync(failed);
        var head = Harness.Git(failed.WorktreePath!, "rev-parse", "HEAD");
        await h.ReopenAsync();
        h.GateFailure = gate;
        if (gate == "verify") h.Commands.On("check", FakeCommand.Fail(1, "fresh verify failure"));
        await h.Scheduler.RetryAsync(failed.Id, null, request);
        await h.Notifier.WaitForRunStateAsync(failed.Id, RunState.Failed);
        Assert.Equal(head, Harness.Git(failed.WorktreePath!, "rev-parse", "HEAD"));
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(failed.Id), e => e.Stage == "commit" && e.Task != 1);
        Assert.Empty(h.FollowingPrompts);
    }
}
