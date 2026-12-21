namespace CFactory.Workspaces.Tests;

/// <summary>
/// Repeated candidate validation of an unchanged worktree must stay exact while starting far fewer git processes
/// than the full temporary-index comparison.
/// </summary>
public sealed class CandidateValidationTests : GitWorkspaceTestBase
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Repair_commit_refuses_a_moved_head_or_a_different_branch_at_the_same_sha(bool moveHead)
    {
        var ws = await CreateRun1Async();
        string Git(params string[] args) => TempRepo.Run(ws.Path, args);
        var parent = Git("rev-parse", "HEAD");
        await provider.VerifyRepairHeadAsync(ws, parent, default);
        File.WriteAllText(Path.Combine(ws.Path, "a.txt"), "attempted repair");
        var checkpoint = await provider.ProbeCheckpointAsync(ws, default);
        if (moveHead) Git("commit", "--allow-empty", "-m", "move after dispatch");
        else Git("checkout", "-b", "other-branch");
        var before = Git("rev-parse", ws.Branch);
        await ThrowsWorkspaceAsync(() => provider.CommitCheckpointAsync(ws, checkpoint, "handoff", default));
        await ThrowsWorkspaceAsync(() => provider.CommitRepairAsync(ws, parent, "repair", default));
        Assert.Equal(before, Git("rev-parse", ws.Branch));
        Assert.Equal(before, Git("rev-parse", "HEAD"));
    }

    [Fact]
    public async Task Repeated_validation_of_an_unchanged_candidate_starts_few_git_processes()
    {
        var ws = await CreateRun1Async();
        var head = TempRepo.Run(ws.Path, "rev-parse", "HEAD").Trim();

        var before = provider.GitProcessesStarted;
        await provider.ValidateCandidateAsync(ws, head, CancellationToken.None);
        var first = provider.GitProcessesStarted - before;
        before = provider.GitProcessesStarted;
        await provider.ValidateCandidateAsync(ws, head, CancellationToken.None);
        await provider.ValidateCandidateAsync(ws, head, CancellationToken.None);
        var repeats = provider.GitProcessesStarted - before;

        // The full temporary-index comparison started about 11 processes per validation.
        Assert.InRange(first, 1, 7);
        Assert.InRange(repeats, 2, 7);
    }

    [Fact]
    public async Task Same_size_same_time_edit_is_refused_after_a_cached_success()
    {
        var ws = await CreateRun1Async();
        var head = TempRepo.Run(ws.Path, "rev-parse", "HEAD").Trim();
        Task Validate() => provider.ValidateCandidateAsync(ws, head, CancellationToken.None);
        await Validate();
        await Validate();

        var file = Path.Combine(ws.Path, "a.txt");
        var original = File.ReadAllText(file);
        var time = File.GetLastWriteTimeUtc(file);
        File.WriteAllText(file, new string('x', original.Length));
        File.SetLastWriteTimeUtc(file, time);
        await ThrowsWorkspaceAsync(Validate);

        File.WriteAllText(file, original);
        File.SetLastWriteTimeUtc(file, time);
        await Validate();
    }

    [Fact]
    public async Task Untracked_file_or_staged_change_after_a_cached_success_is_refused()
    {
        var ws = await CreateRun1Async();
        var head = TempRepo.Run(ws.Path, "rev-parse", "HEAD").Trim();
        Task Validate() => provider.ValidateCandidateAsync(ws, head, CancellationToken.None);
        await Validate();

        var extra = Path.Combine(ws.Path, "new.txt");
        File.WriteAllText(extra, "new");
        await ThrowsWorkspaceAsync(Validate);
        File.Delete(extra);
        await Validate();

        TempRepo.Run(ws.Path, "rm", "--cached", "--quiet", "a.txt");
        await ThrowsWorkspaceAsync(Validate);
        TempRepo.Run(ws.Path, "reset", "--quiet", "HEAD");
        await Validate();
    }

    [Fact]
    public async Task Cached_success_does_not_survive_a_new_commit()
    {
        var ws = await CreateRun1Async();
        var head = TempRepo.Run(ws.Path, "rev-parse", "HEAD").Trim();
        await provider.ValidateCandidateAsync(ws, head, CancellationToken.None);

        TempRepo.Run(ws.Path, "commit", "--allow-empty", "-m", "advance");
        await ThrowsWorkspaceAsync(() => provider.ValidateCandidateAsync(ws, head, CancellationToken.None));
        var advanced = TempRepo.Run(ws.Path, "rev-parse", "HEAD").Trim();
        await provider.ValidateCandidateAsync(ws, advanced, CancellationToken.None);
    }
}
