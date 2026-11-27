using System.Text.Json;

namespace CFactory.Core;

/// <summary>The pull request cannot be opened for this run (a precondition is not met). Nothing was run.</summary>
public sealed class PullRequestRefusedException(string message) : Exception(message);

/// <summary>git push or az failed; the message holds the output of the failing command. Nothing was stored.</summary>
public sealed class PullRequestFailedException(string message) : Exception(message);

/// <summary>
/// Pushes the branch of a succeeded run to origin and opens a draft Azure DevOps pull request with the Azure CLI.
/// Only called by an explicit request; never asks for or stores credentials.
/// </summary>
public sealed class PullRequestService(IRunStore store, ICommandRunner commands, FactoryConfig config, PullRequestGate? gate = null)
{
    private static readonly TimeSpan GitTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan AzTimeout = TimeSpan.FromMinutes(3);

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

        var origin = await RunAsync(run.RepoPath, "git", ["remote", "get-url", "origin"], GitTimeout, ct);
        if (origin.ExitCode != 0)
            throw new PullRequestRefusedException($"The repository of run #{id} has no git remote 'origin'.");

        var push = await RunAsync(run.RepoPath, "git", ["push", "origin", run.Branch], GitTimeout, ct);
        if (push.ExitCode != 0) throw new PullRequestFailedException(push.Failure("git push"));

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
        var az = await RunAsync(run.RepoPath, "az", args, AzTimeout, ct);
        if (az.ExitCode != 0) throw new PullRequestFailedException(az.Failure("az repos pr create"));
        if (!TryParse(az.Output, out var prId, out var prUrl))
            throw new PullRequestFailedException($"az repos pr create gave output the factory cannot read:\n{az.Output}".TrimEnd());

        return await store.SetRunPullRequestAsync(id, prId, prUrl);
    }

    private sealed record Outcome(int? ExitCode, string Output, string? StartError)
    {
        public string Failure(string name) =>
            StartError is not null ? $"{name} could not be started: {StartError}"
            : ExitCode is null ? $"{name} timed out.\n{Output}".TrimEnd()
            : $"{name} failed (exit code {ExitCode}).\n{Output}".TrimEnd();
    }

    private async Task<Outcome> RunAsync(string dir, string file, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct)
    {
        var lines = new List<string>();
        try
        {
            var result = await commands.RunAsync(new CommandRequest(file, args, dir, timeout), line =>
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
