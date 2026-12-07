using CFactory.Core;

namespace CFactory.Workspaces.Tests;

// xUnit constructs a new instance for every case; no repository state is shared between classes.
public abstract class GitWorkspaceTestBase : IDisposable
{
    private protected const string Branch = "cfactory/run-1";
    private protected readonly TempRepo repo = new();
    private readonly List<TempRepo> otherRepos = [];
    private protected readonly GitWorkspaceProvider provider = new();

    public void Dispose()
    {
        foreach (var other in otherRepos) other.Dispose();
        repo.Dispose();
    }

    private protected TempRepo NewRepo(params string[] files)
    {
        var other = new TempRepo(files);
        otherRepos.Add(other);
        return other;
    }

    private protected Task<Workspace> CreateRun1Async() =>
        provider.CreateAsync(repo.Path, "main", repo.WorktreePath("run-1"), Branch, CancellationToken.None);

    private protected static async Task<WorkspaceException> ThrowsWorkspaceAsync(Func<Task> action) =>
        await Assert.ThrowsAsync<WorkspaceException>(action);

    private protected static string RepoState(TempRepo r) => string.Join("|",
        r.Git("rev-parse", "HEAD"), r.Git("show-ref"), r.Git("ls-files", "--stage"),
        r.Git("diff", "--cached", "--name-only"), r.Git("status", "--porcelain"),
        r.Git("worktree", "list", "--porcelain"));

    private protected static void DeleteGitFile(Workspace ws)
    {
        var gitFile = Path.Combine(ws.Path, ".git");
        File.SetAttributes(gitFile, FileAttributes.Normal);
        File.Delete(gitFile);
    }

    private protected static void PointGitFileAt(Workspace ws, TempRepo victim)
    {
        var gitFile = Path.Combine(ws.Path, ".git");
        File.SetAttributes(gitFile, FileAttributes.Normal);
        File.WriteAllText(gitFile, $"gitdir: {victim.Path.Replace('\\', '/')}/.git\n");
    }
}
