using System.Text.Json;
using CFactory.Core;
using CFactory.Core.Tests;
using CFactory.Workspaces;
using CFactory.Workspaces.Tests;
using Microsoft.Data.Sqlite;

namespace CFactory.Host.Tests;

public sealed partial class AutomaticFinalReviewRepairTests
{
    // Capture physical rows, including reference ordering, not just the current dashboard projection.
    private static async Task<Dictionary<string, string>> RetryHistory(Harness h, long run)
    {
        var rows = new Dictionary<string, string>();
        await using var db = new SqliteConnection($"Data Source={h.DatabasePath}");
        await db.OpenAsync();
        foreach (var table in new[] { "reviews", "attempt_feedback", "panel_repair_assignments", "review_decisions", "interventions" })
        {
            await using var cmd = db.CreateCommand();
            cmd.CommandText = $"SELECT rowid, * FROM {table} WHERE run_id=$run";
            cmd.Parameters.AddWithValue("$run", run);
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var values = new object[reader.FieldCount];
                reader.GetValues(values);
                rows.Add($"{table}:{reader.GetInt64(0)}", JsonSerializer.Serialize(values));
            }
        }
        return rows;
    }

    private static async Task SeedRetryCase(Harness h, long run, int task, AttemptFeedback rejection, string scenario)
    {
        await using var db = new SqliteConnection($"Data Source={h.DatabasePath}");
        await db.OpenAsync();
        await using var cmd = db.CreateCommand();
        cmd.Parameters.AddWithValue("$run", run);
        cmd.Parameters.AddWithValue("$task", task);
        if (scenario is "assignment" or "finding" or "criterion")
        {
            cmd.CommandText = (scenario switch
            {
                "assignment" => "DELETE FROM panel_repair_assignments",
                "finding" => "UPDATE panel_repair_assignments SET findings='[\"99999:0\"]'",
                _ => "UPDATE panel_repair_assignments SET criterion_context='[\"99999:criterion:AC2\"]'"
            }) + " WHERE run_id=$run AND task_number=$task";
        }
        else
        {
            if (scenario is "citation" or "ambiguous")
            {
                var source = (await h.Store.ListReviewsAsync(run)).Single(r => r.ExecutionId == rejection.ReviewExecutionId);
                await h.Store.AddReviewAsync(run, source with { ExecutionId = 98765, Findings = [source.Findings[0] with { Problem = "decoy" }] });
            }
            var saved = scenario switch
            {
                "explicit" => rejection with { Details = rejection.Details.Replace($"R{rejection.ReviewExecutionId}-", "R99999-") },
                "missing" => rejection with { ReviewExecutionId = 99999 },
                "citation" => rejection with { ReviewExecutionId = null },
                "unique" or "ambiguous" => rejection with { ReviewExecutionId = null, Details = "Old summary; no citation" },
                _ => throw new ArgumentOutOfRangeException(nameof(scenario))
            };
            cmd.CommandText = "UPDATE attempt_feedback SET json=$json WHERE run_id=$run AND task=$task AND attempt=$attempt";
            cmd.Parameters.AddWithValue("$json", saved.ToJson());
            cmd.Parameters.AddWithValue("$attempt", rejection.Attempt);
        }
        if (await cmd.ExecuteNonQueryAsync() != 1) throw new InvalidOperationException("Expected exactly one synthetic retry row.");
    }

    private static void ScriptRejections(Harness h, int rejections, bool writeCandidate = false)
    {
        var original = h.Runner.Handler!;
        var reviewCount = 0;
        var edits = 0;
        h.Runner.Handler = (call, index, ct) =>
        {
            if (call.Request.Role == "implement")
            {
                if (writeCandidate) File.WriteAllText(Path.Combine(call.Request.WorkingDirectory, "a.cs"), $"change {++edits}\n");
                return Task.FromResult(new AgentResult(true, null, 2, 1, PanelReply.Success(call.Request) ?? "I fixed everything"));
            }
            if (call.Request.Role == "review" && !IsPanel(call.Request))
            {
                var attempt = ++reviewCount - 1; // first review belongs to the original implementation
                if (attempt > 0 && attempt <= rejections)
                {
                    var verdict = JsonSerializer.Serialize(new { summary = "retry", findings = new[]
                    {
                        new { severity = "must", file = "a.cs", line = 1, problem = $"problem-{attempt}", fix = new string('x', 1600) + $"proof-{attempt}" },
                        new { severity = "should", file = "b.cs", line = 2, problem = "advice", fix = "optional" },
                        new { severity = "must", file = "c.cs", line = 3, problem = $"other-{attempt}", fix = "another fix" }
                    }});
                    return Task.FromResult(new AgentResult(true, null, 2, 1, verdict));
                }
            }
            return original(call, index, ct);
        };
        h.Boundary!.Release.TrySetResult();
    }

    [Theory]
    [InlineData(true, false, "explicit")]
    [InlineData(false, false, "citation")]
    [InlineData(true, true, "unique")]
    [InlineData(false, true, "explicit")]
    public async Task Panel_retry_reopens_both_sources_before_each_dispatch(bool automatic, bool criterionOnly, string scenario)
    {
        await using var h = new Harness(enabled: automatic, maxAttempts: 3, holdAllocation: true);
        h.PanelResponse = (name, _) => name switch
        {
            "acceptance" => Acceptance(false),
            "code-quality" when !criterionOnly => """
                {"summary":"two owners","findings":[
                  {"severity":"must","file":"a.cs","line":1,"problem":"A","fix":"Fix A\nDecision rule: A\nProof: complete trace A"},
                  {"severity":"must","file":"b.cs","line":2,"problem":"B","fix":"Fix B\nProof: complete trace B"},
                  {"severity":"should","file":"c.cs","line":3,"problem":"advice","fix":"optional"}]}
                """,
            _ => Pass
        };
        ScriptRejections(h, 2);
        var snapshots = new List<Dictionary<string, string>>();
        h.Boundary!.AfterRejection = async (id, task, feedback) =>
        {
            if (feedback.Attempt == 1) await SeedRetryCase(h, id, task, feedback, scenario);
            snapshots.Add(await RetryHistory(h, id));
            await h.ReopenAtAllocationAsync(); // switch every scheduler read to a new SQLite store
        };
        var run = await h.BeginAsync();
        if (!automatic)
        {
            await h.Notifier.WaitForRunStateAsync(run.Id, RunState.ReviewFailed);
            var panel = await h.Store.ListReviewsAsync(run.Id);
            var selected = new List<string> { $"{panel.Single(r => r.Reviewer == "acceptance").Id}:criterion:AC2" };
            if (!criterionOnly) selected.Add($"{panel.Single(r => r.Reviewer == "code-quality").Id}:1");
            await h.Scheduler.FixAsync(run.Id, selected, false, "repair only this selection");
        }
        await h.WaitForStateOccurrenceAsync(run.Id, RunState.ReviewFailed, automatic ? 1 : 2);
        Assert.Equal(2, snapshots.Count);
        var after = await RetryHistory(h, run.Id);
        foreach (var snapshot in snapshots)
            foreach (var row in snapshot) Assert.Equal(row.Value, after[row.Key]);
        var repairs = (await h.Store.ListTasksAsync(run.Id)).Where(t => t.FixRound == 1).OrderBy(t => t.Number).ToArray();
        Assert.Equal(automatic && !criterionOnly ? 2 : 1, repairs.Length);
        var repair = repairs[0];
        var reviews = await h.Store.ListReviewsAsync(run.Id);
        var acceptance = reviews.Single(r => r.Round == 1 && r.Reviewer == "acceptance");
        var quality = reviews.Single(r => r.Round == 1 && r.Reviewer == "code-quality");
        var calls = h.Runner.Requests.Where(r => r.Role == "implement").ToArray();
        Assert.Equal(3 + repairs.Length, calls.Length);
        Assert.DoesNotContain(PanelReply.Marker, calls[0].Prompt);
        if (criterionOnly) Assert.Empty(PanelReply.Ids(calls[1]));
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "handoff-correction");
        foreach (var attempt in new[] { 1, 2 })
        {
            var prompt = calls[attempt + 1].Prompt;
            AssertRequestEvidence(prompt, criterionOnly ? [] : [(quality, automatic ? 0 : 1)], [acceptance]);
            var source = reviews.Single(r => r.Task == repair.Number && r.Attempt == attempt && r.ExecutionId != 98765);
            var expected = source.Findings.Where(f => f.Severity == RuleSeverity.Must)
                .Select((finding, i) => new { id = $"R{source.ExecutionId}-B{i + 1}", finding });
            var sections = prompt.Split("<task_review_checklist>");
            Assert.Equal(2, sections.Length);
            var checklist = sections[1].Split("</task_review_checklist>")[0].Trim();
            Assert.Equal(JsonSerializer.Serialize(expected, new JsonSerializerOptions(JsonSerializerDefaults.Web)), checklist);
            Assert.Contains($"proof-{attempt}", checklist);
            var expectedIds = (criterionOnly ? Array.Empty<string>() : [$"{quality.Id}:{(automatic ? 0 : 1)}"]).Concat(expected.Select(e => e.id));
            Assert.Equal(expectedIds, PanelReply.Ids(calls[attempt + 1]));
            Assert.DoesNotContain("Address it in this attempt.", prompt);
        }
        Assert.Contains(reviews, r => r.Task == repair.Number && r.Approved);
        Assert.Contains(reviews, r => r.Round == 2 && !r.Approved);
        Assert.True(h.Commands.Requests.Count >= 4);
    }

    private static async Task<string> Candidate(TempRepo repo, Run run)
    {
        var path = run.WorktreePath!;
        var provider = new GitWorkspaceProvider();
        var workspace = await provider.OpenAsync(repo.Path, "main", path, run.Branch!, CancellationToken.None);
        var tree = await provider.SnapshotAsync(workspace, CancellationToken.None);
        if (string.IsNullOrEmpty(tree) || tree == TempRepo.Run(path, "rev-parse", "HEAD^{tree}"))
            throw new InvalidOperationException("Expected a real dirty candidate tree.");
        return JsonSerializer.Serialize(new
        {
            path, run.Branch, head = TempRepo.Run(path, "rev-parse", "HEAD"), tree,
            status = TempRepo.Run(path, "status", "--porcelain"), content = File.ReadAllText(Path.Combine(path, "a.cs"))
        });
    }

    [Theory]
    [InlineData("assignment", "assignment")]
    [InlineData("finding", "99999:0")]
    [InlineData("criterion", "99999:criterion:AC2")]
    [InlineData("missing", "execution 99999")]
    [InlineData("ambiguous", "attempt 1")]
    public async Task Panel_retry_unavailable_stops_without_dispatch_or_candidate_loss(string scenario, string diagnostic)
    {
        using var repo = new TempRepo("a.cs");
        repo.Git("remote", "add", "origin", repo.Path);
        await using var h = new Harness(maxAttempts: 3, holdAllocation: true, gitRepo: repo.Path);
        ScriptRejections(h, 1, writeCandidate: true);
        Dictionary<string, string>? before = null;
        string? candidate = null;
        var calls = 0;
        var checks = 0;
        h.Boundary!.AfterRejection = async (id, task, feedback) =>
        {
            await SeedRetryCase(h, id, task, feedback, scenario);
            before = await RetryHistory(h, id);
            candidate = await Candidate(repo, (await h.Store.GetRunAsync(id))!);
            calls = h.Runner.Requests.Count;
            checks = h.Commands.Requests.Count;
            await h.ReopenAtAllocationAsync();
        };
        var run = await h.ExecuteAsync(RunState.Failed);
        Assert.NotNull(before);
        Assert.Contains("change 2", candidate);
        Assert.Equal(candidate, await Candidate(repo, run));
        Assert.Equal(calls, h.Runner.Requests.Count);
        Assert.Equal(checks, h.Commands.Requests.Count);
        var after = await RetryHistory(h, run.Id);
        foreach (var row in before) Assert.Equal(row.Value, after[row.Key]);
        var task = Assert.Single(await h.Store.ListTasksAsync(run.Id), t => t.FixRound == 1);
        Assert.Null(task.CommitSha);
        var saved = await h.Store.ListFeedbackAsync(run.Id, "implement", task.Number);
        var failure = Assert.Single(saved, f => f.Feedback.Reason == "source-review-unavailable").Feedback;
        Assert.Contains(diagnostic, failure.Details, StringComparison.OrdinalIgnoreCase);
    }
}
