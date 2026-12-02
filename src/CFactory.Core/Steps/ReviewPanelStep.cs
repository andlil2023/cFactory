using System.Globalization;

namespace CFactory.Core;

/// <summary>One reviewer of a panel round: its configuration, its model and the step that runs it.</summary>
internal sealed record PanelEntry(ReviewerConfig Reviewer, string Model, ReviewerStep Step);

/// <summary>The round the panel runs: its number, the reviewers of the repo in config order, and the entries still to run.</summary>
internal sealed record PanelPlan(int Round, IReadOnlyList<string> Configured, IReadOnlyList<PanelEntry> Entries,
    ReviewerRoutingRound? Routing, bool RecordRouting);

/// <summary>
/// After the last task: the review panel. Each selected reviewer reads the whole branch against the whole PBI as its own
/// read-only execution with its own model; StepRunner runs them in parallel and decides the outcome from their stored
/// reviews. The frame (PBI, criteria, rules, tasks, diff) is built once per round and shared by all reviewers.
/// </summary>
public sealed class ReviewPanelStep(IRunStore store, IWorkspaceProvider workspaces, FactoryConfig config, RepoConfig repo,
    string reviewersPath) : IStep
{
    public const string StepName = "review-panel";

    public string Name => StepName;

    /// <summary>The round the panel runs next: one more than the number of times the run was sent back.</summary>
    internal static int CurrentRound(IReadOnlyList<ReviewDecision> decisions) =>
        1 + decisions.Count(d => d.Action == ReviewAction.SendBack);

    /// <summary>The reviewers to run in <paramref name="round"/>, in config order.</summary>
    internal static IReadOnlyList<string> Selected(int round, IReadOnlyList<ReviewerConfig> configured, ReviewDecision? previous,
        IReadOnlyList<Review> reviews, bool hasCriteria)
    {
        IEnumerable<string> names = configured.Select(c => c.Name);
        if (round > 1)
        {
            var owners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var fixRan = false;
            foreach (var reference in previous?.Selected ?? [])
            {
                var bits = reference.Split(':', 3);
                if (long.TryParse(bits[0], NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                    && reviews.FirstOrDefault(r => r.Id == id)?.Reviewer is { } owner)
                    owners.Add(owner);
                // A fix task runs unless only errored reviewers were sent back.
                if (!(bits.Length == 2 && bits[1] == "error")) fixRan = true;
            }
            if (fixRan) owners.Add(Reviewers.Acceptance);
            names = names.Where(owners.Contains);
        }

        if (!hasCriteria) names = names.Where(n => !string.Equals(n, Reviewers.Acceptance, StringComparison.OrdinalIgnoreCase));
        // A reviewer with a stored review for the round already ran: a resume after a usage limit continues the round.
        return [.. names.Where(n => !reviews.Any(r => r.Round == round
            && string.Equals(r.Reviewer, n, StringComparison.OrdinalIgnoreCase)))];
    }

    internal async Task<PanelPlan> PrepareAsync(RunContext context, CancellationToken ct)
    {
        var run = context.Run;
        var configured = config.ReviewersFor(repo);
        var decisions = await store.ListReviewDecisionsAsync(run.Id);
        var round = CurrentRound(decisions);
        var previous = decisions.LastOrDefault(d => d.Action == ReviewAction.SendBack);
        var reviews = await store.ListReviewsAsync(run.Id);
        var hasCriteria = context.Specification is { Criteria.Count: > 0 };
        var all = configured.Select(c => c.Name).ToList();
        // A committed decision belongs to the round, even if the host resumes under different routing settings.
        // The current setting applies only when there is no decision for this round.
        var history = await ReviewerRoutingRound.ListCommittedAsync(store, run.Id);
        var routing = history.SingleOrDefault(r => r.Round == round);
        var recordRouting = false;
        IReadOnlyList<string> names;
        if (routing is not null || config.ReviewRoutingFor(repo) == "changed-files")
        {
            var routingWorkspace = context.Workspace ?? throw new InvalidOperationException("The run has no workspace to review.");
            // Even a plan that skips everyone must not finish successfully in an unsafe worktree.
            await workspaces.VerifyAsync(routingWorkspace, ct);
            if (routing is null)
            {
                // A reviewer may have been absent from the immediately preceding round.
                var previouslySelected = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var earlier in history.Where(r => r.Round < round).OrderBy(r => r.Round))
                    foreach (var decision in earlier.Decisions.Where(d => d.Selected))
                        previouslySelected.TryAdd(decision.Name, earlier.Round);

                var paths = await ReadRoutingPathsAsync(routingWorkspace, ct);
                routing = new ReviewerRoutingRound(round,
                    ReviewerRouting.Select(configured, paths, context.Specification, hasCriteria, previouslySelected));
                recordRouting = true;
            }
            names = routing.Decisions.Where(d => d.Selected && !reviews.Any(r => r.Round == round
                    && string.Equals(r.Reviewer, d.Name, StringComparison.OrdinalIgnoreCase)))
                .Select(d => d.Name).ToList();
        }
        else
        {
            names = Selected(round, configured, previous, reviews, hasCriteria);
        }
        if (names.Count == 0) return new PanelPlan(round, all, [], routing, recordRouting);

        var workspace = context.Workspace ?? throw new InvalidOperationException("The run has no workspace to review.");
        var repoName = run.Repo ?? throw new InvalidOperationException("The run has no repository to review.");
        var tasks = await store.ListTasksAsync(run.Id);
        var replans = await store.ListReplansAsync(run.Id);

        var changed = (await workspaces.ChangedFilesAsync(workspace, ct))
            .Concat(tasks.SelectMany(t => t.ChangedFiles ?? []))
            .Distinct(StringComparer.Ordinal).ToList();
        var diff = await workspaces.DiffFromBaseAsync(workspace, ct);
        var rules = context.Rules.ForReview(repoName, changed);
        var replanMet = replans.SelectMany(r => r.Met).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var verify = (IReadOnlyList<VerifyCommand>)[.. repo.Verify];
        var frame = FinalReviewPrompt.Build(run, rules, verify, diff, context.Specification, tasks, replanMet);

        var previousRound = reviews.Where(r => r.Round == round - 1 && r.Reviewer is not null).ToList();
        var dismissed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var reference in previous?.Dismissed ?? [])
        {
            var bits = reference.Split(':', 3);
            if (bits.Length == 3 && bits[1] == "criterion") dismissed.Add(bits[2]);
        }

        var entries = new List<PanelEntry>();
        foreach (var name in names)
        {
            var reviewer = routing is null ? configured.First(c => c.Name == name)
                : configured.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException($"Selected reviewer '{name}' is no longer configured for this round.");
            var isAcceptance = string.Equals(name, Reviewers.Acceptance, StringComparison.OrdinalIgnoreCase);
            var focus = ReviewerFocus.Load(reviewer, reviewersPath);
            var prompt = ReviewerPrompt.Build(focus, frame, round > 1 ? previous : null, previousRound, isAcceptance);
            var model = config.ModelFor(reviewer);
            var step = new ReviewerStep(store, reviewer, model, round, prompt, rules,
                isAcceptance ? dismissed : new HashSet<string>(), isAcceptance ? replanMet : null);
            entries.Add(new PanelEntry(reviewer, model, step));
        }
        return new PanelPlan(round, all, entries, routing, recordRouting);
    }

    private async Task<IReadOnlyList<string>?> ReadRoutingPathsAsync(Workspace workspace, CancellationToken ct)
    {
        try
        {
            var paths = await workspaces.ChangedFilesFromBaseAsync(workspace, ct);
            ct.ThrowIfCancellationRequested();
            return paths;
        }
        // Only this optional query fails open. WorkspaceException from it signals an unsafe workspace,
        // not an ordinary name-read failure. Required status and diff operations are outside this catch.
        catch (Exception ex) when (ex is not (WorkspaceException or OperationCanceledException))
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }
}
