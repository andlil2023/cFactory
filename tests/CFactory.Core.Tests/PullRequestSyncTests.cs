using System.Diagnostics;
using Microsoft.Extensions.Time.Testing;

namespace CFactory.Core.Tests;

public class PullRequestSyncTests
{
    private const string Sha = "1111111111111111111111111111111111111111";
    private const string Later = "2222222222222222222222222222222222222222";
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);

    private static FactoryConfig Config() => new()
    {
        Repos = new Dictionary<string, RepoConfig> { ["repo"] = new() { Path = "C:/r", BaseBranch = "develop" } },
    };

    private static string Show(string status, DateTimeOffset? closed, string commit, string title = "Add logout", string target = "refs/heads/develop") =>
        "{\"status\": \"" + status + "\", \"title\": \"" + title + "\", \"isDraft\": false, "
        + "\"creationDate\": \"" + Now.AddDays(-40).ToString("o") + "\", "
        + "\"closedDate\": " + (closed is null ? "null" : "\"" + closed.Value.ToString("o") + "\"") + ", "
        + "\"targetRefName\": \"" + target + "\", "
        + "\"lastMergeSourceCommit\": {\"commitId\": \"" + commit + "\"}}";

    private static string ListItem(long id, string title, DateTimeOffset closed) =>
        "{\"pullRequestId\": " + id + ", \"status\": \"completed\", \"title\": \"" + title + "\", \"closedDate\": \"" + closed.ToString("o") + "\"}";

    private static async Task<Run> AddRunAsync(InMemoryRunStore store, long? prId, string? sha = Sha, string repoPath = "C:/r")
    {
        var run = await store.AddRunAsync("pbi:7", "Add logout", PbiSnapshot.Create("b"), "repo", repoPath);
        if (sha is not null) run = await store.SetRunCommitAsync(run.Id, sha, []);
        if (prId is not null) run = await store.SetRunPullRequestAsync(run.Id, prId.Value, "https://x/pullrequest/" + prId);
        return run;
    }

    /// <summary>Records every command line, enforces the read-only allow-list and answers through a script.</summary>
    private sealed class Recorder(Func<string, (int Exit, string Output)> answer) : ICommandRunner
    {
        public List<string> Lines { get; } = [];

        public IEnumerable<string> Az => Lines.Where(l => l.StartsWith("az ", StringComparison.Ordinal));
        public IEnumerable<string> Git => Lines.Where(l => l.StartsWith("git ", StringComparison.Ordinal));

        public async Task<CommandResult> RunAsync(CommandRequest request, Func<string, Task> onLine, CancellationToken ct)
        {
            var line = request.FileName + " " + string.Join(' ', request.Args);
            Assert.True(Allowed(request), "Command is not allowed: " + line);
            lock (Lines) Lines.Add(line);
            var (exit, output) = answer(line);
            foreach (var l in output.Split('\n')) if (l.Length > 0) await onLine(l);
            return new CommandResult(exit, false, TimeSpan.Zero);
        }

        internal static readonly string[] FetchPrefix = ["-c", "maintenance.auto=false", "-c", "gc.auto=0", "-c", "fetch.bundleURI=", "-c", "fetch.writeCommitGraph=false", "-c", "fetch.pruneTags=false", "-c", "remote.origin.followRemoteHEAD=never", "fetch", "--no-tags", "--no-prune", "--no-prune-tags", "--no-recurse-submodules", "--no-auto-maintenance", "--refmap=", "origin"];

        public static bool Allowed(CommandRequest request)
        {
            if (request.FileName == "git" && request.Args.FirstOrDefault() == "-c")
                return request.Args.Count == FetchPrefix.Length + 1 && request.Args.SkipLast(1).SequenceEqual(FetchPrefix)
                    && System.Text.RegularExpressions.Regex.IsMatch(request.Args[^1], @"\A[0-9a-fA-F]{40}\z");
            var line = request.FileName + " " + string.Join(' ', request.Args);
            return
            line.StartsWith("az repos pr show --id ", StringComparison.Ordinal) && line.EndsWith(" --output json", StringComparison.Ordinal)
            || line.StartsWith("az repos pr list --status completed --target-branch ", StringComparison.Ordinal)
            || System.Text.RegularExpressions.Regex.IsMatch(line, @"\Agh pr view [0-9]+ --repo github\.com/[a-z0-9-]+/[a-z0-9._-]+ --json state,createdAt,closedAt,mergedAt,headRefOid,baseRefName,title\z")
            || System.Text.RegularExpressions.Regex.IsMatch(line, @"\Agh pr list --repo github\.com/[a-z0-9-]+/[a-z0-9._-]+ --state merged --base \S+ --json number,title,mergedAt\z")
            || line.StartsWith("git rev-list --count ", StringComparison.Ordinal)
            || line.StartsWith("git diff --numstat ", StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Fetch_allow_list_rejects_collapsed_arguments()
    {
        var request = new CommandRequest("git", [.. Recorder.FetchPrefix, Sha], ".", TimeSpan.Zero);
        Assert.True(Recorder.Allowed(request));
        var collapsed = request.Args.Where(arg => arg != "--no-prune")
            .Select(arg => arg == "--no-tags" ? "--no-tags --no-prune" : arg).ToArray();
        Assert.False(Recorder.Allowed(request with { Args = collapsed }));
    }

    private static PullRequestSyncService Service(InMemoryRunStore store, ICommandRunner runner, TimeProvider time, List<string>? log = null) =>
        new(store, runner, Config(), time, log is null ? null : log.Add);

    private static bool IsList(string line) => line.StartsWith("az repos pr list", StringComparison.Ordinal);

    [Theory]
    [InlineData("OPEN", "active", null)]
    [InlineData("MERGED", "completed", "2026-11-25T00:00:00Z")]
    [InlineData("CLOSED", "abandoned", "2026-11-26T00:00:00Z")]
    public async Task GitHub_reader_maps_state_and_dates(string state, string status, string? expectedClose)
    {
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("pbi:7", "Title", PbiSnapshot.Create("b"), "repo", "C:/r",
            hostingProvider: GitHosting.GitHub, githubRepository: "Owner/Repo");
        run = await store.SetRunPullRequestAsync(run.Id, 7, "https://github.com/owner/repo/pull/7");
        var runner = new GitHubViewRunner(state);
        var result = await Service(store, runner, new FakeTimeProvider(Now)).SyncRunAsync(run.Id);
        Assert.Empty(result!.Failures);
        Assert.Single(result.Synced);
        var stored = await store.GetPrOutcomeAsync(run.Id);
        Assert.NotNull(stored);
        Assert.Equal(status, stored.Status);
        Assert.Equal(DateTimeOffset.Parse("2026-11-01T00:00:00Z"), stored.CreatedAt);
        Assert.Equal(expectedClose is null ? (DateTimeOffset?)null : DateTimeOffset.Parse(expectedClose), stored.ClosedAt);
        Assert.Equal(state == "CLOSED", stored.Final);
        Assert.Equal(state == "MERGED" ? 2 : 1, runner.Calls);
    }

    [Fact]
    public async Task GitHub_reader_rejects_array_root()
    {
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("pbi:7", "Title", PbiSnapshot.Create("b"), "repo", "C:/r",
            hostingProvider: GitHosting.GitHub, githubRepository: "Owner/Repo");
        run = await store.SetRunPullRequestAsync(run.Id, 7, "https://github.com/owner/repo/pull/7");
        var runner = new GitHubViewRunner("OPEN", arrayRoot: true);

        var error = await Assert.ThrowsAnyAsync<Exception>(() => Service(store, runner, new FakeTimeProvider(Now)).ReadGitHubAsync(run));

        Assert.Contains("not a JSON object", error.Message);
        Assert.Null(await store.GetPrOutcomeAsync(run.Id));
        Assert.Equal(1, runner.Calls);
    }

    [Fact]
    public async Task GitHub_reader_ignores_stderr_on_success()
    {
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("pbi:7", "Title", PbiSnapshot.Create("b"), "repo", "C:/r",
            hostingProvider: GitHosting.GitHub, githubRepository: "Owner/Repo");
        run = await store.SetRunPullRequestAsync(run.Id, 7, "https://github.com/owner/repo/pull/7");
        var outcome = await Service(store, new GitHubViewRunner("OPEN"), new FakeTimeProvider(Now)).ReadGitHubAsync(run);
        Assert.Equal("active", outcome.Status);
    }

    [Fact]
    public async Task GitHub_reader_refuses_runner_without_stream_separation()
    {
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("text", "Title", PbiSnapshot.Create("b"), "repo", "C:/r",
            hostingProvider: GitHosting.GitHub, githubRepository: "Owner/Repo");
        run = await store.SetRunPullRequestAsync(run.Id, 7, "https://github.com/owner/repo/pull/7");
        var runner = new Recorder(_ => throw new InvalidOperationException("Combined runner must not be invoked."));

        var error = await Assert.ThrowsAnyAsync<Exception>(() =>
            Service(store, runner, new FakeTimeProvider(Now)).ReadGitHubAsync(run));

        Assert.Contains("requires a runner with separate stdout and stderr support", error.Message);
        Assert.Empty(runner.Lines);
        Assert.Null(await store.GetPrOutcomeAsync(run.Id));
    }

    [Theory]
    [InlineData("MERGED", true, true)]
    [InlineData("MERGED", false, false)]
    [InlineData("OPEN", true, false)]
    [InlineData("CLOSED", true, false)]
    public async Task GitHub_measurements_require_merge_and_factory_commit(string state, bool hasSha, bool measured)
    {
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("pbi:7", "Title", PbiSnapshot.Create("b"), "repo", "C:/r",
            hostingProvider: GitHosting.GitHub, githubRepository: "owner/repo");
        if (hasSha) run = await store.SetRunCommitAsync(run.Id, Sha, []);
        run = await store.SetRunPullRequestAsync(run.Id, 7, "https://github.com/owner/repo/pull/7");
        var runner = new GitHubViewRunner(state, head: Sha);
        var result = await Service(store, runner, new FakeTimeProvider(Now)).SyncRunAsync(run.Id);
        Assert.Empty(result!.Failures);
        var outcome = (await store.GetPrOutcomeAsync(run.Id))!;
        Assert.Equal(measured ? true : (bool?)null, outcome.MergedAsIs);
        Assert.Equal(measured ? 0 : (int?)null, outcome.HumanCommits);
        Assert.Equal(measured ? 0 : (int?)null, outcome.HumanLinesAdded);
        Assert.Equal(measured ? 0 : (int?)null, outcome.HumanLinesRemoved);
        Assert.Equal(state == "MERGED" ? 2 : 1, runner.Calls);
    }

    [Theory]
    [InlineData("view", "exit", false)]
    [InlineData("view", "exit", true)]
    [InlineData("view", "timeout", false)]
    [InlineData("view", "timeout", true)]
    [InlineData("view", "start", false)]
    [InlineData("view", "start", true)]
    [InlineData("list", "exit", false)]
    [InlineData("list", "exit", true)]
    [InlineData("list", "timeout", false)]
    [InlineData("list", "timeout", true)]
    [InlineData("list", "start", false)]
    [InlineData("list", "start", true)]
    public async Task GitHub_execution_failure_preserves_row_continues_and_retries(string command, string failure, bool existing)
    {
        var store = new InMemoryRunStore();
        async Task<Run> AddGitHub(string repository, long id)
        {
            var run = await store.AddRunAsync("text", "Title", PbiSnapshot.Create("b"), "repo", "C:/r",
                hostingProvider: GitHosting.GitHub, githubRepository: repository);
            return await store.SetRunPullRequestAsync(run.Id, id, "https://github.com/" + repository + "/pull/" + id);
        }
        var failed = await AddGitHub("owner/first", 7);
        var later = await AddGitHub("owner/later", 8);
        var previous = new PrOutcome(failed.Id, "active", Now.AddDays(-5), null, null, null, null, null, null, false, Now.AddDays(-1));
        if (existing) await store.UpsertPrOutcomeAsync(previous);
        var runner = new GitHubFailureRunner(command, failure);
        var log = new List<string>();
        var service = Service(store, runner, new FakeTimeProvider(Now), log);

        var result = await service.SyncAllAsync();

        var reported = Assert.Single(result.Failures);
        Assert.Equal(failed.Id, reported.RunId);
        var expectedCommand = command == "view"
            ? "gh pr view 7 --repo github.com/owner/first --json state,createdAt,closedAt,mergedAt,headRefOid,baseRefName,title"
            : "gh pr list --repo github.com/owner/first --state merged --base main --json number,title,mergedAt";
        Assert.Equal(expectedCommand, reported.Command);
        var reason = failure switch { "exit" => "exit code 17", "timeout" => "timed out", _ => "could not be started" };
        var diagnostic = failure == "start" ? "start diagnostic" : "stderr diagnostic";
        Assert.Contains(expectedCommand, reported.Message);
        Assert.Contains(reason, reported.Message);
        Assert.Contains(diagnostic, reported.Message);
        if (failure != "start") Assert.Contains("stdout diagnostic", reported.Message);
        var entry = Assert.Single(log);
        Assert.DoesNotContain('\n', entry);
        Assert.DoesNotContain('\r', entry);
        Assert.Contains(expectedCommand, entry);
        Assert.Contains(reason, entry);
        Assert.Contains(diagnostic, entry);
        if (failure != "start") Assert.Contains("stdout diagnostic", entry);
        Assert.Equal(existing ? previous : null, await store.GetPrOutcomeAsync(failed.Id));
        Assert.Equal(later.Id, Assert.Single(result.Synced).RunId);
        Assert.NotNull(await store.GetPrOutcomeAsync(later.Id));
        Assert.Contains(runner.Calls, c => c.Contains("github.com/owner/later"));

        runner.Fail = false;
        runner.Calls.Clear();
        var retry = await service.SyncAllAsync();
        Assert.Empty(retry.Failures);
        Assert.Equal(new[] { failed.Id, later.Id }, retry.Synced.Select(o => o.RunId).ToArray());
        Assert.Equal("completed", (await store.GetPrOutcomeAsync(failed.Id))!.Status);
        Assert.Contains(expectedCommand, runner.Calls);
        Assert.Single(log);
    }

    // Keep case labels distinct even when xUnit truncates the common JSON prefixes in result names.
    [Theory]
    [InlineData("invalid view JSON", "view", "{invalid", false)]
    [InlineData("view array", "view", "[]", true)]
    [InlineData("missing state", "view", "{}", false)]
    [InlineData("missing creation date", "view", "{\"state\":\"OPEN\"}", true)]
    [InlineData("missing merge date", "view", "{\"state\":\"MERGED\",\"createdAt\":\"2026-11-01T00:00:00Z\"}", false)]
    [InlineData("missing close date", "view", "{\"state\":\"CLOSED\",\"createdAt\":\"2026-11-01T00:00:00Z\"}", true)]
    [InlineData("missing base and title", "view", "{\"state\":\"MERGED\",\"createdAt\":\"2026-11-01T00:00:00Z\",\"mergedAt\":\"2026-11-25T00:00:00Z\"}", false)]
    [InlineData("missing view title", "view", "{\"state\":\"MERGED\",\"createdAt\":\"2026-11-01T00:00:00Z\",\"mergedAt\":\"2026-11-25T00:00:00Z\",\"baseRefName\":\"main\"}", true)]
    [InlineData("missing base", "view", "{\"state\":\"MERGED\",\"createdAt\":\"2026-11-01T00:00:00Z\",\"mergedAt\":\"2026-11-25T00:00:00Z\",\"title\":\"Title\"}", false)]
    [InlineData("invalid creation date", "view", "{\"state\":\"OPEN\",\"createdAt\":\"not-a-date\"}", false)]
    [InlineData("creation time only", "view", "{\"state\":\"OPEN\",\"createdAt\":\"12:00\"}", true)]
    [InlineData("merge time only", "view", "{\"state\":\"MERGED\",\"createdAt\":\"2026-11-01T00:00:00Z\",\"mergedAt\":\"12:00\",\"baseRefName\":\"main\",\"title\":\"Title\"}", false)]
    [InlineData("close time only", "view", "{\"state\":\"CLOSED\",\"createdAt\":\"2026-11-01T00:00:00Z\",\"closedAt\":\"12:00\"}", true)]
    [InlineData("list merge time only", "list", "[{\"number\":8,\"title\":\"Revert #7\",\"mergedAt\":\"12:00\"}]", false)]
    [InlineData("invalid list JSON", "list", "{invalid", true)]
    [InlineData("list object", "list", "{}", false)]
    [InlineData("null list entry", "list", "[null]", true)]
    [InlineData("missing list number", "list", "[{\"title\":\"Revert #7\",\"mergedAt\":\"2026-11-26T00:00:00Z\"}]", false)]
    [InlineData("zero list number", "list", "[{\"number\":0,\"title\":\"Revert #7\",\"mergedAt\":\"2026-11-26T00:00:00Z\"}]", true)]
    [InlineData("missing list title", "list", "[{\"number\":8,\"mergedAt\":\"2026-11-26T00:00:00Z\"}]", false)]
    [InlineData("missing list merge date", "list", "[{\"number\":8,\"title\":\"Revert #7\"}]", true)]
    [InlineData("null list merge date", "list", "[{\"number\":8,\"title\":\"Revert #7\",\"mergedAt\":null}]", false)]
    public async Task GitHub_unreadable_output_preserves_row_continues_and_retries(string scenario, string command, string payload, bool existing)
    {
        var store = new InMemoryRunStore();
        async Task<Run> Add(string repository, long id)
        {
            var run = await store.AddRunAsync("text", "Title", PbiSnapshot.Create("b"), "repo", "C:/r",
                hostingProvider: GitHosting.GitHub, githubRepository: repository);
            return await store.SetRunPullRequestAsync(run.Id, id, "https://github.com/" + repository + "/pull/" + id);
        }
        var failed = await Add("owner/first", 7);
        var later = await Add("owner/later", 8);
        var previous = new PrOutcome(failed.Id, "active", Now.AddDays(-5), null, null, null, null, null, null, false, Now.AddDays(-1));
        if (existing) await store.UpsertPrOutcomeAsync(previous);
        var runner = new GitHubFailureRunner(command, "malformed") { Payload = payload, Stderr = $"distinct stderr warning ({scenario})" };
        var log = new List<string>();
        var service = Service(store, runner, new FakeTimeProvider(Now), log);

        var result = await service.SyncAllAsync();
        var failure = Assert.Single(result.Failures);
        Assert.Equal(failed.Id, failure.RunId);
        Assert.Contains("gh pr " + command, failure.Command);
        Assert.Contains(failure.Command, failure.Message);
        Assert.Contains("cannot read (", failure.Message);
        Assert.Contains(payload, failure.Message);
        Assert.Contains(runner.Stderr, failure.Message);
        var entry = Assert.Single(log);
        Assert.DoesNotContain('\n', entry);
        Assert.DoesNotContain('\r', entry);
        Assert.Contains(failure.Command, entry);
        Assert.Contains("cannot read (", entry);
        Assert.Contains(payload, entry);
        Assert.Contains(runner.Stderr, entry);
        Assert.Equal(existing ? previous : null, await store.GetPrOutcomeAsync(failed.Id));
        Assert.Equal(later.Id, Assert.Single(result.Synced).RunId);
        Assert.NotNull(await store.GetPrOutcomeAsync(later.Id));

        runner.Fail = false;
        var retry = await service.SyncAllAsync();
        Assert.Empty(retry.Failures);
        Assert.Equal(new[] { failed.Id, later.Id }, retry.Synced.Select(o => o.RunId).ToArray());
        Assert.Equal("completed", (await store.GetPrOutcomeAsync(failed.Id))!.Status);
        Assert.Single(log);
    }

    [Theory]
    [InlineData("unknown state", "{\"state\":\"UNKNOWN\",\"createdAt\":\"2026-11-01T00:00:00Z\"}", "unknown state")]
    [InlineData("missing head", "{\"state\":\"MERGED\",\"createdAt\":\"2026-11-01T00:00:00Z\",\"mergedAt\":\"2026-11-25T00:00:00Z\",\"baseRefName\":\"main\",\"title\":\"Title\"}", "headRefOid is missing or invalid")]
    [InlineData("invalid head", "{\"state\":\"MERGED\",\"createdAt\":\"2026-11-01T00:00:00Z\",\"mergedAt\":\"2026-11-25T00:00:00Z\",\"baseRefName\":\"main\",\"title\":\"Title\",\"headRefOid\":\"bad\"}", "headRefOid is missing or invalid")]
    public async Task GitHub_invalid_state_or_required_head_is_reported_and_retried(string scenario, string payload, string parseReason)
    {
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("text", "Title", PbiSnapshot.Create("b"), "repo", "C:/r",
            hostingProvider: GitHosting.GitHub, githubRepository: "owner/first");
        run = await store.SetRunCommitAsync(run.Id, Sha, []);
        run = await store.SetRunPullRequestAsync(run.Id, 7, "https://github.com/owner/first/pull/7");
        var runner = new GitHubFailureRunner("view", "malformed") { Payload = payload, Stderr = $"distinct stderr warning ({scenario})" };
        var log = new List<string>();
        var service = Service(store, runner, new FakeTimeProvider(Now), log);

        var result = await service.SyncAllAsync();
        var failure = Assert.Single(result.Failures);
        var parseError = $"cannot read ({parseReason}):";
        var failureReason = failure.Message.Split('\n', 2)[0];
        Assert.Contains(parseError, failureReason);
        Assert.Contains(payload, failure.Message);
        Assert.Contains(runner.Stderr, failure.Message);
        var entry = Assert.Single(log);
        var logPrefix = $"Pull request sync of run #{run.Id} failed: ";
        Assert.StartsWith(logPrefix, entry);
        var command = failure.Message.Split(" gave output", 2)[0];
        var expectedHeader = $"{logPrefix}{command} gave output the factory cannot read ({parseReason}): ";
        Assert.StartsWith(expectedHeader, entry);
        var echoedPayloadIndex = entry.IndexOf(payload, StringComparison.Ordinal);
        Assert.True(echoedPayloadIndex >= expectedHeader.Length,
            $"Expected echoed payload after the parser-reason header. Log: {entry}");
        Assert.Contains(payload, entry);
        Assert.Contains(runner.Stderr, entry);
        Assert.Null(await store.GetPrOutcomeAsync(run.Id));

        runner.Fail = false;
        var retry = await service.SyncAllAsync();
        Assert.Empty(retry.Failures);
        Assert.True(Assert.Single(retry.Synced).MergedAsIs);
    }

    private sealed class GitHubFailureRunner(string failingCommand, string failure) : ISeparatedCommandRunner
    {
        public bool Fail { get; set; } = true;
        public string Payload { get; set; } = "";
        public string Stderr { get; init; } = "distinct stderr warning";
        public List<string> Calls { get; } = [];
        public Task<CommandResult> RunAsync(CommandRequest request, Func<string, Task> onLine, CancellationToken ct) =>
            throw new InvalidOperationException("GitHub must use separated streams");

        public async Task<CommandResult> RunSeparatedAsync(CommandRequest request, Func<string, Task> onLine, Func<string, Task> onStderr, CancellationToken ct)
        {
            var line = request.FileName + " " + string.Join(' ', request.Args);
            Assert.True(Recorder.Allowed(request), "Command is not allowed: " + line);
            Assert.Same(GitHubCli.Environment, request.Env);
            Calls.Add(line);
            if (Fail && request.Args[1] == failingCommand && line.Contains("github.com/owner/first"))
            {
                if (failure == "start") throw new CommandStartException("start diagnostic");
                if (failure == "malformed")
                {
                    await onLine(Payload);
                    await onStderr(Stderr);
                    return new CommandResult(0, false, TimeSpan.Zero);
                }
                await onLine("stdout diagnostic");
                await onStderr("stderr diagnostic");
                return new CommandResult(failure == "timeout" ? null : 17, failure == "timeout", TimeSpan.Zero);
            }
            await onLine(request.Args[1] == "list" ? "[]" :
                "{\"state\":\"MERGED\",\"createdAt\":\"2026-11-01T00:00:00Z\",\"mergedAt\":\"2026-11-25T00:00:00Z\",\"baseRefName\":\"main\",\"title\":\"Title\",\"headRefOid\":\"" + Sha + "\"}");
            return new CommandResult(0, false, TimeSpan.Zero);
        }
    }

    private sealed class GitHubViewRunner(string state, bool arrayRoot = false, string head = "abc") : ISeparatedCommandRunner
    {
        public int Calls { get; private set; }
        public Task<CommandResult> RunAsync(CommandRequest request, Func<string, Task> onLine, CancellationToken ct) =>
            RunSeparatedAsync(request, onLine, onLine, ct);

        public async Task<CommandResult> RunSeparatedAsync(CommandRequest request, Func<string, Task> onLine, Func<string, Task> onStderr, CancellationToken ct)
        {
            await onStderr("gh debug diagnostic");
            Calls++;
            Assert.Equal("gh", request.FileName);
            Assert.Equal(request.Args[1] == "view"
                ? new[] { "pr", "view", "7", "--repo", "github.com/owner/repo", "--json", "state,createdAt,closedAt,mergedAt,headRefOid,baseRefName,title" }
                : new[] { "pr", "list", "--repo", "github.com/owner/repo", "--state", "merged", "--base", "main", "--json", "number,title,mergedAt" }, request.Args);
            Assert.Equal("C:/r", request.WorkingDirectory);
            Assert.True(request.RequireDirectExecutable);
            Assert.Same(GitHubCli.Environment, request.Env);
            var response = "{\"state\":\"" + state + "\",\"createdAt\":\"2026-11-01T00:00:00Z\"," +
                "\"closedAt\":\"2026-11-26T00:00:00Z\",\"mergedAt\":" +
                (state == "CLOSED" ? "null" : "\"2026-11-25T00:00:00Z\"") + "," +
                "\"headRefOid\":\"" + head + "\",\"baseRefName\":\"main\",\"title\":\"Title\"}";
            await onLine(request.Args[1] == "list" ? "[]" : arrayRoot ? "[" + response + "]" : response);
            return new CommandResult(0, false, TimeSpan.Zero);
        }
    }

    private sealed class GitHubRevertRunner(DateTimeOffset merged, string list, string repository = "github.com/owner/repo", string branch = "main") : ISeparatedCommandRunner
    {
        public List<string> Calls { get; } = [];
        public Task<CommandResult> RunAsync(CommandRequest request, Func<string, Task> onLine, CancellationToken ct) =>
            RunSeparatedAsync(request, onLine, onLine, ct);
        public async Task<CommandResult> RunSeparatedAsync(CommandRequest request, Func<string, Task> onLine, Func<string, Task> onStderr, CancellationToken ct)
        {
            Assert.Equal("gh", request.FileName);
            Assert.True(request.RequireDirectExecutable);
            Assert.Same(GitHubCli.Environment, request.Env);
            var line = string.Join(' ', request.Args);
            Assert.Equal(request.Args[1] == "view"
                ? new[] { "pr", "view", "7", "--repo", repository, "--json", "state,createdAt,closedAt,mergedAt,headRefOid,baseRefName,title" }
                : new[] { "pr", "list", "--repo", repository, "--state", "merged", "--base", branch, "--json", "number,title,mergedAt" }, request.Args);
            Calls.Add(line);
            await onLine(request.Args[1] == "list" ? list : System.Text.Json.JsonSerializer.Serialize(new { state = "MERGED", createdAt = merged.AddDays(-1), mergedAt = merged, baseRefName = branch, title = "Original title" }));
            return new CommandResult(0, false, TimeSpan.Zero);
        }
    }

    [Fact]
    public async Task GitHub_revert_selects_earliest_matching_different_pr_in_inclusive_window()
    {
        var merged = Now.AddDays(-30);
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("text", "Title", PbiSnapshot.Create("b"), "repo", "C:/r", hostingProvider: GitHosting.GitHub, githubRepository: "owner/repo");
        run = await store.SetRunPullRequestAsync(run.Id, 7, "https://github.com/owner/repo/pull/7");
        string Item(long number, string title, DateTimeOffset date) => System.Text.Json.JsonSerializer.Serialize(new { number, title, mergedAt = date });
        var list = "[" + string.Join(",", Item(7, "Revert #7", merged), Item(1, "Revert #7", merged.AddTicks(-1)),
            Item(2, "Revert #7", merged.AddDays(30).AddTicks(1)), Item(3, "Revert PR 7", merged),
            Item(4, "Revert #70", merged), Item(5, "Not Revert #7", merged),
            Item(6, "revert ORIGINAL TITLE", merged.AddDays(30)), Item(8, "Revert #7", merged.AddDays(1)),
            Item(9, "Revert original title", merged)) + "]";
        var runner = new GitHubRevertRunner(merged, list);
        var outcome = await Service(store, runner, new FakeTimeProvider(Now)).ReadGitHubAsync(run);
        Assert.Equal(9, outcome.RevertPrId);
        Assert.False(outcome.Final);
        Assert.Equal(2, runner.Calls.Count);

        var boundary = new GitHubRevertRunner(merged, "[" + Item(6, "revert ORIGINAL TITLE", merged.AddDays(30)) + "]");
        Assert.Equal(6, (await Service(store, boundary, new FakeTimeProvider(Now)).ReadGitHubAsync(run)).RevertPrId);
        var byId = new GitHubRevertRunner(merged, "[" + Item(8, "Revert #7", merged) + "]");
        Assert.Equal(8, (await Service(store, byId, new FakeTimeProvider(Now)).ReadGitHubAsync(run)).RevertPrId);
        var none = new GitHubRevertRunner(merged, "[" + Item(3, "Revert 7", merged) + "," + Item(4, "Revert #70", merged) + "]");
        Assert.Null((await Service(store, none, new FakeTimeProvider(Now)).ReadGitHubAsync(run)).RevertPrId);
        var outside = new GitHubRevertRunner(merged, "[" + Item(10, "Revert #7", merged.AddDays(30).AddTicks(1)) + "]");
        Assert.Null((await Service(store, outside, new FakeTimeProvider(Now)).ReadGitHubAsync(run)).RevertPrId);
        var aged = new GitHubRevertRunner(merged, "[]");
        var previous = outcome with { RevertPrId = 9 };
        var final = await Service(store, aged, new FakeTimeProvider(Now.AddTicks(1))).ReadGitHubAsync(run, previous);
        Assert.True(final.Final);
        Assert.Equal(9, final.RevertPrId);
        Assert.Single(aged.Calls);
    }

    [Fact]
    public async Task GitHub_revert_list_uses_saved_repository_and_reported_base()
    {
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("text", "Title", PbiSnapshot.Create("b"), "repo", "C:/r",
            hostingProvider: GitHosting.GitHub, githubRepository: "another/project");
        run = await store.SetRunPullRequestAsync(run.Id, 7, "https://github.com/another/project/pull/7");
        var runner = new GitHubRevertRunner(Now.AddDays(-1), "[]", "github.com/another/project", "release/next");
        var outcome = await Service(store, runner, new FakeTimeProvider(Now)).ReadGitHubAsync(run);
        Assert.Null(outcome.RevertPrId);
        Assert.Equal(2, runner.Calls.Count);
        Assert.Equal("pr list --repo github.com/another/project --state merged --base release/next --json number,title,mergedAt", runner.Calls[1]);
    }

    [Fact]
    public async Task Merged_as_is_stores_zero_human_figures_and_runs_no_git()
    {
        var store = new InMemoryRunStore();
        var run = await AddRunAsync(store, 5);
        await AddRunAsync(store, null);
        var closed = Now.AddDays(-1);
        var recorder = new Recorder(line => IsList(line) ? (0, "[]") : (0, Show("completed", closed, Sha)));

        var result = await Service(store, recorder, new FakeTimeProvider(Now)).SyncAllAsync();

        Assert.Empty(result.Failures);
        var o = await store.GetPrOutcomeAsync(run.Id);
        Assert.NotNull(o);
        Assert.Equal("completed", o.Status);
        Assert.True(o.MergedAsIs);
        Assert.Equal(0, o.HumanCommits);
        Assert.Equal(0, o.HumanLinesAdded);
        Assert.Equal(0, o.HumanLinesRemoved);
        Assert.False(o.Final);
        Assert.Equal(Now, o.SyncedAt);
        Assert.Empty(recorder.Git);
        Assert.Single(await store.ListPrOutcomesAsync());
        Assert.Equal(2, recorder.Az.Count());
        Assert.Contains("az repos pr show --id 5 --output json", recorder.Lines);
        Assert.Contains("az repos pr list --status completed --target-branch develop --output json", recorder.Lines);
    }

    [Fact]
    public async Task Azure_missing_target_uses_configured_base()
    {
        var store = new InMemoryRunStore();
        var run = await AddRunAsync(store, 5);
        var runner = new Recorder(line => IsList(line) ? (0, "[]") : (0, Show("completed", Now.AddDays(-1), Sha).Replace("\"targetRefName\": \"refs/heads/develop\", ", "")));
        var result = await Service(store, runner, new FakeTimeProvider(Now)).SyncRunAsync(run.Id);
        Assert.Empty(result!.Failures);
        Assert.Contains("az repos pr list --status completed --target-branch develop --output json", runner.Lines);
    }

    [Theory]
    [InlineData("active", true)]
    [InlineData("abandoned", true)]
    [InlineData("completed", false)]
    public async Task Azure_unknown_measurements_remain_null(string status, bool hasSha)
    {
        var store = new InMemoryRunStore();
        var run = await AddRunAsync(store, 5, hasSha ? Sha : null);
        var runner = new Recorder(line => IsList(line) ? (0, "[]") : (0, Show(status, Now.AddDays(-1), Later)));
        var result = await Service(store, runner, new FakeTimeProvider(Now)).SyncRunAsync(run.Id);
        var outcome = Assert.Single(result!.Synced);
        Assert.Null(outcome.MergedAsIs);
        Assert.Null(outcome.HumanCommits);
        Assert.Null(outcome.HumanLinesAdded);
        Assert.Null(outcome.HumanLinesRemoved);
        Assert.Empty(runner.Git);
    }

    [Fact]
    public async Task Finality_follows_status_and_age_and_final_outcomes_are_not_queried_again()
    {
        var store = new InMemoryRunStore();
        var abandoned = await AddRunAsync(store, 1);
        var active = await AddRunAsync(store, 2);
        var recent = await AddRunAsync(store, 3);
        var old = await AddRunAsync(store, 4);
        var recorder = new Recorder(line =>
        {
            if (IsList(line)) return (0, "[]");
            if (line.Contains("--id 1 ")) return (0, Show("abandoned", Now.AddDays(-3), Sha));
            if (line.Contains("--id 2 ")) return (0, Show("active", null, Sha));
            if (line.Contains("--id 3 ")) return (0, Show("completed", Now.AddDays(-29), Sha));
            return (0, Show("completed", Now.AddDays(-31), Sha));
        });
        var service = Service(store, recorder, new FakeTimeProvider(Now));

        await service.SyncAllAsync();

        Assert.True((await store.GetPrOutcomeAsync(abandoned.Id))!.Final);
        Assert.False((await store.GetPrOutcomeAsync(active.Id))!.Final);
        Assert.False((await store.GetPrOutcomeAsync(recent.Id))!.Final);
        Assert.True((await store.GetPrOutcomeAsync(old.Id))!.Final);

        recorder.Lines.Clear();
        await service.SyncAllAsync();

        var shows = recorder.Az.Where(l => l.Contains("repos pr show")).ToList();
        Assert.Equal(2, shows.Count);
        Assert.DoesNotContain(shows, l => l.Contains("--id 1 ") || l.Contains("--id 4 "));
    }

    [Fact]
    public async Task A_failed_az_or_git_call_stores_nothing_logs_one_line_and_is_retried()
    {
        var store = new InMemoryRunStore();
        var azFails = await AddRunAsync(store, 1);
        var gitFails = await AddRunAsync(store, 2);
        var fine = await AddRunAsync(store, 3);
        var previous = new PrOutcome(azFails.Id, "active", Now.AddDays(-5), null, null, null, null, null, null, false, Now.AddDays(-1));
        await store.UpsertPrOutcomeAsync(previous);
        var closed = Now.AddDays(-1);
        var recorder = new Recorder(line =>
        {
            if (IsList(line)) return (0, "[]");
            if (line.Contains("--id 1 ")) return (1, "TF400813: not authorized");
            if (line.Contains("--id 2 ")) return (0, Show("completed", closed, Later));
            if (line.StartsWith("git -c ", StringComparison.Ordinal)) return (128, "fatal: could not read");
            return (0, Show("completed", closed, Sha));
        });
        var log = new List<string>();
        var service = Service(store, recorder, new FakeTimeProvider(Now), log);

        var result = await service.SyncAllAsync();

        Assert.Equal(2, result.Failures.Count);
        Assert.Equal([azFails.Id, gitFails.Id], result.Failures.Select(f => f.RunId).ToArray());
        Assert.Equal(previous, await store.GetPrOutcomeAsync(azFails.Id));
        Assert.Null(await store.GetPrOutcomeAsync(gitFails.Id));
        Assert.NotNull(await store.GetPrOutcomeAsync(fine.Id));
        Assert.Equal(2, log.Count);
        Assert.All(log, l => Assert.DoesNotContain('\n', l));
        Assert.Contains(log, l => l.Contains("az repos pr show --id 1") && l.Contains("not authorized"));
        Assert.Contains(log, l => l.Contains("--refmap= origin " + Later) && l.Contains("could not read"));

        recorder.Lines.Clear();
        await service.SyncAllAsync();

        Assert.Contains("az repos pr show --id 1 --output json", recorder.Lines);
        Assert.Contains("az repos pr show --id 2 --output json", recorder.Lines);
        // Run 3 is completed but still inside the 30-day window, so it is not final and is read again too.
        Assert.Contains("az repos pr show --id 3 --output json", recorder.Lines);
    }

    [Fact]
    public async Task Unreadable_show_output_is_a_failure()
    {
        var store = new InMemoryRunStore();
        var run = await AddRunAsync(store, 1);
        var recorder = new Recorder(_ => (0, "not json"));

        var result = await Service(store, recorder, new FakeTimeProvider(Now)).SyncAllAsync();

        Assert.Single(result.Failures);
        Assert.Null(await store.GetPrOutcomeAsync(run.Id));
    }

    [Fact]
    public async Task Completed_pull_request_within_the_window_with_unreadable_list_output_is_a_failure()
    {
        var store = new InMemoryRunStore();
        var run = await AddRunAsync(store, 1);
        var recorder = new Recorder(line => IsList(line) ? (0, "this is not json") : (0, Show("completed", Now.AddDays(-1), Sha)));
        var log = new List<string>();

        var result = await Service(store, recorder, new FakeTimeProvider(Now), log).SyncAllAsync();

        Assert.Single(result.Failures);
        Assert.Single(log);
        Assert.Null(await store.GetPrOutcomeAsync(run.Id));
    }

    [Fact]
    public async Task Possible_revert_needs_title_start_name_or_id_same_branch_and_a_later_close()
    {
        var store = new InMemoryRunStore();
        var run = await AddRunAsync(store, 7);
        var closed = Now.AddDays(-5);
        var list = "[" + string.Join(",",
            ListItem(20, "Revert something else", closed.AddDays(1)),
            ListItem(21, "Add logout again", closed.AddDays(1)),
            ListItem(22, "Revert \\\"Add logout\\\"", closed.AddDays(-1)),
            ListItem(23, "Revert \\\"Add logout\\\"", closed.AddDays(2))) + "]";
        var recorder = new Recorder(line => IsList(line) ? (0, list) : (0, Show("completed", closed, Sha)));
        var service = Service(store, recorder, new FakeTimeProvider(Now));

        await service.SyncAllAsync();

        Assert.Equal(23, (await store.GetPrOutcomeAsync(run.Id))!.RevertPrId);
        Assert.Contains("az repos pr list --status completed --target-branch develop --output json", recorder.Lines);

        var byId = "[" + ListItem(30, "Revert PR 7", closed.AddDays(1)) + "," + ListItem(31, "Revert PR 70", closed.AddDays(1)) + "]";
        var store2 = new InMemoryRunStore();
        var run2 = await AddRunAsync(store2, 7);
        var r2 = new Recorder(line => IsList(line) ? (0, byId) : (0, Show("completed", closed, Sha, "Other title")));
        await Service(store2, r2, new FakeTimeProvider(Now)).SyncAllAsync();
        Assert.Equal(30, (await store2.GetPrOutcomeAsync(run2.Id))!.RevertPrId);

        var store3 = new InMemoryRunStore();
        var run3 = await AddRunAsync(store3, 7);
        var r3 = new Recorder(line => IsList(line) ? (0, "[" + ListItem(40, "Revert x", closed.AddDays(1)) + "]") : (0, Show("completed", closed, Sha)));
        await Service(store3, r3, new FakeTimeProvider(Now)).SyncAllAsync();
        Assert.Null((await store3.GetPrOutcomeAsync(run3.Id))!.RevertPrId);
    }

    [Fact]
    public async Task Sync_of_one_run_reports_unknown_runs_and_runs_without_a_pull_request()
    {
        var store = new InMemoryRunStore();
        var none = await AddRunAsync(store, null);
        var with = await AddRunAsync(store, 3);
        var recorder = new Recorder(line => IsList(line) ? (0, "[]") : (0, Show("active", null, Sha)));
        var service = Service(store, recorder, new FakeTimeProvider(Now));

        Assert.Null(await service.SyncRunAsync(999));
        await Assert.ThrowsAsync<PullRequestRefusedException>(() => service.SyncRunAsync(none.Id));
        var result = await service.SyncRunAsync(with.Id);

        Assert.Single(result!.Synced);
        Assert.Equal("active", result.Synced[0].Status);
    }

    [Fact]
    public async Task Gate_lets_one_holder_in_at_a_time()
    {
        var gate = new PullRequestGate();
        var first = await gate.EnterAsync();
        var second = gate.EnterAsync();
        Assert.False(second.IsCompleted);
        first.Dispose();
        (await second).Dispose();
        Assert.False(gate.IsBusy);
    }

    [Fact]
    public async Task Sync_makes_no_az_call_while_the_gate_is_held()
    {
        var store = new InMemoryRunStore();
        await AddRunAsync(store, 5);
        var recorder = new Recorder(line => IsList(line) ? (0, "[]") : (0, Show("active", null, Sha)));
        var gate = new PullRequestGate();
        var service = new PullRequestSyncService(store, recorder, Config(), new FakeTimeProvider(Now), null, gate);

        var held = await gate.EnterAsync();
        var sync = service.SyncAllAsync();
        await Task.Delay(100);
        Assert.False(sync.IsCompleted);
        Assert.Empty(recorder.Lines);

        held.Dispose();
        var result = await sync;
        Assert.Single(result.Synced);
        Assert.NotEmpty(recorder.Az);
    }

    /// <summary>Holds each az show call until its own release; answers everything else at once.</summary>
    private sealed class PerCommandGatedRunner : ICommandRunner
    {
        private readonly Dictionary<string, TaskCompletionSource> _entered = [];
        private readonly Dictionary<string, TaskCompletionSource> _release = [];

        public PerCommandGatedRunner(params string[] held)
        {
            foreach (var h in held)
            {
                _entered[h] = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _release[h] = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public Task Entered(string line) => _entered[line].Task;
        public bool HasEntered(string line) => _entered[line].Task.IsCompleted;
        public void Release(string line) => _release[line].TrySetResult();

        public async Task<CommandResult> RunAsync(CommandRequest request, Func<string, Task> onLine, CancellationToken ct)
        {
            var line = request.FileName + " " + string.Join(' ', request.Args);
            if (_entered.TryGetValue(line, out var entered))
            {
                entered.TrySetResult();
                await _release[line].Task;
            }
            // OpenAsync checks that origin is an Azure DevOps repository before it pushes.
            if (line.StartsWith("git remote get-url", StringComparison.Ordinal)) await onLine("https://dev.azure.com/o/p/_git/r");
            else if (line.StartsWith("az repos pr show", StringComparison.Ordinal)) await onLine(Show("active", null, Sha));
            else if (line.StartsWith("az repos pr create", StringComparison.Ordinal))
                await onLine("""{"pullRequestId": 42, "repository": {"webUrl": "https://dev.azure.com/o/p/_git/r"}}""");
            return new CommandResult(0, false, TimeSpan.Zero);
        }
    }

    [Fact]
    public async Task Sync_holds_the_gate_for_one_pull_request_at_a_time_so_OpenAsync_waits_for_at_most_one()
    {
        var store = new InMemoryRunStore();
        await AddRunAsync(store, 7);
        await AddRunAsync(store, 8);
        var openRun = await store.AddRunAsync("pbi:9", "Add logout", PbiSnapshot.Create("b"), "repo", "C:/r");
        await store.SetRunWorkspaceAsync(openRun.Id, $"cfactory/run-{openRun.Id}", "C:/w");
        await store.SetRunStateAsync(openRun.Id, RunState.Running);
        await store.SetRunStateAsync(openRun.Id, RunState.Succeeded);

        const string show7 = "az repos pr show --id 7 --output json";
        const string show8 = "az repos pr show --id 8 --output json";
        var runner = new PerCommandGatedRunner(show7, show8);
        var gate = new PullRequestGate();
        var sync = new PullRequestSyncService(store, runner, Config(), new FakeTimeProvider(Now), null, gate);
        var opener = new PullRequestService(store, runner, Config(), gate);
        var timeout = TimeSpan.FromSeconds(10);

        var syncTask = sync.SyncAllAsync();
        await runner.Entered(show7).WaitAsync(timeout);
        var openTask = opener.OpenAsync(openRun.Id, Describe);
        await Task.Delay(100);
        Assert.False(openTask.IsCompleted);

        runner.Release(show7);
        await Task.WhenAny(runner.Entered(show8), openTask).WaitAsync(timeout);
        var opened = await openTask.WaitAsync(timeout);

        Assert.Equal(42, opened!.PullRequestId);
        Assert.False(syncTask.IsCompleted);

        runner.Release(show8);
        var result = await syncTask.WaitAsync(timeout);
        Assert.Equal(2, result.Synced.Count);
    }

    private static Task<string> Describe() => Task.FromResult("DESC");

    private sealed class ThrowingRunner(Func<CommandResult> result) : ICommandRunner
    {
        public Task<CommandResult> RunAsync(CommandRequest request, Func<string, Task> onLine, CancellationToken ct) =>
            Task.FromResult(result());
    }

    private sealed class CannotStartRunner : ICommandRunner
    {
        public Task<CommandResult> RunAsync(CommandRequest request, Func<string, Task> onLine, CancellationToken ct) =>
            throw new CommandStartException("az not found");
    }

    [Fact]
    public async Task An_az_that_cannot_be_started_is_one_failure_with_one_log_line_and_no_row()
    {
        var store = new InMemoryRunStore();
        var run = await AddRunAsync(store, 1);
        var log = new List<string>();

        var result = await Service(store, new CannotStartRunner(), new FakeTimeProvider(Now), log).SyncAllAsync();

        Assert.Single(result.Failures);
        Assert.Single(log);
        Assert.Contains("could not be started", log[0]);
        Assert.Null(await store.GetPrOutcomeAsync(run.Id));
    }

    [Fact]
    public async Task An_az_that_times_out_is_one_failure_with_one_log_line_and_no_row()
    {
        var store = new InMemoryRunStore();
        var run = await AddRunAsync(store, 1);
        var log = new List<string>();
        var runner = new ThrowingRunner(() => new CommandResult(null, true, TimeSpan.Zero));

        var result = await Service(store, runner, new FakeTimeProvider(Now), log).SyncAllAsync();

        Assert.Single(result.Failures);
        Assert.Single(log);
        Assert.Contains("timed out", log[0]);
        Assert.Null(await store.GetPrOutcomeAsync(run.Id));
    }

    // ---- real local git repositories ----

    private sealed class GitRunner(string showJson, List<string> lines) : ISeparatedCommandRunner
    {
        public Task<CommandResult> RunSeparatedAsync(CommandRequest request, Func<string, Task> onLine, Func<string, Task> onStderr, CancellationToken ct) => RunAsync(request, onLine, ct);

        public async Task<CommandResult> RunAsync(CommandRequest request, Func<string, Task> onLine, CancellationToken ct)
        {
            var line = request.FileName + " " + string.Join(' ', request.Args);
            Assert.True(Recorder.Allowed(request), "Command is not allowed: " + line);
            lines.Add(line);
            if (request.FileName is "az" or "gh")
            {
                if (request.FileName == "gh")
                {
                    Assert.True(request.RequireDirectExecutable);
                    Assert.Same(GitHubCli.Environment, request.Env);
                }
                await onLine(IsList(line) || line.StartsWith("gh pr list ", StringComparison.Ordinal) ? "[]" : showJson);
                return new CommandResult(0, false, TimeSpan.Zero);
            }
            var (exit, output) = Run(request.WorkingDirectory, request.Args.ToArray());
            foreach (var l in output.Split('\n')) if (l.Length > 0) await onLine(l.TrimEnd('\r'));
            return new CommandResult(exit, false, TimeSpan.Zero);
        }
    }

    private static (int Exit, string Output) Run(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = dir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in new[] { "-c", "user.name=t", "-c", "user.email=t@t", "-c", "commit.gpgsign=false", "-c", "core.autocrlf=false" }) psi.ArgumentList.Add(a);
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEndAsync();
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, output + err.Result);
    }

    private static string G(string dir, params string[] args)
    {
        var (exit, output) = Run(dir, args);
        Assert.True(exit == 0, "git " + string.Join(' ', args) + " failed: " + output);
        return output.Trim();
    }

    private static void DeleteDir(string dir)
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(dir, true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task Human_commits_and_lines_are_counted_and_the_clone_is_left_untouched()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-prsync-" + Guid.NewGuid().ToString("N"));
        var origin = Path.Combine(root, "origin");
        var clone = Path.Combine(root, "clone");
        var githubClone = Path.Combine(root, "github-clone");
        Directory.CreateDirectory(origin);
        try
        {
            G(origin, "init", "-b", "main");
            File.WriteAllText(Path.Combine(origin, "a.txt"), "1\n2\n3\n");
            G(origin, "add", "-A");
            G(origin, "commit", "-m", "factory");
            var factory = G(origin, "rev-parse", "HEAD");

            G(root, "clone", origin, clone);
            G(root, "clone", origin, githubClone);

            File.WriteAllText(Path.Combine(origin, "b.txt"), "1\n2\n3\n4\n5\n");
            G(origin, "add", "-A");
            G(origin, "commit", "-m", "human 1");
            File.WriteAllText(Path.Combine(origin, "a.txt"), "1\n2\nx\ny\n");
            File.WriteAllBytes(Path.Combine(origin, "c.bin"), [0, 1, 2, 0, 3, 0, 0, 4]);
            G(origin, "add", "-A");
            G(origin, "commit", "-m", "human 2");
            var head = G(origin, "rev-parse", "HEAD");

            G(origin, "tag", "remote-only", head);
            G(origin, "branch", "new-default", head);
            G(origin, "symbolic-ref", "HEAD", "refs/heads/new-default");
            foreach (var dir in new[] { clone, githubClone })
            {
                G(dir, "config", "--add", "remote.origin.fetch", "+" + head + ":refs/remotes/origin/mapped");
                G(dir, "config", "fetch.prune", "true");
                G(dir, "config", "remote.origin.pruneTags", "true");
                G(dir, "config", "remote.origin.tagOpt", "--tags");
                G(dir, "config", "remote.origin.followRemoteHEAD", "always");
                G(dir, "update-ref", "refs/remotes/origin/new-default", factory);
                G(dir, "update-ref", "refs/remotes/origin/stale", factory);
                Assert.Equal("refs/remotes/origin/main", G(dir, "symbolic-ref", "refs/remotes/origin/HEAD"));
                File.WriteAllText(Path.Combine(dir, "scratch.txt"), "local\n");
                Assert.NotEqual(0, Run(dir, "cat-file", "-e", head + "^{commit}").Exit);
            }
            string Snapshot(string dir) => string.Join("\n---\n", G(dir, "for-each-ref", "--format=%(refname) %(objectname) %(symref)"),
                G(dir, "rev-parse", "HEAD"), G(dir, "symbolic-ref", "HEAD"), G(dir, "status", "--porcelain"), File.ReadAllText(Path.Combine(dir, "scratch.txt")));
            var before = Snapshot(clone);
            var githubBefore = Snapshot(githubClone);

            var store = new InMemoryRunStore();
            var run = await AddRunAsync(store, 9, factory, clone);
            var lines = new List<string>();
            var runner = new GitRunner(Show("completed", Now.AddDays(-1), head), lines);

            var result = await Service(store, runner, new FakeTimeProvider(Now)).SyncAllAsync();

            Assert.Empty(result.Failures);
            var o = (await store.GetPrOutcomeAsync(run.Id))!;
            Assert.False(o.MergedAsIs);
            Assert.Equal(2, o.HumanCommits);
            Assert.Equal(7, o.HumanLinesAdded);
            Assert.Equal(1, o.HumanLinesRemoved);
            Assert.Equal(before, Snapshot(clone));
            Assert.Contains("git -c maintenance.auto=false -c gc.auto=0 -c fetch.bundleURI= -c fetch.writeCommitGraph=false -c fetch.pruneTags=false -c remote.origin.followRemoteHEAD=never fetch --no-tags --no-prune --no-prune-tags --no-recurse-submodules --no-auto-maintenance --refmap= origin " + head, lines);

            var github = await store.AddRunAsync("pbi:9", "Title", PbiSnapshot.Create("b"), "repo", githubClone,
                hostingProvider: GitHosting.GitHub, githubRepository: "owner/repo");
            github = await store.SetRunCommitAsync(github.Id, factory, []);
            github = await store.SetRunPullRequestAsync(github.Id, 9, "https://github.com/owner/repo/pull/9");
            lines.Clear();
            var json = "{\"state\":\"MERGED\",\"createdAt\":\"2026-11-01T00:00:00Z\",\"mergedAt\":\"2026-11-25T00:00:00Z\",\"headRefOid\":\"" + head + "\",\"baseRefName\":\"main\",\"title\":\"Title\"}";
            var ghResult = await Service(store, new GitRunner(json, lines), new FakeTimeProvider(Now)).SyncRunAsync(github.Id);
            Assert.Empty(ghResult!.Failures);
            var ghOutcome = (await store.GetPrOutcomeAsync(github.Id))!;
            Assert.False(ghOutcome.MergedAsIs);
            Assert.Equal(2, ghOutcome.HumanCommits);
            Assert.Equal(7, ghOutcome.HumanLinesAdded);
            Assert.Equal(1, ghOutcome.HumanLinesRemoved);
            Assert.Equal(githubBefore, Snapshot(githubClone));
            Assert.NotEqual(0, Run(githubClone, "show-ref", "--verify", "--quiet", "refs/tags/remote-only").Exit);
            Assert.NotEqual(0, Run(githubClone, "show-ref", "--verify", "--quiet", "refs/remotes/origin/mapped").Exit);
            Assert.Equal("local\n", File.ReadAllText(Path.Combine(githubClone, "scratch.txt")));
            Assert.Equal(new[] {
                "git -c maintenance.auto=false -c gc.auto=0 -c fetch.bundleURI= -c fetch.writeCommitGraph=false -c fetch.pruneTags=false -c remote.origin.followRemoteHEAD=never fetch --no-tags --no-prune --no-prune-tags --no-recurse-submodules --no-auto-maintenance --refmap= origin " + head,
                "git rev-list --count " + factory + ".." + head,
                "git diff --numstat " + factory + " " + head
            }, lines.Where(line => line.StartsWith("git ", StringComparison.Ordinal)).ToArray());
        }
        finally
        {
            DeleteDir(root);
        }
    }

    [Fact]
    public async Task Bulk_skips_invalid_targets_and_routes_saved_providers_in_order()
    {
        var store = new InMemoryRunStore();
        var invalid = new List<Run>();
        foreach (var repository in new string?[] { null, "bad", "https://enterprise.example/owner/repo" })
        {
            var run = await store.AddRunAsync("text", "Title", PbiSnapshot.Create("b"), "repo", "C:/r", hostingProvider: GitHosting.GitHub, githubRepository: repository);
            invalid.Add(await store.SetRunPullRequestAsync(run.Id, 10, "https://github.com/fallback/project/pull/10"));
        }
        var unknown = await store.AddRunAsync("text", "Title", PbiSnapshot.Create("b"), "repo", "C:/r", hostingProvider: "other");
        invalid.Add(await store.SetRunPullRequestAsync(unknown.Id, 11, "https://example.com"));
        var azure = await AddRunAsync(store, 12);
        var github = await store.AddRunAsync("text", "Title", PbiSnapshot.Create("b"), "repo", "C:/r", hostingProvider: GitHosting.GitHub, githubRepository: "Owner/Repo");
        github = await store.SetRunPullRequestAsync(github.Id, 7, "https://github.com/different/project/pull/7");
        var runner = new MixedRunner();
        var service = Service(store, runner, new FakeTimeProvider(Now));

        var result = await service.SyncAllAsync();
        Assert.Empty(result.Failures);
        Assert.Equal(new[] { azure.Id, github.Id }, result.Synced.Select(x => x.RunId));
        Assert.Equal(new[] { "az repos pr show --id 12 --output json", "gh pr view 7 --repo github.com/owner/repo --json state,createdAt,closedAt,mergedAt,headRefOid,baseRefName,title" }, runner.Lines);
        foreach (var run in invalid)
        {
            var error = await Assert.ThrowsAsync<PullRequestRefusedException>(() => service.SyncRunAsync(run.Id));
            Assert.Contains(run.Id == unknown.Id ? "provider" : "GitHubRepository", error.Message);
        }
        Assert.Equal(2, runner.Lines.Count);
        Assert.Single((await service.SyncRunAsync(github.Id))!.Synced);
        Assert.Equal(3, runner.Lines.Count);
    }

    private sealed class MixedRunner : ISeparatedCommandRunner
    {
        public List<string> Lines { get; } = [];
        public Task<CommandResult> RunAsync(CommandRequest request, Func<string, Task> onLine, CancellationToken ct) => RunSeparatedAsync(request, onLine, onLine, ct);
        public async Task<CommandResult> RunSeparatedAsync(CommandRequest request, Func<string, Task> onLine, Func<string, Task> onStderr, CancellationToken ct)
        {
            var line = request.FileName + " " + string.Join(' ', request.Args);
            Assert.True(Recorder.Allowed(request), "Command is not allowed: " + line);
            Lines.Add(line);
            if (request.FileName == "gh")
            {
                Assert.Same(GitHubCli.Environment, request.Env);
                Assert.True(request.RequireDirectExecutable);
                Assert.Equal(new[] { "pr", "view", "7", "--repo", "github.com/owner/repo", "--json", "state,createdAt,closedAt,mergedAt,headRefOid,baseRefName,title" }, request.Args);
                await onLine("{\"state\":\"OPEN\",\"createdAt\":\"2026-11-01T00:00:00Z\"}");
            }
            else
            {
                Assert.Equal("az", request.FileName);
                Assert.Null(request.Env);
                Assert.Equal(new[] { "repos", "pr", "show", "--id", "12", "--output", "json" }, request.Args);
                await onLine(Show("active", null, Sha));
            }
            return new CommandResult(0, false, TimeSpan.Zero);
        }
    }

    [Fact]
    public async Task GitHub_aging_preserves_revert_at_finality_boundary()
    {
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("text", "Title", PbiSnapshot.Create("b"), "repo", "C:/r", hostingProvider: GitHosting.GitHub, githubRepository: "owner/repo");
        run = await store.SetRunPullRequestAsync(run.Id, 7, "https://github.com/owner/repo/pull/7");
        var merged = Now.AddDays(-30);
        var runner = new GitHubRevertRunner(merged, "[{\"number\":8,\"title\":\"Revert #7\",\"mergedAt\":\"2026-11-01T12:00:00Z\"}]");
        var clock = new FakeTimeProvider(Now);
        var service = Service(store, runner, clock);
        var boundary = Assert.Single((await service.SyncRunAsync(run.Id))!.Synced);
        Assert.False(boundary.Final);
        Assert.Equal(8, boundary.RevertPrId);
        Assert.Equal(2, runner.Calls.Count);
        var page = Enumerable.Range(20, 30).Select(number => new { number, title = "Unrelated", mergedAt = Now });
        runner = new GitHubRevertRunner(merged, System.Text.Json.JsonSerializer.Serialize(page));
        service = Service(store, runner, clock);
        var refreshed = Assert.Single((await service.SyncRunAsync(run.Id))!.Synced);
        Assert.False(refreshed.Final);
        Assert.Equal(8, refreshed.RevertPrId);
        Assert.Equal(refreshed, await store.GetPrOutcomeAsync(run.Id));
        clock.Advance(TimeSpan.FromTicks(1));
        var final = Assert.Single((await service.SyncRunAsync(run.Id))!.Synced);
        Assert.True(final.Final);
        Assert.Equal(8, final.RevertPrId);
        Assert.Equal(3, runner.Calls.Count);
        var persisted = await store.GetPrOutcomeAsync(run.Id);
        Assert.Equal(final, persisted);
        clock.Advance(TimeSpan.FromDays(1));
        Assert.Empty((await service.SyncAllAsync()).Synced);
        Assert.Equal(persisted, await store.GetPrOutcomeAsync(run.Id));
        Assert.Equal(3, runner.Calls.Count);
        Assert.Equal(final, Assert.Single((await service.SyncRunAsync(run.Id))!.Synced));
        Assert.Equal(persisted, await store.GetPrOutcomeAsync(run.Id));
        Assert.Equal(3, runner.Calls.Count);
    }

    [Fact]
    public async Task GitHub_final_outcome_is_skipped_in_bulk_and_returned_unchanged_explicitly()
    {
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("text", "Title", PbiSnapshot.Create("b"), "repo", "C:/r", hostingProvider: GitHosting.GitHub, githubRepository: "owner/repo");
        run = await store.SetRunPullRequestAsync(run.Id, 7, "https://github.com/owner/repo/pull/7");
        var runner = new GitHubViewRunner("CLOSED");
        var service = Service(store, runner, new FakeTimeProvider(Now));
        var saved = Assert.Single((await service.SyncRunAsync(run.Id))!.Synced);
        Assert.True(saved.Final);
        Assert.Empty((await service.SyncAllAsync()).Synced);
        Assert.Equal(saved, Assert.Single((await service.SyncRunAsync(run.Id))!.Synced));
        Assert.Equal(1, runner.Calls);
    }
}
