using CFactory.Core;

namespace CFactory.Core.Tests;

public sealed class RecoveryWorkspaceProviderTests
{
    [Fact]
    public async Task Checkpoint_tracks_candidate_across_reopen_and_rejects_unavailable_or_unsafe_workspace()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var fake = new RecoveryWorkspaceProvider { Head = "custom-base" };
            IWorkspaceProvider provider = fake;
            IWorkspaceCheckpointProvider checkpoints = fake;
            var workspace = await provider.CreateAsync(root, "main", Path.Combine(root, "work"), "branch", default);
            var file = Path.Combine(workspace.Path, "file.txt");
            await File.WriteAllTextAsync(file, "candidate");
            var recorded = await checkpoints.ProbeCheckpointAsync(workspace, default);
            var reopened = await provider.OpenAsync(root, "main", workspace.Path, "branch", default);
            Assert.Equal("custom-base", workspace.BaseCommit);
            Assert.Equal(workspace.BaseCommit, reopened.BaseCommit);
            Assert.Equal(recorded, await checkpoints.ProbeCheckpointAsync(reopened, default));
            await checkpoints.ValidateCheckpointAsync(reopened, recorded, default);
            await File.WriteAllTextAsync(file, "Candidate");
            await Assert.ThrowsAsync<WorkspaceException>(() => checkpoints.ValidateCheckpointAsync(reopened, recorded, default));
            await File.WriteAllTextAsync(file, "candidate");
            await checkpoints.ValidateCheckpointAsync(reopened, recorded, default);
            fake.Unsafe = true;
            await Assert.ThrowsAsync<WorkspaceException>(() => checkpoints.ProbeCheckpointAsync(reopened, default));
            await Assert.ThrowsAsync<WorkspaceException>(() => checkpoints.ValidateCheckpointAsync(reopened, recorded, default));
            fake.Unsafe = false;
            fake.CheckpointUnavailable = true;
            await Assert.ThrowsAsync<WorkspaceException>(() => checkpoints.ProbeCheckpointAsync(reopened, default));
            await Assert.ThrowsAsync<WorkspaceException>(() => checkpoints.ValidateCheckpointAsync(reopened, recorded, default));
            await Assert.ThrowsAsync<WorkspaceException>(() => provider.OpenAsync(root, "main", workspace.Path, "other", default));
            await Assert.ThrowsAsync<WorkspaceException>(() => provider.RemoveAsync("other-repo", workspace.Path, "branch", default));
            Assert.Equal("candidate", await File.ReadAllTextAsync(file));
            Assert.Equal(workspace, await provider.OpenAsync(root, "main", workspace.Path, "branch", default));
            await provider.RemoveAsync(root, workspace.Path, "branch", default);
            Directory.CreateDirectory(workspace.Path);
            await Assert.ThrowsAsync<WorkspaceException>(() => provider.OpenAsync(root, "main", workspace.Path, "branch", default));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Failed_initial_read_does_not_register_workspace()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var work = Path.Combine(root, "work");
        Directory.CreateDirectory(work);
        try
        {
            var file = Path.Combine(work, "locked.txt");
            await File.WriteAllTextAsync(file, "baseline");
            var provider = new RecoveryWorkspaceProvider();
            using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                await Assert.ThrowsAnyAsync<IOException>(() => provider.CreateAsync(root, "main", work, "branch", default));
            await Assert.ThrowsAsync<WorkspaceException>(() => provider.OpenAsync(root, "main", work, "branch", default));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Reset_restores_accepted_files_and_commits_record_actual_changes()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var fake = new RecoveryWorkspaceProvider { Head = "commit-1" };
            fake.SeedFiles["seed.txt"] = System.Text.Encoding.UTF8.GetBytes("baseline");
            IWorkspaceProvider provider = fake;
            var workspace = await provider.CreateAsync(root, "main", Path.Combine(root, "work"), "branch", default);
            var file = Path.Combine(workspace.Path, "seed.txt");
            await File.WriteAllTextAsync(file, "accepted");
            var sha = await provider.CommitAllAsync(workspace, "accept", default);
            Assert.Equal(sha, fake.Head);
            Assert.NotEqual(workspace.BaseCommit, sha);
            Assert.Empty(await fake.ChangedFilesAtCommitAsync(workspace, workspace.BaseCommit!, default));
            Assert.Equal(new[] { "seed.txt" }, Assert.Single(fake.Commits).Paths);
            IWorkspaceCandidateValidator validator = fake;
            await validator.ValidateCandidateAsync(workspace, sha, default);
            fake.Head = "commit-1";
            await Assert.ThrowsAsync<WorkspaceException>(() => validator.ValidateCandidateAsync(workspace, "commit-1", default));
            fake.Head = "unknown";
            await Assert.ThrowsAsync<WorkspaceException>(() => validator.ValidateCandidateAsync(workspace, "unknown", default));
            fake.Head = sha;
            await File.WriteAllTextAsync(file, "discard");
            await File.WriteAllTextAsync(Path.Combine(workspace.Path, "new.txt"), "discard");
            await provider.ResetAsync(workspace, default);
            Assert.Equal("accepted", await File.ReadAllTextAsync(file));
            Assert.False(File.Exists(Path.Combine(workspace.Path, "new.txt")));
            File.Delete(file);
            Directory.CreateDirectory(file);
            await File.WriteAllTextAsync(Path.Combine(file, "nested"), "discard");
            await provider.ResetAsync(workspace, default);
            Assert.Equal("accepted", await File.ReadAllTextAsync(file));
            Assert.Empty(await provider.ChangedFilesAsync(workspace, default));
            Assert.Contains("seed.txt", await provider.DiffFromBaseAsync(workspace, default));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
