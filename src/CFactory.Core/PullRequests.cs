using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CFactory.Core;

/// <summary>The pull request cannot be opened for this run (a precondition is not met). Nothing was run.</summary>
public sealed class PullRequestRefusedException(string message) : Exception(message);

/// <summary>Git or the hosting CLI failed. No pull request was recorded.</summary>
public sealed class PullRequestFailedException(string message) : Exception(message);

/// <summary>
/// Pushes the branch of a succeeded run to origin and opens a draft pull request on the recorded provider.
/// Only called by an explicit request; never asks for or stores credentials.
/// </summary>
public sealed class PullRequestService(IRunStore store, ICommandRunner commands, FactoryConfig config, PullRequestGate? gate = null)
{
    private static readonly TimeSpan GitTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan HostingTimeout = TimeSpan.FromMinutes(3);
    private static readonly Regex ClosingReference = new(
        @"\b(?:close[sd]?|fix(?:es|ed)?|resolve[sd]?)\s*:?\s*(?=(?:[\w.-]+/[\w.-]+)?#\d|https://github\.com/)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>Returns null when the run does not exist. <paramref name="describe"/> builds the description once all checks passed.</summary>
    public async Task<Run?> OpenAsync(long id, Func<Task<string>> describe, CancellationToken ct = default)
    {
        using var held = gate is null ? null : await gate.EnterAsync(ct);
        var run = await store.GetRunAsync(id);
        if (run is null) return null;

        if (run.BenchId is not null)
            throw new PullRequestRefusedException($"Run #{id} is a benchmark run. A benchmark run never opens a pull request.");
        if (run.PullRequestUrl is not null)
            throw new PullRequestRefusedException($"Run #{id} already has a pull request: {run.PullRequestUrl}");
        if (run.State == RunState.Blocked)
            throw new PullRequestRefusedException($"Run #{id} is blocked. Unblock it and let it succeed before opening a pull request.");
        if (run.State != RunState.Succeeded)
            throw new PullRequestRefusedException($"Run #{id} is {run.State}, not Succeeded.");
        if (run.Repo is null || run.RepoPath is null || run.Branch is null)
            throw new PullRequestRefusedException($"Run #{id} has no repository or branch.");
        if (!config.TryGetRepo(run.Repo, out _, out var repo))
            throw new PullRequestRefusedException($"Repository '{run.Repo}' of run #{id} is no longer configured.");

        if (repo.LocalOnly)
            throw new PullRequestRefusedException($"Repository '{run.Repo}' is local-only. Pushing and opening pull requests are disabled.");
        if (run.HostingProvider != config.HostingFor(repo))
            throw new PullRequestRefusedException($"The configured hosting provider for run #{id} changed. Restore the original configuration or submit a new run.");
        if (run.HostingProvider == GitHosting.GitHub)
        {
            if (GitHubRepository.Parse(run.GitHubRepository) is not { } github || github != GitHubRepository.Parse(repo.GitHubRepository))
                throw new PullRequestRefusedException($"The configured GitHub repository for run #{id} no longer matches its saved destination.");
            return await OpenOnGitHubAsync(run, repo, github, describe, ct);
        }
        if (run.HostingProvider != GitHosting.AzureDevOps)
            throw new PullRequestRefusedException($"Run #{id} has an unsupported hosting provider.");

        await CheckPushOriginAsync(run, GitHosting.IsAzureRemote, "an Azure DevOps repository", ct);
        await PushAsync(run, ct);

        var args = new List<string>
        {
            "repos", "pr", "create", "--draft", "--source-branch", run.Branch, "--target-branch", repo.BaseBranch,
            "--title", run.Title, "--description", await describe(), "--output", "json",
        };
        if (run.Source.StartsWith("pbi:", StringComparison.Ordinal) && run.Source.Length > 4)
        {
            args.Add("--work-items");
            args.Add(run.Source[4..]);
        }
        var az = await RunAsync(run.RepoPath, "az", args, HostingTimeout, ct);
        if (az.ExitCode != 0) throw new PullRequestFailedException(az.Failure("az repos pr create"));
        if (!TryParse(az.Output, out var prId, out var prUrl))
            throw new PullRequestFailedException($"az repos pr create gave output the factory cannot read:\n{az.Output}".TrimEnd());

        return await store.SetRunPullRequestAsync(id, prId, prUrl);
    }

    private async Task<Run> OpenOnGitHubAsync(Run run, RepoConfig repo, GitHubRepository github,
        Func<Task<string>> describe, CancellationToken ct)
    {
        var directory = run.RepoPath!;
        await CheckPushOriginAsync(run, url => GitHubRepository.FromOrigin(url) == github, github.CliTarget, ct);

        var auth = await RunAsync(directory, "gh", ["auth", "status", "--hostname", "github.com"],
            TimeSpan.FromSeconds(30), ct, GitHubCli.Environment);
        if (auth.ExitCode != 0)
            throw new PullRequestFailedException("GitHub CLI is not ready. Install gh if needed and run 'gh auth login --hostname github.com'. Nothing was pushed.");

        var body = ClosingReference.Replace(await describe(), "Refs ");
        if (GitHubRepository.FromIssueUrl(run.Source) is { } issue && issue.Repo == github)
            body += $"\n\nCloses #{issue.Number}\n";

        // Don't place a model-generated or multiline description on a shell command line.
        var temp = Directory.CreateTempSubdirectory("cfactory-pr-");
        try
        {
            var bodyFile = Path.Combine(temp.FullName, "body.md");
            await File.WriteAllTextAsync(bodyFile, body, new UTF8Encoding(false), ct);
            await PushAsync(run, ct);
            var created = await RunAsync(directory, "gh", ["pr", "create", "--draft", "--repo", github.CliTarget,
                "--head", run.Branch!, "--base", repo.BaseBranch, "--title", ClosingReference.Replace(run.Title, "Refs "), "--body-file", bodyFile],
                HostingTimeout, ct, GitHubCli.Environment);
            if (created.ExitCode != 0)
                throw new PullRequestFailedException(created.ExitCode is null
                    ? "GitHub CLI timed out creating the PR. Check GitHub before retrying."
                    : "GitHub CLI could not open the draft PR. Check repository permissions and whether this branch already has a PR.");

            var matches = created.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(GitHubRepository.FromPullRequestUrl).Where(pr => pr is not null && pr.Value.Repo == github)
                .Select(pr => pr!.Value.Number).Distinct().ToArray();
            if (matches.Length != 1)
                throw new PullRequestFailedException("GitHub CLI did not return one PR URL for the configured repository. Check GitHub before retrying.");
            return await store.SetRunPullRequestAsync(run.Id, matches[0], github.PullRequestUrl(matches[0]));
        }
        finally
        {
            try { temp.Delete(recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private async Task CheckPushOriginAsync(Run run, Func<string, bool> matches, string expected, CancellationToken ct)
    {
        // Git may have a separate push URL, or push to several destinations. Never check only the fetch URL.
        var origin = await RunAsync(run.RepoPath!, "git", ["remote", "get-url", "--push", "--all", "origin"], GitTimeout, ct);
        if (origin.ExitCode != 0)
            throw new PullRequestRefusedException($"The repository of run #{run.Id} has no git remote 'origin'.");
        var remotes = origin.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (remotes.Length != 1 || !matches(remotes[0]))
            throw new PullRequestRefusedException($"The 'origin' push destination for run #{run.Id} must match {expected}. Nothing was pushed.");
    }

    private async Task PushAsync(Run run, CancellationToken ct)
    {
        var push = await RunAsync(run.RepoPath!, "git", ["push", "origin", run.Branch!], GitTimeout, ct);
        if (push.ExitCode != 0) throw new PullRequestFailedException(push.Failure("git push"));
    }

    private sealed record Outcome(int? ExitCode, string Output, string? StartError)
    {
        public string Failure(string name) =>
            StartError is not null ? $"{name} could not be started: {StartError}"
            : ExitCode is null ? $"{name} timed out.\n{Output}".TrimEnd()
            : $"{name} failed (exit code {ExitCode}).\n{Output}".TrimEnd();
    }

    private async Task<Outcome> RunAsync(string dir, string file, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct,
        IReadOnlyDictionary<string, string>? env = null)
    {
        var lines = new List<string>();
        try
        {
            var result = await commands.RunAsync(new CommandRequest(file, args, dir, timeout, env, RequireDirectExecutable: file == "gh"), line =>
            {
                lines.Add(line);
                return Task.CompletedTask;
            }, ct);
            return new Outcome(result.ExitCode, string.Join("\n", lines), null);
        }
        catch (CommandStartException ex)
        {
            return new Outcome(-1, "", ex.Message);
        }
    }

    private static bool TryParse(string output, out long id, out string url)
    {
        id = 0;
        url = "";
        var start = output.IndexOf('{');
        var end = output.LastIndexOf('}');
        if (start < 0 || end < start) return false;
        try
        {
            using var doc = JsonDocument.Parse(output[start..(end + 1)]);
            var root = doc.RootElement;
            if (!root.TryGetProperty("pullRequestId", out var idElement) || !idElement.TryGetInt64(out id)) return false;
            if (!root.TryGetProperty("repository", out var repo) || !repo.TryGetProperty("webUrl", out var web)
                || web.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(web.GetString())) return false;
            url = $"{web.GetString()!.TrimEnd('/')}/pullrequest/{id}";
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
