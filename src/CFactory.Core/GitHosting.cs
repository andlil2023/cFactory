using System.Globalization;
using System.Text.RegularExpressions;

namespace CFactory.Core;

public static class GitHosting
{
    public const string AzureDevOps = "azure-devops";
    public const string GitHub = "github";

    public static bool IsKnown(string? provider) => provider is AzureDevOps or GitHub;

    public static bool IsAzureRemote(string remote)
    {
        if (remote.StartsWith("git@ssh.dev.azure.com:", StringComparison.OrdinalIgnoreCase)
            || remote.StartsWith("git@vs-ssh.visualstudio.com:", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!Uri.TryCreate(remote, UriKind.Absolute, out var uri)) return false;
        return uri.Scheme switch
        {
            "https" or "http" => uri.Host.Equals("dev.azure.com", StringComparison.OrdinalIgnoreCase)
                || uri.Host.EndsWith(".visualstudio.com", StringComparison.OrdinalIgnoreCase),
            "ssh" => uri.Host.Equals("ssh.dev.azure.com", StringComparison.OrdinalIgnoreCase)
                || uri.Host.Equals("vs-ssh.visualstudio.com", StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
    }
}

/// <summary>A canonical public GitHub host identity. Both public and private repositories use github.com.</summary>
public sealed record GitHubRepository
{
    private const string Owner = "[A-Za-z0-9](?:[A-Za-z0-9-]{0,37}[A-Za-z0-9])?";
    private const string Name = "[A-Za-z0-9._-]{1,100}";
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex SlugPattern = new($@"\A{Owner}/{Name}\z", Options);
    private static readonly Regex WebReference = new($@"\Ahttps://github\.com/(?<repo>{Owner}/{Name})/(?<kind>issues|pull)/(?<number>[1-9][0-9]{{0,18}})/?\z", Options);
    private static readonly Regex OriginPattern = new($@"\A(?:https://github\.com/|ssh://git@github\.com(?::22)?/|git@github\.com:)(?<repo>{Owner}/{Name})/?\z", Options);

    private GitHubRepository(string slug) => Slug = slug;
    public string Slug { get; }
    public string CliTarget => $"github.com/{Slug}";
    public string IssueUrl(long number) => $"https://github.com/{Slug}/issues/{number.ToString(CultureInfo.InvariantCulture)}";
    public string PullRequestUrl(long number) => $"https://github.com/{Slug}/pull/{number.ToString(CultureInfo.InvariantCulture)}";

    public static GitHubRepository? Parse(string? slug) =>
        slug is null || !SlugPattern.IsMatch(slug) || slug[(slug.IndexOf('/') + 1)..] is "." or ".."
            ? null : new GitHubRepository(slug.ToLowerInvariant());

    public static GitHubRepository? FromOrigin(string remote)
    {
        var match = OriginPattern.Match(remote);
        if (!match.Success) return null;
        var slug = match.Groups["repo"].Value;
        return Parse(slug.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? slug[..^4] : slug);
    }

    public static (GitHubRepository Repo, long Number)? FromIssueUrl(string? url) => FromWebUrl(url, "issues");
    public static (GitHubRepository Repo, long Number)? FromPullRequestUrl(string? url) => FromWebUrl(url, "pull");

    private static (GitHubRepository Repo, long Number)? FromWebUrl(string? url, string kind)
    {
        if (url is null) return null;
        var match = WebReference.Match(url);
        if (!match.Success || !match.Groups["kind"].Value.Equals(kind, StringComparison.OrdinalIgnoreCase)
            || !long.TryParse(match.Groups["number"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            || Parse(match.Groups["repo"].Value) is not { } repo)
            return null;
        return (repo, number);
    }
}
