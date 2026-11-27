using CFactory.Core;

namespace CFactory.Core.Tests;

public sealed class BenchCaseTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "cfactory-bench-" + Guid.NewGuid().ToString("N"));

    public BenchCaseTests() => Directory.CreateDirectory(folder);

    public void Dispose() => Directory.Delete(folder, true);

    private const string Valid = "---\nrepo: cfactory\nbaseCommit: abc123\ntitle: Retry note\n---\nDo the thing.\n";

    [Fact]
    public void A_valid_case_file_is_parsed()
    {
        var (repo, commit, title, text) = BenchCases.ParseCaseFile(Valid);
        Assert.Equal("cfactory", repo);
        Assert.Equal("abc123", commit);
        Assert.Equal("Retry note", title);
        Assert.Equal("Do the thing.", text);
    }

    [Theory]
    [InlineData("---\nbaseCommit: a\ntitle: t\n---\ntext", "repo is required")]
    [InlineData("---\nrepo: r\ntitle: t\n---\ntext", "baseCommit is required")]
    [InlineData("---\nrepo: r\nbaseCommit: a\n---\ntext", "title is required")]
    [InlineData("---\nrepo: r\nbaseCommit: a\ntitle: t\nx: 1\n---\ntext", "unknown key 'x'")]
    [InlineData("---\nrepo: r\nrepo: s\nbaseCommit: a\ntitle: t\n---\ntext", "duplicate key 'repo'")]
    [InlineData("---\nrepo: r\nbaseCommit: a\ntitle: t\n---\n  \n", "the PBI text is empty")]
    [InlineData("repo: r", "no front matter")]
    [InlineData("---\nrepo: r\n", "front matter is not closed")]
    public void A_bad_case_file_is_refused(string content, string reason) =>
        Assert.Equal(reason, Assert.Throws<BenchCaseFormatException>(() => BenchCases.ParseCaseFile(content)).Message);

    [Fact]
    public void Commands_are_parsed_and_validated()
    {
        var commands = BenchCases.ParseCommands("""[{ "name": "t", "command": "dotnet", "args": ["test"], "timeoutMinutes": 5 }]""");
        Assert.Equal("dotnet", Assert.Single(commands).Command);
        Assert.Throws<BenchCaseFormatException>(() => BenchCases.ParseCommands("not json"));
        Assert.Throws<BenchCaseFormatException>(() => BenchCases.ParseCommands("[]"));
        Assert.Throws<BenchCaseFormatException>(() => BenchCases.ParseCommands("""[{ "name": "t" }]"""));
    }

    private sealed class Commits(params string[] known) : IWorkspaceProvider
    {
        public Task<bool> CommitExists(string commit) => Task.FromResult(known.Contains(commit));
        Task<bool> IWorkspaceProvider.CommitExistsAsync(string repoPath, string commit, CancellationToken ct) => CommitExists(commit);
        public Task<Workspace> CreateAsync(string repoPath, string baseBranch, string worktreePath, string branch, CancellationToken ct) => throw new NotSupportedException();
        public Task VerifyAsync(Workspace workspace, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ChangedFilesAsync(Workspace workspace, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> CommitAllAsync(Workspace workspace, string message, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> DiffAsync(Workspace workspace, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> DiffFromBaseAsync(Workspace workspace, CancellationToken ct) => throw new NotSupportedException();
        public Task ResetAsync(Workspace workspace, CancellationToken ct) => throw new NotSupportedException();
        public Task RemoveAsync(string repoPath, string worktreePath, string? branch, CancellationToken ct) => throw new NotSupportedException();
    }

    private void Write(string name, string? caseMd, string? commands = null)
    {
        var dir = Path.Combine(folder, name);
        Directory.CreateDirectory(dir);
        if (caseMd is not null) File.WriteAllText(Path.Combine(dir, "case.md"), caseMd);
        if (commands is null) return;
        Directory.CreateDirectory(Path.Combine(dir, "grade"));
        File.WriteAllText(Path.Combine(dir, "grade", "commands.json"), commands);
    }

    [Fact]
    public async Task The_loader_reports_each_problem_with_the_case_name()
    {
        var config = new FactoryConfig { Repos = new() { ["cfactory"] = new RepoConfig { Path = @"C:\r" } } };
        Write("good", Valid, """[{ "name": "t", "command": "x" }]""");
        Write("Bad_Name", Valid);
        Write("nokey", "---\nrepo: cfactory\ntitle: t\n---\ntext");
        Write("norepo", Valid.Replace("cfactory", "ghost"));
        Write("nocommit", Valid.Replace("abc123", "zzz"));
        Write("badcmd", Valid, "{ broken");

        var load = await BenchCases.LoadAsync(folder, config, new Commits("abc123"), CancellationToken.None);

        Assert.Equal(["good"], load.Cases.Select(c => c.Name));
        var reasons = load.Problems.ToDictionary(p => p.Case, p => p.Reason);
        Assert.Contains("[a-z0-9-]+", reasons["Bad_Name"]);
        Assert.Equal("baseCommit is required", reasons["nokey"]);
        Assert.Contains("'ghost' is not configured", reasons["norepo"]);
        Assert.Contains("'zzz' does not exist", reasons["nocommit"]);
        Assert.Contains("commands.json", reasons["badcmd"]);
    }

    [Fact]
    public void ResolveBenchPath_uses_the_state_folder_unless_set()
    {
        Assert.Equal(Path.Combine(@"C:\state", "bench"), new FactoryConfig().ResolveBenchPath(@"C:\state"));
        Assert.Equal(@"C:\cases", new FactoryConfig { BenchPath = @"C:\cases" }.ResolveBenchPath(@"C:\state"));
    }
}
