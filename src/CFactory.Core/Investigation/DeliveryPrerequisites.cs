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
        var (gates, unsupported, trackers) = DeliveryGate.Read(text);
        if (gates.Count == 0 && !unsupported) return null;

        var repository = source.Repo;
        var workspace = context.Workspace;
        var revision = workspace?.BaseCommit is { Length: 40 } sha && sha.All(char.IsAsciiHexDigit) ? sha : null;
        var scope = $"{repository.Slug} issue #{source.Number}; prepared base {revision ?? "unavailable"}";
        var facts = new List<string> { scope };
        // Keep successes provisional until every response is consistent and we recheck the prepared checkout.
        var verified = new List<string>();
        var gaps = new List<Gap>();
        DeliveryEvidence Finish(string? problem = null)
        {
            if (problem is not null) Block(problem);
            else facts.AddRange(verified);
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
        var index = GitHubDelivery.BuildIndex(repo.GitHubDeliveries ?? [], repository);
        if (hosting != GitHosting.GitHub || run.HostingProvider != hosting || GitHubRepository.Parse(run.GitHubRepository) != repository ||
            GitHubRepository.Parse(repo.GitHubRepository) != repository || index is null ||
            workspace is null || revision is null || run.BaseCommit != revision || workspaces is not IWorkspaceDeliveryHistory history ||
            commands is not ISeparatedCommandRunner cli)
            return Finish("check the configured GitHub repository, delivery links and recorded workspace base");

        index.Issues.Add(source.Number);
        foreach (var tracker in trackers) index.Issues.Add(tracker);
        foreach (var gate in gates)
            (gate.PullRequest ? index.Pulls : index.Issues).Add(gate.Number);
        var collision = index.Pulls.FirstOrDefault(index.Issues.Contains);
        if (collision != 0)
            return Finish($"#{collision} cannot be both issue and PR; check the gate and githubDeliveries");

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            if (!await history.MatchesBaseAsync(workspace, repository, budget.Token))
                return Finish("check the origin repository and prepared worktree HEAD before resubmitting");
            var lookup = new GitHubDeliveryLookup(cli, directory, repository);
            // The lookup and cache belong to this request's canonical repository and prepared SHA only.
            var checks = new Dictionary<(bool Pull, int Number), (GitHubDeliveryLookup.Result Result, bool Included)>();
            var outcomes = new Dictionary<int, bool>();
            foreach (var gate in gates)
            {
                var children = index.Links.GetValueOrDefault(gate.Number)?.RequiredIssues;
                if (gate.Number == source.Number || children?.Any(id => id == source.Number) == true)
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
                var complete = true;
                foreach (var issue in children ?? [gate.Number])
                {
                    if (outcomes.TryGetValue(issue, out var delivered))
                    {
                        if (children is not null) facts.Add($"{tracker}issue #{issue} (same delivery check)");
                        complete &= delivered;
                        continue;
                    }
                    if (children is not null && trackers.Contains(issue))
                        return Finish($"{tracker}tracker #{issue}; confirm the required deliveries without nested trackers");
                    var before = gaps.Count;
                    var pulls = index.Links.GetValueOrDefault(issue)?.PullRequests;
                    var direct = gate.PullRequest || pulls is not null;
                    foreach (var number in pulls ?? [issue])
                    {
                        if (!checks.TryGetValue((direct, number), out var check))
                        {
                            if (checks.Count == GitHubDelivery.Limit)
                                return Finish("too many delivery checks; confirm the complete prerequisite list");
                            var result = await lookup.ReadAsync(number, direct, budget.Token);
                            if (result.Pull is { } id && index.Issues.Contains(id))
                                return Finish($"#{id} cannot be both issue and PR; check the closing link and githubDeliveries");
                            check = (result, result.Merge is { } revisionToCheck &&
                                await history.IncludesMergeAsync(workspace, revisionToCheck, budget.Token));
                            checks.Add((direct, number), check);
                        }
                        var label = tracker + (gate.PullRequest ? $"required PR #{number}" : pulls is not null
                            ? $"issue #{issue} operator-linked PR #{number}" : $"issue #{issue} GitHub closing PR");
                        if (!direct && check.Result.Pull is { } pr) label += $" #{pr}";
                        if (check.Result.Merge is not { } merge) Block($"{label}: {check.Result.Problem}");
                        else if (!check.Included)
                            Block($"{label} merged at {merge} but inclusion not proven; verify base branch and history");
                        else verified.Add($"VERIFIED: {label} merged at {merge}, ancestor of or equal to prepared base");
                    }
                    outcomes.Add(issue, before == gaps.Count);
                    complete &= before == gaps.Count;
                }
                if (children is not null && complete)
                    verified.Add($"VERIFIED: tracker #{gate.Number}, all operator-required deliveries included");
            }
            if (!await history.MatchesBaseAsync(workspace, repository, budget.Token))
                return Finish("origin or prepared worktree HEAD changed during verification; check the checkout and resubmit");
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
