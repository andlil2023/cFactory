using System.Globalization;
using System.Text.Json;

namespace CFactory.Core;

public sealed class GitHubIssueRefusedException(string message) : Exception(message);
public sealed class GitHubIssueFailedException(string message) : Exception(message);

public sealed record GitHubIssueSnapshot(string Url, long Number, string Title, string Body)
{
    public string Text => $"# GitHub issue #{Number.ToString(CultureInfo.InvariantCulture)}: {Title}\n\n{Url}\n\n{Body}";
}

internal static class GitHubCli
{
    internal static readonly IReadOnlyDictionary<string, string> Environment = new Dictionary<string, string>
    {
        ["GH_PROMPT_DISABLED"] = "1",
        ["GH_NO_UPDATE_NOTIFIER"] = "1",
        ["GH_NO_EXTENSION_UPDATE_NOTIFIER"] = "1",
    };
}

/// <summary>Fetches one issue via the operator's GitHub CLI. Never edits or closes it.</summary>
public sealed class GitHubIssues(ICommandRunner commands, string stateDirectory)
{
    public async Task<GitHubIssueSnapshot> ReadAsync(string issue, RepoConfig? target, FactoryConfig config, CancellationToken ct)
    {
        if (target is not null && config.HostingFor(target) != GitHosting.GitHub)
            throw new GitHubIssueRefusedException("The configured repository does not use GitHub.");
        var targetRepo = GitHubRepository.Parse(target?.GitHubRepository);
        var reference = GitHubRepository.FromIssueUrl(issue);
        if (reference is null && long.TryParse(issue, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0)
        {
            if (targetRepo is null) throw new GitHubIssueRefusedException("An issue number requires a configured GitHub --repo.");
            reference = (targetRepo, number);
        }
        if (reference is not { } selected)
            throw new GitHubIssueRefusedException("Use a positive issue number with --repo, or a https://github.com/owner/repository/issues/number URL.");
        if (target is not null && selected.Repo != targetRepo)
            throw new GitHubIssueRefusedException("The GitHub issue URL does not match the configured repository.");

        List<string> lines = [];
        CommandResult result;
        try
        {
            var args = new[] { "issue", "view", selected.Number.ToString(CultureInfo.InvariantCulture), "--repo", selected.Repo.CliTarget,
                "--json", "number,title,body,url" };
            result = await commands.RunAsync(new CommandRequest("gh", args, stateDirectory, TimeSpan.FromSeconds(30), GitHubCli.Environment, RequireDirectExecutable: true),
                line => { lines.Add(line); return Task.CompletedTask; }, ct);
        }
        catch (CommandStartException)
        {
            throw new GitHubIssueFailedException("Could not start GitHub CLI. Install gh and run 'gh auth login --hostname github.com'.");
        }
        if (result.TimedOut) throw new GitHubIssueFailedException("GitHub CLI timed out while reading the issue.");
        if (result.ExitCode != 0)
            throw new GitHubIssueFailedException($"GitHub CLI could not read {selected.Repo.IssueUrl(selected.Number)}. " +
                "Check that the issue exists and that 'gh auth status --hostname github.com' reports access.");

        foreach (var line in lines)
        {
            if (!line.TrimStart().StartsWith('{')) continue;
            try
            {
                using var json = JsonDocument.Parse(line);
                var root = json.RootElement;
                if (!root.TryGetProperty("number", out var n) || n.ValueKind != JsonValueKind.Number || !n.TryGetInt64(out var nn)
                    || nn != selected.Number || !root.TryGetProperty("url", out var url) || url.ValueKind != JsonValueKind.String
                    || GitHubRepository.FromIssueUrl(url.GetString()) != selected
                    || !root.TryGetProperty("title", out var title) || title.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(title.GetString())
                    || !root.TryGetProperty("body", out var body) || body.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)) continue;
                return new GitHubIssueSnapshot(selected.Repo.IssueUrl(selected.Number), selected.Number, title.GetString()!,
                    body.ValueKind == JsonValueKind.String ? body.GetString()! : "");
            }
            catch (JsonException) { /* Non-JSON diagnostic line; look for the CLI result. */ }
        }
        throw new GitHubIssueFailedException("GitHub CLI did not return a readable issue matching the requested repository and number.");
    }
}
