using System.Net;
using System.Net.Http.Json;
using CFactory.Contracts;
using CFactory.Core;
using CFactory.Core.Tests;
using Microsoft.Extensions.Time.Testing;

namespace CFactory.Host.Tests;

public class PrSyncOutcomeApiTests
{
    [Fact]
    public async Task Edited_outcomes_reach_scorecards_and_filtered_metrics_for_both_providers()
    {
        const string sha = "1111111111111111111111111111111111111111";
        const string head = "2222222222222222222222222222222222222222";
        var created = DateTimeOffset.UtcNow.AddHours(-4);
        var merged = created.AddHours(2);
        var revert = merged.AddMinutes(1);
        var commands = new FakeCommandRunner()
            .On("az repos pr show --id 7 --output json", FakeCommand.Pass($$"""{"status":"completed","creationDate":"{{created:O}}","closedDate":"{{merged:O}}","title":"Change","lastMergeSourceCommit":{"commitId":"{{head}}"},"targetRefName":"refs/heads/main"}"""))
            .On("gh pr view 8 --repo github.com/owner/repo --json state,createdAt,closedAt,mergedAt,headRefOid,baseRefName,title", FakeCommand.Pass($$"""{"state":"MERGED","createdAt":"{{created:O}}","mergedAt":"{{merged:O}}","headRefOid":"{{head}}","baseRefName":"main","title":"Change"}"""))
            .On("az repos pr list --status completed --target-branch main --output json", FakeCommand.Pass($$"""[{"pullRequestId":99,"title":"Revert Change","closedDate":"{{revert:O}}"}]"""))
            .On("gh pr list --repo github.com/owner/repo --state merged --base main --json number,title,mergedAt", FakeCommand.Pass($$"""[{"number":99,"title":"Revert Change","mergedAt":"{{revert:O}}"}]"""))
            .On($"git rev-list --count {sha}..{head}", FakeCommand.Pass("2"))
            .On($"git diff --numstat {sha} {head}", FakeCommand.Pass("7\t1\ta.cs"));
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), commands: new StdoutCommandRunner(commands), startScheduler: false);
        async Task<Run> Add(string repo, string provider, long pr)
        {
            var run = await factory.Store.AddRunAsync("text", "Change", PbiSnapshot.Create("b"), repo: repo, repoPath: @"C:\repo", hostingProvider: provider, githubRepository: provider == GitHosting.GitHub ? "owner/repo" : null);
            await factory.Store.AddTasksAsync(run.Id, 1, [new TaskDraft("Task", "do it", ["c1"], ["src"])]);
            await factory.Store.SetTaskDoneAsync(run.Id, 1, sha, ["a.cs"], 10, 2);
            await factory.Store.SetRunCommitAsync(run.Id, sha, ["a.cs"]);
            await factory.Store.SetRunPullRequestAsync(run.Id, pr, "http://pr/" + pr);
            await factory.Store.SetRunStateAsync(run.Id, RunState.Running);
            await factory.Store.SetRunStateAsync(run.Id, RunState.Succeeded);
            return (await factory.Store.GetRunAsync(run.Id))!;
        }
        var azure = await Add("azure", GitHosting.AzureDevOps, 7);
        var github = await Add("github", GitHosting.GitHub, 8);
        foreach (var run in new[] { azure, github })
        {
            var response = await factory.Http.PostAsync($"/api/runs/{run.Id}/pr-sync", null);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var result = (await response.Content.ReadFromJsonAsync<PrSyncResultDto>())!;
            Assert.Empty(result.Failures);
            var outcome = Assert.Single(result.Synced);
            Assert.Equal("completed", outcome.Status);
            Assert.Equal(created, outcome.CreatedAt);
            Assert.Equal(merged, outcome.ClosedAt);
            Assert.False(outcome.MergedAsIs);
            Assert.Equal(2, outcome.HumanCommits);
            Assert.Equal(7, outcome.HumanLinesAdded);
            Assert.Equal(1, outcome.HumanLinesRemoved);
            Assert.Equal(99, outcome.RevertPrId);
            Assert.False(outcome.Final);
            var card = (await factory.Http.GetFromJsonAsync<ScorecardDto>($"/api/runs/{run.Id}/scorecard"))!;
            Assert.Equal("completed", card.PrStatus);
            Assert.False(card.MergedAsIs);
            Assert.Equal(2, card.HumanCommits);
            Assert.Equal(7, card.HumanLinesAdded);
            Assert.Equal(1, card.HumanLinesRemoved);
            Assert.Equal(99, card.RevertPrId);
            Assert.Equal((merged - run.FinishedAt!.Value).TotalSeconds, card.TimeToMergeSeconds!.Value, 3);
        }
        // Both outcomes must exist before either filter is checked, so cross-repository leakage is observable.
        foreach (var run in new[] { azure, github })
        {
            var metrics = (await factory.Http.GetFromJsonAsync<MetricsDto>($"/api/metrics?repo={run.Repo}"))!.Total;
            Assert.Equal(1, metrics.PrCompleted);
            Assert.Equal(0, metrics.MergedAsIsRate!.Value);
            Assert.Equal(new FigureDto(0.4, 1, 0), metrics.HumanLinesShare);
            Assert.Equal((merged - created).TotalSeconds, metrics.TimeToMergeMedianSeconds!.Value!.Value, 3);
            // Revert rates include only final completed outcomes, even when a revert is already visible.
            Assert.Null(metrics.PossibleRevertRate!.Value);
        }
        var aging = new PullRequestSyncService(factory.Store, new StdoutCommandRunner(commands), factory.Config, new FakeTimeProvider(merged.AddDays(31)));
        foreach (var run in new[] { azure, github })
        {
            var final = Assert.Single((await aging.SyncRunAsync(run.Id))!.Synced);
            Assert.True(final.Final);
            Assert.Equal(99, final.RevertPrId);
            var card = (await factory.Http.GetFromJsonAsync<ScorecardDto>($"/api/runs/{run.Id}/scorecard"))!;
            Assert.Equal(99, card.RevertPrId);
            var metrics = (await factory.Http.GetFromJsonAsync<MetricsDto>($"/api/metrics?repo={run.Repo}"))!.Total;
            Assert.Equal(new FigureDto(1, 1, 0), metrics.PossibleRevertRate);
        }
    }
}
