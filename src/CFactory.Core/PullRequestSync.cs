using System.Globalization;
using System.Text.Json;

namespace CFactory.Core;

/// <summary>Explicit read-only observation of a saved PR. Never uses a checkout or current hosting defaults.</summary>
public sealed class PullRequestSync(IRunStore store, ICommandRunner commands, TimeProvider? clock = null)
{
    public async Task<Run?> SyncAsync(long id, CancellationToken ct = default)
    {
        var run = await store.GetRunAsync(id);
        if (run is null) return null;
        if (run.PullRequestId is not > 0 || string.IsNullOrWhiteSpace(run.PullRequestUrl))
            throw new PullRequestRefusedException("Run has no complete saved pull request reference.");
        var number = run.PullRequestId.Value;
        var github = run.HostingProvider == GitHosting.GitHub;
        string file;
        string[] args;
        GitHubRepository? repo = null;
        AzureDestination? azure = null;
        if (github)
        {
            repo = GitHubRepository.Parse(run.GitHubRepository);
            var reference = GitHubRepository.FromPullRequestUrl(run.PullRequestUrl);
            if (repo is null || reference is null || reference.Value.Repo != repo || reference.Value.Number != number)
                throw new PullRequestRefusedException("Saved GitHub repository and pull request reference do not match.");
            file = "gh";
            args = ["pr", "view", number.ToString(CultureInfo.InvariantCulture), "--repo", repo.CliTarget,
                "--json", "number,url,state,isDraft,mergedAt"];
        }
        else if (run.HostingProvider == GitHosting.AzureDevOps)
        {
            azure = AzureDestination.Parse(run.PullRequestUrl, number);
            if (azure is null) throw new PullRequestRefusedException("Saved Azure DevOps destination and pull request reference do not match.");
            file = "az";
            args = ["repos", "pr", "show", "--id", number.ToString(CultureInfo.InvariantCulture), "--organization", azure.Organization, "--output", "json"];
        }
        else throw new PullRequestRefusedException("Run has an unsupported saved hosting provider.");

        var help = github
            ? "Check gh installation, 'gh auth login --hostname github.com', and access to the saved PR."
            : "Check az installation, the Azure DevOps extension, existing az authentication, and access to the saved PR.";
        var output = new List<string>();
        CommandResult result;
        try
        {
            result = await commands.RunAsync(new CommandRequest(file, args, AppContext.BaseDirectory,
                TimeSpan.FromMinutes(2), RequireDirectExecutable: github, StandardOutputOnly: true), line => { output.Add(line); return Task.CompletedTask; }, ct);
        }
        catch (CommandStartException) { throw new PullRequestFailedException($"PR sync could not start the hosting CLI. {help}"); }
        if (result.TimedOut || result.ExitCode != 0)
            throw new PullRequestFailedException($"PR sync failed or timed out. {help}");

        string status;
        DateTimeOffset? mergedAt;
        try
        {
            using var doc = JsonDocument.Parse(string.Join("\n", output));
            var root = doc.RootElement;
            if (github)
            {
                var reference = GitHubRepository.FromPullRequestUrl(root.GetProperty("url").GetString());
                if (root.GetProperty("number").GetInt64() != number || reference is null || reference.Value.Repo != repo || reference.Value.Number != number)
                    throw new FormatException();
            }
            else
            {
                if (root.GetProperty("pullRequestId").GetInt64() != number
                    || AzureDestination.Parse(root.GetProperty("repository").GetProperty("webUrl").GetString() + $"/pullrequest/{number}", number) != azure)
                    throw new FormatException();
            }
            var draft = root.GetProperty("isDraft").GetBoolean();
            status = (github ? root.GetProperty("state") : root.GetProperty("status")).GetString() switch
            {
                "OPEN" when github => draft ? "draft" : "open",
                "MERGED" when github => "merged",
                "CLOSED" when github => "closed",
                "active" when !github => draft ? "draft" : "open",
                "completed" when !github => "merged",
                "abandoned" when !github => "closed",
                _ => throw new FormatException()
            };
            mergedAt = null;
            if (root.TryGetProperty(github ? "mergedAt" : "closedDate", out var timestamp) && timestamp.ValueKind != JsonValueKind.Null)
            {
                if (timestamp.ValueKind != JsonValueKind.String || !timestamp.TryGetDateTimeOffset(out var parsed)) throw new FormatException();
                if (status == "merged") mergedAt = parsed.ToUniversalTime();
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException)
        {
            throw new PullRequestFailedException($"PR sync returned an invalid or mismatched PR response; previous observation kept. {help}");
        }
        ct.ThrowIfCancellationRequested();
        return await store.SetRunPullRequestObservationAsync(id, status, mergedAt, (clock ?? TimeProvider.System).GetUtcNow());
    }

    private sealed record AzureDestination(string Organization, string Project, string Repository)
    {
        public static AzureDestination? Parse(string? value, long number)
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "https" || !uri.IsDefaultPort
                || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0) return null;
            var parts = uri.AbsolutePath.Trim('/').Split('/');
            string org;
            if (uri.Host.Equals("dev.azure.com", StringComparison.OrdinalIgnoreCase))
            {
                if (parts.Length != 6) return null;
                org = parts[0];
                parts = parts[1..];
            }
            else if (uri.Host.EndsWith(".visualstudio.com", StringComparison.OrdinalIgnoreCase))
            {
                org = uri.Host[..^".visualstudio.com".Length];
                if (org.Length == 0 || org.Contains('.')) return null;
            }
            else return null;
            if (string.IsNullOrWhiteSpace(org) || org.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')) return null;
            if (parts.Length != 5 || parts.Any(string.IsNullOrWhiteSpace) || parts[1] != "_git" || !parts[3].Equals("pullrequest", StringComparison.OrdinalIgnoreCase)
                || parts[4] != number.ToString(CultureInfo.InvariantCulture)) return null;
            return new($"https://dev.azure.com/{org.ToLowerInvariant()}", parts[0].ToLowerInvariant(), parts[2].ToLowerInvariant());
        }
    }
}
