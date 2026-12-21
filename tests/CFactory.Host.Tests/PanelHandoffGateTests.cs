using System.Text.Json;
using CFactory.Core;
using CFactory.Core.Tests;
using CFactory.Workspaces.Tests;
using Microsoft.Data.Sqlite;

namespace CFactory.Host.Tests;

public sealed partial class AutomaticFinalReviewRepairTests
{
    private static AgentResult Reply(string json) => new(true, null, 2, 1, json);
    private static string Dispositions(params object[] entries) => JsonSerializer.Serialize(new { dispositions = entries });
    private static object Address(string id) => new { id, status = "addressed", change = "Check input", reference = "a.cs:7" };
    private static object Block(string id) => new { id, status = "blocked", impediment = "Which input is canonical? Cannot pick a parser without that decision." };

    private static void ScriptPanel(Harness h, Func<AgentRequest, int, Task<AgentResult>> response, bool git = false)
    {
        var normal = h.Runner.Handler!;
        var edits = 0;
        h.Runner.Handler = async (call, index, ct) =>
        {
            var request = call.Request;
            if (request.Role != "implement") return await normal(call, index, ct);
            if (request.Tools != ToolProfile.WorktreeRead)
            {
                edits++;
                if (git) await File.WriteAllTextAsync(Path.Combine(request.WorkingDirectory, "a.cs"), $"change {edits}\n", ct);
            }
            if (edits == 1) return await normal(call, index, ct); // original work before send-back
            return await response(request, edits - 1);
        };
    }

    [Theory]
    [InlineData(true, "preface")]
    [InlineData(false, "overlong")]
    [InlineData(true, "valid")]
    [InlineData(false, "valid")]
    public async Task Panel_correction_must_be_reviewable_not_just_a_successful_call(bool automatic, string answer)
    {
        await using var h = new Harness(enabled: automatic, maxAttempts: 4);
        h.Config.Models[FactoryConfig.ImplementEscalationKey] = "strong";
        ScriptPanel(h, (request, _) =>
        {
            var json = PanelReply.Success(request)!;
            if (request.Tools != ToolProfile.WorktreeRead) return Task.FromResult(Reply("My changes:\n" + json));
            return Task.FromResult(Reply(answer switch
            {
                "preface" => "Private explanation before JSON:\n" + json,
                "overlong" => json.Replace("Added guard", new string('x', 1501)),
                _ => json
            }));
        });
        var expected = answer == "valid" ? RunState.Succeeded : RunState.Failed;
        var run = await h.ExecuteAsync(automatic ? expected : RunState.ReviewFailed);
        if (!automatic)
        {
            var source = Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.Reviewer == "code-quality");
            await h.Scheduler.FixAsync(run.Id, [$"{source.Id}:0"], false, "Repair this finding");
            await h.Notifier.WaitForRunStateAsync(run.Id, expected);
        }

        var task = Assert.Single(await h.Store.ListTasksAsync(run.Id), t => t.FixRound == 1);
        var calls = h.Runner.Calls.Select(c => c.Request).Where(r => r.Role == "implement").Skip(1).ToArray();
        Assert.Equal(2, calls.Length);
        Assert.Equal(PanelReply.Ids(calls[0]), PanelReply.Ids(calls[1]));
        Assert.All(calls, r =>
        {
            Assert.EndsWith("No preface, summary, code fence or trailing text.", r.Prompt);
            Assert.DoesNotContain("finish with a short summary", r.Prompt);
        });
        Assert.Contains("</prior_response>", calls[1].Prompt);
        Assert.Equal(("strong", ToolProfile.WorktreeRead), (calls[1].Model, calls[1].Tools));
        var executions = (await h.Store.ListExecutionsAsync(run.Id)).Where(e => e.Task == task.Number).ToArray();
        var correction = Assert.Single(executions, e => e.Stage == "handoff-correction");
        Assert.Equal((ExecutionState.Succeeded, 1, "strong"), (correction.State, correction.Attempt, correction.Model));
        var feedback = await h.Store.ListFeedbackAsync(run.Id, "implement", task.Number);
        Assert.Equal("handoff-correction-requested", feedback[0].Feedback.Reason);
        Assert.Contains("preface", feedback[0].Feedback.Details);
        if (answer == "valid")
        {
            Assert.Equal(2, h.Commands.Requests.Count);
            Assert.Contains(executions, e => e.Stage == "review");
            Assert.NotNull(task.CommitSha);
            Assert.Contains(await h.Store.ListReviewsAsync(run.Id), r => r.Round == 2);
        }
        else
        {
            Assert.Single(h.Commands.Requests);
            Assert.Equal(["implement", "handoff-correction"], executions.Select(e => e.Stage));
            Assert.Null(task.CommitSha);
            Assert.Equal("handoff-correction-exhausted", feedback[1].Feedback.Reason);
            Assert.Contains(answer == "preface" ? "preface" : "1500", feedback[1].Feedback.Details);
            Assert.DoesNotContain("Private explanation", feedback[1].Feedback.Details);
        }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("foreign")]
    [InlineData("unknown")]
    [InlineData("malformed")]
    [InlineData("invalid-correction")]
    [InlineData("corrected-blocked")]
    public async Task Panel_gate_corrects_once_before_any_checks(string scenario)
    {
        await using var h = new Harness();
        var corrections = 0;
        string[]? ids = null;
        ScriptPanel(h, async (request, _) =>
        {
            if (request.Tools != ToolProfile.WorktreeRead)
            {
                ids = PanelReply.Ids(request);
                Assert.Equal(2, ids.Length);
                return Reply(scenario switch
                {
                    "duplicate" => Dispositions(Address(ids[0]), Address(ids[0])),
                    "foreign" => Dispositions(Address(ids[0]), Address("90001:4")),
                    "unknown" => Dispositions(Address(ids[0]), new { id = ids[1], status = "waived" }),
                    "malformed" => "{",
                    _ => Dispositions(Address(ids[0]))
                });
            }
            corrections++;
            Assert.Equal(ids, PanelReply.Ids(request));
            Assert.Contains("complete replacement", request.Prompt);
            Assert.Single(h.Commands.Requests); // only the original implementation was checked
            await using var db = new SqliteConnection($"Data Source={h.DatabasePath}");
            await db.OpenAsync();
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT count(*) FROM attempt_feedback WHERE attempt=1 AND json_extract(json,'$.reason')='handoff-correction-requested'";
            Assert.Equal(1L, await cmd.ExecuteScalarAsync());
            if (scenario == "invalid-correction") return Reply(Dispositions(Address(ids![1])));
            if (scenario == "corrected-blocked") return Reply(Dispositions(Address(ids![0]), Block(ids[1])));
            return Reply(Dispositions(Address(ids![0]), Address(ids[1])));
        });
        var rejected = scenario is "invalid-correction" or "corrected-blocked";
        var run = await h.ExecuteAsync(rejected ? RunState.Failed : RunState.Succeeded);
        Assert.Equal(1, corrections);
        var task = Assert.Single(await h.Store.ListTasksAsync(run.Id), t => t.FixRound != null);
        var feedback = await h.Store.ListFeedbackAsync(run.Id, "implement", task.Number);
        Assert.Equal("handoff-correction-requested", feedback[0].Feedback.Reason);
        Assert.Equal(rejected ? 1 : 2, h.Commands.Requests.Count);
        if (rejected)
        {
            Assert.Equal(scenario == "invalid-correction" ? "handoff-correction-exhausted" : "blocked-handoff", feedback[1].Feedback.Reason);
            Assert.DoesNotContain(await h.Store.ListReviewsAsync(run.Id), r => r.Task == task.Number || r.Round == 2);
        }
        else Assert.Contains(await h.Store.ListReviewsAsync(run.Id), r => r.Task == task.Number && r.Approved);
    }

    [Fact]
    public async Task Panel_gate_dispute_allows_checks_but_cannot_overrule_independent_panel()
    {
        await using var h = new Harness(persistent: true);
        ScriptPanel(h, (request, _) => Task.FromResult(Reply(PanelReply.Success(request, dispute: true)!)));
        var run = await h.ExecuteAsync(RunState.ReviewFailed);
        var repair = Assert.Single(await h.Store.ListTasksAsync(run.Id), t => t.FixRound == 1);
        var executions = await h.Store.ListExecutionsAsync(run.Id);
        var edit = Assert.Single(executions, e => e.Task == repair.Number && e.Stage == "implement");
        Assert.Contains(await h.Store.ListOutputAsync(edit.Id), o => o.Text.Contains("verify verify: passed"));
        Assert.DoesNotContain(executions, e => e.Stage == "handoff-correction");
        var reviews = await h.Store.ListReviewsAsync(run.Id);
        var approved = Assert.Single(reviews, r => r.Task == repair.Number && r.Approved);
        Assert.Contains(reviews, r => r.Round == 2 && !r.Approved && r.Id > approved.Id);
        Assert.Empty(Assert.Single(await h.Store.ListReviewDecisionsAsync(run.Id)).Dismissed);
    }

    [Fact]
    public async Task Panel_gate_interrupted_correction_stays_spent_after_reopen_with_dirty_candidate()
    {
        using var repo = new TempRepo("a.cs");
        repo.Git("remote", "add", "origin", repo.Path);
        await using var h = new Harness(gitRepo: repo.Path, maxAttempts: 3);
        var corrections = 0;
        var resumed = false;
        var original = h.Runner.Handler!;
        h.Runner.Handler = async (call, index, ct) =>
        {
            var request = call.Request;
            if (request.Role != "implement") return await original(call, index, ct);
            if (request.Tools == ToolProfile.WorktreeRead) { corrections++; return Limited; }
            var repair = request.Prompt.Contains(PanelReply.Marker);
            if (!resumed) await File.WriteAllTextAsync(Path.Combine(request.WorkingDirectory, "a.cs"), repair ? "dirty" : "initial", ct);
            return Reply(repair ? "malformed" : "original edit");
        };
        var run = await h.ExecuteAsync(RunState.Paused);
        var before = await RetryHistory(h, run.Id);
        var candidate = await Candidate(repo, run);
        Assert.Contains("dirty", candidate);
        await h.ReopenAsync();
        resumed = true;
        await h.StartLoopAsync();
        await h.Scheduler.ResumeAsync(run.Id);
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
        var task = Assert.Single(await h.Store.ListTasksAsync(run.Id), t => t.FixRound != null);
        var calls = (await h.Store.ListExecutionsAsync(run.Id)).Where(e => e.Task == task.Number).ToArray();
        Assert.Equal(["implement", "handoff-correction", "implement"], calls.Select(e => e.Stage));
        Assert.All(calls, e => Assert.Equal(1, e.Attempt));
        Assert.Equal(1, corrections);
        Assert.Single(h.Commands.Requests);
        var feedback = await h.Store.ListFeedbackAsync(run.Id, "implement", task.Number);
        Assert.Equal(["handoff-correction-requested", "handoff-correction-exhausted"], feedback.Select(f => f.Feedback.Reason));
        Assert.Equal(candidate, await Candidate(repo, (await h.Store.GetRunAsync(run.Id))!));
        var after = await RetryHistory(h, run.Id);
        foreach (var row in before) Assert.Equal(row.Value, after[row.Key]);
    }

    [Theory]
    [InlineData("spent")]
    [InlineData("blocked")]
    [InlineData("success")]
    public async Task Panel_gate_verification_repair_shares_authority_and_attempt(string outcome)
    {
        using var repo = new TempRepo("a.cs");
        repo.Git("remote", "add", "origin", repo.Path);
        await using var h = new Harness(gitRepo: repo.Path);
        h.Commands.On("check", FakeCommand.Pass(), FakeCommand.Fail(1, "compiler failed"), FakeCommand.Pass());
        string[]? initial = null;
        string? candidate = null;
        ScriptPanel(h, async (request, edit) =>
        {
            var ids = PanelReply.Ids(request);
            initial ??= ids;
            Assert.Equal(initial, ids);
            if (request.Tools == ToolProfile.WorktreeRead) return Reply(PanelReply.Success(request)!);
            if (edit == 1) return Reply("incomplete");
            Assert.Equal(ToolProfile.WorktreeEdit, request.Tools);
            Assert.Contains("compiler failed", request.Prompt);
            Assert.Equal(2, h.Commands.Requests.Count);
            var active = Assert.Single(await h.Store.ListRunsAsync());
            candidate = await Candidate(repo, active);
            Assert.Null((await h.Store.ListTasksAsync(active.Id)).Single(t => t.FixRound == 1).CommitSha);
            return Reply(outcome switch
            {
                "spent" => "Repaired the build:\n" + PanelReply.Success(request),
                "blocked" => Dispositions(Block(ids[0]), Address(ids[1])),
                _ => PanelReply.Success(request)!
            });
        }, git: true);
        var run = await h.ExecuteAsync(outcome == "success" ? RunState.Succeeded : RunState.Failed);
        var task = Assert.Single(await h.Store.ListTasksAsync(run.Id), t => t.FixRound != null);
        var calls = (await h.Store.ListExecutionsAsync(run.Id)).Where(e => e.Task == task.Number && e.Stage != "commit").ToArray();
        Assert.Equal(outcome == "success" ? new[] { "implement", "handoff-correction", "implement-repair", "review" }
            : ["implement", "handoff-correction", "implement-repair"], calls.Select(e => e.Stage));
        Assert.All(calls, e => Assert.Equal(1, e.Attempt));
        var repair = h.Runner.Calls.Last(c => c.Request.Role == "implement").Request;
        Assert.EndsWith("No preface, summary, code fence or trailing text.", repair.Prompt);
        var feedback = await h.Store.ListFeedbackAsync(run.Id, "implement", task.Number);
        Assert.Equal("handoff-correction-requested", feedback[0].Feedback.Reason);
        Assert.Equal("verify", feedback[1].Feedback.Source);
        Assert.Equal(outcome == "success" ? 3 : 2, h.Commands.Requests.Count);
        if (outcome != "success")
        {
            Assert.Equal(outcome == "spent" ? "handoff-correction-exhausted" : "blocked-handoff", feedback[2].Feedback.Reason);
            Assert.Equal(candidate, await Candidate(repo, run));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Panel_gate_stops_on_repeated_set_or_exhaustion_and_preserves_partial_edits(bool repeat)
    {
        using var repo = new TempRepo("a.cs");
        repo.Git("remote", "add", "origin", repo.Path);
        await using var h = new Harness(maxAttempts: repeat ? 4 : 2, gitRepo: repo.Path);
        string[]? ids = null;
        ScriptPanel(h, (request, edit) =>
        {
            ids ??= PanelReply.Ids(request);
            if (edit == 1) return Task.FromResult(Reply(Dispositions(Address(ids[0]), Block(ids[1]))));
            if (edit == 2) return Task.FromResult(Reply(Dispositions(Block(ids[0]), Block(ids[1]))));
            return Task.FromResult(Reply(request.Tools == ToolProfile.WorktreeRead
                ? Dispositions(Block(ids[1]), Block(ids[0])) : "malformed"));
        }, git: true);
        var run = await h.ExecuteAsync(RunState.Failed);
        var task = Assert.Single(await h.Store.ListTasksAsync(run.Id), t => t.FixRound != null);
        var feedback = (await h.Store.ListFeedbackAsync(run.Id, "implement", task.Number)).Select(f => f.Feedback).ToArray();
        var blocks = feedback.Where(f => f.Reason == "blocked-handoff").ToArray();
        Assert.Equal(repeat ? 3 : 2, blocks.Length);
        Assert.Equal([ids![1]], blocks[0].BlockedIds);
        Assert.Equal(ids, blocks[1].BlockedIds);
        Assert.Single(h.Commands.Requests);
        Assert.DoesNotContain(await h.Store.ListReviewsAsync(run.Id), r => r.Task == task.Number || r.Round == 2);
        Assert.Single(await h.Store.ListReviewDecisionsAsync(run.Id));
        Assert.All(blocks, b => Assert.Null(b.ReviewExecutionId));
        if (repeat)
        {
            Assert.Equal("handoff-correction-requested", feedback[^2].Reason);
            Assert.Equal("changed", blocks[^1].BlockedComparison);
            Assert.Contains("Consecutive", blocks[^1].Summary);
        }
        Assert.Equal($"change {blocks.Length + 1}\n", File.ReadAllText(Path.Combine(run.WorktreePath!, "a.cs")));
        Assert.Contains(blocks[^1].BlockedCandidateTree!, await Candidate(repo, run));
    }
}
