using System.Net;
using System.Net.Http.Json;
using CFactory.Contracts;
using CFactory.Core;

namespace CFactory.Host.Tests;

public class TestFactoryTests
{
    private static readonly SubmitRequest Valid = new("text", "Add a logout button", "Add a logout button. AC: back to login.");

    [Fact]
    public async Task Without_the_scheduler_a_queued_run_stays_queued_and_the_api_answers()
    {
        string directory;
        await using (var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false))
        {
            directory = factory.Directory;
            var run = await factory.Store.AddRunAsync("text", "T", PbiSnapshot.Create("b"));
            var response = await factory.Http.PostAsJsonAsync("/api/runs", Valid);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);

            await Task.Delay(1000);

            Assert.Equal(RunState.Queued, (await factory.Store.GetRunAsync(run.Id))!.State);
            Assert.Empty(await factory.Store.ListExecutionsAsync(run.Id));
            Assert.Equal(HttpStatusCode.OK, (await factory.Http.GetAsync("/api/health")).StatusCode);
        }
        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public async Task A_default_factory_still_runs_a_submitted_run_to_succeeded()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var created = (await (await factory.Http.PostAsJsonAsync("/api/runs", Valid)).Content.ReadFromJsonAsync<RunDto>())!;

        var run = await Poll.UntilAsync(async () => (await factory.Store.GetRunAsync(created.Id))!, r => r.State == RunState.Succeeded);

        Assert.Equal(RunState.Succeeded, run.State);
    }

    [Theory]
    [InlineData(RunState.Succeeded)]
    [InlineData(RunState.Failed)]
    [InlineData(RunState.ReviewFailed)]
    [InlineData(RunState.Blocked)]
    [InlineData(RunState.NeedsClarification)]
    public async Task Seeded_runs_keep_their_state_and_fields_under_a_live_scheduler(RunState state)
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var seeded = new List<Run>();
        for (var i = 0; i < 3; i++)
            seeded.Add(await factory.SeedRunAsync(state, "pbi:5", "Seeded", PbiSnapshot.Create("body " + i), "cfactory", @"C:\repos\cfactory",
                branch: "cfactory/run-x", worktreePath: @"C:\w", failureReason: "why"));

        var submitted = (await (await factory.Http.PostAsJsonAsync("/api/runs", Valid)).Content.ReadFromJsonAsync<RunDto>())!;
        await Poll.UntilAsync(async () => (await factory.Store.GetRunAsync(submitted.Id))!, r => r.State == RunState.Succeeded);
        await Task.Delay(300);

        var finalStates = state is RunState.Succeeded or RunState.Failed or RunState.NeedsClarification;
        foreach (var run in seeded)
        {
            var read = (await factory.Store.GetRunAsync(run.Id))!;
            Assert.Equal(state, read.State);
            Assert.Equal(("pbi:5", "Seeded", "cfactory", @"C:\repos\cfactory"), (read.Source, read.Title, read.Repo, read.RepoPath));
            Assert.Equal(("cfactory/run-x", @"C:\w", "why"), (read.Branch, read.WorktreePath, read.FailureReason));
            Assert.Equal(PbiSnapshot.Create("body " + seeded.IndexOf(run)).Sha256, read.Snapshot.Sha256);
            Assert.NotNull(read.StartedAt);
            Assert.Equal(finalStates, read.FinishedAt is not null);
            Assert.Empty(await factory.Store.ListExecutionsAsync(run.Id));
        }
    }

    [Fact]
    public async Task A_seeded_paused_run_keeps_its_resume_time_and_open_pause()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var resumeAt = DateTimeOffset.UtcNow.AddHours(3);
        var paused = await factory.SeedRunAsync(RunState.Paused, resumeAt: resumeAt);

        var submitted = (await (await factory.Http.PostAsJsonAsync("/api/runs", Valid)).Content.ReadFromJsonAsync<RunDto>())!;
        await Task.Delay(1000);

        // A paused run holds the queue (see RunSchedulerUsageLimitTests.While_a_run_is_paused_no_queued_run_starts),
        // so the live scheduler leaves the new run queued and neither resumes nor runs the seeded one.
        Assert.Equal(RunState.Queued, (await factory.Store.GetRunAsync(submitted.Id))!.State);
        Assert.Empty(await factory.Store.ListExecutionsAsync(submitted.Id));
        var read = (await factory.Store.GetRunAsync(paused.Id))!;
        Assert.Equal(RunState.Paused, read.State);
        Assert.Equal(resumeAt.ToUnixTimeSeconds(), read.ResumeAt!.Value.ToUnixTimeSeconds());
        Assert.Null(Assert.Single(await factory.Store.ListPausesAsync(paused.Id)).ResumedAt);
        Assert.Empty(await factory.Store.ListExecutionsAsync(paused.Id));
    }
}
