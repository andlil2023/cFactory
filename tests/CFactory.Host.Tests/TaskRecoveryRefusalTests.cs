using System.Diagnostics;
using System.Text.Json;
using CFactory.Contracts;
using CFactory.Core;
using CFactory.Core.Tests;
using CFactory.Storage;
using CFactory.Workspaces;
using Microsoft.Data.Sqlite;

namespace CFactory.Host.Tests;

public sealed class TaskRecoveryRefusalTests : TaskRecoveryTestBase
{
    [Theory]
    [InlineData("unsafe")]
    [InlineData("advanced-head")]
    [InlineData("no-edits")]
    [InlineData("usage-limit")]
    public async Task Unsafe_or_ineligible_failure_never_offers_a_checkpoint_or_hides_diagnostic(string failure)
    {
        await using var h = new Harness(true);
        var handler = h.Runner.Handler!;
        h.Runner.Handler = async (call, output, ct) =>
        {
            var result = await handler(call, output, ct);
            if (result.Success) return result;
            var path = call.Request.WorkingDirectory;
            if (failure == "unsafe")
            {
                File.SetAttributes(Path.Combine(path, ".git"), FileAttributes.Normal);
                File.WriteAllText(Path.Combine(path, ".git"), "gitdir: tampered");
            }
            if (failure == "advanced-head") Harness.Git(path, "commit", "--allow-empty", "--quiet", "-m", "unexpected");
            if (failure == "no-edits")
            {
                Harness.Git(path, "checkout", "--", "seed.txt");
                File.Delete(Path.Combine(path, "partial.txt"));
            }
            return failure == "usage-limit" ? result with { UsageLimited = true, LimitResetsAt = DateTimeOffset.UtcNow.AddHours(1) } : result;
        };
        var run = await h.FailAsync(failure == "usage-limit" ? RunState.Paused : RunState.Failed);
        var execution = (await h.Store.ListExecutionsAsync(run.Id)).Last(e => e.Stage == "implement");
        Assert.Null(await h.Store.GetTaskCheckpointAsync(run.Id, 1, execution.Task!.Value, execution.Id));
        if (failure != "usage-limit") Assert.Contains("provider connection interrupted", run.FailureReason!);
        else Assert.Equal(ExecutionState.Limited, execution.State);
    }

    [Fact]
    public async Task Unsupported_provider_refuses_resume_without_a_clean_fallback()
    {
        await using var h = new Harness(true);
        var failed = await h.FailAsync();
        var request = await h.RequestAsync(failed);
        await h.ReopenAsync(start: false);
        var provider = new FakeWorkspaceProvider();
        h.UseWorkspaces(provider);
        var ex = await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.RetryAsync(failed.Id, null, request));
        Assert.Contains("does not support validated checkpoints", ex.Message);
        Assert.Equal("partial 2\n", File.ReadAllText(Path.Combine(failed.WorktreePath!, "seed.txt")));
        Assert.DoesNotContain("reset", provider.Calls);
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(failed.Id), e => e.Stage == "retry");
    }

    [Fact]
    public async Task Failed_clean_reset_releases_the_claim_without_publishing_replacements()
    {
        await using var h = new Harness(true);
        var failed = await h.FailAsync();
        var request = await h.RequestAsync(failed, TaskRecoveryMode.Clean);
        await h.ReopenAsync(start: false);
        var provider = new FakeWorkspaceProvider();
        provider.Throws["reset"] = new WorkspaceException("reset unavailable");
        h.UseWorkspaces(provider);
        var error = await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.RetryAsync(failed.Id, null, request));
        Assert.Contains("reset unavailable", error.Message);
        Assert.Equal(3, (await h.Store.ListTasksAsync(failed.Id)).Count);
        Assert.Equal(RunState.Failed, (await h.Store.GetRunAsync(failed.Id))!.State);
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(failed.Id), e => e.Stage == "retry");
        var source = request.Source;
        Assert.NotNull(await h.Store.TryClaimTaskRecoveryAsync(failed.Id, source.Plan, source.TaskNumber, source.ExecutionId));
    }

    [Fact]
    public async Task Dispatch_revalidates_queued_checkpoint_before_calling_agent()
    {
        await using var h = new Harness(true);
        var failed = await h.FailAsync();
        var request = await h.RequestAsync(failed);
        await h.ReopenAsync(start: false);
        await h.Scheduler.RetryAsync(failed.Id, null, request);
        File.AppendAllText(Path.Combine(failed.WorktreePath!, "seed.txt"), "after queue");
        var calls = h.Runner.Calls.Count;
        h.Start();
        await h.Notifier.WaitForRunStateAsync(failed.Id, RunState.Failed);
        Assert.Equal(calls, h.Runner.Calls.Count);
        Assert.Contains("changed", (await h.Store.GetRunAsync(failed.Id))!.FailureReason!, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("after queue", File.ReadAllText(Path.Combine(failed.WorktreePath!, "seed.txt")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Verification_plan_follows_real_workspace_through_review_and_restart(bool writeRequiredTests)
    {
        await using var h = new Harness();
        h.Config.Repos["r"] = h.Config.Repos["r"] with { FinalVerification = true };
        File.WriteAllText(Path.Combine(h.Repo, "integration.test"), "existing integration verification\n");
        Harness.Git(h.Repo, "add", "integration.test");
        Harness.Git(h.Repo, "commit", "--quiet", "-m", "existing integration test");
        h.Runner.Handler = (call, _, _) =>
        {
            var request = call.Request;
            string? answer = null;
            if (request.Role == "investigate") answer = """
                {"summary":"verification","criteria":[
                  {"id":"AC1","text":"Existing integration remains","check":"test","verification":{"risk":"existing path","existingEvidence":"integration.test","gaps":"none","level":"integration","ownership":"none"}},
                  {"id":"AC2","text":"Failure is covered","check":"test","verification":{"risk":"failure path","existingEvidence":"unknown","gaps":"missing failure case","level":"integration","ownership":"Deliver"}},
                  {"id":"AC3","text":"Required unit test exists","check":"test","verification":{"risk":"boundary","existingEvidence":"unknown","gaps":"PBI requires unit test","level":"unit","ownership":"Deliver"}}
                ],"gaps":[],"tasks":[{"title":"Deliver","description":"Deliver behavior and required tests","criteria":["AC1","AC2","AC3"]}]}
                """;
            else if (request.Role == "implement")
            {
                File.WriteAllText(Path.Combine(request.WorkingDirectory, "behavior.txt"), "implemented\n");
                if (writeRequiredTests)
                {
                    File.WriteAllText(Path.Combine(request.WorkingDirectory, "failure.test"), "failure case\n");
                    File.WriteAllText(Path.Combine(request.WorkingDirectory, "required-unit.test"), "boundary case\n");
                }
            }
            else if (request.Role == "review")
            {
                var integration = File.Exists(Path.Combine(request.WorkingDirectory, "integration.test"));
                var failure = File.Exists(Path.Combine(request.WorkingDirectory, "failure.test"));
                var required = File.Exists(Path.Combine(request.WorkingDirectory, "required-unit.test"));
                if (request.Prompt.StartsWith("## Your focus", StringComparison.Ordinal))
                    answer = JsonSerializer.Serialize(new { summary = "final", criteria = new[] {
                        new { id = "AC1", met = integration, reason = "integration.test" },
                        new { id = "AC2", met = failure, reason = "failure.test" },
                        new { id = "AC3", met = required, reason = "required-unit.test" } }, findings = Array.Empty<object>() });
                else
                    answer = JsonSerializer.Serialize(new { summary = "workspace inspection", findings =
                        new[] { (integration, "AC1"), (failure, "AC2"), (required, "AC3") }
                            .Where(x => !x.Item1).Select(x => new { severity = "must", criterion = x.Item2, problem = "Required verification file is missing" }).ToArray() });
            }
            return Task.FromResult(new AgentResult(true, null, 1, 1, answer));
        };
        var run = await h.FailAsync(writeRequiredTests ? RunState.Succeeded : RunState.Failed,
            "Keep the existing integration behavior, cover failure, and add an explicit unit test.");
        var reviews = await h.Store.ListReviewsAsync(run.Id);
        var criterion = (await h.Store.GetSpecificationAsync(run.Id))!.Criteria;
        Assert.Equal("integration.test", criterion[0].Verification!.ExistingEvidence);
        Assert.Equal("missing failure case", criterion[1].Verification!.Gaps);
        Assert.Equal("unit", criterion[2].Verification!.Level);
        if (writeRequiredTests)
        {
            Assert.All(reviews, r => Assert.True(r.Approved));
            Assert.Contains(reviews, r => r.Task is null);
            Assert.True(Assert.Single(await h.Store.ListFinalVerificationsAsync(run.Id)).Completed);
            Assert.Single(await h.Store.ListTasksAsync(run.Id));
            var changed = Harness.Git(h.Repo, "show", "--format=", "--name-only", $"cfactory/run-{run.Id}");
            Assert.Contains("required-unit.test", changed);
            Assert.DoesNotContain("integration.test", changed);
        }
        else
        {
            Assert.Contains(reviews, r => !r.Approved && r.Findings.Any(f => f.Criterion == "AC2" && f.Severity == RuleSeverity.Must));
            Assert.DoesNotContain(reviews, r => r.Task is null);
            Assert.Empty(await h.Store.ListFinalVerificationsAsync(run.Id));
        }
        await h.ReopenAsync(start: false);
        var persisted = (await h.Store.GetSpecificationAsync(run.Id))!.Criteria;
        Assert.Equal(criterion[0].Verification, persisted[0].Verification);
        Assert.Equal(criterion[2].Verification, persisted[2].Verification);
    }

    [Fact]
    public async Task Unreadable_decision_consumes_one_lifetime_slot_across_reopen_and_operator_retry()
    {
        await using var h = new Harness(maxReplans: 1);
        // The script returns investigation JSON (no solvable decision) on both replan dispatches.
        var failed = await h.FailAsync();
        var attempts = (await h.Store.ListExecutionsAsync(failed.Id)).Where(e => e.Stage == "replan").ToArray();
        Assert.Equal(new[] { 1, 2 }, attempts.Select(e => e.Attempt));
        Assert.Empty(await h.Store.ListReplansAsync(failed.Id));
        await h.ReopenAsync(start: false);
        h.Recovering = false;
        await h.Scheduler.RetryAsync(failed.Id, null);
        h.Start();
        await h.Notifier.WaitForRunStateAsync(failed.Id, RunState.Failed);
        var reason = (await h.Store.GetRunAsync(failed.Id))!.FailureReason;
        Assert.Contains("Lifetime replan budget exhausted (1/1)", reason);
        Assert.Contains("Open blockers:", reason);
        Assert.Equal(attempts.Select(e => e.Id),
            (await h.Store.ListExecutionsAsync(failed.Id)).Where(e => e.Stage == "replan").Select(e => e.Id));
    }
}
