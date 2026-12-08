using CFactory.Contracts;

namespace CFactory.Dashboard;

/// <summary>A presentation-only view of current work. No activity is inferred from historical output.</summary>
public sealed record RunProgress(string State, IReadOnlyList<RunProgressActivity> Activities)
{
    public static RunProgress From(RunDto run, RunDetailDto? detail, DateTimeOffset now, VerificationProgress? verification = null)
    {
        var state = run.State == "Running" ? "Current activity unavailable" : RunFormat.StateLabel(run);
        if (detail is null || detail.Run.Id != run.Id || detail.Run.State != run.State
            || detail.Run.ExecutionCount != run.ExecutionCount
            || detail.Run.FinishedExecutionCount != run.FinishedExecutionCount)
            return new(state, []);
        if (verification is null)
        {
            verification = new VerificationProgress();
            foreach (var line in detail.Output) verification.Observe(line);
        }
        var checks = verification.Project(run, detail, now);
        var badges = BuildBadges(run, detail, checks);
        if (run.State != "Running") return new(state, []) { Badges = badges, Verifications = checks };

        var tasks = detail.Tasks ?? [];
        // Match TaskPlan.Current without coupling the dashboard to the pipeline implementation.
        var latest = tasks.Count == 0 ? 0 : tasks.Max(t => t.Plan);
        var plan = tasks.Where(t => t.State == "Done"
            || (t.Plan == latest && t.State is "Pending" or "Running" or "Blocked"))
            .OrderBy(t => t.Number).ToList();
        var active = detail.Executions.Where(e => e.RunId == run.Id && e.State == "Running" && e.FinishedAt is null)
            .OrderBy(e => e.StartedAt).ThenBy(e => e.Id).ToList();
        var activities = active
            // A review check is a separate execution inside the still-open implement execution.
            .Where(e => e.Stage != "implement" || checks.Any(v => v.ExecutionId == e.Id && v.Status == "running")
                || !active.Any(r => r.Stage == "review"
                && r.Task == e.Task && r.Attempt == e.Attempt && r.StartedAt >= e.StartedAt))
            .Select(e =>
            {
                var index = e.Task is { } number ? plan.FindIndex(t => t.Number == number) : -1;
                var task = e.Task is { } n ? tasks.FirstOrDefault(t => t.Number == n) : null;
                var check = checks.LastOrDefault(v => v.ExecutionId == e.Id && v.Status == "running");
                return new RunProgressActivity(e.Id, check is null ? Activity(e) : $"cFactory — Verifying: {check.Name}", task?.Title,
                    index >= 0 ? index + 1 : null, index >= 0 ? plan.Count : null,
                    e.Attempt, e.StartedAt == default || e.StartedAt > now ? null : RunFormat.Duration(e, now));
            }).ToList();
        return new(activities.Count == 0 ? "Current activity unavailable" : "Running", activities) { Badges = badges, Verifications = checks };
    }

    public IReadOnlyList<RunProgressBadge> Badges { get; init; } = [];
    public IReadOnlyList<RunVerification> Verifications { get; init; } = [];

    private static IReadOnlyList<RunProgressBadge> BuildBadges(RunDto run, RunDetailDto detail, IReadOnlyList<RunVerification> checks)
    {
        if (run.State is "Queued" or "Blocked" or "NeedsClarification") return [];
        var executions = detail.Executions.Where(e => e.RunId == run.Id).OrderBy(e => e.Id).ToList();
        var panel = executions.Select(e => (Execution: e, Reviewer: ParseReviewer(e.Stage)))
            .Where(x => x.Reviewer is not null).ToList();
        var results = detail.Evidence?.Reviewers ?? [];
        var routing = detail.Evidence?.RoutingRounds ?? [];
        var lastRelevant = executions.LastOrDefault(e => e.Stage is "implement" or "review" or "commit" or "replan" or "replan-blocked-pair" or "final-review" or "review-routing"
            || ParseReviewer(e.Stage) is not null);
        var panelFocus = lastRelevant is null ? routing.Count > 0
            : lastRelevant.Stage == "review-routing" || ParseReviewer(lastRelevant.Stage) is not null;
        if (panelFocus)
        {
            var round = panel.Select(x => x.Reviewer!.Value.Round).Concat(results.Select(r => r.Round))
                .Concat(routing.Select(r => r.Round)).Append(detail.Evidence?.LatestEmptyLegacyReviewRound ?? 0).Max();
            var current = panel.Where(x => x.Reviewer!.Value.Round == round).ToList();
            var names = current.Select(x => x.Reviewer!.Value.Name)
                .Concat(results.Where(r => r.Round == round).Select(r => r.Name))
                .Distinct(StringComparer.OrdinalIgnoreCase);
            return names.Select(name =>
            {
                var execution = current.Where(x => string.Equals(x.Reviewer!.Value.Name, name, StringComparison.OrdinalIgnoreCase))
                    .Select(x => x.Execution).OrderBy(e => e.Id).LastOrDefault();
                var result = results.LastOrDefault(r => r.Round == round && string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase)
                    && (execution is null || r.ExecutionId == execution.Id));
                var status = result?.Status is "pass" or "fail" or "error" or "passed-by-decision"
                    ? result.Status : execution is null ? "unjudged" : ExecutionStatus(execution, run, true);
                return new RunProgressBadge(name, status);
            }).Concat(routing.Where(r => r.Round == round).SelectMany(r => r.Selections)
                .Where(s => !s.Selected).Select(s => new RunProgressBadge(s.Name, "skipped")))
                .DistinctBy(b => b.Label, StringComparer.OrdinalIgnoreCase).ToList();
        }
        if (lastRelevant?.Stage == "final-review") return [ReviewBadge(lastRelevant, run, detail, "Review")];
        if (lastRelevant is null || lastRelevant.Stage is "replan" or "replan-blocked-pair") return [];
        if (run.TaskCount != detail.Run.TaskCount || run.TasksDone != detail.Run.TasksDone) return [];

        var tasks = detail.Tasks ?? [];
        var plan = tasks.Count == 0 ? 0 : tasks.Max(t => t.Plan);
        var focus = lastRelevant.Task;
        if (tasks.Count > 0 && (focus is null || !tasks.Any(t => t.Number == focus &&
            (t.Plan == plan || t.State == "Done") && t.State is "Running" or "Failed" or "Stopped" or "Done"))) return [];
        if (run.State == "Running")
        {
            var active = executions.Where(e => e.State == "Running" && e.FinishedAt is null).ToList();
            if (active.Any(e => e.Task != focus || e.Stage is not ("implement" or "review" or "commit"))) return [];
        }
        var implementation = executions.LastOrDefault(e => e.Stage == "implement" && e.Task == focus);
        var review = executions.LastOrDefault(e => e.Stage == "review" && e.Task == focus &&
            (implementation is null || (e.Attempt == implementation.Attempt && e.Id > implementation.Id)));
        var badges = new List<RunProgressBadge>();
        if (implementation is not null)
        {
            badges.Add(new("Implementation", ExecutionStatus(implementation, run, false)));
            var selected = checks.Where(v => v.ExecutionId == implementation.Id).ToList();
            badges.AddRange(selected.Select(v => new RunProgressBadge(selected.Count == 1 ? "Verification" : v.Name, v.Status)));
        }
        if (review is not null) badges.Add(ReviewBadge(review, run, detail, "Review"));
        return badges;
    }

    private static RunProgressBadge ReviewBadge(ExecutionDto execution, RunDto run, RunDetailDto detail, string label)
    {
        var review = detail.Reviews?.LastOrDefault(r => r.ExecutionId == execution.Id
            && r.Task == execution.Task && r.Attempt == execution.Attempt);
        var status = review?.Outcome switch
        {
            "approved" => "pass",
            "rejected" => "fail",
            _ => ExecutionStatus(execution, run, true)
        };
        return new(label, status);
    }

    private static string ExecutionStatus(ExecutionDto execution, RunDto run, bool review) => execution.State switch
    {
        "Running" when execution.FinishedAt is null => run.State == "Running" ? "running" : "inactive",
        "Succeeded" => review ? "unjudged" : "completed",
        "Failed" => "error",
        "Stopped" => "stopped",
        _ => "unjudged",
    };

    private static (string Name, int Round)? ParseReviewer(string stage)
    {
        if (!stage.StartsWith("review:", StringComparison.Ordinal)) return null;
        var separator = stage.LastIndexOf('#');
        if (separator <= "review:".Length || !int.TryParse(stage[(separator + 1)..], out var round) || round < 1)
            return null;
        return (stage["review:".Length..separator], round);
    }

    private static string Activity(ExecutionDto execution) => execution.Stage switch
    {
        // This lifetime includes the agent and its checks; it is not all coding time.
        "implement" => "Implementation / checks",
        "review" => execution.Task is null ? "Review" : "Task review",
        "investigate" => "Investigation",
        "final-review" => "Final review",
        _ when execution.Stage.StartsWith("review:", StringComparison.Ordinal) => "Final review",
        _ => string.IsNullOrWhiteSpace(execution.Stage) ? "Current activity unavailable" : execution.Stage,
    };
}

public sealed record RunProgressBadge(string Label, string Status)
{
    public string Symbol => Status switch
    {
        "pass" => "✓",
        "fail" or "error" => "✕",
        "running" => "●",
        "completed" => "✓",
        "passed-by-decision" => "◇",
        "stopped" => "■",
        _ => "○",
    };

    public string StatusLabel => Status switch
    {
        "pass" => "Passed",
        "fail" => "Findings / fail",
        "error" => "Error",
        "passed-by-decision" => "Passed by decision",
        "running" => "Running",
        "completed" => "Completed",
        "inactive" => "Inactive",
        "stopped" => "Stopped",
        "skipped" => "Not run (skipped)",
        _ => "Not judged",
    };
}

public sealed record RunProgressActivity(long ExecutionId, string Activity, string? TaskTitle,
    int? TaskPosition, int? TaskTotal, int Attempt, string? ExecutionElapsed);
