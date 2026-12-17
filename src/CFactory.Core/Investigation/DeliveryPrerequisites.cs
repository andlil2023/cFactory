namespace CFactory.Core;

internal sealed record DeliveryEvidence(string Text, IReadOnlyList<Gap> Gaps)
{
    internal const string Kind = "delivery-evidence";
}

/// <summary>Per investigation request, after workspace preparation. No proof is carried over to a different base.</summary>
internal sealed class DeliveryPrerequisites(RepoConfig repo, string hosting, IWorkspaceProvider workspaces,
    ICommandRunner commands, string directory)
{
    internal async Task<DeliveryEvidence?> CheckAsync(RunContext context, CancellationToken ct)
    {
        var run = context.Run;
        if (GitHubRepository.FromIssueUrl(run.Source) is not { } source) return null;
        // Exclude the factory's own issue number and URL from the gate list.
        var header = new GitHubIssueSnapshot(run.Source, source.Number, run.Title, "").Text;
        var text = run.Snapshot.Text.StartsWith(header, StringComparison.Ordinal)
            ? run.Title + "\n" + run.Snapshot.Text[header.Length..] : run.Snapshot.Text;
        var (gates, unsupported) = DeliveryGate.Read(text);
        if (gates.Count == 0 && !unsupported) return null;

        var repository = source.Repo;
        var workspace = context.Workspace;
        var revision = workspace?.BaseCommit is { Length: 40 } sha && sha.All(char.IsAsciiHexDigit) ? sha : null;
        var scope = $"{repository.Slug} issue #{source.Number}; prepared base {revision ?? "unavailable"}";
        var facts = new List<string> { scope };
        var gaps = new List<Gap>();
        DeliveryEvidence Finish(string? problem = null)
        {
            if (problem is not null) Block(problem);
            return new(string.Join("\n", facts), gaps);
        }
        void Block(string problem)
        {
            facts.Add("UNRESOLVED: " + problem);
            gaps.Add(new(GapSeverity.Blocking, null, $"Delivery prerequisite ({scope}): {problem}.", null));
        }

        if (unsupported) return Finish("ambiguous or unsupported start gate; confirm the exact repository and required deliveries");
        facts.Add("Required start gates: " + string.Join(", ", gates.Select(g =>
            (g.PullRequest ? "PR" : g.Tracker ? "tracker" : "issue") + $" #{g.Number}")));
        var mappings = repo.GitHubDeliveries ?? [];
        if (hosting != GitHosting.GitHub || run.HostingProvider != hosting || GitHubRepository.Parse(run.GitHubRepository) != repository ||
            GitHubRepository.Parse(repo.GitHubRepository) != repository || !GitHubDelivery.Valid(mappings, repository) ||
            workspace is null || revision is null || run.BaseCommit != revision || workspaces is not IWorkspaceDeliveryHistory history ||
            commands is not ISeparatedCommandRunner cli)
            return Finish("check the configured GitHub repository, delivery links and recorded workspace base");

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            if (!await history.MatchesBaseAsync(workspace, repository, budget.Token))
                return Finish("check the origin repository and prepared worktree HEAD before resubmitting");
            var lookup = new GitHubDeliveryLookup(cli, directory, repository);
            var links = mappings.ToDictionary(d => GitHubRepository.FromIssueUrl(d.Issue)!.Value.Number);
            var remaining = GitHubDelivery.Limit;
            foreach (var gate in gates)
            {
                var children = links.GetValueOrDefault(gate.Number)?.RequiredIssues;
                if (gate.Number == source.Number || (gate.PullRequest && (gate.Tracker || links.ContainsKey(gate.Number))))
                {
                    Block($"confirm the inconsistent identity of #{gate.Number}");
                    continue;
                }
                if (gate.Tracker && children is null)
                {
                    Block($"identify all required child issues for tracker #{gate.Number} in githubDeliveries");
                    continue;
                }
                var tracker = children is null ? "" : $"operator tracker #{gate.Number} requires ";
                var before = gaps.Count;
                foreach (var issue in children ?? [gate.Number])
                {
                    var pulls = links.GetValueOrDefault(issue)?.PullRequests;
                    foreach (var number in pulls ?? [issue])
                    {
                        if (--remaining < 0) return Finish("too many delivery checks; confirm the complete prerequisite list");
                        var label = tracker + (gate.PullRequest ? $"required PR #{number}" : pulls is not null
                            ? $"issue #{issue} operator-linked PR #{number}" : $"issue #{issue} GitHub closing PR");
                        var result = await lookup.ReadAsync(number, gate.PullRequest || pulls is not null, budget.Token);
                        if (!gate.PullRequest && pulls is null && result.Pull is { } pr) label += $" #{pr}";
                        if (result.Merge is not { } merge) Block($"{label}: {result.Problem}");
                        else if (!await history.IncludesMergeAsync(workspace, merge, budget.Token))
                            Block($"{label} merged at {merge} but inclusion not proven; verify base branch and history");
                        else facts.Add($"VERIFIED: {label} merged at {merge}, ancestor of or equal to prepared base");
                    }
                }
                if (children is not null && before == gaps.Count)
                    facts.Add($"VERIFIED: tracker #{gate.Number}, all operator-required deliveries included");
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Finish("verification timed out; check GitHub access and retry submission");
        }
        catch (Exception ex) when (ex is WorkspaceException or IOException or UnauthorizedAccessException)
        {
            return Finish("check that origin and the prepared Git history are available");
        }
        return Finish();
    }
}
