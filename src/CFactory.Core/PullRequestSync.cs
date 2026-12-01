using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CFactory.Core;

/// <summary>
/// Lets one pull request activity (opening a pull request, a sync) run at a time. Shared by
/// <see cref="PullRequestService"/> and <see cref="PullRequestSyncService"/>.
/// </summary>
public sealed class PullRequestGate
{
    // First come, first served: a holder that releases and asks again goes behind those already waiting.
    private readonly object _lock = new();
    private readonly LinkedList<TaskCompletionSource> _waiters = new();
    private bool _held;

    public bool IsBusy { get { lock (_lock) return _held; } }

    public IDisposable? TryEnter()
    {
        lock (_lock)
        {
            if (_held) return null;
            _held = true;
            return new Releaser(this);
        }
    }

    public async Task<IDisposable> EnterAsync(CancellationToken ct = default)
    {
        LinkedListNode<TaskCompletionSource> node;
        lock (_lock)
        {
            if (!_held)
            {
                _held = true;
                return new Releaser(this);
            }
            node = _waiters.AddLast(new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        }
        using var registration = ct.Register(() =>
        {
            lock (_lock)
            {
                if (node.List is not null) _waiters.Remove(node);
            }
            node.Value.TrySetCanceled(ct);
        });
        await node.Value.Task;
        return new Releaser(this);
    }

    private void Release()
    {
        lock (_lock)
        {
            if (_waiters.First is { } next)
            {
                _waiters.RemoveFirst();
                // Ownership passes to the waiter; _held stays true.
                if (next.Value.TrySetResult()) return;
                // The waiter was cancelled meanwhile; try the next one.
                Release();
                return;
            }
            _held = false;
        }
    }

    private sealed class Releaser(PullRequestGate gate) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) gate.Release();
        }
    }
}

/// <summary>A run whose pull request could not be read. Nothing was stored for it; the next sync tries again.</summary>
public sealed record PrSyncFailure(long RunId, string Command, string Message);

public sealed record PrSyncResult(IReadOnlyList<PrOutcome> Synced, IReadOnlyList<PrSyncFailure> Failures);

/// <summary>
/// Reads and stores factory pull request outcomes from Azure DevOps and GitHub. Commands are read-only;
/// a failed or unreadable command stores nothing for that run.
/// </summary>
public sealed class PullRequestSyncService(IRunStore store, ICommandRunner commands, FactoryConfig config, TimeProvider time,
    Action<string>? log = null, PullRequestGate? gate = null)
{
    private static readonly TimeSpan GitTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan AzTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan RevertWindow = TimeSpan.FromDays(30);

    private sealed class SyncFailedException(string command, string message) : Exception(message)
    {
        public string Command { get; } = command;
    }

    /// <summary>Syncs every run with a pull request whose outcome is not final, one at a time.</summary>
    public async Task<PrSyncResult> SyncAllAsync(CancellationToken ct = default)
    {
        var synced = new List<PrOutcome>();
        var failures = new List<PrSyncFailure>();
        // Skip unsupported or misconfigured providers without preventing later runs from syncing.
        var runs = (await store.ListRunsAsync())
            .Where(r => r.PullRequestId is not null && EligibilityError(r) is null).OrderBy(r => r.Id).ToList();
        foreach (var run in runs)
        {
            ct.ThrowIfCancellationRequested();
            using var held = gate is null ? null : await gate.EnterAsync(ct);
            var existing = await store.GetPrOutcomeAsync(run.Id);
            if (existing is { Final: true }) continue;
            await SyncOneAsync(run, existing, synced, failures, ct);
        }
        return new PrSyncResult(synced, failures);
    }

    /// <summary>
    /// Syncs one run. Returns null when the run does not exist; throws <see cref="PullRequestRefusedException"/> when it has
    /// no pull request. A final outcome is returned as stored, without any command.
    /// </summary>
    public async Task<PrSyncResult?> SyncRunAsync(long id, CancellationToken ct = default)
    {
        using var held = gate is null ? null : await gate.EnterAsync(ct);
        return await SyncRunUnderGateAsync(id, ct);
    }

    /// <summary>Syncs a run while the caller owns the shared gate.</summary>
    public async Task<PrSyncResult?> SyncRunUnderGateAsync(long id, CancellationToken ct = default)
    {
        var run = await store.GetRunAsync(id);
        if (run is null) return null;
        if (run.PullRequestId is null)
            throw new PullRequestRefusedException($"Run #{id} has no pull request opened by the factory.");
        if (EligibilityError(run) is { } error)
            throw new PullRequestRefusedException($"Run #{id}: {error}");
        var existing = await store.GetPrOutcomeAsync(id);
        var synced = new List<PrOutcome>();
        var failures = new List<PrSyncFailure>();
        if (existing is { Final: true })
            synced.Add(existing);
        else
            await SyncOneAsync(run, existing, synced, failures, ct);
        return new PrSyncResult(synced, failures);
    }

    /// <summary>Returns the reason a saved run cannot be synced, or null when its provider is supported.</summary>
    public static string? EligibilityError(Run run) => run.HostingProvider switch
    {
        GitHosting.AzureDevOps => null,
        GitHosting.GitHub when GitHubRepository.Parse(run.GitHubRepository) is not null => null,
        GitHosting.GitHub => "GitHubRepository is missing or invalid; expected a github.com owner/name.",
        _ => $"Unsupported hosting provider '{run.HostingProvider}'.",
    };

    private async Task SyncOneAsync(Run run, PrOutcome? existing, List<PrOutcome> synced, List<PrSyncFailure> failures, CancellationToken ct)
    {
        try
        {
            var outcome = run.HostingProvider == GitHosting.GitHub
                ? await ReadGitHubAsync(run, existing, ct)
                : await ReadAsync(run, existing, ct);
            await store.UpsertPrOutcomeAsync(outcome);
            synced.Add(outcome);
        }
        catch (SyncFailedException ex)
        {
            failures.Add(new PrSyncFailure(run.Id, ex.Command, ex.Message));
            log?.Invoke($"Pull request sync of run #{run.Id} failed: {ex.Message}".ReplaceLineEndings(" "));
        }
    }

    // GitHub and Azure share the successful-read upsert but keep their readers separate.
    internal async Task<PrOutcome> ReadGitHubAsync(Run run, PrOutcome? existing = null, CancellationToken ct = default)
    {
        var repository = GitHubRepository.Parse(run.GitHubRepository)
            ?? throw new ArgumentException("Run has no valid GitHubRepository.", nameof(run));
        var dir = run.RepoPath ?? throw new SyncFailedException("gh pr view", $"Run #{run.Id} has no repository.");
        var args = new[] { "pr", "view", run.PullRequestId!.Value.ToString(CultureInfo.InvariantCulture),
            "--repo", repository.CliTarget, "--json", "state,createdAt,closedAt,mergedAt,headRefOid,baseRefName,title" };
        var command = "gh " + string.Join(' ', args);
        var diagnostics = "";
        var output = await RunAsync(dir, "gh", args, AzTimeout, ct, value => diagnostics = value);
        try
        {
            using var doc = JsonDocument.Parse(output);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new FormatException("not a JSON object");
            var status = Str(root, "state") switch
            {
                "OPEN" => "active",
                "MERGED" => "completed",
                "CLOSED" => "abandoned",
                _ => throw new FormatException("unknown state"),
            };
            var created = GitHubDate(root, "createdAt");
            DateTimeOffset? closed = status switch
            {
                "completed" => GitHubDate(root, "mergedAt"),
                "abandoned" => GitHubDate(root, "closedAt"),
                _ => null,
            };
            bool? mergedAsIs = null;
            int? humanCommits = null, humanAdded = null, humanRemoved = null;
            if (status == "completed" && run.CommitSha is not null)
            {
                var head = Str(root, "headRefOid");
                if (head is null || !Regex.IsMatch(head, @"\A[0-9a-fA-F]{40}\z", RegexOptions.CultureInvariant))
                    throw new FormatException("headRefOid is missing or invalid");
                if (string.Equals(head, run.CommitSha, StringComparison.OrdinalIgnoreCase))
                {
                    mergedAsIs = true;
                    humanCommits = humanAdded = humanRemoved = 0;
                }
                else
                {
                    mergedAsIs = false;
                    await RunAsync(dir, "git", ["-c", "maintenance.auto=false", "-c", "gc.auto=0", "-c", "fetch.bundleURI=", "-c", "fetch.writeCommitGraph=false", "-c", "fetch.pruneTags=false", "-c", "remote.origin.followRemoteHEAD=never", "fetch", "--no-tags", "--no-prune", "--no-prune-tags", "--no-recurse-submodules", "--no-auto-maintenance", "--refmap=", "origin", head], GitTimeout, ct);
                    var count = await RunAsync(dir, "git", ["rev-list", "--count", $"{run.CommitSha}..{head}"], GitTimeout, ct);
                    if (!int.TryParse(count.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var commitCount))
                        throw new SyncFailedException($"git rev-list --count {run.CommitSha}..{head}",
                            $"git rev-list --count gave output the factory cannot read:\n{count}".TrimEnd());
                    humanCommits = commitCount;
                    var numstat = await RunAsync(dir, "git", ["diff", "--numstat", run.CommitSha, head], GitTimeout, ct);
                    (humanAdded, humanRemoved) = SumNumstat(numstat);
                }
            }
            var now = time.GetUtcNow();
            var final = status == "abandoned";
            long? revertId = null;
            if (status == "completed")
            {
                if (now - closed!.Value > RevertWindow)
                {
                    final = true;
                    revertId = existing?.RevertPrId;
                }
                else
                {
                    var branch = Str(root, "baseRefName");
                    var title = Str(root, "title");
                    if (string.IsNullOrWhiteSpace(branch) || string.IsNullOrWhiteSpace(title))
                        throw new FormatException("baseRefName or title is missing");
                    revertId = await FindGitHubRevertAsync(dir, repository.CliTarget, branch, run.PullRequestId!.Value, title, closed.Value, existing?.RevertPrId, ct);
                }
            }
            return new PrOutcome(run.Id, status, created, closed, mergedAsIs, humanCommits, humanAdded, humanRemoved, revertId, final, now);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            throw new SyncFailedException(command, $"{command} gave output the factory cannot read ({ex.Message}):\n{diagnostics}".TrimEnd());
        }
    }

    private async Task<long?> FindGitHubRevertAsync(string dir, string repository, string branch, long prId, string title,
        DateTimeOffset merged, long? previousRevert, CancellationToken ct)
    {
        var args = new[] { "pr", "list", "--repo", repository, "--state", "merged", "--base", branch,
            "--json", "number,title,mergedAt" };
        var command = "gh " + string.Join(' ', args);
        var diagnostics = "";
        var output = await RunAsync(dir, "gh", args, AzTimeout, ct, value => diagnostics = value);
        try
        {
            using var doc = JsonDocument.Parse(output);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) throw new FormatException("not a JSON array");
            var idPattern = new Regex($@"#{prId}(?!\d)", RegexOptions.CultureInvariant);
            (long Id, DateTimeOffset Merged)? best = null;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) throw new FormatException("list item is not a JSON object");
                if (!item.TryGetProperty("number", out var number) || number.ValueKind != JsonValueKind.Number || !number.TryGetInt64(out var id) || id <= 0)
                    throw new FormatException("number is missing or invalid");
                if (id == previousRevert) previousRevert = null; // Re-evaluate the visible candidate below.
                var itemTitle = Str(item, "title");
                if (string.IsNullOrWhiteSpace(itemTitle)) throw new FormatException("title is missing or invalid");
                var date = GitHubDate(item, "mergedAt");
                if (id == prId || !itemTitle.StartsWith("Revert", StringComparison.OrdinalIgnoreCase)) continue;
                if (!(title.Length > 0 && itemTitle.Contains(title, StringComparison.OrdinalIgnoreCase)) && !idPattern.IsMatch(itemTitle)) continue;
                if (date < merged || date - merged > RevertWindow) continue;
                if (best is null || date < best.Value.Merged) best = (id, date);
            }
            // gh pr list defaults to 30 rows. An unseen, previously matched PR may simply be off the page.
            return best?.Id ?? (doc.RootElement.GetArrayLength() >= 30 ? previousRevert : null);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            throw new SyncFailedException(command, $"{command} gave output the factory cannot read ({ex.Message}):\n{diagnostics}".TrimEnd());
        }
    }

    private async Task<PrOutcome> ReadAsync(Run run, PrOutcome? existing, CancellationToken ct)
    {
        var prId = run.PullRequestId!.Value;
        if (run.RepoPath is null)
            throw new SyncFailedException("az repos pr show", $"Run #{run.Id} has no repository.");
        var dir = run.RepoPath;
        var now = time.GetUtcNow();

        var showArgs = new[] { "repos", "pr", "show", "--id", prId.ToString(CultureInfo.InvariantCulture), "--output", "json" };
        var showOutput = await RunAsync(dir, "az", showArgs, AzTimeout, ct);
        JsonElement root;
        string status, title;
        DateTimeOffset created;
        DateTimeOffset? closed;
        string? mergeCommit, target;
        var showCommand = "az " + string.Join(' ', showArgs);
        try
        {
            using var doc = ParseJson(showOutput, '{', '}');
            root = doc.RootElement.Clone();
            status = (Str(root, "status") ?? "").ToLowerInvariant();
            if (status is not ("active" or "completed" or "abandoned"))
                throw new FormatException($"unknown status '{status}'");
            created = Date(root, "creationDate") ?? throw new FormatException("creationDate is missing");
            closed = Date(root, "closedDate");
            if (status == "completed" && closed is null) throw new FormatException("closedDate is missing");
            title = Str(root, "title") ?? run.Title;
            mergeCommit = root.TryGetProperty("lastMergeSourceCommit", out var lm) && lm.ValueKind == JsonValueKind.Object
                ? Str(lm, "commitId") : null;
            target = Str(root, "targetRefName");
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            throw new SyncFailedException(showCommand, $"{showCommand} gave output the factory cannot read ({ex.Message}):\n{showOutput}".TrimEnd());
        }

        bool? mergedAsIs = null;
        int? humanCommits = null, humanAdded = null, humanRemoved = null;
        long? revertId = null;
        var final = status == "abandoned";

        if (status == "completed")
        {
            if (run.CommitSha is not null)
            {
                if (mergeCommit is null)
                    throw new SyncFailedException(showCommand, $"{showCommand} gave no lastMergeSourceCommit.");
                if (string.Equals(mergeCommit, run.CommitSha, StringComparison.OrdinalIgnoreCase))
                {
                    mergedAsIs = true;
                    humanCommits = humanAdded = humanRemoved = 0;
                }
                else
                {
                    mergedAsIs = false;
                    await RunAsync(dir, "git", ["-c", "maintenance.auto=false", "-c", "gc.auto=0", "-c", "fetch.bundleURI=", "-c", "fetch.writeCommitGraph=false", "-c", "fetch.pruneTags=false", "-c", "remote.origin.followRemoteHEAD=never", "fetch", "--no-tags", "--no-prune", "--no-prune-tags", "--no-recurse-submodules", "--no-auto-maintenance", "--refmap=", "origin", mergeCommit], GitTimeout, ct);
                    var count = await RunAsync(dir, "git", ["rev-list", "--count", $"{run.CommitSha}..{mergeCommit}"], GitTimeout, ct);
                    if (!int.TryParse(count.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var commitCount))
                        throw new SyncFailedException($"git rev-list --count {run.CommitSha}..{mergeCommit}",
                            $"git rev-list --count gave output the factory cannot read:\n{count}".TrimEnd());
                    humanCommits = commitCount;
                    var numstat = await RunAsync(dir, "git", ["diff", "--numstat", run.CommitSha, mergeCommit], GitTimeout, ct);
                    (humanAdded, humanRemoved) = SumNumstat(numstat);
                }
            }

            var age = now - closed!.Value;
            if (age > RevertWindow)
            {
                final = true;
                revertId = existing?.RevertPrId;
            }
            else
            {
                revertId = await FindRevertAsync(run, dir, prId, title, closed.Value, target, ct);
            }
        }

        return new PrOutcome(run.Id, status, created, closed, mergedAsIs, humanCommits, humanAdded, humanRemoved, revertId, final, now);
    }

    private async Task<long?> FindRevertAsync(Run run, string dir, long prId, string title, DateTimeOffset closed, string? targetRef,
        CancellationToken ct)
    {
        var branch = targetRef is null ? null : targetRef.StartsWith("refs/heads/", StringComparison.Ordinal) ? targetRef["refs/heads/".Length..] : targetRef;
        if (string.IsNullOrWhiteSpace(branch) && run.Repo is not null && config.TryGetRepo(run.Repo, out _, out var repo))
            branch = repo.BaseBranch;
        var args = new[] { "repos", "pr", "list", "--status", "completed", "--target-branch", branch ?? "", "--output", "json" };
        var command = "az " + string.Join(' ', args);
        if (string.IsNullOrWhiteSpace(branch))
            throw new SyncFailedException(command, $"Pull request #{prId} of run #{run.Id} has no target branch.");
        var output = await RunAsync(dir, "az", args, AzTimeout, ct);

        var idPattern = new Regex($@"(?<!\d){prId}(?!\d)", RegexOptions.CultureInvariant);
        try
        {
            using var doc = ParseJson(output, '[', ']');
            if (doc.RootElement.ValueKind != JsonValueKind.Array) throw new FormatException("not a JSON array");
            (long Id, DateTimeOffset Closed)? best = null;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var itemStatus = Str(item, "status");
                if (itemStatus is not null && !itemStatus.Equals("completed", StringComparison.OrdinalIgnoreCase)) continue;
                if (!item.TryGetProperty("pullRequestId", out var idEl) || !idEl.TryGetInt64(out var id) || id == prId) continue;
                var itemTitle = Str(item, "title");
                if (itemTitle is null || !itemTitle.StartsWith("Revert", StringComparison.OrdinalIgnoreCase)) continue;
                var mentions = (title.Length > 0 && itemTitle.Contains(title, StringComparison.OrdinalIgnoreCase)) || idPattern.IsMatch(itemTitle);
                if (!mentions) continue;
                var itemClosed = Date(item, "closedDate");
                if (itemClosed is null || itemClosed < closed || itemClosed - closed > RevertWindow) continue;
                if (best is null || itemClosed < best.Value.Closed) best = (id, itemClosed.Value);
            }
            return best?.Id;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            throw new SyncFailedException(command, $"{command} gave output the factory cannot read ({ex.Message}):\n{output}".TrimEnd());
        }
    }

    private static (int Added, int Removed) SumNumstat(string output)
    {
        int added = 0, removed = 0;
        foreach (var line in output.Split('\n'))
        {
            var parts = line.TrimEnd('\r').Split('\t');
            if (parts.Length < 3) continue;
            if (int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var a)) added += a;
            if (int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var r)) removed += r;
        }
        return (added, removed);
    }

    private static JsonDocument ParseJson(string output, char open, char close)
    {
        var start = output.IndexOf(open);
        var end = output.LastIndexOf(close);
        if (start < 0 || end < start) throw new FormatException("no JSON found");
        return JsonDocument.Parse(output[start..(end + 1)]);
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // GitHub returns ISO 8601 timestamps; do not invent a date for partial values.
    private static DateTimeOffset GitHubDate(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String ||
            !Regex.IsMatch(value.GetString()!, @"\A\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:\d{2})\z", RegexOptions.CultureInvariant) ||
            !value.TryGetDateTimeOffset(out var date))
            throw new FormatException($"{name} is missing or invalid");
        return date;
    }

    private static DateTimeOffset? Date(JsonElement e, string name)
    {
        var s = Str(e, name);
        if (s is null) return null;
        if (!DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d))
            throw new FormatException($"{name} '{s}' is not a date");
        return d;
    }

    /// <summary>Runs one command and returns its output; throws <see cref="SyncFailedException"/> when it fails.</summary>
    private async Task<string> RunAsync(string dir, string file, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, Action<string>? captureDiagnostics = null)
    {
        var name = file + " " + string.Join(' ', args);
        var lines = new List<string>();
        var stdout = new List<string>();
        CommandResult result;
        try
        {
            var request = new CommandRequest(file, args, dir, timeout,
                file == "gh" ? GitHubCli.Environment : null, RequireDirectExecutable: file == "gh");
            Task Record(string line) { lines.Add(line); return Task.CompletedTask; }
            Task RecordStdout(string line) { stdout.Add(line); return Record(line); }
            result = file == "gh"
                ? await (commands as ISeparatedCommandRunner
                    ?? throw new CommandStartException("GitHub sync requires a runner with separate stdout and stderr support."))
                    .RunSeparatedAsync(request, RecordStdout, Record, ct)
                : await commands.RunAsync(request, Record, ct);
        }
        catch (CommandStartException ex)
        {
            throw new SyncFailedException(name, $"{name} could not be started: {ex.Message}");
        }
        var output = string.Join("\n", lines);
        captureDiagnostics?.Invoke(output);
        if (result.ExitCode is null)
            throw new SyncFailedException(name, $"{name} timed out.\n{output}".TrimEnd());
        if (result.ExitCode != 0)
            throw new SyncFailedException(name, $"{name} failed (exit code {result.ExitCode}).\n{output}".TrimEnd());
        return file == "gh" ? string.Join("\n", stdout) : output;
    }
}
