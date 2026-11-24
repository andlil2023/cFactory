using System.Net;
using System.Net.Http.Json;
using CFactory.Contracts;

namespace CFactory.Host.Tests;

public class ApiTests
{
    private static readonly SubmitRequest Valid = new("text", "Add a logout button", "Add a logout button. AC: back to login.");

    private static async Task<RunDto> SubmitAsync(TestFactory factory, SubmitRequest? request = null)
    {
        var response = await factory.Http.PostAsJsonAsync("/api/runs", request ?? Valid);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<RunDto>())!;
    }

    private static Task<RunDto> WaitForStateAsync(TestFactory factory, long id, string state) =>
        Poll.UntilAsync(async () => (await factory.Http.GetFromJsonAsync<RunDetailDto>($"/api/runs/{id}"))!.Run,
            run => run.State == state);

    [Fact]
    public async Task Request_with_Origin_is_forbidden_and_factory_stays_up()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/shutdown");
        request.Headers.Add("Origin", "http://evil.example");
        var response = await factory.Http.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        var health = await factory.Http.GetAsync("/api/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
    }

    [Fact]
    public async Task Request_with_foreign_Host_is_forbidden()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/runs");
        request.Headers.Host = "evil.example";
        Assert.Equal(HttpStatusCode.Forbidden, (await factory.Http.SendAsync(request)).StatusCode);

        var wrongPort = new HttpRequestMessage(HttpMethod.Get, "/api/health");
        wrongPort.Headers.Host = "127.0.0.1:1";
        Assert.Equal(HttpStatusCode.Forbidden, (await factory.Http.SendAsync(wrongPort)).StatusCode);
    }

    [Fact]
    public async Task Localhost_Host_header_is_allowed()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/health");
        request.Headers.Host = $"localhost:{factory.Config.ApiPort}";
        Assert.Equal(HttpStatusCode.OK, (await factory.Http.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task Health_ok()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var response = await factory.Http.GetAsync("/api/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"status\":\"ok\"", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Submit_returns_201_and_run_becomes_succeeded()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var created = await SubmitAsync(factory);
        Assert.Equal("Add a logout button", created.Title);
        Assert.Equal("text", created.Source);

        var run = await WaitForStateAsync(factory, created.Id, "Succeeded");
        Assert.Equal("Succeeded", run.State);
        Assert.Equal("haiku", run.Model);
        Assert.Equal(11, run.InputTokens);
        Assert.Equal(22, run.OutputTokens);

        var list = await factory.Http.GetFromJsonAsync<List<RunDto>>("/api/runs");
        Assert.Equal([created.Id], list!.Select(r => r.Id));
    }

    [Theory]
    [InlineData("", "text")]
    [InlineData("  ", "text")]
    [InlineData("title", "")]
    public async Task Submit_empty_title_or_text_400(string title, string text)
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var response = await factory.Http.PostAsJsonAsync("/api/runs", new SubmitRequest("text", title, text));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Get_unknown_404()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var response = await factory.Http.GetAsync("/api/runs/999");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Detail_includes_snapshot_text_executions_and_output()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var created = await SubmitAsync(factory);
        await WaitForStateAsync(factory, created.Id, "Succeeded");

        var detail = (await factory.Http.GetFromJsonAsync<RunDetailDto>($"/api/runs/{created.Id}"))!;
        Assert.Equal(Valid.SnapshotText, detail.SnapshotText);
        Assert.Equal(created.SnapshotSha256, detail.Run.SnapshotSha256);
        var execution = Assert.Single(detail.Executions);
        Assert.Equal("summarise", execution.Stage);
        Assert.Equal("Succeeded", execution.State);
        Assert.Equal(2, detail.Output.Count);
        Assert.All(detail.Output, o => Assert.Equal(execution.Id, o.ExecutionId));
        Assert.Equal("system", detail.Output[0].Kind);
        Assert.Equal("summarise, attempt 1 of 3", detail.Output[0].Text);
        Assert.Equal("text", detail.Output[1].Kind);
        Assert.Equal("Summary: logout button", detail.Output[1].Text);
    }

    [Fact]
    public async Task Stop_running_returns_200_and_state_stopped()
    {
        var runner = new FakeAgentRunner { Hold = true };
        await using var factory = await TestFactory.StartAsync(runner);
        var created = await SubmitAsync(factory);
        await runner.Started;

        var response = await factory.Http.PostAsync($"/api/runs/{created.Id}/stop", null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var run = await WaitForStateAsync(factory, created.Id, "Stopped");
        Assert.Equal("Stopped", run.State);
    }

    [Fact]
    public async Task Stop_finished_409()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var created = await SubmitAsync(factory);
        await WaitForStateAsync(factory, created.Id, "Succeeded");

        var response = await factory.Http.PostAsync($"/api/runs/{created.Id}/stop", null);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task Stop_unknown_404()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var response = await factory.Http.PostAsync("/api/runs/999/stop", null);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Shutdown_returns_202_stops_running_agents_and_exits()
    {
        var runner = new FakeAgentRunner { Hold = true };
        await using var factory = await TestFactory.StartAsync(runner);
        var created = await SubmitAsync(factory);
        await runner.Started;

        var stopped = new TaskCompletionSource();
        factory.App.Lifetime.ApplicationStopping.Register(() => stopped.TrySetResult());
        var response = await factory.Http.PostAsync("/api/shutdown", null);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        // StartAsync-hosted apps only signal the stop; a real `start` waits on it and stops the host.
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await factory.App.StopAsync();

        // The factory is down; read the stored state straight from the database.
        await using var store = new CFactory.Storage.SqliteRunStore(Path.Combine(factory.Directory, "factory.db"), TimeProvider.System);
        await store.InitializeAsync();
        Assert.Equal(CFactory.Core.RunState.Stopped, (await store.GetRunAsync(created.Id))!.State);
    }

    [Fact]
    public async Task Listens_on_loopback_only()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        Assert.Equal([$"http://127.0.0.1:{factory.Config.ApiPort}"], factory.App.Urls);
    }

    [Theory]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("POST")]
    [InlineData("DELETE")]
    public async Task No_route_modifies_snapshot(string method)
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var created = await SubmitAsync(factory);
        var request = new HttpRequestMessage(new HttpMethod(method), $"/api/runs/{created.Id}")
        {
            Content = JsonContent.Create(new SubmitRequest("text", "x", "changed")),
        };
        var response = await factory.Http.SendAsync(request);
        Assert.True(response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed, response.StatusCode.ToString());

        var detail = (await factory.Http.GetFromJsonAsync<RunDetailDto>($"/api/runs/{created.Id}"))!;
        Assert.Equal(Valid.SnapshotText, detail.SnapshotText);
    }
}
