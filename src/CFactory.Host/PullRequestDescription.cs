using System.Text;
using CFactory.Contracts;

namespace CFactory.Host;

/// <summary>Builds the Markdown description of a pull request from a run. Pure; limited to 4000 characters.</summary>
public static class PullRequestDescription
{
    public const int MaxLength = 4000;
    private const int Margin = 50;

    public static string Build(RunDetailDto detail, string runPageUrl)
    {
        var limit = MaxLength - Margin;
        var rows = detail.Evidence?.Criteria.Count ?? 0;

        foreach (var cut in new int?[] { null, 160, 80, 40, 20 })
        {
            var text = Render(detail, cut, rows, null);
            if (text.Length <= limit) return text;
        }

        for (var keep = rows - 1; keep >= 0; keep--)
        {
            var text = Render(detail, 20, keep, Omitted(detail.Run.Id, rows - keep, runPageUrl));
            if (text.Length <= limit) return text;
        }

        var last = Render(detail, 20, 0, Omitted(detail.Run.Id, rows, runPageUrl));
        return last.Length <= MaxLength ? last : last[..(MaxLength - 1)] + "…";
    }

    private static string Omitted(long runId, int count, string url) =>
        $"{count} more {(count == 1 ? "criterion" : "criteria")} not shown, see run #{runId} on the run page: {url}";

    private static string Render(RunDetailDto detail, int? cut, int rows, string? omitted)
    {
        var run = detail.Run;
        var sb = new StringBuilder();
        var pbi = run.Source.StartsWith("pbi:", StringComparison.Ordinal) ? run.Source[4..] : null;
        sb.Append(pbi is null
            ? $"cFactory run #{run.Id}: {Line(run.Title)}"
            : $"cFactory run #{run.Id} for PBI {pbi}: {Line(run.Title)}").Append("\n\n");

        var suspected = detail.FinalVerificationRetries.SelectMany(r => r.SuspectedFlakyTests)
            .Distinct(StringComparer.Ordinal).ToList();
        if (suspected.Count > 0)
        {
            // Inline code keeps untrusted test labels out of the surrounding Markdown.
            var sample = string.Join(", ", suspected.Take(3).Select(t => "`" + Short(t, 140).Replace('`', '\'') + "`"));
            var more = suspected.Count > 3 ? $" (+{suspected.Count - 3} more)" : "";
            sb.Append($"> **Warning: suspected flaky tests** — not reported again on the same candidate: {sample}{more}.\n\n");
        }

        sb.Append("## Evidence\n\n");
        if (detail.Evidence is null || detail.Evidence.Criteria.Count == 0)
        {
            sb.Append("No specification, so no evidence table.\n\n");
        }
        else
        {
            sb.Append("| Id | Criterion | Check | Status | Reason | Evidence |\n|---|---|---|---|---|---|\n");
            foreach (var c in detail.Evidence.Criteria.Take(rows))
            {
                var ev = string.Join("<br>", c.Evidence.Select(e =>
                    Cell((e.Line is { } l ? $"{e.File}:{l}" : e.File) + (string.IsNullOrWhiteSpace(e.Note) ? "" : " - " + Short(e.Note, cut)))));
                sb.Append($"| {Cell(c.Id)} | {Cell(c.Text)} | {Cell(c.Check)} | {Cell(c.Status)} | {Cell(Short(c.Reason, cut))} | {ev} |\n");
            }
            sb.Append('\n');
        }

        AppendReviewers(sb, detail.Evidence);

        sb.Append("## Verify results\n\n");
        var verify = detail.Evidence?.Verify ?? [];
        if (verify.Count == 0) sb.Append("No verify results.\n");
        foreach (var v in verify)
            sb.Append($"- {Line(v.Name)}: {(v.Passed ? "passed" : "failed")} ({(v.DurationMs / 1000.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)} s)\n");
        sb.Append('\n');

        sb.Append("## Tasks\n\n");
        var tasks = detail.Tasks ?? [];
        if (tasks.Count == 0) sb.Append("No tasks.\n");
        foreach (var t in tasks)
        {
            var sha = string.IsNullOrEmpty(t.CommitSha) ? "no commit" : t.CommitSha[..Math.Min(7, t.CommitSha.Length)];
            sb.Append($"{t.Number}. {Line(t.Title)} ({t.State.ToLowerInvariant()}, {sha})\n");
        }

        if (omitted is not null) sb.Append('\n').Append(omitted);
        return sb.ToString().TrimEnd('\n');
    }

    /// <summary>The Reviewers table: the final round of every reviewer, and a line when the run was accepted with open items.</summary>
    private static void AppendReviewers(StringBuilder sb, EvidenceDto? evidence)
    {
        if (evidence is null || evidence.Reviewers.Count == 0) return;

        sb.Append("## Reviewers\n\n");
        sb.Append("| Reviewer | Model | Rounds | Result | Blocking | Advisory |\n|---|---|---|---|---|---|\n");
        var seen = new List<string>();
        foreach (var r in evidence.Reviewers)
            if (!seen.Contains(r.Name, StringComparer.OrdinalIgnoreCase)) seen.Add(r.Name);
        foreach (var name in seen)
        {
            var rounds = evidence.Reviewers.Where(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
            var last = rounds.OrderBy(r => r.Round).Last();
            var blocking = last.Findings.Count(f => f.Severity == "must") + last.UnmetCriteria.Count + (last.Status == "error" ? 1 : 0);
            var advisory = last.Findings.Count(f => f.Severity != "must");
            sb.Append($"| {Cell(name)} | {Cell(last.Model ?? "-")} | {rounds.Count} | {Cell(last.Status)} | {blocking} | {advisory} |\n");
        }
        sb.Append('\n');

        if (evidence.Decisions.LastOrDefault(d => d.Action == "accept") is { } accepted)
        {
            sb.Append($"Accepted with {accepted.Dismissed.Count} open findings");
            if (!string.IsNullOrWhiteSpace(accepted.Note)) sb.Append(": ").Append(Short(accepted.Note, 200));
            sb.Append("\n\n");
        }
    }

    private static string Short(string s, int? max)
    {
        s = Line(s);
        return max is { } m && s.Length > m ? s[..(m - 1)] + "…" : s;
    }

    private static string Line(string s) =>
        string.Join(' ', s.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();

    private static string Cell(string s) => Line(s).Replace("|", "\\|");
}
