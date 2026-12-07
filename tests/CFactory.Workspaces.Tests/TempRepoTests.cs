using System.Text;

namespace CFactory.Workspaces.Tests;

// This collection must not overlap other tests: it temporarily changes process-wide Git environment.
[CollectionDefinition("Git environment", DisableParallelization = true)]
public class GitEnvironmentCollection { }

[Collection("Git environment")]
public class TempRepoTests
{
    [Fact]
    public void Repositories_preserve_initial_contract_and_are_independent()
    {
        using var first = new TempRepo();
        using var second = new TempRepo("nested/one.txt", "two.txt");
        AssertInitial(first, "a.txt", "b.txt");
        AssertInitial(second, "nested/one.txt", "two.txt");

        var originalHead = second.Git("rev-parse", "HEAD");
        var originalRefs = second.Git("show-ref");
        var originalRegistration = second.Git("worktree", "list", "--porcelain");
        first.Git("config", "user.name", "Changed Name");
        first.WriteFile("a.txt", "changed\n");
        first.Git("add", "a.txt");
        first.Git("worktree", "add", "-b", "other", first.WorktreePath("other"));
        Assert.NotEmpty(first.Git("diff", "--cached", "--name-only"));
        Assert.Contains("refs/heads/other", first.Git("show-ref"));
        Assert.Contains("other", first.Git("worktree", "list", "--porcelain"));

        first.Dispose();
        Assert.False(Directory.Exists(first.Root));
        AssertInitial(second, "nested/one.txt", "two.txt");
        Assert.Equal(originalHead, second.Git("rev-parse", "HEAD"));
        Assert.Equal(originalRefs, second.Git("show-ref"));
        Assert.Equal(originalRegistration, second.Git("worktree", "list", "--porcelain"));
    }

    [Fact]
    public void Template_settings_are_replaced_and_remain_writable()
    {
        var template = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "cfactory template " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(template);
        try
        {
            File.WriteAllText(System.IO.Path.Combine(template, "config"),
                "[user]\n name = Template User\n email = template@example.invalid\n" +
                "[commit]\n gpgsign = true\n[core]\n autocrlf = true\n[fixture]\n marker = from-template\n");
            using var repo = new TempRepo(template, []);
            Assert.Equal("from-template", repo.Git("config", "--local", "fixture.marker"));
            AssertInitial(repo, "a.txt", "b.txt");
            repo.Git("config", "user.name", "Changed Name");
            Assert.Equal("Changed Name", repo.Git("config", "--local", "--get-all", "user.name"));
        }
        finally
        {
            TempRepo.DeleteFolder(template);
        }
    }

    [Fact]
    public void Alternate_git_directory_uses_its_local_config()
    {
        var oldDir = Environment.GetEnvironmentVariable("GIT_DIR");
        var oldTree = Environment.GetEnvironmentVariable("GIT_WORK_TREE");
        try
        {
            Environment.SetEnvironmentVariable("GIT_DIR", "../metadata");
            Environment.SetEnvironmentVariable("GIT_WORK_TREE", ".");
            using var repo = new TempRepo();
            Assert.False(Directory.Exists(System.IO.Path.Combine(repo.Path, ".git")));
            Assert.True(File.Exists(System.IO.Path.Combine(repo.Root, "metadata", "config")));
            AssertInitial(repo, "a.txt", "b.txt");
            repo.Git("config", "user.name", "Changed Name");
            Assert.Equal("Changed Name", repo.Git("config", "--local", "user.name"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("GIT_DIR", oldDir);
            Environment.SetEnvironmentVariable("GIT_WORK_TREE", oldTree);
        }
    }

    private static void AssertInitial(TempRepo repo, params string[] files)
    {
        Assert.Contains(" ", repo.Root);
        Assert.Equal(System.IO.Path.Combine(repo.Root, "repo"), repo.Path);
        Assert.Equal(System.IO.Path.Combine(repo.Root, "worktrees"), repo.WorktreeRoot);
        Assert.True(Directory.Exists(repo.WorktreeRoot));
        Assert.Equal("main", repo.Git("branch", "--show-current"));
        Assert.Equal("1", repo.Git("rev-list", "--count", "HEAD"));
        Assert.Equal(string.Empty, repo.Git("status", "--porcelain"));
        Assert.Equal(string.Join("\n", files.OrderBy(f => f, StringComparer.Ordinal)),
            repo.Git("ls-tree", "-r", "--name-only", "HEAD").Replace("\r\n", "\n"));
        foreach (var file in files)
            Assert.Equal(Encoding.UTF8.GetBytes(file + "\n"), File.ReadAllBytes(System.IO.Path.Combine(repo.Path, file)));
        Assert.Equal(TempRepo.UserName, repo.Git("config", "--local", "user.name"));
        Assert.Equal(TempRepo.UserEmail, repo.Git("config", "--local", "user.email"));
        Assert.Equal("false", repo.Git("config", "--local", "commit.gpgsign"));
        Assert.Equal("false", repo.Git("config", "--local", "core.autocrlf"));
        Assert.Single(repo.Git("worktree", "list", "--porcelain").Split('\n'), line => line.StartsWith("worktree "));
    }
}
