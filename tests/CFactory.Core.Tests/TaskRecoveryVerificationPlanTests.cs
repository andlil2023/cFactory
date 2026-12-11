using System.Text;
using System.Text.Json;
using CFactory.Core;

namespace CFactory.Core.Tests;

public sealed class TaskRecoveryVerificationPlanTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Verification_plan_follows_real_workspace_through_review_and_restart(bool writeRequiredTests)
    {
        await using var h = new TaskRecoveryHarness();
        h.Config.Repos["r"] = h.Config.Repos["r"] with { FinalVerification = true };
        h.Workspaces.SeedFiles["integration.test"] = Encoding.UTF8.GetBytes("existing integration verification\n");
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
                var integration = File.Exists(Path.Combine(request.WorkingDirectory, "integration.test")) &&
                    File.ReadAllText(Path.Combine(request.WorkingDirectory, "integration.test")) == "existing integration verification\n";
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
                            .Where(x => !x.Item1).Select(x => new { severity = "must", criterion = x.Item2, problem = "Required verification file is missing",
                                criterionEvidence = new { kind = "test-gap", trigger = x.Item2 == "AC2" ? "The failure case occurs" : "The required unit boundary is exercised",
                                    failure = "The required behavior is not verified", inspection = new { result = "no-tests-found",
                                        searched = "Synthetic workspace verification files", missing = x.Item2 == "AC2" ? "No failure case test exists" : "No required unit test exists" } } }).ToArray() });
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
            var changed = Assert.Single(h.Workspaces.Commits).Paths;
            Assert.Contains("behavior.txt", changed);
            Assert.Contains("failure.test", changed);
            Assert.Contains("required-unit.test", changed);
            Assert.DoesNotContain("integration.test", changed);
        }
        else
        {
            Assert.Contains(reviews, r => !r.Approved && r.Findings.Any(f => f.Criterion == "AC2" && f.Severity == RuleSeverity.Must));
            Assert.Contains(reviews, r => !r.Approved && r.Findings.Any(f => f.Criterion == "AC3" && f.Severity == RuleSeverity.Must));
            Assert.DoesNotContain(reviews, r => r.Task is null);
            Assert.Empty(await h.Store.ListFinalVerificationsAsync(run.Id));
        }
        await h.ReopenAsync();
        var persisted = (await h.Store.GetSpecificationAsync(run.Id))!.Criteria;
        Assert.Equal(criterion[0].Verification, persisted[0].Verification);
        Assert.Equal(criterion[1].Verification, persisted[1].Verification);
        Assert.Equal(criterion[2].Verification, persisted[2].Verification);
    }
}
