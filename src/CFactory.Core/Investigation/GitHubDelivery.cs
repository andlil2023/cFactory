using System.Globalization;
using System.Text.Json;

namespace CFactory.Core;

/// <summary>Trusted config declares linkage only. A tracker requires all its listed child issues.</summary>
public sealed record GitHubDelivery(string Issue, int[]? PullRequests = null, int[]? RequiredIssues = null)
{
    internal const int Limit = 12;

    public static bool Valid(IReadOnlyList<GitHubDelivery> deliveries, GitHubRepository? repository) =>
        BuildIndex(deliveries, repository) is not null;

    internal sealed record Index(Dictionary<long, GitHubDelivery> Links, HashSet<long> Issues, HashSet<long> Pulls);

    internal static Index? BuildIndex(IReadOnlyList<GitHubDelivery> deliveries, GitHubRepository? repository)
    {
        var index = new Index([], [], []);
        foreach (var delivery in deliveries)
        {
            if (delivery is null || GitHubRepository.FromIssueUrl(delivery.Issue) is not { } issue ||
                issue.Repo != repository || issue.Number > int.MaxValue || !index.Links.TryAdd(issue.Number, delivery) ||
                (delivery.PullRequests is null) == (delivery.RequiredIssues is null)) return null;
            var ids = delivery.PullRequests ?? delivery.RequiredIssues!;
            if (ids.Length is 0 or > Limit || ids.Any(id => id <= 0 || id == issue.Number) ||
                ids.Distinct().Count() != ids.Length) return null;
            index.Issues.Add(issue.Number);
            var identities = delivery.RequiredIssues is null ? index.Pulls : index.Issues;
            foreach (var id in ids) identities.Add(id);
        }
        // Issues and PRs share one number namespace, including children without their own entry.
        if (index.Issues.Overlaps(index.Pulls) || deliveries.Any(d =>
            d.RequiredIssues?.Any(id => index.Links.GetValueOrDefault(id)?.RequiredIssues is not null) == true)) return null;
        return index;
    }
}

/// <summary>Only validated identities and a full merge SHA leave the CLI boundary. No title/body matching.</summary>
internal sealed class GitHubDeliveryLookup(ISeparatedCommandRunner commands, string directory, GitHubRepository repository)
{
    private const string PullFields = "number url merged mergeCommit { oid }";
    private const string Query = "query($owner:String!,$name:String!,$number:Int!){repository(owner:$owner,name:$name){";
    private const string PullQuery = Query + "pullRequest(number:$number){" + PullFields + "}}}";
    private const string IssueQuery = Query + "issue(number:$number){number url " +
        "closedByPullRequestsReferences(first:2,includeClosedPrs:true,excludeUserLinked:true){totalCount nodes{" + PullFields + "}}}}}";

    internal sealed record Result(int? Pull, string? Merge, string? Problem);

    internal async Task<Result> ReadAsync(int number, bool pullRequest, CancellationToken ct)
    {
        var unavailable = new Result(null, null, "GitHub evidence unavailable or invalid; check access and linkage");
        var slug = repository.Slug.Split('/');
        string[] args = ["api", "graphql", "--hostname", "github.com", "-f", "query=" + (pullRequest ? PullQuery : IssueQuery),
            "-f", "owner=" + slug[0], "-f", "name=" + slug[1], "-F", "number=" + number.ToString(CultureInfo.InvariantCulture)];
        string? payload = null;
        try
        {
            var result = await commands.RunSeparatedAsync(new CommandRequest("gh", args, directory, TimeSpan.FromSeconds(10),
                GitHubCli.Environment, RequireDirectExecutable: true), line =>
            {
                payload = payload is null && line.Length <= 8192 ? line : "";
                return Task.CompletedTask;
            }, _ => Task.CompletedTask, ct);
            if (result.ExitCode != 0 || result.TimedOut || string.IsNullOrEmpty(payload)) return unavailable;
            using var json = JsonDocument.Parse(payload, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = json.RootElement;
            if (root.TryGetProperty("errors", out _)) return unavailable;
            var repo = root.GetProperty("data").GetProperty("repository");
            JsonElement pr;
            if (pullRequest) pr = repo.GetProperty("pullRequest");
            else
            {
                var issue = repo.GetProperty("issue");
                if (issue.GetProperty("number").GetInt32() != number ||
                    GitHubRepository.FromIssueUrl(issue.GetProperty("url").GetString()) != (repository, number)) return unavailable;
                var links = issue.GetProperty("closedByPullRequestsReferences");
                var nodes = links.GetProperty("nodes");
                if (links.GetProperty("totalCount").GetInt32() != 1 || nodes.GetArrayLength() != 1)
                    return new(null, null, "no unique GitHub closing PR; identify the delivery PR(s) or tracker children in githubDeliveries");
                pr = nodes[0];
            }
            var id = pr.GetProperty("number").GetInt32();
            if (id <= 0 || (pullRequest ? id != number : id == number) ||
                GitHubRepository.FromPullRequestUrl(pr.GetProperty("url").GetString()) != (repository, id)) return unavailable;
            if (!pr.GetProperty("merged").GetBoolean()) return new(id, null, "not merged; wait for merge");
            var sha = pr.GetProperty("mergeCommit").GetProperty("oid").GetString();
            return sha is { Length: 40 } && sha.All(char.IsAsciiHexDigit) ? new(id, sha, null) : unavailable;
        }
        catch (Exception ex) when (ex is CommandStartException or IOException or JsonException or KeyNotFoundException
            or InvalidOperationException or FormatException)
        {
            return unavailable;
        }
    }
}
