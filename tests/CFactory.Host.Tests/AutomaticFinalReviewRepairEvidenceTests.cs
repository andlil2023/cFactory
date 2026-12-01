using CFactory.Contracts;
using CFactory.Core;
using CFactory.Dashboard;
using CFactory.Dashboard.Components;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CFactory.Host.Tests;

public sealed class AutomaticFinalReviewRepairEvidenceTests
{
    [Theory]
    [InlineData(false, "Succeeded", "pass")]
    [InlineData(true, "ReviewFailed", "fail")]
    public async Task Reopened_history_and_dashboard_link_automatic_repair_to_original_round_and_checks(
        bool persistent, string state, string verdict)
    {
        await using var h = new AutomaticFinalReviewRepairTests.Harness(persistent: persistent);
        var run = await h.ExecuteAsync(Enum.Parse<RunState>(state));
        await h.ReopenAsync();

        var detail = (await new DtoMapper { Config = h.Config }.BuildDetailAsync(h.Store, run.Id))!;
        Assert.Equal(state, detail.Run.State);
        var repair = Assert.Single(detail.Tasks!, t => t.FixRound != null);
        Assert.Equal(1, repair.FixRound);
        Assert.Equal("Automatic repair of review findings (round 1)", repair.Title);
        Assert.Equal("Done", repair.State);
        Assert.NotNull(repair.CommitSha);
        Assert.Contains("Automatic final-review repair from round 1", repair.Description);
        Assert.Contains("First problem", repair.Description);
        Assert.Contains("Missing evidence", repair.Description);
        var evidence = detail.Evidence!;
        var decision = Assert.Single(evidence.Decisions);
        Assert.Equal((1, "send-back"), (decision.Round, decision.Action));
        Assert.Contains("Automatic final-review repair", decision.Note);
        Assert.Contains("round 1", decision.Note);
        Assert.Empty(decision.Dismissed);
        var original = Assert.Single(evidence.Reviewers, r => r.Name == "code-quality" && r.Round == 1);
        var finding = Assert.Single(original.Findings, f => f.Problem == "First problem");
        Assert.Equal("sent-back", finding.Decision);
        Assert.Contains(finding.Ref, decision.Selected);
        Assert.Equal("a.cs", finding.File);
        Assert.Equal(7, finding.Line);
        Assert.Equal("First fix", finding.Fix);
        Assert.Contains(evidence.Reviewers, r => r.Name == "code-quality" && r.Round == 2 && r.Status == verdict);
        Assert.Contains(evidence.Reviewers, r => r.Name == "acceptance" && r.Round == 2 && r.Status == verdict);
        Assert.All(evidence.Verify, v => Assert.True(v.Passed));
        Assert.NotEmpty(evidence.Verify);
        var implementation = Assert.Single(detail.Executions, e => e.Stage == "implement" && e.Task == repair.Number);
        Assert.Equal("Succeeded", implementation.State);
        Assert.Contains(detail.Reviews!, r => r.Task == repair.Number && r.Outcome == "approved");
        Assert.Contains(detail.Executions, e => e.Stage == "review:code-quality#2");

        // Render the actual existing blocks, not a second projection of the DTOs.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IRunActionSource>(new FactoryStateStore());
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        var tasksHtml = await RenderAsync<TasksBlock>(renderer, new() { ["Tasks"] = detail.Tasks! });
        Assert.Contains(repair.Title, tasksHtml);
        Assert.Contains("Done", tasksHtml);
        Assert.Contains(repair.CommitSha![..7], tasksHtml);
        var panelHtml = await RenderAsync<ReviewPanelBlock>(renderer, new()
        {
            ["Evidence"] = evidence, ["RunId"] = run.Id, ["State"] = state,
        });
        Assert.Contains("Automatic final-review repair", panelHtml);
        Assert.Contains("round 1", panelHtml);
        Assert.Contains("Round 1", panelHtml);
        Assert.Contains("round 2 of", panelHtml);
        Assert.Contains("First problem", panelHtml);
        Assert.Contains("First fix", panelHtml);
        Assert.Contains("a.cs:7", panelHtml);
        Assert.Contains("Missing evidence", panelHtml);
        Assert.Contains($"badge-{verdict}", panelHtml);
        var checksHtml = await RenderAsync<EvidenceBlock>(renderer, new() { ["Evidence"] = evidence });
        Assert.Contains("verify-passed", checksHtml);
        var executionsHtml = await RenderAsync<ExecutionsBlock>(renderer, new()
        {
            ["Executions"] = detail.Executions, ["ShowTask"] = true, ["RunState"] = state,
        });
        Assert.Contains("implement", executionsHtml);
        Assert.Contains($"<td>{repair.Number}</td>", executionsHtml);
        Assert.Contains("review:code-quality#2", executionsHtml);
    }

    private static Task<string> RenderAsync<T>(HtmlRenderer renderer, Dictionary<string, object?> parameters)
        where T : IComponent => renderer.Dispatcher.InvokeAsync(async () =>
        {
            var rendered = await renderer.RenderComponentAsync<T>(ParameterView.FromDictionary(parameters));
            return rendered.ToHtmlString();
        });
}
