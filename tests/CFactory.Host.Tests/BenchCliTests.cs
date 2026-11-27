using System.Diagnostics;
using CFactory.Core;

namespace CFactory.Host.Tests;

public sealed class BenchCliTests : IDisposable
{
    private readonly string state = Path.Combine(Path.GetTempPath(), "cfactory-benchcli-" + Guid.NewGuid().ToString("N"));
    private readonly string repo;
    private readonly string commit;

    public BenchCliTests()
    {
        repo = Path.Combine(state, "repo");
        Directory.CreateDirectory(repo);
        Git("init", "--quiet", "-b", "main");
        Git("config", "user.name", "t");
        Git("config", "user.email", "t@example.invalid");
        Git("config", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "a\n");
        Git("add", "-A");
        Git("commit", "--quiet", "-m", "initial");
        commit = Git("rev-parse", "HEAD");
        new FactoryConfig { Repos = new() { ["cfactory"] = new RepoConfig { Path = repo } } }
            .Save(ConfigLoader.ConfigPath(state));
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(state, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(state, true);
    }

    private string Git(params string[] args)
    {
        var psi = new ProcessStartInfo("git") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        psi.ArgumentList.Add("-C");
        psi.ArgumentList.Add(repo);
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
        return output.Trim();
    }

    private void AddCase(string name, string caseMd, string? commands = null)
    {
        var dir = Path.Combine(state, "bench", name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "case.md"), caseMd);
        if (commands is null) return;
        Directory.CreateDirectory(Path.Combine(dir, "grade"));
        File.WriteAllText(Path.Combine(dir, "grade", "commands.json"), commands);
    }

    private void CopyCases(string destinationState)
    {
        foreach (var dir in Directory.GetDirectories(Path.Combine(state, "bench")))
        {
            var target = Path.Combine(destinationState, "bench", Path.GetFileName(dir));
            Directory.CreateDirectory(target);
            foreach (var file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
            {
                var to = Path.Combine(target, Path.GetRelativePath(dir, file));
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Copy(file, to, true);
            }
        }
    }

    private string CaseMd(string repoName = "cfactory", string? baseCommit = null) =>
        $"---\nrepo: {repoName}\nbaseCommit: {baseCommit ?? commit}\ntitle: T\n---\nDo it.\n";

    private async Task<(int Exit, string Out, string Err)> CheckAsync()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var context = new CliContext(state, stdout, stderr, new FakeDashboardLauncher(),
            _ => new FakeAgentRunner(), _ => new CFactory.Workspaces.GitWorkspaceProvider(), TimeProvider.System);
        var exit = await Commands.RunAsync(["bench", "check"], context);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    [Fact]
    public async Task Run_queues_k_runs_per_case_and_prints_the_benchmark_id()
    {
        AddCase("alpha", CaseMd());
        AddCase("beta", CaseMd());
        var repos = new Dictionary<string, RepoConfig> { ["cfactory"] = new RepoConfig { Path = repo } };
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner { Hold = true }, repos: repos);
        CopyCases(factory.Directory);
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var context = new CliContext(factory.Directory, stdout, stderr, new FakeDashboardLauncher(),
            _ => new FakeAgentRunner(), _ => new CFactory.Workspaces.GitWorkspaceProvider(), TimeProvider.System);

        var exit = await Commands.RunAsync(["bench", "run", "--k", "2", "--label", "first"], context);

        Assert.Equal(0, exit);
        Assert.Equal("", stderr.ToString());
        Assert.Contains("Benchmark #1 queued: 4 runs.", stdout.ToString());
        var runs = await factory.Store.ListRunsAsync();
        var benchRuns = runs.Where(r => r.BenchId == 1).OrderBy(r => r.Source, StringComparer.Ordinal).ToList();
        Assert.Equal(4, benchRuns.Count);
        Assert.Equal(["bench:alpha#1", "bench:alpha#2", "bench:beta#1", "bench:beta#2"], benchRuns.Select(r => r.Source));
        Assert.All(benchRuns, r => Assert.Equal(commit, r.BaseCommit));
        var items = await ((IBenchStore)factory.Store).ListBenchItemsAsync(1);
        Assert.Equal(4, items.Count);
        Assert.Equal(4, items.Select(i => i.RunId).Distinct().Count());
    }

    [Fact]
    public async Task Run_refuses_an_unknown_case_and_queues_nothing()
    {
        AddCase("alpha", CaseMd());
        var repos = new Dictionary<string, RepoConfig> { ["cfactory"] = new RepoConfig { Path = repo } };
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner { Hold = true }, repos: repos);
        CopyCases(factory.Directory);
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var context = new CliContext(factory.Directory, stdout, stderr, new FakeDashboardLauncher(),
            _ => new FakeAgentRunner(), _ => new CFactory.Workspaces.GitWorkspaceProvider(), TimeProvider.System);

        Assert.Equal(1, await Commands.RunAsync(["bench", "run", "--case", "ghost"], context));
        Assert.Contains("ghost", stderr.ToString());
        Assert.Equal(1, await Commands.RunAsync(["bench", "run", "--k", "0"], context));
        Assert.Empty(await factory.Store.ListRunsAsync());
    }

    [Fact]
    public async Task Check_passes_for_valid_cases_without_a_running_factory()
    {
        AddCase("one", CaseMd());
        AddCase("two", CaseMd(), """[{ "name": "t", "command": "dotnet", "args": ["test"] }]""");
        var result = await CheckAsync();
        Assert.Equal(0, result.Exit);
        Assert.Equal("", result.Err);
    }

    [Fact]
    public async Task Check_prints_a_Malformed_line_for_each_problem_and_exits_1()
    {
        AddCase("good", CaseMd());
        AddCase("nokey", "---\nrepo: cfactory\ntitle: T\n---\nDo it.\n");
        AddCase("norepo", CaseMd("ghost"));
        AddCase("nocommit", CaseMd(baseCommit: "deadbeefdeadbeef"));
        AddCase("badcmd", CaseMd(), "{ nope");
        AddCase("Bad_Name", CaseMd());

        var result = await CheckAsync();

        Assert.Equal(1, result.Exit);
        Assert.Contains("Malformed: nokey: baseCommit is required", result.Err);
        Assert.Contains("Malformed: norepo: repository 'ghost' is not configured", result.Err);
        Assert.Contains("Malformed: nocommit: baseCommit 'deadbeefdeadbeef' does not exist", result.Err);
        Assert.Contains("Malformed: badcmd: commands.json", result.Err);
        Assert.Contains("Malformed: Bad_Name:", result.Err);
        Assert.DoesNotContain("Malformed: good", result.Err);
    }
}
