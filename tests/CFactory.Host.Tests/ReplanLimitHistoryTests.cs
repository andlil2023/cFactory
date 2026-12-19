using System.Net.Http.Json;
using CFactory.Contracts;
using CFactory.Core;
using CFactory.Dashboard.Components;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CFactory.Host.Tests;

public sealed class ReplanLimitHistoryTests : TaskRecoveryTestBase
{
    [Theory]
    [InlineData(3, 10)]
    [InlineData(0, 7)]
    [InlineData(3, 0)]
    public async Task Reopened_run_reports_decision_time_limits_not_current_configuration(int proposal, int lifetime)
    {
        await using var h = new Harness(maxReplans: 1, maxNewTasksPerReplan: proposal, maxReplacedTasksPerRun: lifetime) { ReportPlanConflict = true };
        var original = h.Runner.Handler!;
        h.Runner.Handler = (call, index, ct) => call.Request.Prompt.Contains("<recovery_evidence>")
            ? Task.FromResult(new AgentResult(true, null, 1, 1, """{"solvable":false,"reason":"Need an operator decision."}"""))
            : original(call, index, ct);
        var run = await h.FailAsync(lifetime == 0 ? RunState.Failed : RunState.NeedsClarification);
        await h.ReopenAsync(start: false);

        var current = h.Config with { MaxNewTasksPerReplan = 91, MaxReplacedTasksPerRun = 92, ApiPort = 0, PrSyncMinutes = 0 };
        await using var app = FactoryApp.Build(current, h.Store, h.Runner, h.Workspaces, h.Commands, [], h.Root, h.Root);
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        http.DefaultRequestHeaders.Host = "127.0.0.1:0"; // Configured host header; connect to the allocated loopback port.
        var detail = (await http.GetFromJsonAsync<RunDetailDto>($"/api/runs/{run.Id}"))!;
        if (lifetime == 0)
        {
            Assert.Empty(detail.Replans!);
            Assert.DoesNotContain(detail.Executions, e => e.Stage == "replan");
            Assert.Contains("No replan dispatched", detail.Run.FailureReason);
            return;
        }
        Assert.Equal("NeedsClarification", detail.Run.State);
        Assert.True(detail.Recovery?.CanResume);
        var decision = Assert.Single(detail.Replans!);
        Assert.False(decision.Solvable);
        Assert.Equal(new ReplanLimitsDto(proposal, lifetime), decision.Limits);
        await using var renderer = new HtmlRenderer(app.Services, app.Services.GetRequiredService<ILoggerFactory>());
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var block = await renderer.RenderComponentAsync<TasksBlock>(ParameterView.FromDictionary(new Dictionary<string, object?>
                { [nameof(TasksBlock.Tasks)] = detail.Tasks, [nameof(TasksBlock.Replans)] = detail.Replans }));
            return block.ToHtmlString();
        });
        Assert.Contains($"Decision limits: {proposal} new tasks per proposal; {lifetime} replaced tasks per run", html);
    }
}
